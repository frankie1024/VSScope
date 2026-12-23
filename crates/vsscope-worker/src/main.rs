mod bench_m0;
mod shm;

use std::collections::{HashMap, VecDeque};
use std::io::{self, BufRead, Write};
use std::sync::Arc;
use std::time::Instant;

use vsscope_gpu::VulkanVideoPipeline;
use vsscope_proto::{PlaneViewMode, WorkerRequest, WorkerResponse};
use vsscope_vs_sys::{VsFrameRef, VsRuntime, VsScriptSession};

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

fn main() {
    if std::env::args().any(|a| a == "--bench-m0" || a == "--bench-gpu") {
        if let Err(e) = bench_m0::run() {
            eprintln!("GPU verification failed: {e}");
            std::process::exit(1);
        }
        return;
    }

    if let Err(e) = run_ipc_loop() {
        eprintln!("vsscope-worker fatal error: {e}");
        std::process::exit(1);
    }
}

fn emit(resp: &WorkerResponse) -> io::Result<()> {
    let mut out = io::stdout().lock();
    serde_json::to_writer(&mut out, resp)?;
    out.write_all(b"\n")?;
    out.flush()
}

fn run_ipc_loop() -> Result<(), Box<dyn std::error::Error>> {
    let runtime = VsRuntime::load(None)?;
    let mut gpu: Option<VulkanVideoPipeline> = None;
    let mut session = VsScriptSession::new(Arc::clone(&runtime))?;
    let mut generation: u64 = 0;
    let mut cache = FrameLruCache::new(1024);
    let mut shm = shm::ShmTransport::new();

    for line in io::stdin().lock().lines() {
        let line = line?;
        if line.trim().is_empty() {
            continue;
        }
        let req: WorkerRequest = match serde_json::from_str(&line) {
            Ok(r) => r,
            Err(e) => {
                emit(&WorkerResponse::Error {
                    request_id: 0,
                    message: format!("Invalid IPC request: {e}"),
                })?;
                continue;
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
                        let resp = WorkerResponse::Ready {
                            vs_version,
                            vs_api_version: runtime.vs_api_version,
                            vsscript_api_version: runtime.vsscript_api_version,
                            gpu_name: Some(pipe.gpu_name.clone()),
                            gpu_luid: pipe.gpu_luid,
                            external_memory_supported: pipe.supports_zero_copy_surface(),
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
                shm_name,
                shm_capacity,
                include_all_props,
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

                let Some(pipe) = gpu.as_mut() else {
                    emit(&WorkerResponse::Error {
                        request_id,
                        message: "GPU pipeline not initialized".into(),
                    })?;
                    continue;
                };

                let alpha_frame = if view.plane_mode == PlaneViewMode::Alpha {
                    session.get_alpha_frame(output_index, frame_number).ok().flatten()
                } else {
                    None
                };
                let target_frame = alpha_frame.as_ref().unwrap_or(&frame);
                let width = target_frame.width(0);
                let height = target_frame.height(0);

                let use_ext = use_external_surface && pipe.supports_zero_copy_surface();
                let need_shm = !use_ext && shm_name.is_some() && shm_capacity.is_some();

                match pipe.render_frame(
                    target_frame,
                    Some((generation, output_index as u32, frame_number)),
                    &color,
                    &view,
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
                            properties,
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
                let alpha = session.get_alpha_frame(output_index, frame_number).ok().flatten();
                let sample = frame.sample_pixel(x, y, alpha.as_ref());
                emit(&WorkerResponse::PixelSampled { request_id, sample })?;
            }
            WorkerRequest::IntrospectPlugins { request_id } => {
                let t0 = Instant::now();
                let plugins = session.introspect_plugins();
                emit(&WorkerResponse::PluginsIntrospected {
                    request_id,
                    plugin_count: plugins.len(),
                    elapsed_ms: t0.elapsed().as_secs_f64() * 1000.0,
                })?;
            }
            WorkerRequest::Shutdown => break,
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn golden_wysiwyg_all_gpus_and_vsview_names() {
        let runtime = VsRuntime::load(None).expect("VapourSynth runtime");
        let adapters = VulkanVideoPipeline::enumerate_gpus().expect("enumerate GPUs");
        assert!(!adapters.is_empty(), "at least one Vulkan GPU required");

        for adapter in &adapters {
            let mut gpu =
                VulkanVideoPipeline::new_for_adapter_index(adapter.index).expect("Vulkan GPU");
            bench_m0::verify_golden_accuracy(&runtime, &mut gpu)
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

    #[cfg(windows)]
    #[test]
    fn external_d3d11_vulkan_surface_roundtrip() {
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
}
