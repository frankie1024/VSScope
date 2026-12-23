pub mod ffi;

use std::collections::HashMap;
use std::ffi::{CStr, CString, c_char, c_int};
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::{Arc, Mutex};

use libloading::Library;
use thiserror::Error;
use vsscope_proto::{
    FrameColorProps, FramePropertyEntry, OutputDescriptor, PixelSample, PlaneSample,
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
    pub vsscript: &'static VSSCRIPTAPI,
    pub vsapi: &'static VSAPI,
    pub vsscript_api_version: i32,
    pub vs_api_version: i32,
    pub library_path: PathBuf,
}

// SAFETY: VSAPI and VSSCRIPTAPI are immutable process-global function tables.
unsafe impl Send for VsRuntime {}
unsafe impl Sync for VsRuntime {}

// Process-singleton cache: vsscript.dll hosts embedded CPython which must not be unloaded and re-initialized.
static CACHED_DEFAULT_RUNTIME: Mutex<Option<Arc<VsRuntime>>> = Mutex::new(None);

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
                && let Ok(cur) = std::env::var("PATH")
            {
                let parent_str = parent.to_string_lossy();
                if !cur.contains(&*parent_str) {
                    unsafe {
                        std::env::set_var("PATH", format!("{parent_str};{cur}"));
                    }
                }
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

        let vsscript: &'static VSSCRIPTAPI = unsafe { &*script_api_ptr };

        let (vs_api_ptr, negotiated_vs_ver) = [
            VAPOURSYNTH_API_43,
            VAPOURSYNTH_API_42,
            VAPOURSYNTH_API_41,
            VAPOURSYNTH_API_40,
        ]
        .into_iter()
        .find_map(|ver| {
            let p = unsafe { (vsscript.getVSAPI)(ver) };
            (!p.is_null()).then_some((p, ver))
        })
        .ok_or_else(|| VsError::ApiInitFailed("getVSAPI returned NULL".to_string()))?;

        let vsapi: &'static VSAPI = unsafe { &*vs_api_ptr };

        Ok(Arc::new(Self {
            _lib: lib,
            vsscript,
            vsapi,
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
        unsafe { (self.vsapi.getCoreInfo)(core, &mut info) };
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
        let mut plugin = unsafe { (self.vsapi.getNextPlugin)(ptr::null_mut(), core) };
        while !plugin.is_null() {
            let mut functions = Vec::new();
            let mut func = unsafe { (self.vsapi.getNextPluginFunction)(ptr::null_mut(), plugin) };
            while !func.is_null() {
                functions.push(PluginFunctionInfo {
                    name: cstr_opt(unsafe { (self.vsapi.getPluginFunctionName)(func) }),
                    arguments: cstr_opt(unsafe { (self.vsapi.getPluginFunctionArguments)(func) }),
                    return_type: cstr_opt(unsafe {
                        (self.vsapi.getPluginFunctionReturnType)(func)
                    }),
                });
                func = unsafe { (self.vsapi.getNextPluginFunction)(func, plugin) };
            }
            plugins.push(PluginInfo {
                namespace: cstr_opt(unsafe { (self.vsapi.getPluginNamespace)(plugin) }),
                identifier: cstr_opt(unsafe { (self.vsapi.getPluginID)(plugin) }),
                name: cstr_opt(unsafe { (self.vsapi.getPluginName)(plugin) }),
                functions,
            });
            plugin = unsafe { (self.vsapi.getNextPlugin)(plugin, core) };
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
        let vk_api = unsafe { (self.vsapi.getVulkanAPI)() };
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
                name: cstr_opt(e.deviceName.as_ptr()),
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
"#;

pub struct VsScriptSession {
    runtime: Arc<VsRuntime>,
    handle: *mut VSScript,
    outputs: Vec<OutputSlot>,
}

struct OutputSlot {
    index: i32,
    node: *mut VSNode,
    alpha: Option<*mut VSNode>,
    descriptor: OutputDescriptor,
}

impl VsScriptSession {
    pub fn new(runtime: Arc<VsRuntime>) -> Result<Self, VsError> {
        let handle = create_script_handle(&runtime)?;
        Ok(Self {
            runtime,
            handle,
            outputs: Vec::new(),
        })
    }

    pub fn version_summary(&self) -> String {
        let core = unsafe { (self.runtime.vsscript.getCore)(self.handle) };
        self.runtime.version_summary_from_core(core)
    }

    pub fn introspect_plugins(&self) -> Vec<PluginInfo> {
        let core = unsafe { (self.runtime.vsscript.getCore)(self.handle) };
        self.runtime.introspect_plugins_from_core(core)
    }

    /// Aligns VapourSynth R82's internal Vulkan 1.4 device to the same physical GPU LUID
    /// as Avalonia / vsscope-gpu before any GPU filter activates.
    pub fn align_vulkan_device_to_luid(&self, preferred_luid: Option<[u8; 8]>) -> Option<String> {
        if self.runtime.vs_api_version < VAPOURSYNTH_API_43 {
            return None;
        }
        let vk_api = unsafe { (self.runtime.vsapi.getVulkanAPI)() };
        if vk_api.is_null() {
            return None;
        }
        let core = unsafe { (self.runtime.vsscript.getCore)(self.handle) };
        if core.is_null() {
            return None;
        }
        let devices = self.runtime.enumerate_vulkan_devices();
        let chosen = preferred_luid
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

    pub fn vulkan_core_device_name(&self) -> Option<String> {
        if self.runtime.vs_api_version < VAPOURSYNTH_API_43 {
            return None;
        }
        let vk_api = unsafe { (self.runtime.vsapi.getVulkanAPI)() };
        if vk_api.is_null() {
            return None;
        }
        let core = unsafe { (self.runtime.vsscript.getCore)(self.handle) };
        if core.is_null() {
            return None;
        }
        let mut info: VSVulkanCoreInfo = unsafe { std::mem::zeroed() };
        let mut err = [0 as c_char; 256];
        let rc = unsafe {
            ((*vk_api).getVulkanCoreInfo)(core, &mut info, err.as_mut_ptr(), err.len() as c_int)
        };
        (rc == 0).then(|| cstr_opt(info.deviceName.as_ptr()))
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
        self.clear_outputs();

        let content_json = serde_json::to_string(script_content).expect("str JSON encode");
        let filename_json = serde_json::to_string(script_filename).expect("str JSON encode");
        let chdir_stmt = match working_dir.filter(|d| !d.trim().is_empty()) {
            Some(dir) => {
                let dir_json = serde_json::to_string(dir).expect("str JSON encode");
                format!("import os as __vs_os\nif __vs_os.path.isdir({dir_json}): __vs_os.chdir({dir_json})\n")
            }
            None => String::new(),
        };

        let runner = format!(
            "{PREVIEW_SHIM_PRELUDE}\n\
{chdir_stmt}\
import json as __vs_json, vapoursynth as __vs_mod\n\
__vs_mod.clear_outputs()\n\
__vsscope_ns = {{\"__name__\": \"__vsscope__\", \"__file__\": {filename_json}, \"__package__\": None}}\n\
exec(compile({content_json}, {filename_json}, \"exec\"), __vsscope_ns)\n\
__vsscope_output_names_json__ = __vs_json.dumps(__vsscope_output_names__)\n"
        );

        let c_buf = CString::new(runner)?;
        let c_name = CString::new(script_filename)?;

        let rc = unsafe {
            (self.runtime.vsscript.evaluateBuffer)(self.handle, c_buf.as_ptr(), c_name.as_ptr())
        };
        if rc != 0 {
            let err_ptr = unsafe { (self.runtime.vsscript.getError)(self.handle) };
            let msg = if err_ptr.is_null() {
                "Unknown VapourSynth script evaluation error".to_string()
            } else {
                unsafe { CStr::from_ptr(err_ptr) }.to_string_lossy().into_owned()
            };
            // Per VSScript4.h, a handle in error state must be recreated before reuse.
            self.recreate_handle()?;
            return Err(VsError::EvalFailed(msg));
        }

        let shim_names = read_script_output_names(&self.runtime, self.handle);
        let flags = if allow_gpu_resident && self.runtime.vsscript_api_version >= VSSCRIPT_API_44 {
            SGF_ALLOW_GPU_RESIDENT
        } else {
            0
        };

        let indices = enumerate_output_indices(&self.runtime, self.handle, flags);
        if indices.is_empty() {
            return Err(VsError::NoOutputs);
        }

        let mut outputs = Vec::with_capacity(indices.len());
        for idx in indices {
            let node = if self.runtime.vsscript_api_version >= VSSCRIPT_API_44 {
                unsafe { (self.runtime.vsscript.getOutputNodeEx)(self.handle, idx, flags) }
            } else {
                unsafe { (self.runtime.vsscript.getOutputNode)(self.handle, idx) }
            };
            if node.is_null() {
                continue;
            }
            if unsafe { (self.runtime.vsapi.getNodeType)(node) } != MT_VIDEO {
                unsafe { (self.runtime.vsapi.freeNode)(node) };
                continue;
            }

            let alpha_ptr = if self.runtime.vsscript_api_version >= VSSCRIPT_API_44 {
                unsafe { (self.runtime.vsscript.getOutputAlphaNodeEx)(self.handle, idx, flags) }
            } else {
                unsafe { (self.runtime.vsscript.getOutputAlphaNode)(self.handle, idx) }
            };
            let alpha = (!alpha_ptr.is_null()).then_some(alpha_ptr);

            let vi = unsafe { &*(self.runtime.vsapi.getVideoInfo)(node) };
            let mut fmt_buf = [0 as c_char; 64];
            let fmt_name = if unsafe {
                (self.runtime.vsapi.getVideoFormatName)(&vi.format, fmt_buf.as_mut_ptr())
            } != 0
            {
                unsafe { CStr::from_ptr(fmt_buf.as_ptr()) }.to_string_lossy().into_owned()
            } else {
                "Unknown".to_string()
            };

            let is_gpu_resident = self.runtime.vs_api_version >= VAPOURSYNTH_API_43
                && unsafe { (self.runtime.vsapi.getNodeResidency)(node) == NR_GPU };

            let mut initial_color = FrameColorProps::default();
            let mut prop_name = None;
            if vi.numFrames > 0 {
                let mut err_buf = [0 as c_char; 512];
                let f0 = unsafe { (self.runtime.vsapi.getFrame)(0, node, err_buf.as_mut_ptr(), 512) };
                if !f0.is_null() {
                    let props_map = unsafe { (self.runtime.vsapi.getFramePropertiesRO)(f0) };
                    initial_color = extract_color_props(self.runtime.vsapi, props_map);
                    prop_name = read_map_string(self.runtime.vsapi, props_map, "Name");
                    unsafe { (self.runtime.vsapi.freeFrame)(f0) };
                }
            }

            let name = shim_names
                .get(&idx)
                .cloned()
                .or(prop_name)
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
                (self.runtime.vsapi.freeNode)(slot.node);
                if let Some(a) = slot.alpha {
                    (self.runtime.vsapi.freeNode)(a);
                }
            }
        }
    }

    fn recreate_handle(&mut self) -> Result<(), VsError> {
        self.clear_outputs();
        if !self.handle.is_null() {
            unsafe { (self.runtime.vsscript.freeScript)(self.handle) };
            self.handle = ptr::null_mut();
        }
        self.handle = create_script_handle(&self.runtime)?;
        Ok(())
    }

    pub fn outputs(&self) -> Vec<OutputDescriptor> {
        self.outputs.iter().map(|s| s.descriptor.clone()).collect()
    }

    pub fn get_frame(&self, output_index: i32, frame_number: u32) -> Result<VsFrameRef, VsError> {
        let slot = self
            .outputs
            .iter()
            .find(|s| s.index == output_index)
            .ok_or(VsError::OutputNotFound(output_index))?;

        let mut err_buf = [0 as c_char; 1024];
        let f = unsafe {
            (self.runtime.vsapi.getFrame)(
                frame_number as c_int,
                slot.node,
                err_buf.as_mut_ptr(),
                err_buf.len() as c_int,
            )
        };
        if f.is_null() {
            let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }
                .to_string_lossy()
                .into_owned();
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: msg,
            });
        }
        Ok(VsFrameRef {
            runtime: Arc::clone(&self.runtime),
            ptr: f,
        })
    }

    pub fn get_alpha_frame(
        &self,
        output_index: i32,
        frame_number: u32,
    ) -> Result<Option<VsFrameRef>, VsError> {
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
            (self.runtime.vsapi.getFrame)(
                frame_number as c_int,
                alpha_node,
                err_buf.as_mut_ptr(),
                err_buf.len() as c_int,
            )
        };
        Ok((!f.is_null()).then(|| VsFrameRef {
            runtime: Arc::clone(&self.runtime),
            ptr: f,
        }))
    }

    /// Deterministic CPU reference RGB24 frame via VapourSynth's built-in zimg (`resize.Bicubic`),
    /// or direct passthrough for RGB24 clips (0 GPU driver variance for PNG / slow.pics exports).
    pub fn get_reference_rgb24_frame(
        &self,
        output_index: i32,
        frame_number: u32,
    ) -> Result<VsFrameRef, VsError> {
        let slot = self
            .outputs
            .iter()
            .find(|s| s.index == output_index)
            .ok_or(VsError::OutputNotFound(output_index))?;

        let raw = self.get_frame(output_index, frame_number)?;
        let fmt = raw.format();
        if fmt.colorFamily == CF_RGB && fmt.sampleType == ST_INTEGER && fmt.bitsPerSample == 8 {
            return Ok(raw);
        }

        let core = unsafe { (self.runtime.vsscript.getCore)(self.handle) };
        let resize_plugin =
            unsafe { (self.runtime.vsapi.getPluginByNamespace)(c"resize".as_ptr(), core) };
        if resize_plugin.is_null() {
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: "VapourSynth resize plugin not available".into(),
            });
        }

        let rgb24_id = unsafe {
            (self.runtime.vsapi.queryVideoFormatID)(CF_RGB, ST_INTEGER, 8, 0, 0, core)
        };
        let color = raw.color_props();
        let w = raw.width(0);
        let h = raw.height(0);
        let is_rgb = fmt.colorFamily == CF_RGB;

        let args = unsafe { (self.runtime.vsapi.createMap)() };
        unsafe {
            (self.runtime.vsapi.mapSetNode)(args, c"clip".as_ptr(), slot.node, 0);
            (self.runtime.vsapi.mapSetInt)(args, c"format".as_ptr(), rgb24_id as i64, 0);
            if !is_rgb {
                (self.runtime.vsapi.mapSetInt)(
                    args,
                    c"matrix_in".as_ptr(),
                    color.effective_matrix(w, h, false) as i64,
                    0,
                );
                (self.runtime.vsapi.mapSetInt)(
                    args,
                    c"range_in".as_ptr(),
                    i64::from(color.effective_full_range(false)),
                    0,
                );
                if fmt.subSamplingW > 0 || fmt.subSamplingH > 0 {
                    (self.runtime.vsapi.mapSetInt)(
                        args,
                        c"chromaloc_in".as_ptr(),
                        color.effective_chroma_location(w, h) as i64,
                        0,
                    );
                }
            }
        }

        let ret = unsafe { (self.runtime.vsapi.invoke)(resize_plugin, c"Bicubic".as_ptr(), args) };
        unsafe { (self.runtime.vsapi.freeMap)(args) };
        if ret.is_null() {
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: "resize.Bicubic returned null map".into(),
            });
        }

        let err_ptr = unsafe { (self.runtime.vsapi.mapGetError)(ret) };
        if !err_ptr.is_null() {
            let msg = unsafe { CStr::from_ptr(err_ptr) }.to_string_lossy().into_owned();
            unsafe { (self.runtime.vsapi.freeMap)(ret) };
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: msg,
            });
        }

        let mut map_err: c_int = 0;
        let rgb_node = unsafe { (self.runtime.vsapi.mapGetNode)(ret, c"clip".as_ptr(), 0, &mut map_err) };
        unsafe { (self.runtime.vsapi.freeMap)(ret) };
        if rgb_node.is_null() || map_err != PE_SUCCESS {
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: "resize.Bicubic did not return a clip node".into(),
            });
        }

        let mut err_buf = [0 as c_char; 1024];
        let f = unsafe {
            (self.runtime.vsapi.getFrame)(
                frame_number as c_int,
                rgb_node,
                err_buf.as_mut_ptr(),
                err_buf.len() as c_int,
            )
        };
        unsafe { (self.runtime.vsapi.freeNode)(rgb_node) };
        if f.is_null() {
            let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }
                .to_string_lossy()
                .into_owned();
            return Err(VsError::FrameFailed {
                frame: frame_number,
                message: msg,
            });
        }
        Ok(VsFrameRef {
            runtime: Arc::clone(&self.runtime),
            ptr: f,
        })
    }
}

impl Drop for VsScriptSession {
    fn drop(&mut self) {
        // SAFETY: All VSNodes must be freed before freeScript per VSScript4.h.
        self.clear_outputs();
        if !self.handle.is_null() {
            unsafe { (self.runtime.vsscript.freeScript)(self.handle) };
            self.handle = ptr::null_mut();
        }
    }
}

fn create_script_handle(runtime: &VsRuntime) -> Result<*mut VSScript, VsError> {
    let core = unsafe { (runtime.vsapi.createCore)(0) };
    let handle = unsafe { (runtime.vsscript.createScript)(core) };
    if handle.is_null() {
        if !core.is_null() {
            unsafe { (runtime.vsapi.freeCore)(core) };
        }
        return Err(VsError::EvalFailed("createScript returned NULL".to_string()));
    }
    Ok(handle)
}

fn read_script_output_names(runtime: &VsRuntime, handle: *mut VSScript) -> HashMap<i32, String> {
    let map = unsafe { (runtime.vsapi.createMap)() };
    if map.is_null() {
        return HashMap::new();
    }
    let var_name = c"__vsscope_output_names_json__";
    let ok = unsafe { (runtime.vsscript.getVariable)(handle, var_name.as_ptr(), map) == 0 };
    let names = if ok
        && let Some(raw_json) = read_map_string(runtime.vsapi, map, "__vsscope_output_names_json__")
        && let Ok(parsed) = serde_json::from_str::<HashMap<String, String>>(&raw_json)
    {
        parsed
            .into_iter()
            .filter_map(|(k, v)| k.parse::<i32>().ok().map(|i| (i, v)))
            .collect()
    } else {
        HashMap::new()
    };
    unsafe { (runtime.vsapi.freeMap)(map) };
    names
}

pub struct VsFrameRef {
    runtime: Arc<VsRuntime>,
    ptr: *const VSFrame,
}

// SAFETY: VSFrame is immutable and reference-counted thread-safely inside VapourSynth core.
unsafe impl Send for VsFrameRef {}
unsafe impl Sync for VsFrameRef {}

impl Clone for VsFrameRef {
    fn clone(&self) -> Self {
        let new_ptr = unsafe { (self.runtime.vsapi.addFrameRef)(self.ptr) };
        Self {
            runtime: Arc::clone(&self.runtime),
            ptr: new_ptr,
        }
    }
}

impl Drop for VsFrameRef {
    fn drop(&mut self) {
        if !self.ptr.is_null() {
            unsafe { (self.runtime.vsapi.freeFrame)(self.ptr) };
        }
    }
}

impl VsFrameRef {
    pub fn format(&self) -> VSVideoFormat {
        unsafe { *(self.runtime.vsapi.getVideoFrameFormat)(self.ptr) }
    }

    pub fn width(&self, plane: usize) -> u32 {
        unsafe { (self.runtime.vsapi.getFrameWidth)(self.ptr, plane as c_int).max(0) as u32 }
    }

    pub fn height(&self, plane: usize) -> u32 {
        unsafe { (self.runtime.vsapi.getFrameHeight)(self.ptr, plane as c_int).max(0) as u32 }
    }

    pub fn stride(&self, plane: usize) -> usize {
        unsafe { (self.runtime.vsapi.getStride)(self.ptr, plane as c_int).max(0) as usize }
    }

    pub fn is_gpu_resident(&self) -> bool {
        self.runtime.vs_api_version >= VAPOURSYNTH_API_43
            && unsafe { (self.runtime.vsapi.getFrameResidency)(self.ptr) == NR_GPU }
    }

    pub fn plane_bytes(&self, plane: usize) -> Option<&[u8]> {
        let p = unsafe { (self.runtime.vsapi.getReadPtr)(self.ptr, plane as c_int) };
        if p.is_null() {
            return None;
        }
        let h = self.height(plane) as usize;
        let stride = self.stride(plane);
        Some(unsafe { std::slice::from_raw_parts(p, h * stride) })
    }

    pub fn byte_size(&self) -> usize {
        let fmt = self.format();
        (0..fmt.numPlanes as usize)
            .map(|p| self.height(p) as usize * self.stride(p))
            .sum()
    }

    pub fn color_props(&self) -> FrameColorProps {
        let map = unsafe { (self.runtime.vsapi.getFramePropertiesRO)(self.ptr) };
        extract_color_props(self.runtime.vsapi, map)
    }

    pub fn all_props(&self) -> Vec<FramePropertyEntry> {
        let map = unsafe { (self.runtime.vsapi.getFramePropertiesRO)(self.ptr) };
        extract_all_props(self.runtime.vsapi, map)
    }

    pub fn is_combed(&self) -> bool {
        let map = unsafe { (self.runtime.vsapi.getFramePropertiesRO)(self.ptr) };
        read_map_int(self.runtime.vsapi, map, "_Combed").unwrap_or(0) != 0
    }

    pub fn prop_int(&self, key: &str) -> Option<i64> {
        let map = unsafe { (self.runtime.vsapi.getFramePropertiesRO)(self.ptr) };
        read_map_int(self.runtime.vsapi, map, key)
    }

    pub fn prop_string(&self, key: &str) -> Option<String> {
        let map = unsafe { (self.runtime.vsapi.getFramePropertiesRO)(self.ptr) };
        read_map_string(self.runtime.vsapi, map, key)
    }

    pub fn sample_pixel(&self, x: u32, y: u32, alpha: Option<&VsFrameRef>) -> PixelSample {
        let fmt = self.format();
        let w0 = self.width(0).max(1);
        let h0 = self.height(0).max(1);
        let px = x.min(w0 - 1);
        let py = y.min(h0 - 1);
        let bits = fmt.bitsPerSample.max(8) as u32;
        let is_float = fmt.sampleType == ST_FLOAT;
        let denom = if is_float { 1.0 } else { ((1u64 << bits) - 1) as f64 };

        let (family_str, names): (&str, [&str; 3]) = match fmt.colorFamily {
            CF_YUV => ("YUV", ["Y", "U", "V"]),
            CF_RGB => ("RGB", ["R", "G", "B"]),
            CF_GRAY => ("GRAY", ["Y", "P1", "P2"]),
            _ => ("UNKNOWN", ["P0", "P1", "P2"]),
        };

        let mut planes = Vec::with_capacity(fmt.numPlanes as usize);
        for (p, &plane_name) in names
            .iter()
            .enumerate()
            .take(fmt.numPlanes.min(3) as usize)
        {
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
            let abits = afmt.bitsPerSample.max(8) as u32;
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
        let stride = self.stride(plane);
        let offset = y as usize * stride + x as usize * fmt.bytesPerSample as usize;
        match (fmt.sampleType, fmt.bytesPerSample) {
            (ST_INTEGER, 1) => bytes.get(offset).copied().unwrap_or(0) as f64,
            (ST_INTEGER, 2) if offset + 2 <= bytes.len() => {
                u16::from_le_bytes([bytes[offset], bytes[offset + 1]]) as f64
            }
            (ST_INTEGER, 4) if offset + 4 <= bytes.len() => u32::from_le_bytes([
                bytes[offset],
                bytes[offset + 1],
                bytes[offset + 2],
                bytes[offset + 3],
            ]) as f64,
            (ST_FLOAT, 2) if offset + 2 <= bytes.len() => {
                f16_bits_to_f64(u16::from_le_bytes([bytes[offset], bytes[offset + 1]]))
            }
            (ST_FLOAT, 4) if offset + 4 <= bytes.len() => f32::from_le_bytes([
                bytes[offset],
                bytes[offset + 1],
                bytes[offset + 2],
                bytes[offset + 3],
            ]) as f64,
            _ => 0.0,
        }
    }
}

fn f16_bits_to_f64(h: u16) -> f64 {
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
        let count =
            unsafe { (runtime.vsscript.getAvailableOutputNodesEx)(handle, 0, ptr::null_mut(), flags) };
        if count > 0 {
            let mut buf = vec![0 as c_int; count as usize];
            unsafe {
                (runtime.vsscript.getAvailableOutputNodesEx)(handle, count, buf.as_mut_ptr(), flags);
            }
            buf.sort_unstable();
            return buf;
        }
    } else if runtime.vsscript_api_version >= VSSCRIPT_API_42 {
        let count = unsafe { (runtime.vsscript.getAvailableOutputNodes)(handle, 0, ptr::null_mut()) };
        if count > 0 {
            let mut buf = vec![0 as c_int; count as usize];
            unsafe {
                (runtime.vsscript.getAvailableOutputNodes)(handle, count, buf.as_mut_ptr());
            }
            buf.sort_unstable();
            return buf;
        }
    }
    vec![0]
}

fn cstr_opt(ptr: *const c_char) -> String {
    if ptr.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(ptr) }.to_string_lossy().into_owned()
    }
}

fn read_map_int(vsapi: &VSAPI, map: *const VSMap, key: &str) -> Option<i64> {
    let ckey = CString::new(key).ok()?;
    let mut err: c_int = 0;
    let v = unsafe { (vsapi.mapGetInt)(map, ckey.as_ptr(), 0, &mut err) };
    (err == PE_SUCCESS).then_some(v)
}

fn read_map_float(vsapi: &VSAPI, map: *const VSMap, key: &str) -> Option<f64> {
    let ckey = CString::new(key).ok()?;
    let mut err: c_int = 0;
    let v = unsafe { (vsapi.mapGetFloat)(map, ckey.as_ptr(), 0, &mut err) };
    (err == PE_SUCCESS).then_some(v)
}

fn read_map_string(vsapi: &VSAPI, map: *const VSMap, key: &str) -> Option<String> {
    let ckey = CString::new(key).ok()?;
    let mut err: c_int = 0;
    let data = unsafe { (vsapi.mapGetData)(map, ckey.as_ptr(), 0, &mut err) };
    if err != PE_SUCCESS || data.is_null() {
        return None;
    }
    let size = unsafe { (vsapi.mapGetDataSize)(map, ckey.as_ptr(), 0, &mut err) };
    if err != PE_SUCCESS || size <= 0 {
        return None;
    }
    let slice = unsafe { std::slice::from_raw_parts(data as *const u8, size as usize) };
    Some(String::from_utf8_lossy(slice).into_owned())
}

fn has_map_key(vsapi: &VSAPI, map: *const VSMap, key: &str) -> bool {
    CString::new(key)
        .map(|ckey| unsafe { (vsapi.mapNumElements)(map, ckey.as_ptr()) > 0 })
        .unwrap_or(false)
}

fn extract_color_props(vsapi: &VSAPI, map: *const VSMap) -> FrameColorProps {
    if map.is_null() {
        return FrameColorProps::default();
    }
    // VS API 4.2+ `_Range`: 0=Limited, 1=Full; legacy `_ColorRange` used inverted values.
    let normalized_range = read_map_int(vsapi, map, "_Range")
        .map(|v| v as i32)
        .or_else(|| read_map_int(vsapi, map, "_ColorRange").map(|v| if v == 0 { 1 } else { 0 }));
    FrameColorProps {
        matrix: read_map_int(vsapi, map, "_Matrix").map(|v| v as i32),
        color_range: normalized_range,
        transfer: read_map_int(vsapi, map, "_Transfer").map(|v| v as i32),
        primaries: read_map_int(vsapi, map, "_Primaries").map(|v| v as i32),
        chroma_location: read_map_int(vsapi, map, "_ChromaLocation").map(|v| v as i32),
        field_based: read_map_int(vsapi, map, "_FieldBased").map(|v| v as i32),
        sar_num: read_map_int(vsapi, map, "_SARNum"),
        sar_den: read_map_int(vsapi, map, "_SARDen"),
        pict_type: read_map_string(vsapi, map, "_PictType"),
        max_cll: read_map_float(vsapi, map, "ContentLightLevelMax")
            .or_else(|| read_map_int(vsapi, map, "ContentLightLevelMax").map(|v| v as f64))
            .map(|v| v as f32),
        max_fall: read_map_float(vsapi, map, "ContentLightLevelAverage")
            .or_else(|| read_map_int(vsapi, map, "ContentLightLevelAverage").map(|v| v as f64))
            .map(|v| v as f32),
        mastering_max_luminance: read_map_float(vsapi, map, "MasteringDisplayMaxLuminance")
            .map(|v| v as f32),
        mastering_min_luminance: read_map_float(vsapi, map, "MasteringDisplayMinLuminance")
            .map(|v| v as f32),
        has_dolby_vision_rpu: has_map_key(vsapi, map, "_DolbyVisionRPU")
            || has_map_key(vsapi, map, "DolbyVisionRPU"),
    }
}

fn extract_all_props(vsapi: &VSAPI, map: *const VSMap) -> Vec<FramePropertyEntry> {
    if map.is_null() {
        return Vec::new();
    }
    let count = unsafe { (vsapi.mapNumKeys)(map) };
    let mut entries = Vec::with_capacity(count.max(0) as usize);
    for i in 0..count {
        let key_ptr = unsafe { (vsapi.mapGetKey)(map, i) };
        if key_ptr.is_null() {
            continue;
        }
        let key = unsafe { CStr::from_ptr(key_ptr) }.to_string_lossy().into_owned();
        let ty = unsafe { (vsapi.mapGetType)(map, key_ptr) };
        let value = match ty {
            PT_INT => {
                let mut err = 0;
                unsafe { (vsapi.mapGetInt)(map, key_ptr, 0, &mut err) }.to_string()
            }
            PT_FLOAT => {
                let mut err = 0;
                format!("{:.6}", unsafe { (vsapi.mapGetFloat)(map, key_ptr, 0, &mut err) })
            }
            PT_DATA => {
                let mut err = 0;
                let size = unsafe { (vsapi.mapGetDataSize)(map, key_ptr, 0, &mut err) };
                if size > 256 {
                    format!("<binary {size} bytes>")
                } else {
                    read_map_string(vsapi, map, &key).unwrap_or_else(|| "<data>".to_string())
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
    let mut list = Vec::new();
    if let Some(p) = explicit {
        list.push(p.to_path_buf());
    }
    if let Ok(env_path) = std::env::var("VSSCOPE_VSSCRIPT_LIB")
        && !env_path.trim().is_empty()
    {
        list.push(PathBuf::from(env_path));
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
        list.push(PathBuf::from("/usr/lib/libvapoursynth-script.so"));
        list.push(PathBuf::from("/usr/local/lib/libvapoursynth-script.so"));
    }

    list
}
