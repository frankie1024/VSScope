mod analysis;
mod autocrop;
#[cfg(any(test, feature = "bench-gpu"))]
mod bench_gpu;
mod diagnostics;
mod export;
mod icc_profiles;
mod repair;
mod shm;

use std::collections::{HashMap, HashSet, VecDeque};
use std::fs::File;
use std::io::{self, BufRead, BufWriter, Write};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::Instant;

use vsscope_gpu::{CompareSlotInput, VulkanVideoPipeline};
use vsscope_proto::{
    AlphaMode, PlaneViewMode, PluginDescriptor, PluginFunctionDescriptor, WorkerRequest,
    WorkerResponse,
};
use vsscope_vs_sys::{VsFrameRef, VsRuntime, VsScriptSession};

fn fetch_cached_frame(
    session: &VsScriptSession,
    cache: &mut FrameLruCache,
    generation: u64,
    output_index: i32,
    frame_number: u32,
) -> Result<(VsFrameRef, bool), vsscope_vs_sys::VsError> {
    let key = (generation, output_index, frame_number);
    if let Some(cached) = cache.get(key) {
        return Ok((cached, true));
    }
    let f = session.get_frame(output_index, frame_number)?;
    cache.insert(key, f.clone());
    Ok((f, false))
}

struct FrameLruCache {
    budget_bytes: usize,
    used_bytes: usize,
    order: VecDeque<(u64, i32, u32)>,
    entries: HashMap<(u64, i32, u32), (VsFrameRef, usize)>,
}

impl FrameLruCache {
    fn new(budget_mb: u32) -> Self {
        Self {
            budget_bytes: (budget_mb.max(64) as usize) * 1024 * 1024,
            used_bytes: 0,
            order: VecDeque::new(),
            entries: HashMap::new(),
        }
    }

    fn clear(&mut self) {
        self.entries.clear();
        self.order.clear();
        self.used_bytes = 0;
    }

    fn get(&mut self, key: (u64, i32, u32)) -> Option<VsFrameRef> {
        let frame = self.entries.get(&key).map(|(f, _)| f.clone())?;
        if let Some(pos) = self.order.iter().position(|k| *k == key) {
            self.order.remove(pos);
            self.order.push_back(key);
        }
        Some(frame)
    }

    fn insert(&mut self, key: (u64, i32, u32), frame: VsFrameRef) {
        let bytes = frame.byte_size().max(4096);
        if bytes > self.budget_bytes {
            return;
        }
        if let Some((_, old_bytes)) = self.entries.remove(&key) {
            self.used_bytes = self.used_bytes.saturating_sub(old_bytes);
            if let Some(pos) = self.order.iter().position(|k| *k == key) {
                self.order.remove(pos);
            }
        }
        while self.used_bytes + bytes > self.budget_bytes {
            let Some(evict_key) = self.order.pop_front() else {
                break;
            };
            if let Some((_, b)) = self.entries.remove(&evict_key) {
                self.used_bytes = self.used_bytes.saturating_sub(b);
            }
        }
        self.used_bytes += bytes;
        self.order.push_back(key);
        self.entries.insert(key, (frame, bytes));
    }
}

fn fetch_cached_alpha_frame(
    session: &VsScriptSession,
    alpha_cache: &mut FrameLruCache,
    generation: u64,
    output_index: i32,
    frame_number: u32,
) -> Option<VsFrameRef> {
    let key = (generation, output_index, frame_number);
    if let Some(cached) = alpha_cache.get(key) {
        return Some(cached);
    }
    let alpha = session.get_alpha_frame(output_index, frame_number).ok().flatten()?;
    alpha_cache.insert(key, alpha.clone());
    Some(alpha)
}

static IPC_IN: OnceLock<File> = OnceLock::new();
static IPC_OUT: OnceLock<Mutex<BufWriter<File>>> = OnceLock::new();

/// Duplicates the process's original stdin & stdout pipes into private IPC handles and redirects
/// OS fd 0 / STD_INPUT_HANDLE to NUL (or /dev/null) and OS fd 1 / STD_OUTPUT_HANDLE to stderr.
///
/// Isolating stdout prevents Python `print()` or VapourSynth plugin `printf()` from corrupting
/// JSON-lines IPC. Isolating stdin prevents Windows NPFS.sys kernel deadlocks when third-party
/// DLLs (e.g. MinGW-compiled `libscipy_openblas64` loaded by `numpy`/`awsmfunc`) call
/// `GetFileType(STD_INPUT_HANDLE)` inside `DllMain` while our reader thread is blocked in `ReadFile`.
fn isolate_ipc_stdio() {
    #[cfg(windows)]
    {
        use std::ffi::c_void;
        use std::os::windows::io::{FromRawHandle, IntoRawHandle};
        const STD_INPUT_HANDLE: u32 = (-10i32) as u32;
        const STD_OUTPUT_HANDLE: u32 = (-11i32) as u32;
        const STD_ERROR_HANDLE: u32 = (-12i32) as u32;
        const DUPLICATE_SAME_ACCESS: u32 = 2;
        const O_RDONLY: i32 = 0;

        #[link(name = "kernel32")]
        unsafe extern "system" {
            fn GetCurrentProcess() -> *mut c_void;
            fn GetStdHandle(n_std_handle: u32) -> *mut c_void;
            fn SetStdHandle(n_std_handle: u32, h_handle: *mut c_void) -> i32;
            fn DuplicateHandle(
                src_proc: *mut c_void,
                src_handle: *mut c_void,
                dst_proc: *mut c_void,
                dst_handle: *mut *mut c_void,
                desired_access: u32,
                inherit_handle: i32,
                options: u32,
            ) -> i32;
        }
        unsafe extern "C" {
            fn _open_osfhandle(osfhandle: isize, flags: i32) -> i32;
            fn _dup2(fd1: i32, fd2: i32) -> i32;
            fn _close(fd: i32) -> i32;
        }

        unsafe {
            let proc = GetCurrentProcess();

            // 1. Isolate stdin pipe into IPC_IN and point fd 0 + STD_INPUT_HANDLE to NUL.
            let h_in = GetStdHandle(STD_INPUT_HANDLE);
            if !h_in.is_null() && h_in != (-1isize as *mut c_void) {
                let mut dup_in: *mut c_void = std::ptr::null_mut();
                if DuplicateHandle(proc, h_in, proc, &mut dup_in, 0, 0, DUPLICATE_SAME_ACCESS) != 0
                    && !dup_in.is_null()
                {
                    if let Ok(nul_std) = File::open("NUL") {
                        let _ = SetStdHandle(STD_INPUT_HANDLE, nul_std.into_raw_handle());
                    }
                    if let Ok(nul_crt) = File::open("NUL") {
                        let nul_fd = _open_osfhandle(nul_crt.into_raw_handle() as isize, O_RDONLY);
                        if nul_fd >= 0 {
                            let _ = _dup2(nul_fd, 0);
                            if nul_fd != 0 {
                                let _ = _close(nul_fd);
                            }
                        }
                    }
                    let _ = IPC_IN.set(File::from_raw_handle(dup_in));
                }
            }

            // 2. Isolate stdout pipe into IPC_OUT and point fd 1 + STD_OUTPUT_HANDLE to stderr.
            let h_out = GetStdHandle(STD_OUTPUT_HANDLE);
            let h_err = GetStdHandle(STD_ERROR_HANDLE);
            if !h_out.is_null() && h_out != (-1isize as *mut c_void) {
                let mut dup_out: *mut c_void = std::ptr::null_mut();
                if DuplicateHandle(proc, h_out, proc, &mut dup_out, 0, 0, DUPLICATE_SAME_ACCESS) != 0
                    && !dup_out.is_null()
                {
                    let _ = _dup2(2, 1);
                    if !h_err.is_null() && h_err != (-1isize as *mut c_void) {
                        let _ = SetStdHandle(STD_OUTPUT_HANDLE, h_err);
                    }
                    let _ = IPC_OUT.set(Mutex::new(BufWriter::with_capacity(64 * 1024, File::from_raw_handle(dup_out))));
                }
            }
        }
    }

    #[cfg(unix)]
    {
        use std::os::unix::io::{AsRawFd, FromRawFd};
        unsafe extern "C" {
            fn dup(oldfd: i32) -> i32;
            fn dup2(oldfd: i32, newfd: i32) -> i32;
        }
        unsafe {
            let saved_in = dup(0);
            if saved_in >= 0 {
                if let Ok(devnull) = File::open("/dev/null") {
                    let _ = dup2(devnull.as_raw_fd(), 0);
                }
                let _ = IPC_IN.set(File::from_raw_fd(saved_in));
            }
            let saved_out = dup(1);
            if saved_out >= 0 {
                let _ = dup2(2, 1);
                let _ = IPC_OUT.set(Mutex::new(BufWriter::with_capacity(64 * 1024, File::from_raw_fd(saved_out))));
            }
        }
    }
}

fn main() {
    #[cfg(feature = "bench-gpu")]
    if std::env::args().any(|a| a == "--bench-gpu") {
        if let Err(e) = bench_gpu::run() {
            eprintln!("GPU verification failed: {e}");
            std::process::exit(1);
        }
        return;
    }

    isolate_ipc_stdio();

    if let Err(e) = run_ipc_loop() {
        eprintln!("vsscope-worker fatal error: {e}");
        std::process::exit(1);
    }
}

fn emit(resp: &WorkerResponse) -> io::Result<()> {
    if let Some(m) = IPC_OUT.get() {
        let mut out = m.lock().unwrap_or_else(|e| e.into_inner());
        serde_json::to_writer(&mut *out, resp)?;
        out.write_all(b"\n")?;
        return out.flush();
    }
    let mut out = io::stdout().lock();
    serde_json::to_writer(&mut out, resp)?;
    out.write_all(b"\n")?;
    out.flush()
}

fn pack_rgb24_to_rgba8(frame: &VsFrameRef) -> Option<Vec<u8>> {
    let w = frame.width(0) as usize;
    let h = frame.height(0) as usize;
    let r = frame.plane_bytes(0)?;
    let g = frame.plane_bytes(1)?;
    let b = frame.plane_bytes(2)?;
    let rs = frame.stride(0);
    let gs = frame.stride(1);
    let bs = frame.stride(2);
    let mut out = vec![255u8; w * h * 4];
    for y in 0..h {
        let dst = y * w * 4;
        let rr = y * rs;
        let gr = y * gs;
        let br = y * bs;
        for x in 0..w {
            let di = dst + x * 4;
            out[di] = r[rr + x];
            out[di + 1] = g[gr + x];
            out[di + 2] = b[br + x];
        }
    }
    Some(out)
}

fn run_ipc_loop() -> Result<(), Box<dyn std::error::Error>> {
    let runtime = VsRuntime::load(None)?;
    let mut gpu: Option<VulkanVideoPipeline> = None;
    let mut session = VsScriptSession::new(Arc::clone(&runtime))?;
    let mut cached_plugins: Vec<vsscope_vs_sys::PluginInfo> = Vec::new();
    let mut cached_plugin_index: Option<diagnostics::PluginSigIndex> = None;
    let mut generation: u64 = 0;
    let mut cache = FrameLruCache::new(1024);
    let mut alpha_cache = FrameLruCache::new(128);
    let mut last_histogram: Option<((u64, i32, u32), vsscope_proto::FrameHistogram)> = None;
    let mut shm = shm::ShmTransport::new();

    // Dedicated stdin reader thread so CancelOp/Shutdown take effect immediately even while a long scan is running.
    struct IpcQueueState {
        pending: VecDeque<(u64, WorkerRequest)>,
        cancelled_ids: HashSet<u64>,
        next_seq: u64,
        cancel_all_before_seq: u64,
        eof: bool,
        shutdown_or_eof: bool,
    }
    let queue_pair = Arc::new((
        Mutex::new(IpcQueueState {
            pending: VecDeque::new(),
            cancelled_ids: HashSet::new(),
            next_seq: 1,
            cancel_all_before_seq: 0,
            eof: false,
            shutdown_or_eof: false,
        }),
        Condvar::new(),
    ));
    let cancel_flag = Arc::new(AtomicBool::new(false));
    let active_req_id = Arc::new(AtomicU64::new(0));
    {
        let q = Arc::clone(&queue_pair);
        let cf = Arc::clone(&cancel_flag);
        let ar = Arc::clone(&active_req_id);
        std::thread::Builder::new()
            .name("vsscope-ipc-reader".into())
            .spawn(move || {
                let handle_line = |line: String| -> bool {
                    if line.trim().is_empty() {
                        return true;
                    }
                    match serde_json::from_str::<WorkerRequest>(&line) {
                        Ok(WorkerRequest::CancelOp { request_id }) => {
                            let (lock, _) = &*q;
                            let mut guard = lock.lock().unwrap_or_else(|e| e.into_inner());
                            let cur = ar.load(Ordering::Acquire);
                            if request_id == 0 {
                                guard.cancel_all_before_seq = guard.next_seq;
                                cf.store(true, Ordering::Release);
                            } else if cur == request_id {
                                cf.store(true, Ordering::Release);
                            } else {
                                if guard.cancelled_ids.len() >= 64 {
                                    guard.cancelled_ids.clear();
                                }
                                guard.cancelled_ids.insert(request_id);
                            }
                            true
                        }
                        Ok(req) => {
                            let is_shutdown = matches!(req, WorkerRequest::Shutdown);
                            let (lock, cvar) = &*q;
                            let mut guard = lock.lock().unwrap_or_else(|e| e.into_inner());
                            if is_shutdown {
                                guard.shutdown_or_eof = true;
                                cf.store(true, Ordering::Release);
                            }
                            let seq = guard.next_seq;
                            guard.next_seq = guard.next_seq.saturating_add(1);
                            guard.pending.push_back((seq, req));
                            cvar.notify_one();
                            !is_shutdown
                        }
                        Err(e) => {
                            let _ = emit(&WorkerResponse::Error {
                                request_id: 0,
                                message: format!("Invalid IPC request: {e}"),
                            });
                            true
                        }
                    }
                };

                if let Some(ipc_in) = IPC_IN.get().and_then(|f| f.try_clone().ok()) {
                    for line in io::BufReader::new(ipc_in).lines() {
                        let Ok(line) = line else { break };
                        if !handle_line(line) {
                            break;
                        }
                    }
                } else {
                    let stdin = io::stdin();
                    for line in stdin.lock().lines() {
                        let Ok(line) = line else { break };
                        if !handle_line(line) {
                            break;
                        }
                    }
                }
                let (lock, cvar) = &*q;
                let mut guard = lock.lock().unwrap_or_else(|e| e.into_inner());
                guard.eof = true;
                guard.shutdown_or_eof = true;
                cf.store(true, Ordering::Release);
                cvar.notify_one();
            })?;
    }

    let begin_cancellable = |req_seq: u64, req_id: u64| {
        let (lock, _) = &*queue_pair;
        let mut guard = lock.lock().unwrap_or_else(|e| e.into_inner());
        let pre_cancelled = guard.shutdown_or_eof
            || guard.cancelled_ids.remove(&req_id)
            || req_seq < guard.cancel_all_before_seq;
        cancel_flag.store(pre_cancelled, Ordering::Release);
        active_req_id.store(req_id, Ordering::Release);
    };
    let end_cancellable = || {
        let (lock, _) = &*queue_pair;
        let guard = lock.lock().unwrap_or_else(|e| e.into_inner());
        active_req_id.store(0, Ordering::Release);
        if !guard.shutdown_or_eof {
            cancel_flag.store(false, Ordering::Release);
        }
    };

    loop {
        let (req_seq, req) = {
            let (lock, cvar) = &*queue_pair;
            let mut guard = lock.lock().unwrap_or_else(|e| e.into_inner());
            loop {
                if let Some(next) = guard.pending.pop_front() {
                    break next;
                }
                if guard.eof {
                    return Ok(());
                }
                guard = cvar.wait(guard).unwrap_or_else(|e| e.into_inner());
            }
        };

        match req {
            WorkerRequest::Init {
                preferred_luid,
                ui_pid,
                cache_budget_mb,
            } => {
                if let Some(mb) = cache_budget_mb {
                    cache = FrameLruCache::new(mb);
                }
                let vs_version = session.version_summary();
                match VulkanVideoPipeline::new_for_ui(preferred_luid, ui_pid) {
                    Ok(pipe) => {
                        let _ = session.align_vulkan_device_to_luid(pipe.gpu_luid.or(preferred_luid));
                        let resp = WorkerResponse::Ready {
                            vs_version,
                            vs_api_version: runtime.vs_api_version,
                            vsscript_api_version: runtime.vsscript_api_version,
                            gpu_name: Some(pipe.gpu_name.clone()),
                            gpu_luid: pipe.gpu_luid,
                            external_memory_supported: pipe.supports_zero_copy_surface(),
                            vs_library_path: Some(runtime.library_path.display().to_string()),
                        };
                        gpu = Some(pipe);
                        emit(&resp)?;
                    }
                    Err(e) => {
                        emit(&WorkerResponse::Ready {
                            vs_version,
                            vs_api_version: runtime.vs_api_version,
                            vsscript_api_version: runtime.vsscript_api_version,
                            gpu_name: Some(format!("CPU fallback ({e})")),
                            gpu_luid: None,
                            external_memory_supported: false,
                            vs_library_path: Some(runtime.library_path.display().to_string()),
                        })?;
                    }
                }
            }
            WorkerRequest::EvalScript {
                request_id,
                content,
                script_path,
                working_dir,
            } => {
                let t0 = Instant::now();
                let filename = script_path.as_deref().unwrap_or("<vsscope.vpy>");
                cache.clear();
                alpha_cache.clear();
                match session.reload(&content, filename, working_dir.as_deref(), false) {
                    Ok(outputs) => {
                        generation += 1;
                        emit(&WorkerResponse::ScriptEvaluated {
                            request_id,
                            eval_ms: t0.elapsed().as_secs_f64() * 1000.0,
                            outputs,
                        })?;
                    }
                    Err(e) => {
                        emit(&WorkerResponse::Error {
                            request_id,
                            message: e.to_string(),
                        })?;
                    }
                }
            }
            WorkerRequest::RenderFrame {
                request_id,
                output_index,
                frame_number,
                view,
                use_external_surface,
                reset_external_surface,
                shm_name,
                shm_capacity,
                include_all_props,
                include_histogram,
            } => {
                let t_all = Instant::now();
                let key = (generation, output_index, frame_number);
                let t_vs = Instant::now();
                let (frame, cache_hit) = if let Some(cached) = cache.get(key) {
                    (cached, true)
                } else {
                    match session.get_frame(output_index, frame_number) {
                        Ok(f) => {
                            cache.insert(key, f.clone());
                            (f, false)
                        }
                        Err(e) => {
                            emit(&WorkerResponse::Error {
                                request_id,
                                message: e.to_string(),
                            })?;
                            continue;
                        }
                    }
                };
                let vs_decode_ms = t_vs.elapsed().as_secs_f64() * 1000.0;
                let color = frame.color_props();
                let properties = if include_all_props {
                    frame.all_props()
                } else {
                    Vec::new()
                };
                let histogram = if include_histogram {
                    let hkey = (generation, output_index, frame_number);
                    if let Some((k, ref h)) = last_histogram
                        && k == hkey
                    {
                        Some(Box::new(h.clone()))
                    } else {
                        let computed = analysis::compute_frame_histogram(&frame, &color);
                        last_histogram = Some((hkey, computed.clone()));
                        Some(Box::new(computed))
                    }
                } else {
                    None
                };

                let Some(pipe) = gpu.as_mut() else {
                    // Functional CPU fallback via deterministic zimg RGB24 -> RGBA8 over SHM when Vulkan is unavailable.
                    match session.get_reference_rgb24_frame(output_index, frame_number) {
                        Ok(rgb24) => {
                            let width = rgb24.width(0);
                            let height = rgb24.height(0);
                            let Some(rgba) = pack_rgb24_to_rgba8(&rgb24) else {
                                emit(&WorkerResponse::Error {
                                    request_id,
                                    message: "CPU fallback failed to read RGB24 planes".into(),
                                })?;
                                continue;
                            };
                            let shm_bytes_written = if let (Some(name), Some(cap)) = (shm_name, shm_capacity) {
                                match shm.write(&name, cap, &rgba) {
                                    Ok(n) => Some(n),
                                    Err(e) => {
                                        emit(&WorkerResponse::Error {
                                            request_id,
                                            message: format!("Shared memory write failed: {e}"),
                                        })?;
                                        continue;
                                    }
                                }
                            } else {
                                None
                            };
                            emit(&WorkerResponse::FrameRendered {
                                request_id,
                                output_index,
                                frame_number,
                                width,
                                height,
                                cache_hit,
                                vs_decode_ms,
                                gpu_render_ms: 0.0,
                                total_ms: t_all.elapsed().as_secs_f64() * 1000.0,
                                external_surface: None,
                                shm_bytes_written,
                                color,
                                color_a: None,
                                properties,
                                properties_a: Vec::new(),
                                histogram,
                            })?;
                        }
                        Err(e) => {
                            emit(&WorkerResponse::Error {
                                request_id,
                                message: format!("CPU fallback failed: {e}"),
                            })?;
                        }
                    }
                    continue;
                };

                if reset_external_surface {
                    pipe.reset_external_surface();
                }

                let want_alpha = view.plane_mode == PlaneViewMode::Alpha
                    || view.plane_mode == PlaneViewMode::SplitPlanes
                    || view.alpha_mode != AlphaMode::None;
                let alpha_frame = if want_alpha {
                    fetch_cached_alpha_frame(&session, &mut alpha_cache, generation, output_index, frame_number)
                } else {
                    None
                };
                if view.plane_mode == PlaneViewMode::Alpha && alpha_frame.is_none() {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "Current clip has no alpha plane".into(),
                    })?;
                    continue;
                }
                let (target_frame, overlay_alpha, effective_color, effective_view) =
                    if view.plane_mode == PlaneViewMode::Alpha {
                        let af = alpha_frame.as_ref().expect("checked alpha_frame");
                        (af, None, af.color_props(), view.clone())
                    } else {
                        (&frame, alpha_frame.as_ref(), color.clone(), view.clone())
                    };
                let width = target_frame.width(0);
                let height = target_frame.height(0);

                let use_ext = use_external_surface && pipe.supports_zero_copy_surface();
                let need_shm = !use_ext && shm_name.is_some() && shm_capacity.is_some();

                match pipe.render_frame_with_alpha(
                    target_frame,
                    overlay_alpha,
                    Some((generation, output_index as u32, frame_number)),
                    &effective_color,
                    &effective_view,
                    use_ext,
                    need_shm,
                ) {
                    Ok(timings) => {
                        let shm_bytes_written = if need_shm
                            && let (Some(name), Some(cap)) = (shm_name, shm_capacity)
                        {
                            let rgba = pipe.output_rgba_slice(width, height);
                            match shm.write(&name, cap, rgba) {
                                Ok(n) => Some(n),
                                Err(e) => {
                                    emit(&WorkerResponse::Error {
                                        request_id,
                                        message: format!("Shared memory write failed: {e}"),
                                    })?;
                                    continue;
                                }
                            }
                        } else {
                            None
                        };

                        emit(&WorkerResponse::FrameRendered {
                            request_id,
                            output_index,
                            frame_number,
                            width,
                            height,
                            cache_hit,
                            vs_decode_ms,
                            gpu_render_ms: timings.gpu_kernel_ms,
                            total_ms: t_all.elapsed().as_secs_f64() * 1000.0,
                            external_surface: timings.external_surface,
                            shm_bytes_written,
                            color,
                            color_a: None,
                            properties,
                            properties_a: Vec::new(),
                            histogram,
                        })?;
                    }
                    Err(e) => {
                        emit(&WorkerResponse::Error {
                            request_id,
                            message: e.to_string(),
                        })?;
                    }
                }
            }
            WorkerRequest::PinSnapshot {
                request_id,
                output_index,
                frame_number,
                view,
            } => {
                let frame = match fetch_cached_frame(&session, &mut cache, generation, output_index, frame_number) {
                    Ok((f, _)) => f,
                    Err(e) => {
                        emit(&WorkerResponse::Error {
                            request_id,
                            message: e.to_string(),
                        })?;
                        continue;
                    }
                };
                let Some(pipe) = gpu.as_mut() else {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "GPU pipeline not initialized".into(),
                    })?;
                    continue;
                };
                let alpha = if view.alpha_mode != vsscope_proto::AlphaMode::None
                    || view.plane_mode == vsscope_proto::PlaneViewMode::Alpha
                    || view.plane_mode == vsscope_proto::PlaneViewMode::SplitPlanes
                {
                    fetch_cached_alpha_frame(&session, &mut alpha_cache, generation, output_index, frame_number)
                } else {
                    None
                };
                let (target_frame, overlay_alpha, effective_color, effective_view) =
                    if view.plane_mode == vsscope_proto::PlaneViewMode::Alpha {
                        if let Some(af) = alpha.as_ref() {
                            (af, None, af.color_props(), view.clone())
                        } else {
                            let mut fv = view.clone();
                            fv.plane_mode = vsscope_proto::PlaneViewMode::Color;
                            (&frame, None, frame.color_props(), fv)
                        }
                    } else {
                        (&frame, alpha.as_ref(), frame.color_props(), view.clone())
                    };
                match pipe.pin_snapshot(
                    target_frame,
                    overlay_alpha,
                    Some((generation, output_index as u32, frame_number)),
                    &effective_color,
                    &effective_view,
                ) {
                    Ok((width, height)) => emit(&WorkerResponse::SnapshotPinned {
                        request_id,
                        width,
                        height,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::RenderCompare {
                request_id,
                slot_a_pinned,
                output_a,
                frame_a,
                view_a,
                output_b,
                frame_b,
                view_b,
                compare,
                use_external_surface,
                reset_external_surface,
                shm_name,
                shm_capacity,
                include_all_props,
                include_histogram,
            } => {
                let t_all = Instant::now();
                let t_vs = Instant::now();
                let frame_a_res = if slot_a_pinned {
                    None
                } else {
                    match fetch_cached_frame(&session, &mut cache, generation, output_a, frame_a) {
                        Ok(v) => Some(v),
                        Err(e) => {
                            emit(&WorkerResponse::Error {
                                request_id,
                                message: e.to_string(),
                            })?;
                            continue;
                        }
                    }
                };
                let (frame_b_ref, hit_b) =
                    match fetch_cached_frame(&session, &mut cache, generation, output_b, frame_b) {
                        Ok(v) => v,
                        Err(e) => {
                            emit(&WorkerResponse::Error {
                                request_id,
                                message: e.to_string(),
                            })?;
                            continue;
                        }
                    };
                let vs_decode_ms = t_vs.elapsed().as_secs_f64() * 1000.0;
                let cache_hit = hit_b && frame_a_res.as_ref().is_none_or(|(_, h)| *h);
                let color_a = frame_a_res.as_ref().map(|(f, _)| f.color_props());
                let color_b = frame_b_ref.color_props();
                let properties_a = if include_all_props {
                    frame_a_res.as_ref().map(|(f, _)| f.all_props()).unwrap_or_default()
                } else {
                    Vec::new()
                };
                let properties_b = if include_all_props {
                    frame_b_ref.all_props()
                } else {
                    Vec::new()
                };
                let histogram = if include_histogram {
                    let hkey = (generation, output_b, frame_b);
                    if let Some((k, ref h)) = last_histogram
                        && k == hkey
                    {
                        Some(Box::new(h.clone()))
                    } else {
                        let computed = analysis::compute_frame_histogram(&frame_b_ref, &color_b);
                        last_histogram = Some((hkey, computed.clone()));
                        Some(Box::new(computed))
                    }
                } else {
                    None
                };

                let Some(pipe) = gpu.as_mut() else {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "GPU pipeline not initialized (compare requires Vulkan)".into(),
                    })?;
                    continue;
                };
                if reset_external_surface {
                    pipe.reset_external_surface();
                }
                if slot_a_pinned && !pipe.has_pinned_snapshot() {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "No pinned snapshot available".into(),
                    })?;
                    continue;
                }

                let use_ext = use_external_surface && pipe.supports_zero_copy_surface();
                let need_shm = !use_ext && shm_name.is_some() && shm_capacity.is_some();

                let alpha_a = if !slot_a_pinned
                    && (view_a.alpha_mode != vsscope_proto::AlphaMode::None
                        || view_a.plane_mode == vsscope_proto::PlaneViewMode::Alpha
                        || view_a.plane_mode == vsscope_proto::PlaneViewMode::SplitPlanes)
                {
                    fetch_cached_alpha_frame(&session, &mut alpha_cache, generation, output_a, frame_a)
                } else {
                    None
                };
                let alpha_b = if view_b.alpha_mode != vsscope_proto::AlphaMode::None
                    || view_b.plane_mode == vsscope_proto::PlaneViewMode::Alpha
                    || view_b.plane_mode == vsscope_proto::PlaneViewMode::SplitPlanes
                {
                    fetch_cached_alpha_frame(&session, &mut alpha_cache, generation, output_b, frame_b)
                } else {
                    None
                };

                let eff_color_a: Option<vsscope_proto::FrameColorProps>;
                let mut eff_view_a = view_a.clone();
                let slot_a_arg = if let Some(((f, _), c)) = frame_a_res.as_ref().zip(color_a.as_ref()) {
                    if view_a.plane_mode == vsscope_proto::PlaneViewMode::Alpha {
                        if let Some(af) = alpha_a.as_ref() {
                            eff_color_a = Some(af.color_props());
                            Some(CompareSlotInput {
                                frame: af,
                                alpha_frame: None,
                                key: (generation, output_a, frame_a),
                                color: eff_color_a.as_ref().expect("color a"),
                                view: &eff_view_a,
                            })
                        } else {
                            eff_view_a.plane_mode = vsscope_proto::PlaneViewMode::Color;
                            Some(CompareSlotInput {
                                frame: f,
                                alpha_frame: None,
                                key: (generation, output_a, frame_a),
                                color: c,
                                view: &eff_view_a,
                            })
                        }
                    } else {
                        Some(CompareSlotInput {
                            frame: f,
                            alpha_frame: alpha_a.as_ref(),
                            key: (generation, output_a, frame_a),
                            color: c,
                            view: &eff_view_a,
                        })
                    }
                } else {
                    None
                };

                let eff_color_b: vsscope_proto::FrameColorProps;
                let mut eff_view_b = view_b.clone();
                let slot_b_arg = if view_b.plane_mode == vsscope_proto::PlaneViewMode::Alpha {
                    if let Some(af) = alpha_b.as_ref() {
                        eff_color_b = af.color_props();
                        CompareSlotInput {
                            frame: af,
                            alpha_frame: None,
                            key: (generation, output_b, frame_b),
                            color: &eff_color_b,
                            view: &eff_view_b,
                        }
                    } else {
                        eff_view_b.plane_mode = vsscope_proto::PlaneViewMode::Color;
                        CompareSlotInput {
                            frame: &frame_b_ref,
                            alpha_frame: None,
                            key: (generation, output_b, frame_b),
                            color: &color_b,
                            view: &eff_view_b,
                        }
                    }
                } else {
                    CompareSlotInput {
                        frame: &frame_b_ref,
                        alpha_frame: alpha_b.as_ref(),
                        key: (generation, output_b, frame_b),
                        color: &color_b,
                        view: &eff_view_b,
                    }
                };

                match pipe.render_compare(slot_a_pinned, slot_a_arg, slot_b_arg, &compare, use_ext, need_shm) {
                    Ok((width, height, timings)) => {
                        let shm_bytes_written = if need_shm
                            && let (Some(name), Some(cap)) = (shm_name, shm_capacity)
                        {
                            let rgba = pipe.output_rgba_slice(width, height);
                            match shm.write(&name, cap, rgba) {
                                Ok(n) => Some(n),
                                Err(e) => {
                                    emit(&WorkerResponse::Error {
                                        request_id,
                                        message: format!("Shared memory write failed: {e}"),
                                    })?;
                                    continue;
                                }
                            }
                        } else {
                            None
                        };

                        emit(&WorkerResponse::FrameRendered {
                            request_id,
                            output_index: output_b,
                            frame_number: frame_b,
                            width,
                            height,
                            cache_hit,
                            vs_decode_ms,
                            gpu_render_ms: timings.gpu_kernel_ms,
                            total_ms: t_all.elapsed().as_secs_f64() * 1000.0,
                            external_surface: timings.external_surface,
                            shm_bytes_written,
                            color: color_b,
                            color_a: color_a.map(Box::new),
                            properties: properties_b,
                            properties_a,
                            histogram,
                        })?;
                    }
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::SamplePixel {
                request_id,
                output_index,
                frame_number,
                x,
                y,
            } => {
                let key = (generation, output_index, frame_number);
                let frame = match cache.get(key) {
                    Some(f) => f,
                    None => match session.get_frame(output_index, frame_number) {
                        Ok(f) => {
                            cache.insert(key, f.clone());
                            f
                        }
                        Err(e) => {
                            emit(&WorkerResponse::Error {
                                request_id,
                                message: e.to_string(),
                            })?;
                            continue;
                        }
                    },
                };
                let alpha = fetch_cached_alpha_frame(&session, &mut alpha_cache, generation, output_index, frame_number);
                let sample = frame.sample_pixel(x, y, alpha.as_ref());
                emit(&WorkerResponse::PixelSampled { request_id, sample })?;
            }
            WorkerRequest::SamplePatch {
                request_id,
                cx,
                cy,
                radius,
            } => {
                let Some(pipe) = gpu.as_mut() else {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "GPU pipeline not initialized".into(),
                    })?;
                    continue;
                };
                match pipe.read_output_patch(cx, cy, radius) {
                    Ok((width, height, rgba)) => emit(&WorkerResponse::PatchSampled {
                        request_id,
                        width,
                        height,
                        rgba_base64: export::encode_base64(&rgba),
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::SampleComparePatches {
                request_id,
                cx,
                cy,
                radius,
                mode,
                size_align,
                slot_a_pinned,
            } => {
                let Some(pipe) = gpu.as_mut() else {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "GPU pipeline not initialized".into(),
                    })?;
                    continue;
                };
                match pipe.read_compare_patches(cx, cy, radius, mode, size_align, slot_a_pinned) {
                    Ok(out) => emit(&WorkerResponse::ComparePatchesSampled {
                        request_id,
                        width: out.width,
                        height: out.height,
                        rgba_a_base64: export::encode_base64(&out.rgba_a),
                        rgba_b_base64: export::encode_base64(&out.rgba_b),
                        center_a: out.center_a,
                        center_b: out.center_b,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::ExportPng {
                request_id,
                output_index,
                frame_number,
                path,
                crop,
                view,
                burn_frame_info,
                frame_info_label,
                bit_depth,
                chroma_kernel,
                error_diffusion_dither,
            } => {
                let t0 = Instant::now();
                let need_gpu_view = view.as_ref().is_some_and(|v| {
                    v.tone_map_mode != vsscope_proto::ToneMapMode::Passthrough
                        || v.separate_fields
                        || v.subpixel_offset_x.abs() > 1e-4
                        || v.subpixel_offset_y.abs() > 1e-4
                        || v.plane_mode != PlaneViewMode::Color
                        || v.display_filter != vsscope_proto::DisplayFilter::None
                        || v.alpha_mode != AlphaMode::None
                });

                let normalize_pict_type = |raw: Option<String>| -> Option<String> {
                    raw.map(|s| s.trim().to_ascii_uppercase())
                        .filter(|s| matches!(s.as_str(), "I" | "P" | "B"))
                };

                let build_burn_label = |pict_opt: Option<&str>| -> Option<String> {
                    if !burn_frame_info {
                        return None;
                    }
                    if let Some(ref custom) = frame_info_label
                        && !custom.trim().is_empty()
                    {
                        return Some(custom.trim().to_string());
                    }
                    let raw_name = session
                        .outputs()
                        .into_iter()
                        .find(|o| o.index == output_index)
                        .map(|o| o.name)
                        .unwrap_or_default();
                    let ascii_name: String = raw_name
                        .chars()
                        .filter(|c| c.is_ascii() && (32..=126).contains(&(*c as u32)))
                        .collect();
                    let out_name = if ascii_name.trim().is_empty() || ascii_name.len() * 2 < raw_name.chars().count() {
                        format!("Out {output_index}")
                    } else {
                        ascii_name.trim().to_string()
                    };
                    match pict_opt {
                        Some(p) if !p.is_empty() => Some(format!("{out_name} | #{frame_number} | {p}")),
                        _ => Some(format!("{out_name} | #{frame_number}")),
                    }
                };

                if need_gpu_view
                    && let Some(ref export_view) = view
                    && let Some(pipe) = gpu.as_mut()
                {
                    let frame = match fetch_cached_frame(&session, &mut cache, generation, output_index, frame_number) {
                        Ok((f, _)) => f,
                        Err(e) => {
                            emit(&WorkerResponse::Error {
                                request_id,
                                message: e.to_string(),
                            })?;
                            continue;
                        }
                    };
                    let alpha = if export_view.alpha_mode != AlphaMode::None
                        || export_view.plane_mode == PlaneViewMode::Alpha
                        || export_view.plane_mode == PlaneViewMode::SplitPlanes
                    {
                        fetch_cached_alpha_frame(&session, &mut alpha_cache, generation, output_index, frame_number)
                    } else {
                        None
                    };
                    let pict_type = normalize_pict_type(frame.color_props().pict_type);
                    let burn = build_burn_label(pict_type.as_deref());
                    let (target_frame, overlay_alpha, eff_color, eff_view) =
                        if export_view.plane_mode == PlaneViewMode::Alpha {
                            if let Some(af) = alpha.as_ref() {
                                (af, None, af.color_props(), export_view.clone())
                            } else {
                                let mut fv = export_view.clone();
                                fv.plane_mode = PlaneViewMode::Color;
                                (&frame, None, frame.color_props(), fv)
                            }
                        } else {
                            (&frame, alpha.as_ref(), frame.color_props(), export_view.clone())
                        };
                    match pipe.render_frame_export_rgba(target_frame, overlay_alpha, &eff_color, &eff_view) {
                        Ok((w, h, rgba)) => {
                            let gpu_tag = if eff_view.tone_map_mode == vsscope_proto::ToneMapMode::Passthrough
                                && eff_view.plane_mode == PlaneViewMode::Color
                                && eff_view.display_filter == vsscope_proto::DisplayFilter::None
                            {
                                export::PngColorTag::from_frame_color(&eff_color, w, h, false, 8)
                            } else {
                                export::PngColorTag::srgb_8bit()
                            };
                            match export::write_rgba8_png_with_tag(
                                &rgba,
                                w,
                                h,
                                std::path::Path::new(&path),
                                crop,
                                burn.as_deref(),
                                Some(gpu_tag),
                            ) {
                                Ok((width, height)) => emit(&WorkerResponse::PngExported {
                                    request_id,
                                    path,
                                    width,
                                    height,
                                    elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                                    pict_type,
                                    bit_depth: 8,
                                    color_warning: None,
                                })?,
                                Err(e) => emit(&WorkerResponse::Error {
                                    request_id,
                                    message: e.to_string(),
                                })?,
                            }
                        }
                        Err(e) => emit(&WorkerResponse::Error {
                            request_id,
                            message: e.to_string(),
                        })?,
                    }
                    continue;
                }

                let rgb = match session.get_reference_rgb_frame(
                    output_index,
                    frame_number,
                    bit_depth,
                    chroma_kernel,
                    error_diffusion_dither,
                ) {
                    Ok(f) => f,
                    Err(e) => {
                        emit(&WorkerResponse::Error {
                            request_id,
                            message: e.to_string(),
                        })?;
                        continue;
                    }
                };
                let pict_type = normalize_pict_type(rgb.source_color.pict_type.clone());
                let burn = build_burn_label(pict_type.as_deref());
                let color_tag = export::PngColorTag::from_frame_color(
                    &rgb.source_color,
                    rgb.frame.width(0),
                    rgb.frame.height(0),
                    rgb.is_16bit,
                    rgb.source_bits,
                );
                let write_res = if rgb.is_16bit {
                    export::write_rgb48_png_with_label(
                        &rgb.frame,
                        std::path::Path::new(&path),
                        crop,
                        burn.as_deref(),
                        Some(color_tag),
                    )
                } else {
                    export::write_rgb24_png_with_label(
                        &rgb.frame,
                        std::path::Path::new(&path),
                        crop,
                        burn.as_deref(),
                        Some(color_tag),
                    )
                };
                match write_res {
                    Ok((width, height)) => emit(&WorkerResponse::PngExported {
                        request_id,
                        path,
                        width,
                        height,
                        elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                        pict_type,
                        bit_depth: if rgb.is_16bit { 16 } else { 8 },
                        color_warning: rgb.color_warning,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::ExportCompositePng { request_id, path } => {
                let t0 = Instant::now();
                let Some(pipe) = gpu.as_mut() else {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "GPU pipeline not initialized".into(),
                    })?;
                    continue;
                };
                match pipe.read_last_output_rgba() {
                    Ok((w, h, rgba)) => {
                        match export::write_rgba8_png(&rgba, w, h, std::path::Path::new(&path)) {
                            Ok((width, height)) => emit(&WorkerResponse::PngExported {
                                request_id,
                                path,
                                width,
                                height,
                                elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                                pict_type: None,
                                bit_depth: 8,
                                color_warning: None,
                            })?,
                            Err(e) => emit(&WorkerResponse::Error {
                                request_id,
                                message: e.to_string(),
                            })?,
                        }
                    }
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::AutoCrop {
                request_id,
                output_index,
                sample_count,
            } => {
                let t0 = Instant::now();
                begin_cancellable(req_seq, request_id);
                let res = autocrop::detect_auto_crop_cancellable(&session, output_index, sample_count, Some(&cancel_flag));
                end_cancellable();
                match res {
                    Ok((crop, sampled_frames)) => emit(&WorkerResponse::AutoCropDetected {
                        request_id,
                        crop,
                        sampled_frames,
                        elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::ScanWorstFrames {
                request_id,
                output_a,
                output_b,
                offset_b,
                sample_count,
                top_k,
                skip_intro_pct,
                skip_outro_pct,
                metric,
            } => {
                let t0 = Instant::now();
                begin_cancellable(req_seq, request_id);
                let res = analysis::scan_worst_frames_cancellable(
                    &session,
                    output_a,
                    output_b,
                    offset_b,
                    sample_count,
                    top_k,
                    skip_intro_pct,
                    skip_outro_pct,
                    &metric,
                    Some(&cancel_flag),
                );
                end_cancellable();
                match res {
                    Ok(res) => emit(&WorkerResponse::WorstFramesScanned {
                        request_id,
                        sampled_frames: res.sampled_frames,
                        avg_psnr_db: res.avg_psnr_db,
                        avg_ssim: res.avg_ssim,
                        elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                        worst: res.worst,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::AlignClips {
                request_id,
                output_a,
                output_b,
                frame_a,
                max_temporal_offset,
                max_spatial_shift,
            } => {
                let t0 = Instant::now();
                begin_cancellable(req_seq, request_id);
                let res = analysis::align_clips_cancellable(
                    &session,
                    output_a,
                    output_b,
                    frame_a,
                    max_temporal_offset,
                    max_spatial_shift,
                    Some(&cancel_flag),
                );
                end_cancellable();
                match res {
                    Ok(res) => emit(&WorkerResponse::ClipsAligned {
                        request_id,
                        frame_offset_b: res.frame_offset_b,
                        shift_x: res.shift_x,
                        shift_y: res.shift_y,
                        mae_before: res.mae_before,
                        mae_after: res.mae_after,
                        drift_frames_per_1000: res.drift_frames_per_1000,
                        elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::SampleComparisonFrames {
                request_id,
                primary_output,
                targets,
                start_frame,
                end_frame,
                normal_count,
                dark_count,
                light_count,
                picture_types,
                require_same_pict_type,
                skip_combed,
                seed,
                min_spacing,
                exclude_frames,
                time_sync,
                pict_type_scope,
                motion_count,
                max_i_frame_pct,
            } => {
                let t0 = Instant::now();
                begin_cancellable(req_seq, request_id);
                let res = analysis::sample_comparison_frames_cancellable(
                    &session,
                    primary_output,
                    &targets,
                    start_frame,
                    end_frame,
                    normal_count,
                    dark_count,
                    light_count,
                    &picture_types,
                    require_same_pict_type,
                    skip_combed,
                    seed,
                    min_spacing,
                    &exclude_frames,
                    time_sync,
                    pict_type_scope,
                    motion_count,
                    max_i_frame_pct,
                    Some(&cancel_flag),
                );
                end_cancellable();
                match res {
                    Ok(res) => emit(&WorkerResponse::ComparisonFramesSampled {
                        request_id,
                        probed_count: res.probed_count,
                        elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                        frames: res.frames,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::ScanDirtyEdges {
                request_id,
                output_index,
                sample_count,
                max_edge_lines,
            } => {
                let t0 = Instant::now();
                begin_cancellable(req_seq, request_id);
                let res = repair::scan_dirty_edges_cancellable(&session, output_index, sample_count, max_edge_lines, Some(&cancel_flag));
                end_cancellable();
                match res {
                    Ok(report) => emit(&WorkerResponse::DirtyEdgesScanned {
                        request_id,
                        elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                        report,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::FindNextMarker {
                request_id,
                output_index,
                start_frame,
                direction,
                mode,
                max_scan,
            } => {
                let t0 = Instant::now();
                begin_cancellable(req_seq, request_id);
                let res = analysis::find_next_marker_cancellable(
                    &session,
                    output_index,
                    start_frame,
                    direction,
                    &mode,
                    max_scan,
                    Some(&cancel_flag),
                );
                end_cancellable();
                match res {
                    Ok(res) => emit(&WorkerResponse::MarkerFound {
                        request_id,
                        frame_number: res.frame_number,
                        label: res.label,
                        scanned_frames: res.scanned_frames,
                        elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                    })?,
                    Err(e) => emit(&WorkerResponse::Error {
                        request_id,
                        message: e.to_string(),
                    })?,
                }
            }
            WorkerRequest::IntrospectPlugins { request_id } => {
                let t0 = Instant::now();
                cached_plugins = session.introspect_plugins();
                cached_plugin_index = Some(diagnostics::PluginSigIndex::build(&cached_plugins));
                let mut plugins: Vec<PluginDescriptor> = cached_plugins
                    .iter()
                    .map(|p| PluginDescriptor {
                        namespace: p.namespace.clone(),
                        identifier: p.identifier.clone(),
                        name: p.name.clone(),
                        functions: p
                            .functions
                            .iter()
                            .map(|f| PluginFunctionDescriptor {
                                name: f.name.clone(),
                                arguments: f.arguments.clone(),
                                return_type: f.return_type.clone(),
                            })
                            .collect(),
                    })
                    .collect();
                plugins.sort_by(|a, b| a.namespace.cmp(&b.namespace));
                emit(&WorkerResponse::PluginsIntrospected {
                    request_id,
                    plugin_count: plugins.len(),
                    elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                    plugins,
                })?;
            }
            WorkerRequest::DiagnoseScript {
                request_id,
                content,
                filename,
            } => {
                let t0 = Instant::now();
                if cached_plugins.is_empty() {
                    cached_plugins = session.introspect_plugins();
                    cached_plugin_index = None;
                }
                let idx = cached_plugin_index
                    .get_or_insert_with(|| diagnostics::PluginSigIndex::build(&cached_plugins));
                let diags = diagnostics::diagnose_script_with_index(
                    &content,
                    filename.as_deref().unwrap_or("<script.vpy>"),
                    idx,
                );
                emit(&WorkerResponse::ScriptDiagnosed {
                    request_id,
                    elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                    diagnostics: diags,
                })?;
            }
            WorkerRequest::CancelOp { .. } => {}
            WorkerRequest::Shutdown => break,
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Embedded CPython / VSScript4 is not safe for concurrent multi-thread session init in one process.
    static TEST_VS_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

    #[test]
    fn golden_wysiwyg_all_gpus_and_vsview_names() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let adapters = VulkanVideoPipeline::enumerate_gpus().expect("enumerate GPUs");
        assert!(!adapters.is_empty(), "at least one Vulkan GPU required");

        for adapter in &adapters {
            let mut gpu =
                VulkanVideoPipeline::new_for_adapter_index(adapter.index).expect("Vulkan GPU");
            bench_gpu::verify_golden_accuracy(&runtime, &mut gpu)
                .unwrap_or_else(|e| panic!("Golden accuracy failed on {}: {e}", gpu.gpu_name));
        }

        let script = r#"
import vapoursynth as vs
from vsview import set_output
core = vs.core
clip = core.std.BlankClip(width=64, height=64, format=vs.RGBH, length=1, color=[0.25, 0.5, 0.75])
set_output(clip, "FP16 Named Output")
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "name_test.vpy", None, false)
            .expect("eval");
        let outs = sess.outputs();
        assert_eq!(outs.len(), 1);
        assert_eq!(outs[0].name, "FP16 Named Output");

        let frame = sess.get_frame(0, 0).expect("frame");
        let sample = frame.sample_pixel(10, 10, None);
        assert!((sample.planes[0].raw - 0.25).abs() < 1e-3);
        assert!((sample.planes[1].raw - 0.50).abs() < 1e-3);
        assert!((sample.planes[2].raw - 0.75).abs() < 1e-3);
    }

    #[test]
    fn compare_wipe_diff_sidebyside_and_pin_all_gpus() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        use vsscope_proto::{CompareMode, CompareParams, DiffStyle, RenderViewParams};

        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let script = r#"
import vapoursynth as vs
core = vs.core
a = core.std.BlankClip(width=160, height=90, format=vs.RGB24, length=1, color=[20, 40, 60])
b = core.std.BlankClip(width=320, height=180, format=vs.RGB24, length=1, color=[220, 140, 80])
a.set_output(0)
b.set_output(1)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "cmp.vpy", None, false)
            .expect("eval");
        let fa = sess.get_frame(0, 0).expect("frame a");
        let fb = sess.get_frame(1, 0).expect("frame b");
        let ca = fa.color_props();
        let cb = fb.color_props();
        let view = RenderViewParams::default();

        for adapter in VulkanVideoPipeline::enumerate_gpus().expect("gpus") {
            let mut gpu = VulkanVideoPipeline::new_for_adapter_index(adapter.index).expect("gpu");

            let mk_a = || CompareSlotInput {
                frame: &fa,
                alpha_frame: None,
                key: (1, 0, 0),
                color: &ca,
                view: &view,
            };
            let mk_b = || CompareSlotInput {
                frame: &fb,
                alpha_frame: None,
                key: (1, 1, 0),
                color: &cb,
                view: &view,
            };

            // Mixed-resolution Wipe (160x90 A vs 320x180 B -> 320x180 output)
            let wipe = CompareParams {
                mode: CompareMode::Wipe,
                split_ratio: 0.5,
                ..Default::default()
            };
            let (w, h, _) = gpu
                .render_compare(false, Some(mk_a()), mk_b(), &wipe, false, true)
                .expect("wipe");
            assert_eq!((w, h), (320, 180));
            let px = gpu.output_rgba_slice(w, h);
            assert_eq!(&px[10 * 4..10 * 4 + 3], &[20, 40, 60]);
            assert_eq!(&px[300 * 4..300 * 4 + 3], &[220, 140, 80]);

            // Difference Absolute gain=1 -> |B-A| = [200, 100, 20]
            let diff = CompareParams {
                mode: CompareMode::Difference,
                diff_style: DiffStyle::Absolute,
                diff_gain: 1.0,
                ..Default::default()
            };
            let (w, h, _) = gpu
                .render_compare(false, Some(mk_a()), mk_b(), &diff, false, true)
                .expect("diff");
            let px = gpu.output_rgba_slice(w, h);
            assert!((px[0] as i32 - 200).abs() <= 1);
            assert!((px[1] as i32 - 100).abs() <= 1);
            assert!((px[2] as i32 - 20).abs() <= 1);

            // Side-by-Side -> 640x180
            let sbs = CompareParams {
                mode: CompareMode::SideBySide,
                ..Default::default()
            };
            let (w, h, _) = gpu
                .render_compare(false, Some(mk_a()), mk_b(), &sbs, false, true)
                .expect("sbs");
            assert_eq!((w, h), (640, 180));

            // Snapshot Pin -> compare pinned A against B
            let (pw, ph) = gpu.pin_snapshot(&fa, None, Some((1, 0, 0)), &ca, &view).expect("pin");
            assert_eq!((pw, ph), (160, 90));
            let (w, h, _) = gpu
                .render_compare(true, None, mk_b(), &wipe, false, true)
                .expect("pinned wipe");
            let px = gpu.output_rgba_slice(w, h);
            assert_eq!(&px[10 * 4..10 * 4 + 3], &[20, 40, 60]);
            assert_eq!(&px[300 * 4..300 * 4 + 3], &[220, 140, 80]);
        }
    }

    #[test]
    fn deterministic_png_export_and_loupe_patch() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        use vsscope_proto::CropRect;

        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let script = r#"
import vapoursynth as vs
core = vs.core
clip = core.std.BlankClip(width=160, height=90, format=vs.YUV420P10, length=1, color=[512, 410, 620])
clip = clip.std.SetFrameProps(_Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)
clip.set_output(0)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "exp.vpy", None, false)
            .expect("eval");
        let rgb24 = sess.get_reference_rgb24_frame(0, 0).expect("zimg rgb24");
        let tmp = std::env::temp_dir().join("vsscope_test_export.png");
        let (w, h) = export::write_rgb24_png(
            &rgb24,
            &tmp,
            Some(CropRect {
                left: 10,
                right: 10,
                top: 5,
                bottom: 5,
            }),
        )
        .expect("write png");
        assert_eq!((w, h), (140, 80));
        let bytes = std::fs::read(&tmp).expect("read png");
        assert_eq!(&bytes[0..8], b"\x89PNG\r\n\x1a\n");
        let _ = std::fs::remove_file(&tmp);

        let mut gpu = VulkanVideoPipeline::new(None).expect("gpu");
        let frame = sess.get_frame(0, 0).expect("frame");
        let color = frame.color_props();
        let _ = gpu
            .render_frame(&frame, Some((1, 0, 0)), &color, &Default::default(), false, false)
            .expect("render");
        let (pw, ph, patch) = gpu.read_output_patch(80, 45, 7).expect("patch");
        assert_eq!((pw, ph), (15, 15));
        assert_eq!(patch.len(), 15 * 15 * 4);
        assert_eq!(patch[3], 255);
    }

    #[test]
    fn auto_crop_detects_letterbox_bars() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let script = r#"
import vapoursynth as vs
core = vs.core
inner = core.std.BlankClip(width=280, height=140, format=vs.YUV420P10, length=20, color=[512, 512, 512])
padded = inner.std.AddBorders(left=20, right=20, top=20, bottom=20, color=[64, 512, 512])
padded = padded.std.SetFrameProps(_Range=0)
padded.set_output(0)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "crop.vpy", None, false)
            .expect("eval");
        let (crop, sampled) = autocrop::detect_auto_crop(&sess, 0, 6).expect("autocrop");
        assert!(sampled >= 1);
        assert_eq!(
            crop,
            vsscope_proto::CropRect {
                left: 20,
                right: 20,
                top: 20,
                bottom: 20
            }
        );
    }

    #[cfg(windows)]
    #[test]
    fn external_d3d11_vulkan_surface_roundtrip() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let pid = std::process::id();
        let mut gpu = VulkanVideoPipeline::new_for_ui(None, Some(pid)).expect("Vulkan GPU");
        assert!(gpu.supports_zero_copy_surface(), "Win32 zero-copy D3D11<->Vulkan surface must initialize on modern GPU");

        let script = r#"
import vapoursynth as vs
core = vs.core
clip = core.std.BlankClip(width=320, height=180, format=vs.RGB24, length=1, color=[42, 128, 210])
clip.set_output(0)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "ext.vpy", None, false)
            .expect("eval");
        let frame = sess.get_frame(0, 0).expect("frame");
        let color = frame.color_props();
        let res = gpu
            .render_frame(&frame, Some((1, 0, 0)), &color, &Default::default(), true, true)
            .expect("render into external D3D11/Vulkan KeyedMutex surface");
        let surf = res.external_surface.expect("external surface info");
        assert_eq!(surf.width, 320);
        assert_eq!(surf.height, 180);
        assert_ne!(surf.handle, 0);
        assert!(surf.keyed_mutex);

        let rgba = gpu.output_rgba_slice(320, 180);
        assert_eq!(&rgba[0..4], &[42, 128, 210, 255]);
    }

    #[test]
    fn analysis_scan_worst_frames_and_align_clips() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let script = r#"
import vapoursynth as vs
core = vs.core
base = core.std.BlankClip(width=160, height=90, format=vs.YUV420P8, length=12, color=[100, 128, 128])
bad = core.std.BlankClip(width=160, height=90, format=vs.YUV420P8, length=1, color=[220, 128, 128])
cmp_b = base[:7] + bad + base[8:]
base.set_output(0)
cmp_b.set_output(1)

# Temporal + spatial alignment synthetic clip: distinct per-frame pattern + shifted copy
frames = [core.std.BlankClip(width=160, height=90, format=vs.GRAY8, length=1, color=[30 + i * 15]) for i in range(10)]
seq = core.std.Splice(frames)
# Add a bright horizontal/vertical cross so spatial shift is uniquely identifiable
bar_h = core.std.BlankClip(width=160, height=10, format=vs.GRAY8, length=10, color=[220])
bar_v = core.std.BlankClip(width=10, height=90, format=vs.GRAY8, length=10, color=[220])
a_pat = core.std.StackHorizontal([seq.std.Crop(right=100), bar_v, seq.std.Crop(left=70)])
a_pat = core.std.StackVertical([a_pat.std.Crop(bottom=50), bar_h, a_pat.std.Crop(top=60)])
# Shift B temporally by +2 (so B[f+2] == A[f]) and spatially right by +3, down by +2
b_shifted = core.std.BlankClip(a_pat, length=2) + a_pat
b_shifted = b_shifted.std.Crop(right=3, bottom=2).std.AddBorders(left=3, top=2, color=[0])
a_pat.set_output(2)
b_shifted.set_output(3)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "analysis.vpy", None, false)
            .expect("eval");
        let worst = analysis::scan_worst_frames(&sess, 0, 1, 0, 12, 3, 0.0, 0.0, "psnr").expect("scan worst");
        assert_eq!(worst.sampled_frames, 12);
        assert_eq!(worst.worst[0].frame_a, 7);
        assert!(worst.worst[0].mae > 100.0);
        assert!(worst.worst[0].ssim < 0.99);

        let aligned = analysis::align_clips(&sess, 2, 3, 4, 5, 6).expect("align");
        assert_eq!(aligned.frame_offset_b, 2);
        assert!((aligned.shift_x - 3.0).abs() <= 0.25, "shift_x={}", aligned.shift_x);
        assert!((aligned.shift_y - 2.0).abs() <= 0.25, "shift_y={}", aligned.shift_y);
        assert!(aligned.mae_after < aligned.mae_before);
    }

    #[test]
    fn diagnostics_catches_syntax_and_unknown_vs_plugin() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let sess = VsScriptSession::new(Arc::clone(&runtime)).expect("session");
        let plugins = sess.introspect_plugins();

        let bad_syntax = "import vapoursynth as vs\nif True\n    pass\n";
        let d_syn = diagnostics::diagnose_script(bad_syntax, "syn.vpy", &plugins);
        assert_eq!(d_syn.len(), 1);
        assert_eq!(d_syn[0].severity, "error");
        assert_eq!(d_syn[0].line, 2);

        let bad_vs = "import vapoursynth as vs\ncore = vs.core\nc = core.std.NoSuchFunc()\nc2 = core.no_such_ns.Foo()\nc.set_output(0)\n";
        let d_vs = diagnostics::diagnose_script(bad_vs, "vs.vpy", &plugins);
        assert_eq!(d_vs.len(), 2);
        assert!(d_vs[0].message.contains("core.std.NoSuchFunc"));
        assert!(d_vs[1].message.contains("core.no_such_ns"));

        let ok = "import vapoursynth as vs\ncore = vs.core\nc = core.std.BlankClip()\nc.set_output(0)\n";
        assert!(diagnostics::diagnose_script(ok, "ok.vpy", &plugins).is_empty());
    }

    #[test]
    fn r82_vsvulkan4_enumerate_and_gpu_upload_roundtrip() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let vk_devs = runtime.enumerate_vulkan_devices();
        assert!(!vk_devs.is_empty(), "R82 VSVULKANAPI should enumerate local Vulkan devices");

        let mut sess = VsScriptSession::new(Arc::clone(&runtime)).expect("session");
        let aligned = sess.align_vulkan_device_to_luid(None);
        assert!(aligned.is_some(), "align_vulkan_device_to_luid should pick a usable Vulkan 1.4 device");

        let script = r#"
import vapoursynth as vs
core = vs.core
clip = core.std.BlankClip(width=128, height=72, format=vs.YUV420P8, length=2, color=[144, 128, 128])
if hasattr(core.std, "GPUUpload"):
    clip = core.std.GPUUpload(clip)
clip.set_output(0)
"#;
        let outs = sess.reload(script, "gpu_upload.vpy", None, false).expect("eval GPUUpload");
        assert_eq!(outs.len(), 1);
        let frame = sess.get_frame(0, 0).expect("frame from GPUUpload");
        assert_eq!(frame.sample_pixel(16, 16, None).planes[0].raw, 144.0);
    }

    #[test]
    fn sample_comparison_frames_buckets_dark_normal_light_and_pict_type() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let script = r#"
import vapoursynth as vs
core = vs.core
dark = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=10, color=[20]).std.SetFrameProps(_PictType="B")
mid = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=10, color=[128]).std.SetFrameProps(_PictType="B")
bright = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=10, color=[235]).std.SetFrameProps(_PictType="B")
combed = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=10, color=[240]).std.SetFrameProps(_PictType="I", _Combed=1)
clip = dark + mid + bright + combed
clip.set_output(0)
clip.set_output(1)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "sample.vpy", None, false)
            .expect("eval");
        let targets = vec![
            vsscope_proto::SampleTarget { output_index: 0, frame_offset: 0 },
            vsscope_proto::SampleTarget { output_index: 1, frame_offset: 0 },
        ];
        let res = analysis::sample_comparison_frames(
            &sess,
            0,
            &targets,
            0,
            39,
            2,
            2,
            2,
            &["B".to_string()],
            true,
            true,
            None,
            0,
            &[],
            false,
        )
        .expect("sample frames");
        assert_eq!(res.frames.len(), 6);
        assert_eq!(res.frames.iter().filter(|f| f.category == "dark").count(), 2);
        assert_eq!(res.frames.iter().filter(|f| f.category == "normal").count(), 2);
        assert_eq!(res.frames.iter().filter(|f| f.category == "light").count(), 2);
        assert!(res.frames.iter().all(|f| f.frame_number < 30));
    }

    #[test]
    fn dirty_edge_scan_and_gpu_alpha_modes_all_gpus() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let script = r#"
import vapoursynth as vs
core = vs.core
inner = core.std.BlankClip(width=120, height=80, format=vs.YUV420P8, length=8, color=[160, 128, 128])
# Add 2px darkened dirty lines on left & top, then 8px black letterbox on top & bottom
dirty = inner.std.AddBorders(left=2, top=2, color=[90, 128, 128])
dirty = dirty.std.AddBorders(top=8, bottom=8, color=[16, 128, 128])
dirty.set_output(0)

# Alpha test clip: red RGB24 with left half opaque (255) and right half transparent (0)
rgb = core.std.BlankClip(width=64, height=64, format=vs.RGB24, length=2, color=[220, 40, 40])
a_left = core.std.BlankClip(width=32, height=64, format=vs.GRAY8, length=2, color=[255])
a_right = core.std.BlankClip(width=32, height=64, format=vs.GRAY8, length=2, color=[0])
alpha = core.std.StackHorizontal([a_left, a_right])
rgb.set_output(1, alpha=alpha)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "repair_alpha.vpy", None, false)
            .expect("eval");
        let rep = repair::scan_dirty_edges(&sess, 0, 6, 4).expect("dirty edge scan");
        assert_eq!(rep.crop.top, 8);
        assert_eq!(rep.crop.bottom, 8);
        assert_eq!(rep.dirty_left, 2);
        assert_eq!(rep.dirty_top, 2);
        assert_eq!(rep.dirty_right, 0);
        assert_eq!(rep.dirty_bottom, 0);

        // Chroma-only dirty edge test: Y plane clean, U plane has 1px dirty right edge (=2px luma on 4:2:0)
        let chroma_script = r#"
import vapoursynth as vs
core = vs.core
y = core.std.BlankClip(width=120, height=80, format=vs.GRAY8, length=6, color=[150])
u_inner = core.std.BlankClip(width=59, height=40, format=vs.GRAY8, length=6, color=[128])
u = u_inner.std.AddBorders(right=1, color=[80])
v = core.std.BlankClip(width=60, height=40, format=vs.GRAY8, length=6, color=[128])
yuv = core.std.ShufflePlanes([y, u, v], [0, 0, 0], vs.YUV)
yuv.set_output(0)
"#;
        let csess = VsScriptSession::evaluate(Arc::clone(&runtime), chroma_script, "chroma_dirty.vpy", None, false)
            .expect("eval chroma");
        let crep = repair::scan_dirty_edges(&csess, 0, 6, 4).expect("chroma dirty scan");
        assert_eq!(crep.dirty_right, 2);
        assert!(crep.summary.contains("U/V"));

        let f_rgb = sess.get_frame(1, 0).expect("rgb");
        let f_alpha = sess.get_alpha_frame(1, 0).expect("alpha").expect("has alpha");
        let color = f_rgb.color_props();
        let adapters = VulkanVideoPipeline::enumerate_gpus().expect("enum gpus");
        assert!(!adapters.is_empty());
        for adapter in adapters {
            let mut pipe = VulkanVideoPipeline::new_for_adapter_index(adapter.index).expect("vk init");

            // Checkerboard: left (opaque) stays red ~(220,40,40), right (transparent) becomes gray checker
            let view_chk = vsscope_proto::RenderViewParams {
                alpha_mode: vsscope_proto::AlphaMode::Checkerboard,
                dither_mode: vsscope_proto::DitherMode::None,
                ..Default::default()
            };
            pipe.render_frame_with_alpha(&f_rgb, Some(&f_alpha), None, &color, &view_chk, false, true)
                .expect("checkerboard render");
            let rgba = pipe.output_rgba_slice(64, 64);
            assert!((rgba[4 * 4] as i32 - 220).abs() <= 1, "opaque pixel on {}", adapter.name);
            assert!((rgba[48 * 4] as i32 - rgba[48 * 4 + 1] as i32).abs() <= 1, "checker gray on {}", adapter.name);

            // AlphaPlane: left=255, right=0
            let view_ap = vsscope_proto::RenderViewParams {
                alpha_mode: vsscope_proto::AlphaMode::AlphaPlane,
                dither_mode: vsscope_proto::DitherMode::None,
                ..Default::default()
            };
            pipe.render_frame_with_alpha(&f_rgb, Some(&f_alpha), None, &color, &view_ap, false, true)
                .expect("alpha plane render");
            let rgba_ap = pipe.output_rgba_slice(64, 64);
            assert_eq!(rgba_ap[4 * 4], 255);
            assert_eq!(rgba_ap[48 * 4], 0);
        }
    }

    #[test]
    fn find_next_marker_keyframes_and_scene_cuts_and_filter_gain() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let script = r#"
import vapoursynth as vs
core = vs.core
dark = core.std.BlankClip(width=64, height=64, format=vs.YUV420P8, length=10, color=[30, 128, 128]).std.SetFrameProps(_PictType="B")
bright = core.std.BlankClip(width=64, height=64, format=vs.YUV420P8, length=10, color=[210, 128, 128]).std.SetFrameProps(_PictType="B")
c = dark + bright
def tag(n, f):
    fout = f.copy()
    if n in (0, 6, 14):
        fout.props["_PictType"] = "I"
    return fout
c = c.std.ModifyFrame(c, tag)
c.set_output(0)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "markers.vpy", None, false)
            .expect("eval markers");

        let kf_next = analysis::find_next_marker(&sess, 0, 1, 1, "keyframe", 50).expect("kf next");
        assert_eq!(kf_next.frame_number, Some(6));
        let kf_prev = analysis::find_next_marker(&sess, 0, 14, -1, "keyframe", 50).expect("kf prev");
        assert_eq!(kf_prev.frame_number, Some(6));

        let sc_next = analysis::find_next_marker(&sess, 0, 2, 1, "scene", 50).expect("scene next");
        assert_eq!(sc_next.frame_number, Some(10));
        let sc_prev = analysis::find_next_marker(&sess, 0, 15, -1, "scene", 50).expect("scene prev");
        assert_eq!(sc_prev.frame_number, Some(10));

        // Verify ShadowBoost filter_gain=4.0 lifts dark luma higher than gain=1.0
        let f_dark = sess.get_frame(0, 0).expect("dark frame");
        let color = f_dark.color_props();
        let adapters = VulkanVideoPipeline::enumerate_gpus().expect("enum gpus");
        let mut pipe = VulkanVideoPipeline::new_for_adapter_index(adapters[0].index).expect("vk");
        let v1 = vsscope_proto::RenderViewParams {
            display_filter: vsscope_proto::DisplayFilter::ShadowBoost,
            filter_gain: 1.0,
            dither_mode: vsscope_proto::DitherMode::None,
            ..Default::default()
        };
        pipe.render_frame(&f_dark, None, &color, &v1, false, true).expect("g1");
        let r1 = pipe.output_rgba_slice(64, 64)[0];

        let v4 = vsscope_proto::RenderViewParams {
            display_filter: vsscope_proto::DisplayFilter::ShadowBoost,
            filter_gain: 4.0,
            dither_mode: vsscope_proto::DitherMode::None,
            ..Default::default()
        };
        pipe.render_frame(&f_dark, None, &color, &v4, false, true).expect("g4");
        let r4 = pipe.output_rgba_slice(64, 64)[0];
        assert!(r4 > r1 + 15, "expected gain 4.0 ({r4}) > gain 1.0 ({r1})");
    }

    #[test]
    fn compare_size_align_boost_dual_patches_and_composite_png() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        use vsscope_proto::{
            CompareMode, CompareParams, CompareSizeAlign, DiffStyle, RenderViewParams,
        };

        let runtime = VsRuntime::load(None).expect("load VS");
        let script = r#"
import vapoursynth as vs
core = vs.core
# Different aspect ratios: A=80x40 (2:1), B=160x120 (4:3)
a = core.std.BlankClip(width=80, height=40, format=vs.RGB24, length=1, color=[40, 80, 120])
b = core.std.BlankClip(width=160, height=120, format=vs.RGB24, length=1, color=[48, 88, 128])
a.set_output(0)
b.set_output(1)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "compare_align.vpy", None, false)
            .expect("eval");
        let fa = sess.get_frame(0, 0).expect("fa");
        let fb = sess.get_frame(1, 0).expect("fb");
        let ca = fa.color_props();
        let cb = fb.color_props();
        let view = RenderViewParams::default();
        let mut gpu = VulkanVideoPipeline::new(None).expect("gpu");

        let mk_a = || CompareSlotInput {
            frame: &fa,
            alpha_frame: None,
            key: (1, 0, 0),
            color: &ca,
            view: &view,
        };
        let mk_b = || CompareSlotInput {
            frame: &fb,
            alpha_frame: None,
            key: (1, 1, 0),
            color: &cb,
            view: &view,
        };

        // 1. UniformFit: 80x40 inside 160x120 scales to 160x80 centered vertically -> y=5 is black letterbox, y=60 is A
        let uf = CompareParams {
            mode: CompareMode::Wipe,
            split_ratio: 1.0,
            size_align: CompareSizeAlign::UniformFit,
            ..Default::default()
        };
        let (w, h, _) = gpu.render_compare(false, Some(mk_a()), mk_b(), &uf, false, true).expect("uf");
        assert_eq!((w, h), (160, 120));
        let px = gpu.output_rgba_slice(w, h);
        assert_eq!(&px[(5 * 160 + 80) * 4..(5 * 160 + 80) * 4 + 3], &[0, 0, 0]);
        assert_eq!(&px[(60 * 160 + 80) * 4..(60 * 160 + 80) * 4 + 3], &[40, 80, 120]);

        // 2. Center1To1: 80x40 centered inside 160x120 -> x in [40..120), y in [40..80)
        let c1 = CompareParams {
            mode: CompareMode::Wipe,
            split_ratio: 1.0,
            size_align: CompareSizeAlign::Center1To1,
            ..Default::default()
        };
        let (w, h, _) = gpu.render_compare(false, Some(mk_a()), mk_b(), &c1, false, true).expect("c1");
        let px = gpu.output_rgba_slice(w, h);
        assert_eq!(&px[(60 * 160 + 10) * 4..(60 * 160 + 10) * 4 + 3], &[0, 0, 0]);
        assert_eq!(&px[(60 * 160 + 80) * 4..(60 * 160 + 80) * 4 + 3], &[40, 80, 120]);

        // 3. Non-linear Boost diff (diff_gain = -1.0) vs linear 1x on small 8/255 diff
        let boost = CompareParams {
            mode: CompareMode::Difference,
            diff_style: DiffStyle::Absolute,
            diff_gain: -1.0,
            size_align: CompareSizeAlign::Center1To1,
            ..Default::default()
        };
        let _ = gpu.render_compare(false, Some(mk_a()), mk_b(), &boost, false, true).expect("boost");
        let boosted_r = gpu.output_rgba_slice(160, 120)[(60 * 160 + 80) * 4];
        // (8/255)^0.35 * 255 ≈ 76, much higher than linear 8
        assert!(boosted_r > 60 && boosted_r < 95, "boosted_r={boosted_r}");

        // 3b. Boost diff on identical pixels (A vs A) must produce exact 0 (Absolute) / ~128 (Signed), never NaN
        let boost_same = CompareParams {
            mode: CompareMode::Difference,
            diff_style: DiffStyle::Signed,
            diff_gain: -1.0,
            size_align: CompareSizeAlign::Center1To1,
            ..Default::default()
        };
        let _ = gpu.render_compare(false, Some(mk_b()), mk_b(), &boost_same, false, true).expect("boost same");
        let mid_r = gpu.output_rgba_slice(160, 120)[(60 * 160 + 80) * 4];
        assert!((mid_r as i32 - 128).abs() <= 1, "expected neutral gray ~128 for identical signed boost, got {mid_r}");

        // Restore A vs B render for dual patch + composite checks
        let _ = gpu.render_compare(false, Some(mk_a()), mk_b(), &boost, false, true).expect("boost restore");

        // 4. Dual A|B VRAM patch readback (Center1To1 at center (80, 60) and outside (10, 60))
        // Also verify pin_snapshot (FP16 internal render) does NOT clobber last_out_dims (160x120)
        let _ = gpu.pin_snapshot(&fa, None, Some((1, 0, 0)), &ca, &view).expect("pin a");
        let (cw_after_pin, ch_after_pin, _) = gpu.read_last_output_rgba().expect("read_last_output_rgba after pin");
        assert_eq!((cw_after_pin, ch_after_pin), (160, 120));

        let patches = gpu
            .read_compare_patches(80, 60, 4, CompareMode::Wipe, CompareSizeAlign::Center1To1, false)
            .expect("dual patches center");
        assert_eq!((patches.width, patches.height), (9, 9));
        assert_eq!(patches.center_a, [40, 80, 120]);
        assert_eq!(patches.center_b, [48, 88, 128]);

        let patches_pad = gpu
            .read_compare_patches(10, 60, 4, CompareMode::Wipe, CompareSizeAlign::Center1To1, false)
            .expect("dual patches pad");
        assert_eq!(patches_pad.center_a, [0, 0, 0]);
        assert_eq!(patches_pad.center_b, [48, 88, 128]);

        // 5. Composite PNG readback from last output
        let (cw, ch, rgba) = gpu.read_last_output_rgba().expect("read_last_output_rgba");
        assert_eq!((cw, ch), (160, 120));
        let tmp = std::env::temp_dir().join("vsscope_test_composite.png");
        let (pw, ph) = export::write_rgba8_png(&rgba, cw, ch, &tmp).expect("write composite png");
        assert_eq!((pw, ph), (160, 120));
        let bytes = std::fs::read(&tmp).expect("read composite png");
        assert_eq!(&bytes[0..8], b"\x89PNG\r\n\x1a\n");
        let _ = std::fs::remove_file(&tmp);
    }

    #[test]
    fn diagnostics_wide_align_seeded_sampling_ssim_and_burn_in() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let sess = VsScriptSession::new(Arc::clone(&runtime)).expect("session");
        let plugins = sess.introspect_plugins();

        // 1. Diagnostics: multi-line unknown kwarg + odd crop literal + ignores arithmetic `left=1 + 1` & def params & self.text.strip()
        let bad_script = r#"
import vapoursynth as vs
core = vs.core
def helper(arg_clip):
    a, b = arg_clip, arg_clip
    return a
src: vs.VideoNode = core.std.BlankClip(width=160, height=90)
ok_expr = core.std.CropRel(src, left=1 + 1)
cropped = core.std.CropRel(
    src,
    lef=2,
    right=3,
)
class Dummy:
    def f(self):
        return self.text.strip()
missing_clip.set_output(0)
"#;
        let diags = diagnostics::diagnose_script(bad_script, "diag_test.vpy", &plugins);
        assert!(
            diags.iter().any(|d| d.message.contains("Unknown argument 'lef'") && d.quick_fix_replacement.as_deref() == Some("left")),
            "expected multi-line unknown kwarg Quick-Fix, got: {diags:?}"
        );
        assert!(
            diags.iter().any(|d| d.message.contains("Odd crop value 'right=3'") && d.quick_fix_replacement.as_deref() == Some("4")),
            "expected odd crop advisory, got: {diags:?}"
        );
        assert!(
            !diags.iter().any(|d| d.message.contains("left=1")),
            "must NOT falsely flag arithmetic expression left=1 + 1, got: {diags:?}"
        );
        assert!(
            !diags.iter().any(|d| d.message.contains("text.strip")),
            "must NOT falsely flag self.text.strip(), got: {diags:?}"
        );
        assert!(
            diags.iter().any(|d| d.message.contains("missing_clip")),
            "expected undefined set_output var warning, got: {diags:?}"
        );

        // 2. Wide temporal align (+65 frames) + seeded stratified sampling with min_spacing & exclude_frames + SSIM worst scan
        let script = r#"
import vapoursynth as vs
core = vs.core
frames = [core.std.BlankClip(width=128, height=72, format=vs.GRAY8, length=1, color=[20 + i]) for i in range(180)]
seq = core.std.Splice(frames)
shifted = core.std.BlankClip(seq, length=65) + seq
seq.set_output(0)
shifted.set_output(1)
"#;
        let sess2 = VsScriptSession::evaluate(Arc::clone(&runtime), script, "wide_align.vpy", None, false).expect("eval");
        let aligned = analysis::align_clips(&sess2, 0, 1, 50, 100, 4).expect("wide align");
        assert_eq!(aligned.frame_offset_b, 65, "expected +65 frame offset");

        let s1 = analysis::sample_comparison_frames(
            &sess2, 0, &[], 0, 179, 4, 2, 2, &[], false, false, Some(42), 10, &[10, 20, 30], false,
        )
        .expect("seeded 1");
        let s2 = analysis::sample_comparison_frames(
            &sess2, 0, &[], 0, 179, 4, 2, 2, &[], false, false, Some(42), 10, &[10, 20, 30], false,
        )
        .expect("seeded 2");
        assert_eq!(
            s1.frames.iter().map(|f| f.frame_number).collect::<Vec<_>>(),
            s2.frames.iter().map(|f| f.frame_number).collect::<Vec<_>>(),
            "same seed must be deterministic"
        );
        for f in &s1.frames {
            assert!(!matches!(f.frame_number, 10 | 20 | 30));
        }
        for w in s1.frames.windows(2) {
            assert!(w[1].frame_number - w[0].frame_number >= 10, "min_spacing=10 violated: {:?}", s1.frames);
        }

        // Skip intro/outro + SSIM worst scan
        let worst_ssim = analysis::scan_worst_frames(&sess2, 0, 1, 0, 30, 5, 10.0, 10.0, "ssim").expect("ssim scan");
        assert!(worst_ssim.worst.iter().all(|e| e.frame_a >= 15 && e.frame_a <= 165));

        // 3. Burn-in FrameInfo PNG export
        let mut rgba = vec![40u8; 160 * 90 * 4];
        for px in rgba.as_chunks_mut::<4>().0 {
            px[3] = 255;
        }
        let tmp = std::env::temp_dir().join("vsscope_test_burn.png");
        let (pw, ph) = export::write_rgba8_png_cropped(&rgba, 160, 90, &tmp, None, Some("SRC | #42 | B")).expect("burn png");
        assert_eq!((pw, ph), (160, 90));
        let bytes = std::fs::read(&tmp).expect("read burn png");
        assert_eq!(&bytes[0..8], b"\x89PNG\r\n\x1a\n");
        let _ = std::fs::remove_file(&tmp);
    }

    #[test]
    fn regressions_props_autocrop_float_chroma_hdr_and_diagnostics() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");

        // 1. DT_UTF8 vs DT_BINARY frame properties, MaxCLL=0 fallback to MasteringDisplayMaxLuminance,
        //    all-black frame skipped by detect_auto_crop, and float YUV negative chroma dirty edge detection.
        let script = r#"
import vapoursynth as vs
core = vs.core
# Output 0: UTF-8 string + binary blob + MaxCLL=0 with MasteringDisplayMaxLuminance=4000
p = core.std.BlankClip(width=64, height=64, format=vs.YUV420P8, length=2, color=[128, 128, 128])
p = p.std.SetFrameProps(
    _PictType="I",
    CustomText="hello",
    CustomBin=b"\x00\x01\x02\x03",
    ContentLightLevelMax=0,
    MasteringDisplayMaxLuminance=4000,
)
p.set_output(0)

# Output 1: First frame all-black, remaining frames have 16px top/bottom letterbox
black = core.std.BlankClip(width=128, height=96, format=vs.YUV420P8, length=4, color=[16, 128, 128])
content = core.std.BlankClip(width=128, height=64, format=vs.YUV420P8, length=20, color=[180, 128, 128]).std.AddBorders(top=16, bottom=16, color=[16, 128, 128])
letterboxed = black + content
letterboxed.set_output(1)

# Output 2: Float YUV444PS with negative chroma (-0.30) and dirty right edge (-0.10) on U plane
y_f = core.std.BlankClip(width=64, height=48, format=vs.GRAYS, length=6, color=[0.5])
u_f = core.std.BlankClip(width=63, height=48, format=vs.GRAYS, length=6, color=[-0.30]).std.AddBorders(right=1, color=[-0.10])
v_f = core.std.BlankClip(width=64, height=48, format=vs.GRAYS, length=6, color=[0.0])
yuv_f = core.std.ShufflePlanes([y_f, u_f, v_f], [0, 0, 0], vs.YUV)
yuv_f.set_output(2)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "rt_regressions.vpy", None, false)
            .expect("eval rt");

        // Verify DT_UTF8 displays strings and DT_BINARY displays <binary N bytes>
        let f0 = sess.get_frame(0, 0).expect("f0");
        let props = f0.all_props();
        let pict = props.iter().find(|e| e.key == "_PictType").expect("_PictType prop");
        assert_eq!(pict.value, "I", "DT_UTF8 string must NOT render as binary");
        let txt = props.iter().find(|e| e.key == "CustomText").expect("CustomText prop");
        assert_eq!(txt.value, "hello");
        let bin = props.iter().find(|e| e.key == "CustomBin").expect("CustomBin prop");
        assert_eq!(bin.value, "<binary 4 bytes>");

        // Verify MasteringDisplayMaxLuminance integer fallback
        let c0 = f0.color_props();
        assert_eq!(c0.max_cll, Some(0.0));
        assert_eq!(c0.mastering_max_luminance, Some(4000.0));

        // Verify all-black frames do not collapse detect_auto_crop to 0,0,0,0
        let (crop, sampled) = autocrop::detect_auto_crop(&sess, 1, 12).expect("autocrop");
        assert!(sampled > 0);
        assert_eq!(crop.top, 16);
        assert_eq!(crop.bottom, 16);

        // Verify negative float chroma dirty edge detection
        let rep_f = repair::scan_dirty_edges(&sess, 2, 6, 4).expect("float chroma dirty scan");
        assert_eq!(rep_f.dirty_right, 1, "negative float chroma dirty edge must be detected");

        // Verify diagnostics recognizes (a, b) = ... tuple unpacking & multi-module imports
        let plugins = sess.introspect_plugins();
        let diag_script = r#"
import vapoursynth as vs, os
core = vs.core
(clip_a, clip_b) = (core.std.BlankClip(), core.std.BlankClip())
[clip_c, clip_d] = [clip_a, clip_b]
clip_d.set_output(0)
"#;
        let diags = diagnostics::diagnose_script(diag_script, "unpack.vpy", &plugins);
        assert!(
            diags.is_empty(),
            "tuple/list unpacking and multi-module import must produce 0 diagnostics, got: {diags:?}"
        );
    }

    #[test]
    fn split_planes_and_histogram_work_for_yuv_and_rgb() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let mut pipe = VulkanVideoPipeline::new(None).expect("vulkan pipeline");

        let script = r#"
import vapoursynth as vs
core = vs.core
# Output 0: YUV420P8 with distinct Y=200, U=64, V=220 and full alpha=128
yuv = core.std.BlankClip(width=64, height=64, format=vs.YUV420P8, length=1, color=[200, 64, 220])
alpha = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=1, color=[128])
yuv.set_output(0, alpha=alpha)

# Output 1: YUV420P8 with under-legal (10) left half and over-legal (245) right half
low = core.std.BlankClip(width=32, height=64, format=vs.YUV420P8, length=1, color=[10, 128, 128])
high = core.std.BlankClip(width=32, height=64, format=vs.YUV420P8, length=1, color=[245, 128, 128])
oob = core.std.StackHorizontal([low, high]).std.SetFrameProps(_Range=0)
oob.set_output(1)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "split_hist.vpy", None, false)
            .expect("eval split_hist");

        // 1. Verify SplitPlanes renders 4 distinct quadrants (Y=200, U=64, V=220, Alpha=128)
        let f0 = sess.get_frame(0, 0).expect("f0");
        let a0 = sess.get_alpha_frame(0, 0).expect("a0").expect("alpha frame present");
        let c0 = f0.color_props();
        let split_view = vsscope_proto::RenderViewParams {
            plane_mode: PlaneViewMode::SplitPlanes,
            dither_mode: vsscope_proto::DitherMode::None,
            ..Default::default()
        };
        let (w, h, rgba) = pipe
            .render_frame_export_rgba(&f0, Some(&a0), &c0, &split_view)
            .expect("render split planes");
        assert_eq!((w, h), (64, 64));
        let px = |x: u32, y: u32| rgba[((y * w + x) * 4) as usize];
        // Q0 (top-left): Y ~= 200
        assert!((px(16, 16) as i32 - 200).abs() <= 2, "Q0 Y got {}", px(16, 16));
        // Q1 (top-right): U ~= 64
        assert!((px(48, 16) as i32 - 64).abs() <= 2, "Q1 U got {}", px(48, 16));
        // Q2 (bottom-left): V ~= 220
        assert!((px(16, 48) as i32 - 220).abs() <= 2, "Q2 V got {}", px(16, 48));
        // Q3 (bottom-right): Alpha ~= 128
        assert!((px(48, 48) as i32 - 128).abs() <= 2, "Q3 Alpha got {}", px(48, 48));

        // 2. Verify histogram detects 50% under-legal (<16) and 50% over-legal (>235)
        let f1 = sess.get_frame(1, 0).expect("f1");
        let c1 = f1.color_props();
        let hist = analysis::compute_frame_histogram(&f1, &c1);
        assert!(!hist.is_rgb);
        assert!(!hist.is_gray);
        assert!(!hist.is_full_range);
        assert_eq!(hist.bins_p0.len(), 256);
        assert_eq!(hist.bins_p1.len(), 256);
        assert_eq!(hist.bins_p2.len(), 256);
        assert_eq!(hist.bins_p0[10], 32 * 64);
        assert_eq!(hist.bins_p0[245], 32 * 64);
        assert!((hist.under_legal_pct - 50.0).abs() < 0.1, "under={}", hist.under_legal_pct);
        assert!((hist.over_legal_pct - 50.0).abs() < 0.1, "over={}", hist.over_legal_pct);
    }

    #[test]
    fn redteam_v013_split_planes_alignment_and_float_rgb_histograms() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let mut pipe = VulkanVideoPipeline::new(None).expect("vulkan pipeline");

        let script = r#"
import vapoursynth as vs
core = vs.core
# Output 0: RGB24 64x64 where col 0 has G=250 (else G=20), row 0 has B=240 (else B=30)
r = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=1, color=[100])
g_left = core.std.BlankClip(width=2, height=64, format=vs.GRAY8, length=1, color=[250])
g_rest = core.std.BlankClip(width=62, height=64, format=vs.GRAY8, length=1, color=[20])
g = core.std.StackHorizontal([g_left, g_rest])
b_top = core.std.BlankClip(width=64, height=2, format=vs.GRAY8, length=1, color=[240])
b_rest = core.std.BlankClip(width=64, height=62, format=vs.GRAY8, length=1, color=[30])
b = core.std.StackVertical([b_top, b_rest])
rgb = core.std.ShufflePlanes([r, g, b], [0, 0, 0], vs.RGB)
rgb.set_output(0)

# Output 1: Float YUV444PS tagged _Range=0 with -0.2, 0.5, 1.3, +inf, nan pixels
f_neg = core.std.BlankClip(width=16, height=16, format=vs.GRAYS, length=1, color=[-0.2])
f_mid = core.std.BlankClip(width=16, height=16, format=vs.GRAYS, length=1, color=[0.5])
f_ovr = core.std.BlankClip(width=16, height=16, format=vs.GRAYS, length=1, color=[1.3])
f_inf = core.std.BlankClip(width=16, height=16, format=vs.GRAYS, length=1, color=[1.0]).std.Expr("1 0 /")
f_nan = core.std.BlankClip(width=16, height=16, format=vs.GRAYS, length=1, color=[0.0]).std.Expr("0 0 /")
y_flt = core.std.StackHorizontal([f_neg, f_mid, f_ovr, f_inf, f_nan])
uv_zero = core.std.BlankClip(width=80, height=16, format=vs.GRAYS, length=1, color=[0.0])
yuv_flt = core.std.ShufflePlanes([y_flt, uv_zero, uv_zero], [0, 0, 0], vs.YUV).std.SetFrameProps(_Range=0)
yuv_flt.set_output(1)

# Output 2: Limited-range RGB24 where R=128 (legal), G=10 (under), B=245 (over)
rgb_tv = core.std.BlankClip(width=32, height=32, format=vs.RGB24, length=1, color=[128, 10, 245]).std.SetFrameProps(_Range=0)
rgb_tv.set_output(2)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "rt_v013.vpy", None, false)
            .expect("eval rt_v013");

        // 1. Verify SplitPlanes Q1/Q2 col-0/row-0 alignment & divider protection under DisplayFilter
        let f0 = sess.get_frame(0, 0).expect("f0");
        let c0 = f0.color_props();
        let view = vsscope_proto::RenderViewParams {
            plane_mode: PlaneViewMode::SplitPlanes,
            display_filter: vsscope_proto::DisplayFilter::EdgeHighlight,
            dither_mode: vsscope_proto::DitherMode::None,
            ..Default::default()
        };
        let (w, h, rgba) = pipe
            .render_frame_export_rgba(&f0, None, &c0, &view)
            .expect("render split rgb");
        assert_eq!((w, h), (64, 64));
        let px_r = |x: u32, y: u32| rgba[((y * w + x) * 4) as usize];
        // Divider at mid_x=32 and mid_y=32 must stay neutral slate (~87, 94, 107) unaffected by EdgeHighlight
        assert!((px_r(32, 10) as i32 - 87).abs() <= 2, "divider x=32 got {}", px_r(32, 10));
        assert!((px_r(10, 32) as i32 - 87).abs() <= 2, "divider y=32 got {}", px_r(10, 32));
        // Q1 pixel (33, 10) must sample source col 0 (G=250), not shifted past the 2px stripe
        assert!((px_r(33, 10) as i32 - 250).abs() <= 3, "Q1 col 0 got {}", px_r(33, 10));
        // Q2 pixel (10, 33) must sample source row 0 (B=240)
        assert!((px_r(10, 33) as i32 - 240).abs() <= 3, "Q2 row 0 got {}", px_r(10, 33));

        // 2. Verify float YUV histogram: is_float=true, is_full_range=true, NaN skipped, +Inf in bin 255
        let f1 = sess.get_frame(1, 0).expect("f1");
        let c1 = f1.color_props();
        let h_flt = analysis::compute_frame_histogram(&f1, &c1);
        assert!(h_flt.is_float, "float clip must set is_float=true");
        assert!(h_flt.is_full_range, "float clip must report is_full_range=true");
        assert_eq!(h_flt.bins_p0[0], 16 * 16, "only -0.2 belongs in bin 0 (not NaN or +Inf)");
        assert_eq!(h_flt.bins_p0[255], 2 * 16 * 16, "1.3 and +Inf both belong in bin 255");
        // Out of 4 finite/inf non-NaN tiles: 1/4 = 25% under 0.0, 2/4 = 50% over 1.0
        assert!((h_flt.under_legal_pct - 25.0).abs() < 0.2, "float under={}", h_flt.under_legal_pct);
        assert!((h_flt.over_legal_pct - 50.0).abs() < 0.2, "float over={}", h_flt.over_legal_pct);

        // 3. Verify RGB limited-range clipping tracks all 3 channels (G under, B over => 33.3% each)
        let f2 = sess.get_frame(2, 0).expect("f2");
        let c2 = f2.color_props();
        let h_rgb = analysis::compute_frame_histogram(&f2, &c2);
        assert!(h_rgb.is_rgb);
        assert!(!h_rgb.is_full_range);
        assert!((h_rgb.under_legal_pct - 33.33).abs() < 0.2, "rgb under={}", h_rgb.under_legal_pct);
        assert!((h_rgb.over_legal_pct - 33.33).abs() < 0.2, "rgb over={}", h_rgb.over_legal_pct);
    }

    #[test]
    fn frame_ref_outlives_script_session_and_recreate_handle() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let script = r#"
import vapoursynth as vs
core = vs.core
clip = core.std.BlankClip(width=64, height=64, format=vs.RGB24, length=2, color=[17, 99, 211])
clip.set_output(0)
"#;
        let mut sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "lifetime.vpy", None, false)
            .expect("eval");
        let frame = sess.get_frame(0, 0).expect("frame");
        let cloned = frame.clone();

        // Trigger recreate_handle via an intentional syntax error while frames are still alive.
        assert!(sess.reload("this is not valid python :(", "bad.vpy", None, false).is_err());
        // Drop the entire session before inspecting/dropping the held frames.
        drop(sess);

        let sample_orig = frame.sample_pixel(10, 10, None);
        let sample_clone = cloned.sample_pixel(20, 20, None);
        assert_eq!(sample_orig.planes[0].raw, 17.0);
        assert_eq!(sample_orig.planes[1].raw, 99.0);
        assert_eq!(sample_orig.planes[2].raw, 211.0);
        assert_eq!(sample_clone.planes[0].raw, 17.0);
        assert_eq!(sample_clone.planes[1].raw, 99.0);
        assert_eq!(sample_clone.planes[2].raw, 211.0);
        drop(frame);
        drop(cloned);
    }

    #[test]
    fn png_color_chunks_and_hdr_16bit_export() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let script = r#"
import vapoursynth as vs
core = vs.core
hdr = core.std.BlankClip(width=64, height=40, format=vs.YUV420P10, length=2, color=[512, 512, 512]).std.SetFrameProps(
    _Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2, _PictType="B"
)
sdr = core.std.BlankClip(width=64, height=40, format=vs.YUV420P8, length=2, color=[128, 128, 128]).std.SetFrameProps(
    _Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0, _PictType="P"
)
untagged = core.std.BlankClip(width=64, height=40, format=vs.YUV420P8, length=2, color=[100, 128, 128])
hdr.set_output(0)
sdr.set_output(1)
untagged.set_output(2)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "png_color.vpy", None, false)
            .expect("eval");

        fn parse_png_chunks(bytes: &[u8]) -> Vec<([u8; 4], Vec<u8>)> {
            assert_eq!(&bytes[..8], b"\x89PNG\r\n\x1a\n");
            let mut pos = 8usize;
            let mut out = Vec::new();
            while pos + 12 <= bytes.len() {
                let len = u32::from_be_bytes(bytes[pos..pos + 4].try_into().unwrap()) as usize;
                let tag: [u8; 4] = bytes[pos + 4..pos + 8].try_into().unwrap();
                let data = bytes[pos + 8..pos + 8 + len].to_vec();
                out.push((tag, data));
                pos += 12 + len;
            }
            out
        }

        // 1. HDR10 PQ auto -> 16-bit RGB48 PNG with iCCP + cICP(9,16,0,1) + sBIT(10,10,10) before IDAT
        let hdr_rgb = sess
            .get_reference_rgb_frame(
                0,
                0,
                vsscope_proto::PngBitDepth::Auto,
                vsscope_proto::ExportChromaKernel::Lanczos,
                true,
            )
            .expect("hdr rgb48");
        assert!(hdr_rgb.is_16bit, "HDR10 PQ Auto must select 16-bit");
        assert!(hdr_rgb.color_warning.is_none());
        assert_eq!(hdr_rgb.source_bits, 10);
        assert_eq!(hdr_rgb.source_color.pict_type.as_deref(), Some("B"));

        let hdr_tag = export::PngColorTag::from_frame_color(
            &hdr_rgb.source_color,
            hdr_rgb.frame.width(0),
            hdr_rgb.frame.height(0),
            true,
            hdr_rgb.source_bits,
        );
        let hdr_path = std::env::temp_dir().join("vsscope_test_hdr16.png");
        let (hw, hh) = export::write_rgb48_png_with_label(
            &hdr_rgb.frame,
            &hdr_path,
            None,
            Some("HDR | #0 | B"),
            Some(hdr_tag),
        )
        .expect("write hdr16");
        assert_eq!((hw, hh), (64, 40));

        let hdr_bytes = std::fs::read(&hdr_path).expect("read hdr16");
        let chunks = parse_png_chunks(&hdr_bytes);
        let idx_iccp = chunks.iter().position(|(t, _)| t == b"iCCP").expect("iCCP");
        let idx_cicp = chunks.iter().position(|(t, _)| t == b"cICP").expect("cICP");
        let idx_sbit = chunks.iter().position(|(t, _)| t == b"sBIT").expect("sBIT");
        let idx_idat = chunks.iter().position(|(t, _)| t == b"IDAT").expect("IDAT");
        assert!(idx_iccp < idx_idat && idx_cicp < idx_idat && idx_sbit < idx_idat);
        assert_eq!(chunks[idx_cicp].1, vec![9, 16, 0, 1]);
        assert_eq!(chunks[idx_sbit].1, vec![10, 10, 10]);

        // Decode back with png crate to verify PNG spec validity & 16-bit depth
        let decoder = png::Decoder::new(std::io::Cursor::new(&hdr_bytes));
        let reader = decoder.read_info().expect("decode hdr16");
        assert_eq!(reader.info().bit_depth, png::BitDepth::Sixteen);
        assert_eq!(reader.info().color_type, png::ColorType::Rgb);
        let _ = std::fs::remove_file(&hdr_path);

        // 2. SDR BT.709 auto -> 8-bit RGB24 PNG with Bicubic (Catmull-Rom) chroma + error diffusion + cICP(1,1,0,1)
        let sdr_rgb = sess
            .get_reference_rgb_frame(
                1,
                0,
                vsscope_proto::PngBitDepth::Auto,
                vsscope_proto::ExportChromaKernel::Bicubic,
                true,
            )
            .expect("sdr rgb24");
        assert!(!sdr_rgb.is_16bit);
        assert!(sdr_rgb.color_warning.is_none());
        let sdr_tag = export::PngColorTag::from_frame_color(
            &sdr_rgb.source_color,
            sdr_rgb.frame.width(0),
            sdr_rgb.frame.height(0),
            false,
            sdr_rgb.source_bits,
        );
        assert_eq!(sdr_tag.cicp, [1, 1, 0, 1]);
        assert_eq!(sdr_tag.significant_bits, 8);

        // 3. Untagged clip produces non-blocking color_warning
        let untagged_rgb = sess
            .get_reference_rgb_frame(
                2,
                0,
                vsscope_proto::PngBitDepth::Auto,
                vsscope_proto::ExportChromaKernel::Bicubic,
                true,
            )
            .expect("untagged rgb24");
        let warn = untagged_rgb.color_warning.expect("expected color warning");
        assert!(warn.contains("_Matrix") && warn.contains("_Transfer") && warn.contains("_Primaries"));
    }

    #[test]
    fn smart_sample_asymmetric_gaussian_and_secondary_pict_scope() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let script = r#"
import vapoursynth as vs
core = vs.core
# Output 0: pitch-black (luma=0), detailed dark (luma=18), mid (luma=128), bright (luma=220), all _PictType="I"
black = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=12, color=[0]).std.SetFrameProps(_PictType="I")
dark = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=12, color=[18]).std.SetFrameProps(_PictType="I")
mid = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=12, color=[128]).std.SetFrameProps(_PictType="I")
bright = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=12, color=[220]).std.SetFrameProps(_PictType="I")
src = black + dark + mid + bright
# Output 1: first half (0..23) is B, second half (24..47) is I
enc = (
    core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=24, color=[100]).std.SetFrameProps(_PictType="B")
    + core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=24, color=[100]).std.SetFrameProps(_PictType="I")
)
src.set_output(0)
enc.set_output(1)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "gauss_scope.vpy", None, false)
            .expect("eval");

        // 1. Asymmetric Gaussian strongly prefers detailed dark (luma=18 -> 0.071) over pitch-black (luma=0)
        assert!(
            analysis::asymmetric_gaussian(18.0 / 255.0, 0.065, 0.015, 0.15)
                > analysis::asymmetric_gaussian(0.0, 0.065, 0.015, 0.15) * 100.0
        );
        let dark_res = analysis::sample_comparison_frames_cancellable(
            &sess,
            0,
            &[],
            0,
            47,
            0,
            4,
            0,
            &[],
            false,
            false,
            Some(42),
            0,
            &[],
            false,
            vsscope_proto::PictTypeFilterScope::Primary,
            0,
            None,
            None,
        )
        .expect("dark sample");
        assert_eq!(dark_res.frames.len(), 4);
        assert!(
            dark_res.frames.iter().all(|f| (12..24).contains(&f.frame_number)),
            "expected detailed dark frames (12..24), got {:?}",
            dark_res.frames
        );

        // 2. SecondaryOnly filters only Output 1 (enc) for B frames (0..23), even though Output 0 is all I frames
        let targets = vec![
            vsscope_proto::SampleTarget { output_index: 0, frame_offset: 0 },
            vsscope_proto::SampleTarget { output_index: 1, frame_offset: 0 },
        ];
        let sec_res = analysis::sample_comparison_frames_cancellable(
            &sess,
            0,
            &targets,
            0,
            47,
            4,
            0,
            0,
            &["B".to_string()],
            false,
            false,
            Some(7),
            0,
            &[],
            false,
            vsscope_proto::PictTypeFilterScope::SecondaryOnly,
            0,
            None,
            None,
        )
        .expect("secondary scope sample");
        assert_eq!(sec_res.frames.len(), 4);
        assert!(
            sec_res.frames.iter().all(|f| f.frame_number < 24),
            "SecondaryOnly B filter must only select frames where Output 1 is B (<24), got {:?}",
            sec_res.frames
        );
    }

    #[test]
    fn smart_sample_high_motion_ignores_scene_cuts_and_caps_i_frames() {
        let _guard = TEST_VS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let runtime = VsRuntime::load(None).expect("load VS");
        let script = r#"
import vapoursynth as vs
core = vs.core
# Output 0: static shot A (0..15) -> hard scene cut -> static shot B (16..31) -> true high motion (32..47)
shot_a = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=16, color=[40])
shot_b = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=16, color=[220])
hi_lo = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=1, color=[40])
hi_hi = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=1, color=[210])
motion = (hi_lo + hi_hi) * 8
clip0 = (shot_a + shot_b + motion).std.SetFrameProps(_PictType="B")
clip0.set_output(0)

# Output 1: alternating 20 I-frames and 20 B-frames to verify max_i_frame_pct cap
i_blk = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=1, color=[128]).std.SetFrameProps(_PictType="I")
b_blk = core.std.BlankClip(width=64, height=64, format=vs.GRAY8, length=1, color=[128]).std.SetFrameProps(_PictType="B")
clip1 = (i_blk + b_blk) * 20
clip1.set_output(1)
"#;
        let sess = VsScriptSession::evaluate(Arc::clone(&runtime), script, "motion_icap.vpy", None, false)
            .expect("eval");

        // 1. High-motion bucket must select genuine motion frames (32..47), ignoring static shot & hard scene cut at 15/16
        let m_res = analysis::sample_comparison_frames_cancellable(
            &sess,
            0,
            &[],
            0,
            47,
            0,
            0,
            0,
            &[],
            false,
            false,
            Some(42),
            0,
            &[],
            false,
            vsscope_proto::PictTypeFilterScope::Primary,
            4,
            None,
            None,
        )
        .expect("motion sample");
        assert_eq!(m_res.frames.len(), 4);
        assert!(
            m_res.frames.iter().all(|f| f.category == "motion" && (32..48).contains(&f.frame_number)),
            "expected genuine high-motion frames (32..47), got {:?}",
            m_res.frames
        );

        // 2. max_i_frame_pct=20 on 10 frames must cap I-frames to <= 2 while filling all 10 frames
        let cap_res = analysis::sample_comparison_frames_cancellable(
            &sess,
            1,
            &[],
            0,
            39,
            10,
            0,
            0,
            &["I".to_string(), "P".to_string(), "B".to_string()],
            false,
            false,
            Some(123),
            0,
            &[],
            false,
            vsscope_proto::PictTypeFilterScope::Primary,
            0,
            Some(20),
            None,
        )
        .expect("i-frame cap sample");
        assert_eq!(cap_res.frames.len(), 10);
        let i_count = cap_res
            .frames
            .iter()
            .filter(|f| f.pict_type.as_deref() == Some("I"))
            .count();
        assert!(i_count <= 2, "I-frame cap 20% of 10 must be <= 2, got {i_count}");
    }
}
