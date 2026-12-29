pub mod ffi;

use std::collections::HashMap;
use std::ffi::{CStr, CString, c_char, c_int};
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::{Arc, Mutex};

use libloading::Library;
use thiserror::Error;
use vsscope_proto::{
    ExportChromaKernel, FrameColorProps, FramePropertyEntry, OutputDescriptor, PixelSample,
    PlaneSample, PngBitDepth,
};

use ffi::*;

#[derive(Debug, Error)]
pub enum VsError {
    #[error("Failed to locate VapourSynth VSScript library (tried: {0})")]
    LibraryNotFound(String),
    #[error("Failed to load VSScript library: {0}")]
    LoadFailed(#[from] libloading::Error),
    #[error("VSScript initialization failed: {0}")]
    ApiInitFailed(String),
    #[error("Script evaluation failed: {0}")]
    EvalFailed(String),
    #[error("No video outputs exposed by script")]
    NoOutputs,
    #[error("Output index {0} not found")]
    OutputNotFound(i32),
    #[error("Frame {frame} request failed: {message}")]
    FrameFailed { frame: u32, message: String },
    #[error("Invalid string containing interior NUL")]
    NulError(#[from] std::ffi::NulError),
}

pub struct VsRuntime {
    _lib: Library,
    // Raw pointers avoid creating &'static references over version-gated C structs shorter than API 4.3/4.4.
    vsscript_ptr: *const VSSCRIPTAPI,
    vsapi_ptr: *const VSAPI,
    pub vsscript_api_version: i32,
    pub vs_api_version: i32,
    pub library_path: PathBuf,
}

// SAFETY: VSAPI and VSSCRIPTAPI are immutable process-global function tables kept alive by `_lib`.
unsafe impl Send for VsRuntime {}
unsafe impl Sync for VsRuntime {}

// Accessors read individual function pointer fields via raw pointer offset without materializing
// a reference to trailing fields absent in older VapourSynth/VSScript API versions.
macro_rules! vsapi_fn {
    ($rt:expr, $field:ident) => {
        std::ptr::addr_of!((*$rt.vsapi_ptr).$field).read()
    };
}

macro_rules! vsscript_fn {
    ($rt:expr, $field:ident) => {
        std::ptr::addr_of!((*$rt.vsscript_ptr).$field).read()
    };
}

// Process-singleton cache: vsscript.dll hosts embedded CPython which must not be unloaded and re-initialized.
static CACHED_DEFAULT_RUNTIME: Mutex<Option<Arc<VsRuntime>>> = Mutex::new(None);
#[cfg(windows)]
static PATH_ENV_LOCK: Mutex<()> = Mutex::new(());

#[cfg(windows)]
fn prepend_dirs_to_path(dirs: &[PathBuf]) {
    let _guard = PATH_ENV_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    if let Ok(mut cur) = std::env::var("PATH") {
        let mut changed = false;
        for dir in dirs.iter().rev() {
            let ds = dir.to_string_lossy();
            if !cur.split(';').any(|p| p.eq_ignore_ascii_case(&ds)) {
                cur = format!("{ds};{cur}");
                changed = true;
            }
        }
        if changed {
            // SAFETY: Serialized by `PATH_ENV_LOCK` before DLL loading.
            unsafe {
                std::env::set_var("PATH", cur);
            }
        }
    }
}

impl VsRuntime {
    pub fn load(explicit_path: Option<&Path>) -> Result<Arc<Self>, VsError> {
        if explicit_path.is_none() {
            let mut guard = CACHED_DEFAULT_RUNTIME
                .lock()
                .unwrap_or_else(|e| e.into_inner());
            if let Some(rt) = guard.as_ref() {
                return Ok(Arc::clone(rt));
            }
            let rt = Self::load_uncached(None)?;
            *guard = Some(Arc::clone(&rt));
            return Ok(rt);
        }
        Self::load_uncached(explicit_path)
    }

    fn load_uncached(explicit_path: Option<&Path>) -> Result<Arc<Self>, VsError> {
        // Ensure python3XX.dll resolves when the user configures VSSCOPE_PYTHON outside system PATH.
        #[cfg(windows)]
        if let Ok(py_exe) = std::env::var("VSSCOPE_PYTHON") {
            let trimmed = py_exe.trim();
            if !trimmed.is_empty()
                && let Some(py_dir) = Path::new(trimmed).parent()
                && py_dir.is_dir()
            {
                let mut prepend = Vec::new();
                prepend.push(py_dir.to_path_buf());
                if let Some(venv_root) = py_dir.parent() {
                    let cfg_path = venv_root.join("pyvenv.cfg");
                    if let Ok(cfg) = std::fs::read_to_string(&cfg_path) {
                        for line in cfg.lines() {
                            if let Some((k, v)) = line.split_once('=')
                                && k.trim().eq_ignore_ascii_case("home")
                            {
                                let home_dir = PathBuf::from(v.trim());
                                if home_dir.is_dir() {
                                    prepend.push(home_dir);
                                }
                                break;
                            }
                        }
                    }
                }
                prepend_dirs_to_path(&prepend);
            }
        }

        let candidates = discover_vsscript_paths(explicit_path);
        let mut last_err = None;
        let mut loaded = None;

        for path in &candidates {
            if !path.is_file() && path.components().count() > 1 {
                continue;
            }
            // Ensure sibling DLLs (libvapoursynth.dll) resolve when vsscript.dll is outside PATH.
            #[cfg(windows)]
            if let Some(parent) = path.parent()
                && parent.is_dir()
            {
                prepend_dirs_to_path(&[parent.to_path_buf()]);
            }
            match unsafe { Library::new(path) } {
                Ok(lib) => {
                    loaded = Some((lib, path.clone()));
                    break;
                }
                Err(e) => last_err = Some(e),
            }
        }

        let (lib, library_path) = match loaded {
            Some(v) => v,
            None => {
                if let Some(e) = last_err {
                    return Err(VsError::LoadFailed(e));
                }
                let tried = candidates
                    .iter()
                    .map(|p| p.display().to_string())
                    .collect::<Vec<_>>()
                    .join(", ");
                return Err(VsError::LibraryNotFound(tried));
            }
        };

        let get_vsscript_api: libloading::Symbol<GetVSScriptAPIFn> =
            unsafe { lib.get(b"getVSScriptAPI\0")? };
        let get_last_err: Option<libloading::Symbol<GetVSScriptAPILastErrorFn>> =
            unsafe { lib.get(b"getVSScriptAPILastError\0").ok() };

        let (script_api_ptr, negotiated_script_ver) = [
            VSSCRIPT_API_44,
            VSSCRIPT_API_43,
            VSSCRIPT_API_42,
            VSSCRIPT_API_41,
        ]
        .into_iter()
        .find_map(|ver| {
            let p = unsafe { get_vsscript_api(ver) };
            (!p.is_null()).then_some((p, ver))
        })
        .ok_or_else(|| {
            let detail = get_last_err
                .and_then(|f| {
                    let p = unsafe { f() };
                    (!p.is_null())
                        .then(|| unsafe { CStr::from_ptr(p) }.to_string_lossy().into_owned())
                })
                .unwrap_or_else(|| "getVSScriptAPI returned NULL".to_string());
            VsError::ApiInitFailed(detail)
        })?;

        let get_vsapi = unsafe { std::ptr::addr_of!((*script_api_ptr).getVSAPI).read() };

        let (vs_api_ptr, negotiated_vs_ver) = [
            VAPOURSYNTH_API_43,
            VAPOURSYNTH_API_42,
            VAPOURSYNTH_API_41,
            VAPOURSYNTH_API_40,
        ]
        .into_iter()
        .find_map(|ver| {
            let p = unsafe { get_vsapi(ver) };
            (!p.is_null()).then_some((p, ver))
        })
        .ok_or_else(|| VsError::ApiInitFailed("getVSAPI returned NULL".to_string()))?;

        Ok(Arc::new(Self {
            _lib: lib,
            vsscript_ptr: script_api_ptr,
            vsapi_ptr: vs_api_ptr,
            vsscript_api_version: negotiated_script_ver,
            vs_api_version: negotiated_vs_ver,
            library_path,
        }))
    }

    fn version_summary_from_core(&self, core: *mut VSCore) -> String {
        if core.is_null() {
            return format!(
                "VapourSynth API {}.{}",
                self.vs_api_version >> 16,
                self.vs_api_version & 0xFFFF
            );
        }
        let mut info = VSCoreInfo {
            versionString: ptr::null(),
            core: 0,
            api: 0,
            numThreads: 0,
            maxFramebufferSize: 0,
            usedFramebufferSize: 0,
        };
        unsafe { (vsapi_fn!(self, getCoreInfo))(core, &mut info) };
        if info.versionString.is_null() {
            format!("VapourSynth R{}", info.core)
        } else {
            unsafe { CStr::from_ptr(info.versionString) }
                .to_string_lossy()
                .lines()
                .next()
                .unwrap_or("VapourSynth")
                .to_string()
        }
    }

    fn introspect_plugins_from_core(&self, core: *mut VSCore) -> Vec<PluginInfo> {
        if core.is_null() {
            return Vec::new();
        }
        let mut plugins = Vec::new();
        let mut plugin = unsafe { (vsapi_fn!(self, getNextPlugin))(ptr::null_mut(), core) };
        while !plugin.is_null() {
            let mut functions = Vec::new();
            let mut func = unsafe { (vsapi_fn!(self, getNextPluginFunction))(ptr::null_mut(), plugin) };
            while !func.is_null() {
                functions.push(PluginFunctionInfo {
                    name: cstr_opt(unsafe { (vsapi_fn!(self, getPluginFunctionName))(func) }),
                    arguments: cstr_opt(unsafe { (vsapi_fn!(self, getPluginFunctionArguments))(func) }),
                    return_type: cstr_opt(unsafe {
                        (vsapi_fn!(self, getPluginFunctionReturnType))(func)
                    }),
                });
                func = unsafe { (vsapi_fn!(self, getNextPluginFunction))(func, plugin) };
            }
            plugins.push(PluginInfo {
                namespace: cstr_opt(unsafe { (vsapi_fn!(self, getPluginNamespace))(plugin) }),
                identifier: cstr_opt(unsafe { (vsapi_fn!(self, getPluginID))(plugin) }),
                name: cstr_opt(unsafe { (vsapi_fn!(self, getPluginName))(plugin) }),
                functions,
            });
            plugin = unsafe { (vsapi_fn!(self, getNextPlugin))(plugin, core) };
        }
        plugins
    }
}

#[derive(Debug, Clone)]
pub struct PluginInfo {
    pub namespace: String,
    pub identifier: String,
    pub name: String,
    pub functions: Vec<PluginFunctionInfo>,
}

#[derive(Debug, Clone)]
pub struct PluginFunctionInfo {
    pub name: String,
    pub arguments: String,
    pub return_type: String,
}

#[derive(Debug, Clone)]
pub struct VsVulkanDeviceInfo {
    pub index: i32,
    pub name: String,
    pub api_version: u32,
    pub usable: bool,
    pub luid: Option<[u8; 8]>,
}

impl VsRuntime {
    pub fn enumerate_vulkan_devices(&self) -> Vec<VsVulkanDeviceInfo> {
        if self.vs_api_version < VAPOURSYNTH_API_43 {
            return Vec::new();
        }
        let vk_api = unsafe { (vsapi_fn!(self, getVulkanAPI))() };
        if vk_api.is_null() {
            return Vec::new();
        }
        let mut err = [0 as c_char; 256];
        let count = unsafe {
            ((*vk_api).enumerateVulkanDevices)(ptr::null_mut(), 0, err.as_mut_ptr(), err.len() as c_int)
        };
        if count <= 0 {
            return Vec::new();
        }
        let mut raw: Vec<VSVulkanDeviceListEntry> = (0..count as usize)
            .map(|_| unsafe { std::mem::zeroed() })
            .collect();
        let written = unsafe {
            ((*vk_api).enumerateVulkanDevices)(
                raw.as_mut_ptr(),
                count,
                err.as_mut_ptr(),
                err.len() as c_int,
            )
        };
        if written <= 0 {
            return Vec::new();
        }
        raw.into_iter()
            .take(written as usize)
            .enumerate()
            .map(|(idx, e)| VsVulkanDeviceInfo {
                index: idx as i32,
                name: c_char_buf_to_string(&e.deviceName),
                api_version: e.apiVersion,
                usable: e.usable != 0,
                luid: (e.deviceLUIDValid != 0).then_some(e.deviceLUID),
            })
            .collect()
    }
}

const PREVIEW_SHIM_PRELUDE: &str = r#"
def __vsscope_install_shims():
    import sys, types, vapoursynth as _vs
    # Never allow user script print() statements to corrupt worker stdout IPC.
    if sys.stdout is not sys.stderr:
        sys.stdout = sys.stderr
    _captured_names = {}
    def _is_preview():
        return True
    def _next_idx():
        ex = _vs.get_outputs()
        return 0 if not ex else max(int(k) for k in ex.keys()) + 1
    def _set_output(node, *args, name=None, alpha=None, index=None, **kwargs):
        for a in args:
            if isinstance(a, bool): continue
            if isinstance(a, int) and index is None: index = a
            elif isinstance(a, str) and name is None: name = a
            elif isinstance(a, _vs.VideoNode) and alpha is None: alpha = a
        def _reg(n, nm, al, idx):
            ti = int(idx) if idx is not None else _next_idx()
            if isinstance(n, _vs.VideoNode):
                if al is not None:
                    n.set_output(ti, alpha=al)
                else:
                    n.set_output(ti)
                if isinstance(nm, str) and nm.strip():
                    _captured_names[str(ti)] = nm.strip()
            elif isinstance(n, _vs.AudioNode):
                n.set_output(ti)
            return n
        if isinstance(node, (list, tuple)):
            ni = index
            for item in node:
                _reg(item, name, alpha, ni)
                if ni is not None: ni += 1
            return node
        return _reg(node, name, alpha, index)
    for root in ("vsview", "vspreview"):
        m = types.ModuleType(root); m.__path__ = []
        api = types.ModuleType(root + ".api"); api.__path__ = []
        info = types.ModuleType(root + ".api.info")
        info.is_preview = _is_preview
        api.info = info; api.is_preview = _is_preview; api.set_output = _set_output
        m.api = api; m.is_preview = _is_preview; m.set_output = _set_output
        sys.modules[root] = m
        sys.modules[root + ".api"] = api
        sys.modules[root + ".api.info"] = info
    return _captured_names
__vsscope_output_names__ = __vsscope_install_shims()
del __vsscope_install_shims

def __vsscope_exec_with_log_hook(code_str, filename_str, ns):
    import re as _re, sys as _sys, vapoursynth as _vs
    _pct_re = _re.compile(r"(\d{1,3})%")
    _last_pct = [-1]
    def _log_cb(msg_type, msg):
        if not msg:
            return
        s = str(msg).strip()
        if not s:
            return
        low = s.lower()
        if "index" in low and "%" in s:
            m = _pct_re.search(s)
            if m:
                pct = max(0, min(100, int(m.group(1))))
                if pct != _last_pct[0]:
                    _last_pct[0] = pct
                    try:
                        _sys.stderr.write(f"__VSSCOPE_PROGRESS__|{pct}|{s}\n")
                        _sys.stderr.flush()
                    except Exception:
                        pass
            return
        if int(msg_type) >= 2:
            try:
                _sys.stderr.write(f"[VS] {s}\n")
                _sys.stderr.flush()
            except Exception:
                pass
    _log_h = None
    try:
        _log_h = _vs.core.add_log_handler(_log_cb)
    except Exception:
        _log_h = None
    try:
        exec(compile(code_str, filename_str, "exec"), ns)
    finally:
        if _log_h is not None:
            try:
                _vs.core.remove_log_handler(_log_h)
            except Exception:
                pass
"#;

struct VsScriptHandle {
    runtime: Arc<VsRuntime>,
    handle: *mut VSScript,
}

// SAFETY: `VsScriptHandle` is shared via `Arc` solely to keep the underlying `VSScript` / `VSCore`
// alive while `VsFrameRef` or `VsCambiNode` instances exist. All mutating `VSScript` API calls
// happen exclusively through the owning `VsScriptSession` (which is `!Send`/`!Sync`), and
// `freeScript` runs in `Drop` only once the last `Arc<VsScriptHandle>` is dropped (after every
// session `VSNode`, `VsCambiNode`, and `VsFrameRef` has already been freed in its own `Drop`).
unsafe impl Send for VsScriptHandle {}
unsafe impl Sync for VsScriptHandle {}

impl VsScriptHandle {
    fn create(runtime: Arc<VsRuntime>) -> Result<Self, VsError> {
        let handle = create_script_handle(&runtime)?;
        Ok(Self { runtime, handle })
    }
}

impl Drop for VsScriptHandle {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            unsafe { (vsscript_fn!(&self.runtime, freeScript))(self.handle) };
            self.handle = ptr::null_mut();
        }
    }
}

pub struct VsScriptSession {
    runtime: Arc<VsRuntime>,
    script: Option<Arc<VsScriptHandle>>,
    outputs: Vec<OutputSlot>,
    preferred_vulkan_luid: Option<[u8; 8]>,
}

struct OutputSlot {
    index: i32,
    node: *mut VSNode,
    alpha: Option<*mut VSNode>,
    descriptor: OutputDescriptor,
}

pub struct ReferenceRgbFrame {
    pub frame: VsFrameRef,
    pub source_color: FrameColorProps,
    pub source_bits: u8,
    pub is_16bit: bool,
    pub color_warning: Option<String>,
}

fn check_missing_color_props(color_family: i32, color: &FrameColorProps) -> Option<String> {
    let mut missing: Vec<&'static str> = Vec::new();
    if color_family == CF_YUV && matches!(color.matrix, None | Some(2)) {
        missing.push("_Matrix");
    }
    if (color_family == CF_YUV || color_family == CF_RGB) && matches!(color.transfer, None | Some(2))
    {
        missing.push("_Transfer");
    }
    if (color_family == CF_YUV || color_family == CF_RGB) && matches!(color.primaries, None | Some(2))
    {
        missing.push("_Primaries");
    }
    if missing.is_empty() {
        None
    } else {
        Some(format!(
            "Missing or unspecified color props ({}); inferred defaults used",
            missing.join(", ")
        ))
    }
}

impl VsScriptSession {
    pub fn new(runtime: Arc<VsRuntime>) -> Result<Self, VsError> {
        let script = Arc::new(VsScriptHandle::create(Arc::clone(&runtime))?);
        Ok(Self {
            runtime,
            script: Some(script),
            outputs: Vec::new(),
            preferred_vulkan_luid: None,
        })
    }

    pub fn version_summary(&self) -> String {
        let Some(script) = self.script.as_ref() else {
            return self.runtime.version_summary_from_core(ptr::null_mut());
        };
        let core = unsafe { (vsscript_fn!(&self.runtime, getCore))(script.handle) };
        self.runtime.version_summary_from_core(core)
    }

    pub fn introspect_plugins(&self) -> Vec<PluginInfo> {
        let Some(script) = self.script.as_ref() else {
            return Vec::new();
        };
        let core = unsafe { (vsscript_fn!(&self.runtime, getCore))(script.handle) };
        self.runtime.introspect_plugins_from_core(core)
    }

    /// Aligns VapourSynth R82's internal Vulkan 1.4 device to the same physical GPU LUID
    /// as Avalonia / vsscope-gpu before any GPU filter activates.
    pub fn align_vulkan_device_to_luid(&mut self, preferred_luid: Option<[u8; 8]>) -> Option<String> {
        self.preferred_vulkan_luid = preferred_luid;
        self.apply_vulkan_luid_alignment()
    }

    fn apply_vulkan_luid_alignment(&self) -> Option<String> {
        let script = self.script.as_ref()?;
        if self.runtime.vs_api_version < VAPOURSYNTH_API_43 {
            return None;
        }
        let vk_api = unsafe { (vsapi_fn!(&self.runtime, getVulkanAPI))() };
        if vk_api.is_null() {
            return None;
        }
        let core = unsafe { (vsscript_fn!(&self.runtime, getCore))(script.handle) };
        if core.is_null() {
            return None;
        }
        let devices = self.runtime.enumerate_vulkan_devices();
        let chosen = self
            .preferred_vulkan_luid
            .and_then(|want| {
                devices
                    .iter()
                    .find(|d| d.usable && d.luid == Some(want))
            })
            .or_else(|| devices.iter().find(|d| d.usable))?;

        let mut err = [0 as c_char; 256];
        let rc = unsafe {
            ((*vk_api).setVulkanDevice)(core, chosen.index, err.as_mut_ptr(), err.len() as c_int)
        };
        (rc == 0).then(|| chosen.name.clone())
    }

    pub fn evaluate(
        runtime: Arc<VsRuntime>,
        script_content: &str,
        script_filename: &str,
        working_dir: Option<&str>,
        allow_gpu_resident: bool,
    ) -> Result<Self, VsError> {
        let mut sess = Self::new(runtime)?;
        sess.reload(script_content, script_filename, working_dir, allow_gpu_resident)?;
        Ok(sess)
    }

    pub fn reload(
        &mut self,
        script_content: &str,
        script_filename: &str,
        working_dir: Option<&str>,
        allow_gpu_resident: bool,
    ) -> Result<Vec<OutputDescriptor>, VsError> {
        if self.script.is_none() {
            self.script = Some(Arc::new(VsScriptHandle::create(Arc::clone(&self.runtime))?));
            let _ = self.apply_vulkan_luid_alignment();
        }
        self.clear_outputs();
        let handle = self
            .script
            .as_ref()
            .expect("script initialized above")
            .handle;

        let content_json = serde_json::to_string(script_content).expect("str JSON encode");
        let filename_json = serde_json::to_string(script_filename).expect("str JSON encode");
        let chdir_stmt = match working_dir.filter(|d| !d.trim().is_empty()) {
            Some(dir) => {
                let dir_json = serde_json::to_string(dir).expect("str JSON encode");
                format!(
                    "import os as __vs_os, sys as __vs_sys\nif __vs_os.path.isdir({dir_json}):\n    __vs_os.chdir({dir_json})\n    if {dir_json} not in __vs_sys.path: __vs_sys.path.insert(0, {dir_json})\n"
                )
            }
            None => String::new(),
        };

        let runner = format!(
            "{PREVIEW_SHIM_PRELUDE}\n\
{chdir_stmt}\
import json as __vs_json, vapoursynth as __vs_mod\n\
__vs_mod.clear_outputs()\n\
__vsscope_ns = {{\"__name__\": \"__vsscope__\", \"__file__\": {filename_json}, \"__package__\": None}}\n\
__vsscope_exec_with_log_hook({content_json}, {filename_json}, __vsscope_ns)\n\
__vsscope_output_names_json__ = __vs_json.dumps(__vsscope_output_names__)\n"
        );

        let c_buf = CString::new(runner)?;
        let c_name = CString::new(script_filename)?;

        let rc = unsafe {
            (vsscript_fn!(&self.runtime, evaluateBuffer))(handle, c_buf.as_ptr(), c_name.as_ptr())
        };
        if rc != 0 {
            let err_ptr = unsafe { (vsscript_fn!(&self.runtime, getError))(handle) };
            let msg = if err_ptr.is_null() {
                "Unknown VapourSynth script evaluation error".to_string()
            } else {
                unsafe { CStr::from_ptr(err_ptr) }.to_string_lossy().into_owned()
            };
            // Per VSScript4.h, a handle in error state must be recreated before reuse.
            self.recreate_handle()?;
            return Err(VsError::EvalFailed(msg));
        }

        let shim_names = read_script_output_names(&self.runtime, handle);
        let flags = if allow_gpu_resident && self.runtime.vsscript_api_version >= VSSCRIPT_API_44 {
            SGF_ALLOW_GPU_RESIDENT
        } else {
            0
        };

        let indices = enumerate_output_indices(&self.runtime, handle, flags);
        if indices.is_empty() {
            return Err(VsError::NoOutputs);
        }

        let mut outputs = Vec::with_capacity(indices.len());
        for idx in indices {
            let node = if self.runtime.vsscript_api_version >= VSSCRIPT_API_44 {
                unsafe { (vsscript_fn!(&self.runtime, getOutputNodeEx))(handle, idx, flags) }
            } else {
                unsafe { (vsscript_fn!(&self.runtime, getOutputNode))(handle, idx) }
            };
            if node.is_null() {
                continue;
            }
            if unsafe { (vsapi_fn!(&self.runtime, getNodeType))(node) } != MT_VIDEO {
                unsafe { (vsapi_fn!(&self.runtime, freeNode))(node) };
                continue;
            }

            let alpha_ptr = if self.runtime.vsscript_api_version >= VSSCRIPT_API_44 {
                unsafe { (vsscript_fn!(&self.runtime, getOutputAlphaNodeEx))(handle, idx, flags) }
            } else {
                unsafe { (vsscript_fn!(&self.runtime, getOutputAlphaNode))(handle, idx) }
            };
            let alpha = if !alpha_ptr.is_null() {
                if unsafe { (vsapi_fn!(&self.runtime, getNodeType))(alpha_ptr) } == MT_VIDEO {
                    Some(alpha_ptr)
                } else {
                    unsafe { (vsapi_fn!(&self.runtime, freeNode))(alpha_ptr) };
                    None
                }
            } else {
                None
            };

            let vi_ptr = unsafe { (vsapi_fn!(&self.runtime, getVideoInfo))(node) };
            if vi_ptr.is_null() {
                unsafe {
                    (vsapi_fn!(&self.runtime, freeNode))(node);
                    if let Some(a) = alpha {
                        (vsapi_fn!(&self.runtime, freeNode))(a);
                    }
                }
                continue;
            }
            let vi = unsafe { &*vi_ptr };
            let mut fmt_buf = [0 as c_char; 64];
            let fmt_name = if unsafe {
                (vsapi_fn!(&self.runtime, getVideoFormatName))(&vi.format, fmt_buf.as_mut_ptr())
            } != 0
            {
                c_char_buf_to_string(&fmt_buf)
            } else {
                "Unknown".to_string()
            };

            let is_gpu_resident = self.runtime.vs_api_version >= VAPOURSYNTH_API_43
                && unsafe { (vsapi_fn!(&self.runtime, getNodeResidency))(node) == NR_GPU };

            // Avoid synchronously calling getFrame(0) on every output node during EvalScript:
            // heavy filters (QTGMC / BM3D / vsmlrt / source indexers) would block script evaluation
            // and discard the decoded frame. Live FrameColorProps are reported on first RenderFrame / RenderCompare.
            let initial_color = FrameColorProps::default();

            let name = shim_names
                .get(&idx)
                .cloned()
                .unwrap_or_else(|| format!("Output {idx}"));

            outputs.push(OutputSlot {
                index: idx,
                node,
                alpha,
                descriptor: OutputDescriptor {
                    index: idx,
                    name,
                    width: vi.width.max(0) as u32,
                    height: vi.height.max(0) as u32,
                    num_frames: vi.numFrames.max(0) as u32,
                    fps_num: vi.fpsNum,
                    fps_den: vi.fpsDen,
                    format_name: fmt_name,
                    color_family: vi.format.colorFamily,
                    sample_type: vi.format.sampleType,
                    bits_per_sample: vi.format.bitsPerSample.max(0) as u32,
                    bytes_per_sample: vi.format.bytesPerSample.max(0) as u32,
                    subsampling_w: vi.format.subSamplingW.max(0) as u32,
                    subsampling_h: vi.format.subSamplingH.max(0) as u32,
                    has_alpha: alpha.is_some(),
                    is_gpu_resident,
                    initial_color,
                },
            });
        }

        if outputs.is_empty() {
            return Err(VsError::NoOutputs);
        }

        self.outputs = outputs;
        Ok(self.outputs())
    }

    fn clear_outputs(&mut self) {
        for slot in self.outputs.drain(..) {
            unsafe {
                (vsapi_fn!(&self.runtime, freeNode))(slot.node);
                if let Some(a) = slot.alpha {
                    (vsapi_fn!(&self.runtime, freeNode))(a);
                }
            }
        }
    }

    fn recreate_handle(&mut self) -> Result<(), VsError> {
        self.clear_outputs();
        self.script = None;
        self.script = Some(Arc::new(VsScriptHandle::create(Arc::clone(&self.runtime))?));
        let _ = self.apply_vulkan_luid_alignment();
        Ok(())
    }

    pub fn outputs(&self) -> Vec<OutputDescriptor> {
        self.outputs.iter().map(|s| s.descriptor.clone()).collect()
    }

    pub fn get_frame(&self, output_index: i32, frame_number: u32) -> Result<VsFrameRef, VsError> {
        let frame_c = frame_number_to_c_int(frame_number)?;
        let script = self.script.as_ref().ok_or_else(|| VsError::FrameFailed {
            frame: frame_number,
            message: "VapourSynth script session is not initialized".into(),
        })?;
        let slot = self
            .outputs
            .iter()
            .find(|s| s.index == output_index)
            .ok_or(VsError::OutputNotFound(output_index))?;

        let mut err_buf = [0 as c_char; 1024];
        let f = unsafe {
            (vsapi_fn!(&self.runtime, getFrame))(
                frame_c,
                slot.node,
                err_buf.as_mut_ptr(),
                err_buf.len() as c_int,
            )
        };
        if f.is_null() {
            let msg = c_char_buf_to_string(&err_buf);
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: msg,
            });
        }
        Ok(VsFrameRef {
            script: Arc::clone(script),
            ptr: f,
        })
    }

    pub fn get_alpha_frame(
        &self,
        output_index: i32,
        frame_number: u32,
    ) -> Result<Option<VsFrameRef>, VsError> {
        let frame_c = frame_number_to_c_int(frame_number)?;
        let script = self.script.as_ref().ok_or_else(|| VsError::FrameFailed {
            frame: frame_number,
            message: "VapourSynth script session is not initialized".into(),
        })?;
        let slot = self
            .outputs
            .iter()
            .find(|s| s.index == output_index)
            .ok_or(VsError::OutputNotFound(output_index))?;
        let Some(alpha_node) = slot.alpha else {
            return Ok(None);
        };
        let mut err_buf = [0 as c_char; 1024];
        let f = unsafe {
            (vsapi_fn!(&self.runtime, getFrame))(
                frame_c,
                alpha_node,
                err_buf.as_mut_ptr(),
                err_buf.len() as c_int,
            )
        };
        Ok((!f.is_null()).then(|| VsFrameRef {
            script: Arc::clone(script),
            ptr: f,
        }))
    }

    /// Deterministic CPU reference RGB24 frame via VapourSynth's built-in zimg (`resize.Bicubic`),
    /// or direct passthrough for RGB24 clips (0 GPU driver variance for CPU preview fallback).
    pub fn get_reference_rgb24_frame(
        &self,
        output_index: i32,
        frame_number: u32,
    ) -> Result<VsFrameRef, VsError> {
        self.get_reference_rgb_frame(
            output_index,
            frame_number,
            PngBitDepth::Bit8,
            ExportChromaKernel::Bicubic,
            false,
        )
        .map(|r| r.frame)
    }

    /// Deterministic CPU reference RGB24 (8-bit) or RGB48 (16-bit) frame via VapourSynth's zimg.
    /// Subsampled YUV is upsampled to YUV444P16 using `chroma_kernel` before matrix conversion to RGB,
    /// with optional error-diffusion dithering when targeting 8-bit RGB24.
    pub fn get_reference_rgb_frame(
        &self,
        output_index: i32,
        frame_number: u32,
        bit_depth: PngBitDepth,
        chroma_kernel: ExportChromaKernel,
        error_diffusion_dither: bool,
    ) -> Result<ReferenceRgbFrame, VsError> {
        let frame_c = frame_number_to_c_int(frame_number)?;
        let slot = self
            .outputs
            .iter()
            .find(|s| s.index == output_index)
            .ok_or(VsError::OutputNotFound(output_index))?;

        let raw = self.get_frame(output_index, frame_number)?;
        let fmt = raw.format();
        let color = raw.color_props();
        let w = raw.width(0);
        let h = raw.height(0);
        let source_bits = fmt.bitsPerSample.clamp(8, 16) as u8;
        let color_warning = check_missing_color_props(fmt.colorFamily, &color);
        let out16 = match bit_depth {
            PngBitDepth::Bit16 => true,
            PngBitDepth::Bit8 => false,
            PngBitDepth::Auto => color.is_hdr(),
        };

        if fmt.colorFamily == CF_RGB
            && fmt.sampleType == ST_INTEGER
            && ((out16 && fmt.bitsPerSample == 16) || (!out16 && fmt.bitsPerSample == 8))
        {
            return Ok(ReferenceRgbFrame {
                frame: raw,
                source_color: color,
                source_bits,
                is_16bit: out16,
                color_warning,
            });
        }

        let script = self.script.as_ref().ok_or_else(|| VsError::FrameFailed {
            frame: frame_number,
            message: "VapourSynth script session is not initialized".into(),
        })?;
        let core = unsafe { (vsscript_fn!(&self.runtime, getCore))(script.handle) };
        if core.is_null() {
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: "VapourSynth core is unavailable".into(),
            });
        }
        let resize_plugin =
            unsafe { (vsapi_fn!(&self.runtime, getPluginByNamespace))(c"resize".as_ptr(), core) };
        if resize_plugin.is_null() {
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: "VapourSynth resize plugin not available".into(),
            });
        }

        let invoke_resize = |func: &CStr, args: *mut VSMap| -> Result<*mut VSNode, VsError> {
            let ret = unsafe { (vsapi_fn!(&self.runtime, invoke))(resize_plugin, func.as_ptr(), args) };
            unsafe { (vsapi_fn!(&self.runtime, freeMap))(args) };
            if ret.is_null() {
                return Err(VsError::FrameFailed {
                    frame: frame_number,
                    message: format!("resize.{} returned null map", func.to_string_lossy()),
                });
            }
            let err_ptr = unsafe { (vsapi_fn!(&self.runtime, mapGetError))(ret) };
            if !err_ptr.is_null() {
                let msg = unsafe { CStr::from_ptr(err_ptr) }.to_string_lossy().into_owned();
                unsafe { (vsapi_fn!(&self.runtime, freeMap))(ret) };
                return Err(VsError::FrameFailed {
                    frame: frame_number,
                    message: msg,
                });
            }
            let mut map_err: c_int = 0;
            let node = unsafe { (vsapi_fn!(&self.runtime, mapGetNode))(ret, c"clip".as_ptr(), 0, &mut map_err) };
            unsafe { (vsapi_fn!(&self.runtime, freeMap))(ret) };
            if node.is_null() || map_err != PE_SUCCESS {
                return Err(VsError::FrameFailed {
                    frame: frame_number,
                    message: format!("resize.{} did not return a clip node", func.to_string_lossy()),
                });
            }
            Ok(node)
        };

        let target_bits = if out16 { 16 } else { 8 };
        let target_rgb_id = unsafe {
            (vsapi_fn!(&self.runtime, queryVideoFormatID))(CF_RGB, ST_INTEGER, target_bits, 0, 0, core)
        };
        let is_yuv = fmt.colorFamily == CF_YUV;

        // Step 1 (YUV): promote / upsample chroma to YUV444P16 with the requested kernel.
        let mut owned_intermediate: *mut VSNode = ptr::null_mut();
        let src_for_rgb: *mut VSNode = if is_yuv
            && (fmt.subSamplingW > 0
                || fmt.subSamplingH > 0
                || fmt.sampleType != ST_INTEGER
                || fmt.bitsPerSample < 16)
        {
            let yuv444p16_id = unsafe {
                (vsapi_fn!(&self.runtime, queryVideoFormatID))(CF_YUV, ST_INTEGER, 16, 0, 0, core)
            };
            let up_args = unsafe { (vsapi_fn!(&self.runtime, createMap))() };
            if up_args.is_null() {
                return Err(VsError::FrameFailed {
                    frame: frame_number,
                    message: "Failed to allocate VapourSynth argument map".into(),
                });
            }
            unsafe {
                (vsapi_fn!(&self.runtime, mapSetNode))(up_args, c"clip".as_ptr(), slot.node, 0);
                (vsapi_fn!(&self.runtime, mapSetInt))(up_args, c"format".as_ptr(), yuv444p16_id as i64, 0);
                if fmt.subSamplingW > 0 || fmt.subSamplingH > 0 {
                    (vsapi_fn!(&self.runtime, mapSetInt))(
                        up_args,
                        c"chromaloc_in".as_ptr(),
                        color.effective_chroma_location(w, h) as i64,
                        0,
                    );
                }
            }
            let up_func = if fmt.subSamplingW > 0 || fmt.subSamplingH > 0 {
                match chroma_kernel {
                    ExportChromaKernel::Bicubic => c"Bicubic",
                    ExportChromaKernel::Lanczos => c"Lanczos",
                }
            } else {
                c"Point"
            };
            owned_intermediate = invoke_resize(up_func, up_args)?;
            owned_intermediate
        } else {
            slot.node
        };

        // Step 2: matrix / bit-depth convert to RGB48 or dithered RGB24 via Point.
        let args = unsafe { (vsapi_fn!(&self.runtime, createMap))() };
        if args.is_null() {
            if !owned_intermediate.is_null() {
                unsafe { (vsapi_fn!(&self.runtime, freeNode))(owned_intermediate) };
            }
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: "Failed to allocate VapourSynth argument map".into(),
            });
        }
        unsafe {
            (vsapi_fn!(&self.runtime, mapSetNode))(args, c"clip".as_ptr(), src_for_rgb, 0);
            (vsapi_fn!(&self.runtime, mapSetInt))(args, c"format".as_ptr(), target_rgb_id as i64, 0);
            if is_yuv {
                (vsapi_fn!(&self.runtime, mapSetInt))(
                    args,
                    c"matrix_in".as_ptr(),
                    color.effective_matrix(w, h, false) as i64,
                    0,
                );
                (vsapi_fn!(&self.runtime, mapSetInt))(
                    args,
                    c"range_in".as_ptr(),
                    i64::from(color.effective_full_range(false)),
                    0,
                );
                if let Some(t) = color.transfer
                    && t != 2
                {
                    (vsapi_fn!(&self.runtime, mapSetInt))(args, c"transfer_in".as_ptr(), t as i64, 0);
                }
                if let Some(p) = color.primaries
                    && p != 2
                {
                    (vsapi_fn!(&self.runtime, mapSetInt))(args, c"primaries_in".as_ptr(), p as i64, 0);
                }
            } else if fmt.colorFamily == CF_GRAY {
                (vsapi_fn!(&self.runtime, mapSetInt))(
                    args,
                    c"range_in".as_ptr(),
                    i64::from(color.effective_full_range(false)),
                    0,
                );
            }
            if !out16 && error_diffusion_dither {
                let d = b"error_diffusion";
                (vsapi_fn!(&self.runtime, mapSetData))(
                    args,
                    c"dither_type".as_ptr(),
                    d.as_ptr() as *const c_char,
                    d.len() as c_int,
                    DT_UTF8,
                    0,
                );
            }
        }

        let rgb_node = match invoke_resize(c"Point", args) {
            Ok(n) => n,
            Err(e) => {
                if !owned_intermediate.is_null() {
                    unsafe { (vsapi_fn!(&self.runtime, freeNode))(owned_intermediate) };
                }
                return Err(e);
            }
        };

        let mut err_buf = [0 as c_char; 1024];
        let f = unsafe {
            (vsapi_fn!(&self.runtime, getFrame))(
                frame_c,
                rgb_node,
                err_buf.as_mut_ptr(),
                err_buf.len() as c_int,
            )
        };
        unsafe { (vsapi_fn!(&self.runtime, freeNode))(rgb_node) };
        if !owned_intermediate.is_null() {
            unsafe { (vsapi_fn!(&self.runtime, freeNode))(owned_intermediate) };
        }
        if f.is_null() {
            let msg = c_char_buf_to_string(&err_buf);
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: msg,
            });
        }
        Ok(ReferenceRgbFrame {
            frame: VsFrameRef {
                script: Arc::clone(script),
                ptr: f,
            },
            source_color: color,
            source_bits,
            is_16bit: out16,
            color_warning,
        })
    }

    /// Builds a reusable `akarin.Cambi` banding-score node (10-bit GRAY10 luma input) for an output slot.
    pub fn open_cambi_node(&self, output_index: i32) -> Result<VsCambiNode, VsError> {
        let slot = self
            .outputs
            .iter()
            .find(|s| s.index == output_index)
            .ok_or(VsError::OutputNotFound(output_index))?;

        let script = self
            .script
            .as_ref()
            .ok_or_else(|| VsError::EvalFailed("VapourSynth script session is not initialized".into()))?;
        let core = unsafe { (vsscript_fn!(&self.runtime, getCore))(script.handle) };
        if core.is_null() {
            return Err(VsError::EvalFailed("VapourSynth core is unavailable".into()));
        }
        let akarin =
            unsafe { (vsapi_fn!(&self.runtime, getPluginByNamespace))(c"akarin".as_ptr(), core) };
        if akarin.is_null() {
            return Err(VsError::EvalFailed(
                "akarin.Cambi plugin is not installed in this VapourSynth environment".into(),
            ));
        }

        let gray10_id = unsafe {
            (vsapi_fn!(&self.runtime, queryVideoFormatID))(CF_GRAY, ST_INTEGER, 10, 0, 0, core)
        };

        let invoke_clip = |plugin: *mut VSPlugin, func: &CStr, args: *mut VSMap| -> Result<*mut VSNode, VsError> {
            let ret = unsafe { (vsapi_fn!(&self.runtime, invoke))(plugin, func.as_ptr(), args) };
            unsafe { (vsapi_fn!(&self.runtime, freeMap))(args) };
            if ret.is_null() {
                return Err(VsError::EvalFailed(format!(
                    "VapourSynth filter {:?} returned null map",
                    func
                )));
            }
            let err_ptr = unsafe { (vsapi_fn!(&self.runtime, mapGetError))(ret) };
            if !err_ptr.is_null() {
                let msg = unsafe { CStr::from_ptr(err_ptr) }.to_string_lossy().into_owned();
                unsafe { (vsapi_fn!(&self.runtime, freeMap))(ret) };
                return Err(VsError::EvalFailed(msg));
            }
            let mut map_err: c_int = 0;
            let node = unsafe { (vsapi_fn!(&self.runtime, mapGetNode))(ret, c"clip".as_ptr(), 0, &mut map_err) };
            unsafe { (vsapi_fn!(&self.runtime, freeMap))(ret) };
            if node.is_null() || map_err != PE_SUCCESS {
                return Err(VsError::EvalFailed(format!(
                    "VapourSynth filter {:?} did not return a clip node",
                    func
                )));
            }
            Ok(node)
        };

        let owned_intermediate: Option<*mut VSNode>;
        let luma10_node: *mut VSNode = if slot.descriptor.color_family == CF_RGB {
            let resize = unsafe { (vsapi_fn!(&self.runtime, getPluginByNamespace))(c"resize".as_ptr(), core) };
            if resize.is_null() {
                return Err(VsError::EvalFailed("VapourSynth resize plugin not available".into()));
            }
            let args = unsafe { (vsapi_fn!(&self.runtime, createMap))() };
            if args.is_null() {
                return Err(VsError::EvalFailed("VapourSynth createMap returned null".into()));
            }
            unsafe {
                (vsapi_fn!(&self.runtime, mapSetNode))(args, c"clip".as_ptr(), slot.node, 0);
                (vsapi_fn!(&self.runtime, mapSetInt))(args, c"format".as_ptr(), gray10_id as i64, 0);
                (vsapi_fn!(&self.runtime, mapSetInt))(args, c"matrix".as_ptr(), 1, 0);
                (vsapi_fn!(&self.runtime, mapSetInt))(args, c"range_in".as_ptr(), 1, 0);
                (vsapi_fn!(&self.runtime, mapSetInt))(args, c"range".as_ptr(), 0, 0);
            }
            let n = invoke_clip(resize, c"Bilinear", args)?;
            owned_intermediate = Some(n);
            n
        } else {
            let mut cur_node = slot.node;
            let mut temp_y: Option<*mut VSNode> = None;
            if slot.descriptor.color_family != CF_GRAY {
                let std_p = unsafe { (vsapi_fn!(&self.runtime, getPluginByNamespace))(c"std".as_ptr(), core) };
                if std_p.is_null() {
                    return Err(VsError::EvalFailed("VapourSynth std plugin not available".into()));
                }
                let args = unsafe { (vsapi_fn!(&self.runtime, createMap))() };
                if args.is_null() {
                    return Err(VsError::EvalFailed("VapourSynth createMap returned null".into()));
                }
                unsafe {
                    (vsapi_fn!(&self.runtime, mapSetNode))(args, c"clips".as_ptr(), cur_node, 0);
                    (vsapi_fn!(&self.runtime, mapSetInt))(args, c"planes".as_ptr(), 0, 0);
                    (vsapi_fn!(&self.runtime, mapSetInt))(args, c"colorfamily".as_ptr(), CF_GRAY as i64, 0);
                }
                let yn = invoke_clip(std_p, c"ShufflePlanes", args)?;
                temp_y = Some(yn);
                cur_node = yn;
            }
            if slot.descriptor.bits_per_sample != 10 || slot.descriptor.sample_type != ST_INTEGER {
                let resize = unsafe { (vsapi_fn!(&self.runtime, getPluginByNamespace))(c"resize".as_ptr(), core) };
                if resize.is_null() {
                    if let Some(yn) = temp_y {
                        unsafe { (vsapi_fn!(&self.runtime, freeNode))(yn) };
                    }
                    return Err(VsError::EvalFailed("VapourSynth resize plugin not available".into()));
                }
                let args = unsafe { (vsapi_fn!(&self.runtime, createMap))() };
                if args.is_null() {
                    if let Some(yn) = temp_y {
                        unsafe { (vsapi_fn!(&self.runtime, freeNode))(yn) };
                    }
                    return Err(VsError::EvalFailed("VapourSynth createMap returned null".into()));
                }
                unsafe {
                    (vsapi_fn!(&self.runtime, mapSetNode))(args, c"clip".as_ptr(), cur_node, 0);
                    (vsapi_fn!(&self.runtime, mapSetInt))(args, c"format".as_ptr(), gray10_id as i64, 0);
                    (vsapi_fn!(&self.runtime, mapSetInt))(args, c"range_in".as_ptr(), 0, 0);
                    (vsapi_fn!(&self.runtime, mapSetInt))(args, c"range".as_ptr(), 0, 0);
                }
                let res = invoke_clip(resize, c"Point", args);
                if let Some(yn) = temp_y {
                    unsafe { (vsapi_fn!(&self.runtime, freeNode))(yn) };
                }
                let gn = res?;
                owned_intermediate = Some(gn);
                gn
            } else {
                owned_intermediate = temp_y;
                cur_node
            }
        };

        let c_args = unsafe { (vsapi_fn!(&self.runtime, createMap))() };
        if c_args.is_null() {
            if let Some(inter) = owned_intermediate {
                unsafe { (vsapi_fn!(&self.runtime, freeNode))(inter) };
            }
            return Err(VsError::EvalFailed("VapourSynth createMap returned null".into()));
        }
        unsafe {
            (vsapi_fn!(&self.runtime, mapSetNode))(c_args, c"clip".as_ptr(), luma10_node, 0);
        }
        let cambi_res = invoke_clip(akarin, c"Cambi", c_args);
        if let Some(inter) = owned_intermediate {
            unsafe { (vsapi_fn!(&self.runtime, freeNode))(inter) };
        }
        let cambi_node = cambi_res?;

        Ok(VsCambiNode {
            script: Arc::clone(script),
            node: cambi_node,
        })
    }
}

pub struct VsCambiNode {
    script: Arc<VsScriptHandle>,
    node: *mut VSNode,
}

impl VsCambiNode {
    pub fn score_frame(&self, frame_number: u32) -> Result<f64, VsError> {
        let frame_c = frame_number_to_c_int(frame_number)?;
        let mut err_buf = [0 as c_char; 512];
        let f = unsafe {
            (vsapi_fn!(&self.script.runtime, getFrame))(
                frame_c,
                self.node,
                err_buf.as_mut_ptr(),
                err_buf.len() as c_int,
            )
        };
        if f.is_null() {
            let msg = c_char_buf_to_string(&err_buf);
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: msg,
            });
        }
        let props = unsafe { (vsapi_fn!(&self.script.runtime, getFramePropertiesRO))(f) };
        let mut err: c_int = 0;
        let val = if !props.is_null() {
            unsafe { (vsapi_fn!(&self.script.runtime, mapGetFloat))(props, c"CAMBI".as_ptr(), 0, &mut err) }
        } else {
            err = 1;
            0.0
        };
        unsafe { (vsapi_fn!(&self.script.runtime, freeFrame))(f) };
        if err != PE_SUCCESS || !val.is_finite() {
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: "akarin.Cambi did not attach CAMBI score property".into(),
            });
        }
        Ok(val)
    }
}

impl Drop for VsCambiNode {
    fn drop(&mut self) {
        // SAFETY: `Drop::drop` runs before field `self.script` drops, ensuring `freeNode`
        // always completes before `VsScriptHandle::drop` can invoke `freeScript`.
        if !self.node.is_null() {
            unsafe { (vsapi_fn!(&self.script.runtime, freeNode))(self.node) };
            self.node = ptr::null_mut();
        }
    }
}

impl Drop for VsScriptSession {
    fn drop(&mut self) {
        // SAFETY: All VSNodes owned by the session must be freed before dropping `self.script`
        // (and before `freeScript` runs when the final `Arc<VsScriptHandle>` drops).
        self.clear_outputs();
        self.script = None;
    }
}

fn create_script_handle(runtime: &VsRuntime) -> Result<*mut VSScript, VsError> {
    let core = unsafe { (vsapi_fn!(runtime, createCore))(0) };
    let handle = unsafe { (vsscript_fn!(runtime, createScript))(core) };
    if handle.is_null() {
        if !core.is_null() {
            unsafe { (vsapi_fn!(runtime, freeCore))(core) };
        }
        return Err(VsError::EvalFailed("createScript returned NULL".to_string()));
    }
    Ok(handle)
}

fn read_script_output_names(runtime: &VsRuntime, handle: *mut VSScript) -> HashMap<i32, String> {
    let map = unsafe { (vsapi_fn!(runtime, createMap))() };
    if map.is_null() {
        return HashMap::new();
    }
    let var_name = c"__vsscope_output_names_json__";
    let ok = unsafe { (vsscript_fn!(runtime, getVariable))(handle, var_name.as_ptr(), map) == 0 };
    let names = if ok
        && let Some(raw_json) = read_map_string(runtime, map, "__vsscope_output_names_json__")
        && let Ok(parsed) = serde_json::from_str::<HashMap<String, String>>(&raw_json)
    {
        parsed
            .into_iter()
            .filter_map(|(k, v)| k.parse::<i32>().ok().map(|i| (i, v)))
            .collect()
    } else {
        HashMap::new()
    };
    unsafe { (vsapi_fn!(runtime, freeMap))(map) };
    names
}

pub struct VsFrameRef {
    script: Arc<VsScriptHandle>,
    ptr: *const VSFrame,
}

// SAFETY: VSFrame is immutable and reference-counted thread-safely inside VapourSynth core,
// and `script: Arc<VsScriptHandle>` keeps the owning VSScript / VSCore alive until after
// `freeFrame(self.ptr)` runs in `Drop`.
unsafe impl Send for VsFrameRef {}
unsafe impl Sync for VsFrameRef {}

impl Clone for VsFrameRef {
    fn clone(&self) -> Self {
        let new_ptr = unsafe { (vsapi_fn!(&self.script.runtime, addFrameRef))(self.ptr) };
        Self {
            script: Arc::clone(&self.script),
            ptr: new_ptr,
        }
    }
}

impl Drop for VsFrameRef {
    fn drop(&mut self) {
        // SAFETY: `Drop::drop` runs before field `self.script` drops, ensuring `freeFrame`
        // always completes before `VsScriptHandle::drop` can invoke `freeScript`.
        if !self.ptr.is_null() {
            unsafe { (vsapi_fn!(&self.script.runtime, freeFrame))(self.ptr) };
            self.ptr = ptr::null();
        }
    }
}

impl VsFrameRef {
    pub fn format(&self) -> VSVideoFormat {
        let ptr = unsafe { (vsapi_fn!(&self.script.runtime, getVideoFrameFormat))(self.ptr) };
        if ptr.is_null() {
            VSVideoFormat::default()
        } else {
            unsafe { *ptr }
        }
    }

    pub fn width(&self, plane: usize) -> u32 {
        unsafe { (vsapi_fn!(&self.script.runtime, getFrameWidth))(self.ptr, plane as c_int).max(0) as u32 }
    }

    pub fn height(&self, plane: usize) -> u32 {
        unsafe { (vsapi_fn!(&self.script.runtime, getFrameHeight))(self.ptr, plane as c_int).max(0) as u32 }
    }

    pub fn stride(&self, plane: usize) -> usize {
        unsafe { (vsapi_fn!(&self.script.runtime, getStride))(self.ptr, plane as c_int).max(0) as usize }
    }

    pub fn plane_bytes(&self, plane: usize) -> Option<&[u8]> {
        let p = unsafe { (vsapi_fn!(&self.script.runtime, getReadPtr))(self.ptr, plane as c_int) };
        if p.is_null() {
            return None;
        }
        let h = self.height(plane) as usize;
        let stride = self.stride(plane);
        let len = h.checked_mul(stride)?;
        Some(unsafe { std::slice::from_raw_parts(p, len) })
    }

    pub fn byte_size(&self) -> usize {
        let fmt = self.format();
        (0..fmt.numPlanes.clamp(0, 3) as usize).fold(0usize, |acc, p| {
            acc.saturating_add((self.height(p) as usize).saturating_mul(self.stride(p)))
        })
    }

    pub fn color_props(&self) -> FrameColorProps {
        let map = unsafe { (vsapi_fn!(&self.script.runtime, getFramePropertiesRO))(self.ptr) };
        extract_color_props(&self.script.runtime, map)
    }

    pub fn all_props(&self) -> Vec<FramePropertyEntry> {
        let map = unsafe { (vsapi_fn!(&self.script.runtime, getFramePropertiesRO))(self.ptr) };
        extract_all_props(&self.script.runtime, map)
    }

    pub fn is_combed(&self) -> bool {
        let map = unsafe { (vsapi_fn!(&self.script.runtime, getFramePropertiesRO))(self.ptr) };
        read_map_int(&self.script.runtime, map, "_Combed").unwrap_or(0) != 0
    }

    pub fn prop_int(&self, key: &str) -> Option<i64> {
        let map = unsafe { (vsapi_fn!(&self.script.runtime, getFramePropertiesRO))(self.ptr) };
        read_map_int(&self.script.runtime, map, key)
    }

    pub fn prop_string(&self, key: &str) -> Option<String> {
        let map = unsafe { (vsapi_fn!(&self.script.runtime, getFramePropertiesRO))(self.ptr) };
        read_map_string(&self.script.runtime, map, key)
    }

    pub fn sample_pixel(&self, x: u32, y: u32, alpha: Option<&VsFrameRef>) -> PixelSample {
        let fmt = self.format();
        let w0 = self.width(0).max(1);
        let h0 = self.height(0).max(1);
        let px = x.min(w0 - 1);
        let py = y.min(h0 - 1);
        let bits = fmt.bitsPerSample.clamp(8, 32) as u32;
        let is_float = fmt.sampleType == ST_FLOAT;
        let denom = if is_float { 1.0 } else { ((1u64 << bits) - 1) as f64 };

        let (family_str, names): (&str, [&str; 3]) = match fmt.colorFamily {
            CF_YUV => ("YUV", ["Y", "U", "V"]),
            CF_RGB => ("RGB", ["R", "G", "B"]),
            CF_GRAY => ("GRAY", ["Y", "P1", "P2"]),
            _ => ("UNKNOWN", ["P0", "P1", "P2"]),
        };

        let num_planes = fmt.numPlanes.clamp(0, 3) as usize;
        let mut planes = Vec::with_capacity(num_planes);
        for (p, &plane_name) in names.iter().enumerate().take(num_planes) {
            let sx = if p > 0 && fmt.colorFamily == CF_YUV {
                (px >> fmt.subSamplingW.max(0)).min(self.width(p).saturating_sub(1))
            } else {
                px.min(self.width(p).saturating_sub(1))
            };
            let sy = if p > 0 && fmt.colorFamily == CF_YUV {
                (py >> fmt.subSamplingH.max(0)).min(self.height(p).saturating_sub(1))
            } else {
                py.min(self.height(p).saturating_sub(1))
            };
            let raw = self.read_sample_raw(p, sx, sy, &fmt);
            planes.push(PlaneSample {
                name: plane_name.to_string(),
                raw,
                normalized: if is_float { raw } else { raw / denom },
            });
        }

        let alpha_sample = alpha.map(|af| {
            let afmt = af.format();
            let aw = af.width(0).max(1);
            let ah = af.height(0).max(1);
            let ax = ((px as u64 * aw as u64) / w0 as u64).min(aw as u64 - 1) as u32;
            let ay = ((py as u64 * ah as u64) / h0 as u64).min(ah as u64 - 1) as u32;
            let raw = af.read_sample_raw(0, ax, ay, &afmt);
            let abits = afmt.bitsPerSample.clamp(8, 32) as u32;
            let a_is_float = afmt.sampleType == ST_FLOAT;
            let adenom = if a_is_float { 1.0 } else { ((1u64 << abits) - 1) as f64 };
            PlaneSample {
                name: "A".to_string(),
                raw,
                normalized: if a_is_float { raw } else { raw / adenom },
            }
        });

        PixelSample {
            x: px,
            y: py,
            color_family: family_str.to_string(),
            bits_per_sample: bits,
            is_float,
            planes,
            alpha: alpha_sample,
        }
    }

    fn read_sample_raw(&self, plane: usize, x: u32, y: u32, fmt: &VSVideoFormat) -> f64 {
        let Some(bytes) = self.plane_bytes(plane) else {
            return 0.0;
        };
        let Ok(bps) = usize::try_from(fmt.bytesPerSample) else {
            return 0.0;
        };
        let stride = self.stride(plane);
        let Some(offset) = (y as usize)
            .checked_mul(stride)
            .and_then(|row| (x as usize).checked_mul(bps).and_then(|col| row.checked_add(col)))
        else {
            return 0.0;
        };
        match (fmt.sampleType, bps) {
            (ST_INTEGER, 1) => bytes.get(offset).copied().unwrap_or(0) as f64,
            (ST_INTEGER, 2) => offset
                .checked_add(2)
                .and_then(|end| bytes.get(offset..end))
                .and_then(|s| s.try_into().ok())
                .map(|b| u16::from_le_bytes(b) as f64)
                .unwrap_or(0.0),
            (ST_INTEGER, 4) => offset
                .checked_add(4)
                .and_then(|end| bytes.get(offset..end))
                .and_then(|s| s.try_into().ok())
                .map(|b| u32::from_le_bytes(b) as f64)
                .unwrap_or(0.0),
            (ST_FLOAT, 2) => offset
                .checked_add(2)
                .and_then(|end| bytes.get(offset..end))
                .and_then(|s| s.try_into().ok())
                .map(|b| f16_to_f64(u16::from_le_bytes(b)))
                .unwrap_or(0.0),
            (ST_FLOAT, 4) => offset
                .checked_add(4)
                .and_then(|end| bytes.get(offset..end))
                .and_then(|s| s.try_into().ok())
                .map(|b| f32::from_le_bytes(b) as f64)
                .unwrap_or(0.0),
            _ => 0.0,
        }
    }
}

pub fn f16_to_f64(h: u16) -> f64 {
    let sign = if (h & 0x8000) != 0 { -1.0 } else { 1.0 };
    let exp = ((h >> 10) & 0x1F) as i32;
    let frac = (h & 0x03FF) as u32;
    match exp {
        0 => sign * (frac as f64) * 2.0f64.powi(-24),
        31 => {
            if frac == 0 {
                sign * f64::INFINITY
            } else {
                f64::NAN
            }
        }
        _ => sign * (1.0 + (frac as f64) / 1024.0) * 2.0f64.powi(exp - 15),
    }
}

fn enumerate_output_indices(runtime: &VsRuntime, handle: *mut VSScript, flags: c_int) -> Vec<i32> {
    if runtime.vsscript_api_version >= VSSCRIPT_API_44 {
        let count = unsafe {
            (vsscript_fn!(runtime, getAvailableOutputNodesEx))(handle, 0, ptr::null_mut(), flags)
        };
        if count > 0 {
            let mut buf = vec![0 as c_int; count as usize];
            unsafe {
                (vsscript_fn!(runtime, getAvailableOutputNodesEx))(handle, count, buf.as_mut_ptr(), flags);
            }
            buf.sort_unstable();
            return buf;
        }
    } else if runtime.vsscript_api_version >= VSSCRIPT_API_42 {
        let count = unsafe {
            (vsscript_fn!(runtime, getAvailableOutputNodes))(handle, 0, ptr::null_mut())
        };
        if count > 0 {
            let mut buf = vec![0 as c_int; count as usize];
            unsafe {
                (vsscript_fn!(runtime, getAvailableOutputNodes))(handle, count, buf.as_mut_ptr());
            }
            buf.sort_unstable();
            return buf;
        }
    }
    vec![0]
}

fn frame_number_to_c_int(frame_number: u32) -> Result<c_int, VsError> {
    c_int::try_from(frame_number).map_err(|_| VsError::FrameFailed {
        frame: frame_number,
        message: format!("Frame number {frame_number} exceeds c_int::MAX"),
    })
}

fn c_char_buf_to_string(buf: &[c_char]) -> String {
    // SAFETY: `c_char` and `u8` have identical size and alignment (1 byte).
    let bytes = unsafe { std::slice::from_raw_parts(buf.as_ptr() as *const u8, buf.len()) };
    match CStr::from_bytes_until_nul(bytes) {
        Ok(cstr) => cstr.to_string_lossy().into_owned(),
        Err(_) => String::from_utf8_lossy(bytes).into_owned(),
    }
}

fn cstr_opt(ptr: *const c_char) -> String {
    if ptr.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(ptr) }.to_string_lossy().into_owned()
    }
}

fn read_map_int(runtime: &VsRuntime, map: *const VSMap, key: &str) -> Option<i64> {
    if map.is_null() {
        return None;
    }
    let ckey = CString::new(key).ok()?;
    let mut err: c_int = 0;
    let v = unsafe { (vsapi_fn!(runtime, mapGetInt))(map, ckey.as_ptr(), 0, &mut err) };
    (err == PE_SUCCESS).then_some(v)
}

fn read_map_float(runtime: &VsRuntime, map: *const VSMap, key: &str) -> Option<f64> {
    if map.is_null() {
        return None;
    }
    let ckey = CString::new(key).ok()?;
    let mut err: c_int = 0;
    let v = unsafe { (vsapi_fn!(runtime, mapGetFloat))(map, ckey.as_ptr(), 0, &mut err) };
    (err == PE_SUCCESS).then_some(v)
}

fn read_map_string(runtime: &VsRuntime, map: *const VSMap, key: &str) -> Option<String> {
    if map.is_null() {
        return None;
    }
    let ckey = CString::new(key).ok()?;
    let mut err: c_int = 0;
    let data = unsafe { (vsapi_fn!(runtime, mapGetData))(map, ckey.as_ptr(), 0, &mut err) };
    if err != PE_SUCCESS || data.is_null() {
        return None;
    }
    let size = unsafe { (vsapi_fn!(runtime, mapGetDataSize))(map, ckey.as_ptr(), 0, &mut err) };
    if err != PE_SUCCESS || size <= 0 {
        return None;
    }
    let slice = unsafe { std::slice::from_raw_parts(data as *const u8, size as usize) };
    Some(String::from_utf8_lossy(slice).into_owned())
}

fn has_map_key(runtime: &VsRuntime, map: *const VSMap, key: &str) -> bool {
    if map.is_null() {
        return false;
    }
    CString::new(key)
        .map(|ckey| unsafe { (vsapi_fn!(runtime, mapNumElements))(map, ckey.as_ptr()) > 0 })
        .unwrap_or(false)
}

fn extract_color_props(runtime: &VsRuntime, map: *const VSMap) -> FrameColorProps {
    if map.is_null() {
        return FrameColorProps::default();
    }
    // VS API 4.2+ `_Range`: 0=Limited, 1=Full; legacy `_ColorRange` used inverted values.
    let normalized_range = read_map_int(runtime, map, "_Range")
        .map(|v| v as i32)
        .or_else(|| read_map_int(runtime, map, "_ColorRange").map(|v| if v == 0 { 1 } else { 0 }));
    FrameColorProps {
        matrix: read_map_int(runtime, map, "_Matrix").map(|v| v as i32),
        color_range: normalized_range,
        transfer: read_map_int(runtime, map, "_Transfer").map(|v| v as i32),
        primaries: read_map_int(runtime, map, "_Primaries").map(|v| v as i32),
        chroma_location: read_map_int(runtime, map, "_ChromaLocation").map(|v| v as i32),
        field_based: read_map_int(runtime, map, "_FieldBased").map(|v| v as i32),
        sar_num: read_map_int(runtime, map, "_SARNum"),
        sar_den: read_map_int(runtime, map, "_SARDen"),
        pict_type: read_map_string(runtime, map, "_PictType"),
        max_cll: read_map_float(runtime, map, "ContentLightLevelMax")
            .or_else(|| read_map_int(runtime, map, "ContentLightLevelMax").map(|v| v as f64))
            .map(|v| v as f32),
        max_fall: read_map_float(runtime, map, "ContentLightLevelAverage")
            .or_else(|| read_map_int(runtime, map, "ContentLightLevelAverage").map(|v| v as f64))
            .map(|v| v as f32),
        mastering_max_luminance: read_map_float(runtime, map, "MasteringDisplayMaxLuminance")
            .or_else(|| read_map_int(runtime, map, "MasteringDisplayMaxLuminance").map(|v| v as f64))
            .map(|v| v as f32),
        mastering_min_luminance: read_map_float(runtime, map, "MasteringDisplayMinLuminance")
            .or_else(|| read_map_int(runtime, map, "MasteringDisplayMinLuminance").map(|v| v as f64))
            .map(|v| v as f32),
        has_dolby_vision_rpu: has_map_key(runtime, map, "_DolbyVisionRPU")
            || has_map_key(runtime, map, "DolbyVisionRPU"),
    }
}

fn extract_all_props(runtime: &VsRuntime, map: *const VSMap) -> Vec<FramePropertyEntry> {
    if map.is_null() {
        return Vec::new();
    }
    let count = unsafe { (vsapi_fn!(runtime, mapNumKeys))(map) };
    let mut entries = Vec::with_capacity(count.max(0) as usize);
    for i in 0..count {
        let key_ptr = unsafe { (vsapi_fn!(runtime, mapGetKey))(map, i) };
        if key_ptr.is_null() {
            continue;
        }
        let key = unsafe { CStr::from_ptr(key_ptr) }.to_string_lossy().into_owned();
        let ty = unsafe { (vsapi_fn!(runtime, mapGetType))(map, key_ptr) };
        let num_elems = unsafe { (vsapi_fn!(runtime, mapNumElements))(map, key_ptr) }.max(0);
        let value = match ty {
            PT_INT => {
                if num_elems == 0 {
                    "[]".to_string()
                } else if num_elems == 1 {
                    let mut err = 0;
                    unsafe { (vsapi_fn!(runtime, mapGetInt))(map, key_ptr, 0, &mut err) }.to_string()
                } else {
                    let take = num_elems.min(16);
                    let mut vals = Vec::with_capacity(take as usize);
                    for j in 0..take {
                        let mut err = 0;
                        vals.push(unsafe { (vsapi_fn!(runtime, mapGetInt))(map, key_ptr, j, &mut err) }.to_string());
                    }
                    if num_elems > take {
                        format!("[{}, ... ({num_elems})]", vals.join(", "))
                    } else {
                        format!("[{}]", vals.join(", "))
                    }
                }
            }
            PT_FLOAT => {
                if num_elems == 0 {
                    "[]".to_string()
                } else if num_elems == 1 {
                    let mut err = 0;
                    format!("{:.6}", unsafe { (vsapi_fn!(runtime, mapGetFloat))(map, key_ptr, 0, &mut err) })
                } else {
                    let take = num_elems.min(16);
                    let mut vals = Vec::with_capacity(take as usize);
                    for j in 0..take {
                        let mut err = 0;
                        vals.push(format!("{:.6}", unsafe { (vsapi_fn!(runtime, mapGetFloat))(map, key_ptr, j, &mut err) }));
                    }
                    if num_elems > take {
                        format!("[{}, ... ({num_elems})]", vals.join(", "))
                    } else {
                        format!("[{}]", vals.join(", "))
                    }
                }
            }
            PT_DATA => {
                if num_elems == 0 {
                    "[]".to_string()
                } else {
                    let mut err = 0;
                    let size = unsafe { (vsapi_fn!(runtime, mapGetDataSize))(map, key_ptr, 0, &mut err) };
                    let hint = unsafe { (vsapi_fn!(runtime, mapGetDataTypeHint))(map, key_ptr, 0, &mut err) };
                    if hint == DT_BINARY || size > 256 {
                        format!("<binary {size} bytes>")
                    } else {
                        read_map_string(runtime, map, &key).unwrap_or_else(|| "<data>".to_string())
                    }
                }
            }
            _ => "<object>".to_string(),
        };
        entries.push(FramePropertyEntry { key, value });
    }
    entries.sort_by(|a, b| a.key.cmp(&b.key));
    entries
}

fn discover_vsscript_paths(explicit: Option<&Path>) -> Vec<PathBuf> {
    if let Some(p) = explicit {
        return vec![p.to_path_buf()];
    }
    if let Ok(env_path) = std::env::var("VSSCOPE_VSSCRIPT_LIB")
        && !env_path.trim().is_empty()
    {
        // Explicit user-configured library path is authoritative; never silently fall back to another DLL.
        return vec![PathBuf::from(env_path.trim())];
    }
    let mut list = Vec::new();
    if let Ok(py_exe) = std::env::var("VSSCOPE_PYTHON") {
        let trimmed = py_exe.trim();
        if !trimmed.is_empty()
            && let Some(py_dir) = Path::new(trimmed).parent()
        {
            #[cfg(windows)]
            {
                list.push(
                    py_dir
                        .join("Lib")
                        .join("site-packages")
                        .join("vapoursynth")
                        .join("vsscript.dll"),
                );
                if let Some(venv_root) = py_dir.parent() {
                    list.push(
                        venv_root
                            .join("Lib")
                            .join("site-packages")
                            .join("vapoursynth")
                            .join("vsscript.dll"),
                    );
                }
            }
            #[cfg(not(windows))]
            if let Some(prefix) = py_dir.parent() {
                list.push(prefix.join("lib").join("libvapoursynth-script.so.0"));
                list.push(prefix.join("lib").join("libvapoursynth-script.so"));
            }
        }
    }

    #[cfg(windows)]
    {
        if let Ok(local_app_data) = std::env::var("LOCALAPPDATA") {
            let py_root = PathBuf::from(&local_app_data).join("Programs").join("Python");
            if let Ok(entries) = std::fs::read_dir(&py_root) {
                let mut py_dirs: Vec<PathBuf> = entries
                    .filter_map(|e| e.ok().map(|e| e.path()))
                    .filter(|p| p.is_dir())
                    .collect();
                py_dirs.sort();
                py_dirs.reverse();
                for d in py_dirs {
                    list.push(
                        d.join("Lib")
                            .join("site-packages")
                            .join("vapoursynth")
                            .join("vsscript.dll"),
                    );
                }
            }
            list.push(
                PathBuf::from(&local_app_data)
                    .join("Programs")
                    .join("VapourSynth")
                    .join("core")
                    .join("vsscript.dll"),
            );
        }
        list.push(PathBuf::from(r"C:\Program Files\VapourSynth\core\vsscript.dll"));
        list.push(PathBuf::from("vsscript.dll"));
    }

    #[cfg(not(windows))]
    {
        list.push(PathBuf::from("libvapoursynth-script.so.0"));
        list.push(PathBuf::from("libvapoursynth-script.so"));
        list.push(PathBuf::from("/usr/lib/x86_64-linux-gnu/libvapoursynth-script.so.0"));
        list.push(PathBuf::from("/usr/lib/x86_64-linux-gnu/libvapoursynth-script.so"));
        list.push(PathBuf::from("/usr/lib64/libvapoursynth-script.so.0"));
        list.push(PathBuf::from("/usr/lib64/libvapoursynth-script.so"));
        list.push(PathBuf::from("/usr/lib/libvapoursynth-script.so"));
        list.push(PathBuf::from("/usr/local/lib/libvapoursynth-script.so"));
    }

    list
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frame_number_c_int_bounds() {
        assert_eq!(frame_number_to_c_int(0).unwrap(), 0);
        assert_eq!(frame_number_to_c_int(i32::MAX as u32).unwrap(), i32::MAX);
        assert!(frame_number_to_c_int((i32::MAX as u32) + 1).is_err());
        assert!(frame_number_to_c_int(u32::MAX).is_err());
    }

    #[test]
    fn c_char_buf_handles_unterminated_and_nul_terminated() {
        let nul_term: [c_char; 8] = [b'R' as c_char, b'G' as c_char, b'B' as c_char, 0, b'X' as c_char, 0, 0, 0];
        assert_eq!(c_char_buf_to_string(&nul_term), "RGB");

        let no_nul: [c_char; 4] = [b'Y' as c_char, b'U' as c_char, b'V' as c_char, b'8' as c_char];
        assert_eq!(c_char_buf_to_string(&no_nul), "YUV8");
    }

    #[test]
    fn script_handle_and_frame_ref_trait_bounds() {
        fn assert_send_sync<T: Send + Sync>() {}
        assert_send_sync::<VsRuntime>();
        assert_send_sync::<VsScriptHandle>();
        assert_send_sync::<VsFrameRef>();
    }
}
