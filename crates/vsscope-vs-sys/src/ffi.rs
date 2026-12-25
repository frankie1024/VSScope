#![allow(non_camel_case_types, non_snake_case, dead_code)]

use std::ffi::{c_char, c_double, c_float, c_int, c_void};

pub const fn vs_make_version(major: c_int, minor: c_int) -> c_int {
    (major << 16) | minor
}

pub const VAPOURSYNTH_API_MAJOR: c_int = 4;
pub const VAPOURSYNTH_API_40: c_int = vs_make_version(4, 0);
pub const VAPOURSYNTH_API_41: c_int = vs_make_version(4, 1);
pub const VAPOURSYNTH_API_42: c_int = vs_make_version(4, 2);
pub const VAPOURSYNTH_API_43: c_int = vs_make_version(4, 3);

pub const VSSCRIPT_API_41: c_int = vs_make_version(4, 1);
pub const VSSCRIPT_API_42: c_int = vs_make_version(4, 2);
pub const VSSCRIPT_API_43: c_int = vs_make_version(4, 3);
pub const VSSCRIPT_API_44: c_int = vs_make_version(4, 4);

pub const SGF_ALLOW_GPU_RESIDENT: c_int = 1;

pub const CF_UNDEFINED: c_int = 0;
pub const CF_GRAY: c_int = 1;
pub const CF_RGB: c_int = 2;
pub const CF_YUV: c_int = 3;

pub const ST_INTEGER: c_int = 0;
pub const ST_FLOAT: c_int = 1;

pub const MT_VIDEO: c_int = 1;
pub const MT_AUDIO: c_int = 2;

pub const NR_CPU: c_int = 0;
pub const NR_GPU: c_int = 1;

pub const PT_UNSET: c_int = 0;
pub const PT_INT: c_int = 1;
pub const PT_FLOAT: c_int = 2;
pub const PT_DATA: c_int = 3;

pub const DT_UNKNOWN: c_int = -1;
pub const DT_BINARY: c_int = 0;
pub const DT_UTF8: c_int = 1;

pub const PE_SUCCESS: c_int = 0;

#[repr(C)]
pub struct VSFrame {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSNode {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSCore {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSPlugin {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSPluginFunction {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSFunction {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSMap {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSLogHandle {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSFrameContext {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSScript {
    _private: [u8; 0],
}
#[repr(C)]
pub struct VSVulkanDeviceListEntry {
    pub deviceName: [c_char; 256],
    pub apiVersion: u32,
    pub deviceType: c_int,
    pub deviceMemory: i64,
    pub usable: c_int,
    pub unusableReason: [c_char; 256],
    pub deviceUUID: [u8; 16],
    pub deviceLUID: [u8; 8],
    pub deviceNodeMask: u32,
    pub deviceLUIDValid: c_int,
}

#[repr(C)]
pub struct VSVulkanCoreInfo {
    pub deviceName: [c_char; 256],
    pub deviceMemory: i64,
    pub budget: i64,
    pub allocated: i64,
    pub limit: i64,
    pub deviceUUID: [u8; 16],
    pub deviceLUID: [u8; 8],
    pub deviceNodeMask: u32,
    pub deviceLUIDValid: c_int,
    pub exportHandleType: c_int,
    pub semaphoreExportHandleType: c_int,
    pub unifiedMemory: c_int,
}

#[repr(C)]
pub struct VSVulkanPlaneInfo {
    pub buffer: u64,
    pub bufferSize: u64,
    pub readySemaphore: u64,
    pub readyValue: u64,
}

// Prefix of VSVULKANAPI matching VSVulkan4.h (VapourSynth API 4.3 / R82) exact field order.
#[repr(C)]
pub struct VSVULKANAPI {
    pub enumerateVulkanDevices: unsafe extern "C" fn(
        entries: *mut VSVulkanDeviceListEntry,
        maxEntries: c_int,
        errorMessage: *mut c_char,
        errorMessageSize: c_int,
    ) -> c_int,
    pub setVulkanDevice: unsafe extern "C" fn(
        core: *mut VSCore,
        deviceIndex: c_int,
        errorMessage: *mut c_char,
        errorMessageSize: c_int,
    ) -> c_int,
    pub getVulkanCoreInfo: unsafe extern "C" fn(
        core: *mut VSCore,
        info: *mut VSVulkanCoreInfo,
        errorMessage: *mut c_char,
        errorMessageSize: c_int,
    ) -> c_int,
    pub setMaxVRAMUse: unsafe extern "C" fn(bytes: i64, core: *mut VSCore) -> i64,
    pub getVulkanHandles: *const c_void,
    pub getVulkanFunctions: *const c_void,
    pub lockVulkanQueue: unsafe extern "C" fn(core: *mut VSCore, queue: c_int),
    pub unlockVulkanQueue: unsafe extern "C" fn(core: *mut VSCore, queue: c_int),
    pub newGPUVideoFrame: *const c_void,
    pub getGPUPlane: unsafe extern "C" fn(
        frame: *const VSFrame,
        plane: c_int,
        info: *mut VSVulkanPlaneInfo,
    ) -> c_int,
    pub setGPUPlaneProducer: *const c_void,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct VSVideoFormat {
    pub colorFamily: c_int,
    pub sampleType: c_int,
    pub bitsPerSample: c_int,
    pub bytesPerSample: c_int,
    pub subSamplingW: c_int,
    pub subSamplingH: c_int,
    pub numPlanes: c_int,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct VSVideoInfo {
    pub format: VSVideoFormat,
    pub fpsNum: i64,
    pub fpsDen: i64,
    pub width: c_int,
    pub height: c_int,
    pub numFrames: c_int,
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct VSCoreInfo {
    pub versionString: *const c_char,
    pub core: c_int,
    pub api: c_int,
    pub numThreads: c_int,
    pub maxFramebufferSize: i64,
    pub usedFramebufferSize: i64,
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct VSCoreInfo2 {
    pub versionString: *const c_char,
    pub coreVersion: c_int,
    pub apiVersion: c_int,
    pub creationFlags: c_int,
    pub numThreads: c_int,
    pub maxFramebufferSize: i64,
    pub usedFramebufferSize: i64,
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct VSFilterDependency {
    pub source: *mut VSNode,
    pub requestPattern: c_int,
}

pub type VSFrameDoneCallback = unsafe extern "C" fn(
    userData: *mut c_void,
    f: *const VSFrame,
    n: c_int,
    node: *mut VSNode,
    errorMsg: *const c_char,
);

#[repr(C)]
pub struct VSSCRIPTAPI {
    pub getAPIVersion: unsafe extern "C" fn() -> c_int,
    pub getVSAPI: unsafe extern "C" fn(version: c_int) -> *const VSAPI,
    pub createScript: unsafe extern "C" fn(core: *mut VSCore) -> *mut VSScript,
    pub getCore: unsafe extern "C" fn(handle: *mut VSScript) -> *mut VSCore,
    pub evaluateBuffer: unsafe extern "C" fn(
        handle: *mut VSScript,
        buffer: *const c_char,
        scriptFilename: *const c_char,
    ) -> c_int,
    pub evaluateFile:
        unsafe extern "C" fn(handle: *mut VSScript, scriptFilename: *const c_char) -> c_int,
    pub getError: unsafe extern "C" fn(handle: *mut VSScript) -> *const c_char,
    pub getExitCode: unsafe extern "C" fn(handle: *mut VSScript) -> c_int,
    pub getVariable: unsafe extern "C" fn(
        handle: *mut VSScript,
        name: *const c_char,
        dst: *mut VSMap,
    ) -> c_int,
    pub setVariables: unsafe extern "C" fn(handle: *mut VSScript, vars: *const VSMap) -> c_int,
    pub getOutputNode: unsafe extern "C" fn(handle: *mut VSScript, index: c_int) -> *mut VSNode,
    pub getOutputAlphaNode:
        unsafe extern "C" fn(handle: *mut VSScript, index: c_int) -> *mut VSNode,
    pub getAltOutputMode: unsafe extern "C" fn(handle: *mut VSScript, index: c_int) -> c_int,
    pub freeScript: unsafe extern "C" fn(handle: *mut VSScript),
    pub evalSetWorkingDir: unsafe extern "C" fn(handle: *mut VSScript, setCWD: c_int),
    // API 4.2+
    pub getAvailableOutputNodes:
        unsafe extern "C" fn(handle: *mut VSScript, size: c_int, dst: *mut c_int) -> c_int,
    // API 4.4+
    pub getOutputNodeEx:
        unsafe extern "C" fn(handle: *mut VSScript, index: c_int, flags: c_int) -> *mut VSNode,
    pub getOutputAlphaNodeEx:
        unsafe extern "C" fn(handle: *mut VSScript, index: c_int, flags: c_int) -> *mut VSNode,
    pub getAvailableOutputNodesEx: unsafe extern "C" fn(
        handle: *mut VSScript,
        size: c_int,
        dst: *mut c_int,
        flags: c_int,
    ) -> c_int,
    pub getVariableEx: unsafe extern "C" fn(
        handle: *mut VSScript,
        name: *const c_char,
        dst: *mut VSMap,
        flags: c_int,
    ) -> c_int,
}

#[repr(C)]
pub struct VSAPI {
    // Nodes & filters (12)
    pub createVideoFilter: *const c_void,
    pub createVideoFilter2: *const c_void,
    pub createAudioFilter: *const c_void,
    pub createAudioFilter2: *const c_void,
    pub setLinearFilter: *const c_void,
    pub setCacheMode: unsafe extern "C" fn(node: *mut VSNode, mode: c_int),
    pub setCacheOptions: unsafe extern "C" fn(
        node: *mut VSNode,
        fixedSize: c_int,
        maxSize: c_int,
        maxHistorySize: c_int,
    ),
    pub freeNode: unsafe extern "C" fn(node: *mut VSNode),
    pub addNodeRef: unsafe extern "C" fn(node: *mut VSNode) -> *mut VSNode,
    pub getNodeType: unsafe extern "C" fn(node: *mut VSNode) -> c_int,
    pub getVideoInfo: unsafe extern "C" fn(node: *mut VSNode) -> *const VSVideoInfo,
    pub getAudioInfo: *const c_void,

    // Frames (18)
    pub newVideoFrame: *const c_void,
    pub newVideoFrame2: *const c_void,
    pub newAudioFrame: *const c_void,
    pub newAudioFrame2: *const c_void,
    pub freeFrame: unsafe extern "C" fn(f: *const VSFrame),
    pub addFrameRef: unsafe extern "C" fn(f: *const VSFrame) -> *const VSFrame,
    pub copyFrame: unsafe extern "C" fn(f: *const VSFrame, core: *mut VSCore) -> *mut VSFrame,
    pub getFramePropertiesRO: unsafe extern "C" fn(f: *const VSFrame) -> *const VSMap,
    pub getFramePropertiesRW: unsafe extern "C" fn(f: *mut VSFrame) -> *mut VSMap,
    pub getStride: unsafe extern "C" fn(f: *const VSFrame, plane: c_int) -> isize,
    pub getReadPtr: unsafe extern "C" fn(f: *const VSFrame, plane: c_int) -> *const u8,
    pub getWritePtr: unsafe extern "C" fn(f: *mut VSFrame, plane: c_int) -> *mut u8,
    pub getVideoFrameFormat: unsafe extern "C" fn(f: *const VSFrame) -> *const VSVideoFormat,
    pub getAudioFrameFormat: *const c_void,
    pub getFrameType: unsafe extern "C" fn(f: *const VSFrame) -> c_int,
    pub getFrameWidth: unsafe extern "C" fn(f: *const VSFrame, plane: c_int) -> c_int,
    pub getFrameHeight: unsafe extern "C" fn(f: *const VSFrame, plane: c_int) -> c_int,
    pub getFrameLength: unsafe extern "C" fn(f: *const VSFrame) -> c_int,

    // Formats (6)
    pub getVideoFormatName:
        unsafe extern "C" fn(format: *const VSVideoFormat, buffer: *mut c_char) -> c_int,
    pub getAudioFormatName: *const c_void,
    pub queryVideoFormat: *const c_void,
    pub queryAudioFormat: *const c_void,
    pub queryVideoFormatID: unsafe extern "C" fn(
        colorFamily: c_int,
        sampleType: c_int,
        bitsPerSample: c_int,
        subSamplingW: c_int,
        subSamplingH: c_int,
        core: *mut VSCore,
    ) -> u32,
    pub getVideoFormatByID: *const c_void,

    // Requests (7)
    pub getFrame: unsafe extern "C" fn(
        n: c_int,
        node: *mut VSNode,
        errorMsg: *mut c_char,
        bufSize: c_int,
    ) -> *const VSFrame,
    pub getFrameAsync: unsafe extern "C" fn(
        n: c_int,
        node: *mut VSNode,
        callback: VSFrameDoneCallback,
        userData: *mut c_void,
    ),
    pub getFrameFilter: *const c_void,
    pub requestFrameFilter: *const c_void,
    pub releaseFrameEarly: *const c_void,
    pub cacheFrame: *const c_void,
    pub setFilterError: *const c_void,

    // Functions (4)
    pub createFunction: *const c_void,
    pub freeFunction: *const c_void,
    pub addFunctionRef: *const c_void,
    pub callFunction: *const c_void,

    // Maps (35 pointers: createMap..mapConsumeFunction)
    pub createMap: unsafe extern "C" fn() -> *mut VSMap,
    pub freeMap: unsafe extern "C" fn(map: *mut VSMap),
    pub clearMap: unsafe extern "C" fn(map: *mut VSMap),
    pub copyMap: unsafe extern "C" fn(src: *const VSMap, dst: *mut VSMap),
    pub mapSetError: unsafe extern "C" fn(map: *mut VSMap, errorMessage: *const c_char),
    pub mapGetError: unsafe extern "C" fn(map: *const VSMap) -> *const c_char,
    pub mapNumKeys: unsafe extern "C" fn(map: *const VSMap) -> c_int,
    pub mapGetKey: unsafe extern "C" fn(map: *const VSMap, index: c_int) -> *const c_char,
    pub mapDeleteKey: unsafe extern "C" fn(map: *mut VSMap, key: *const c_char) -> c_int,
    pub mapNumElements: unsafe extern "C" fn(map: *const VSMap, key: *const c_char) -> c_int,
    pub mapGetType: unsafe extern "C" fn(map: *const VSMap, key: *const c_char) -> c_int,
    pub mapSetEmpty:
        unsafe extern "C" fn(map: *mut VSMap, key: *const c_char, ty: c_int) -> c_int,
    pub mapGetInt: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> i64,
    pub mapGetIntSaturated: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> c_int,
    pub mapGetIntArray: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        error: *mut c_int,
    ) -> *const i64,
    pub mapSetInt: unsafe extern "C" fn(
        map: *mut VSMap,
        key: *const c_char,
        i: i64,
        append: c_int,
    ) -> c_int,
    pub mapSetIntArray: *const c_void,
    pub mapGetFloat: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> c_double,
    pub mapGetFloatSaturated: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> c_float,
    pub mapGetFloatArray: *const c_void,
    pub mapSetFloat: *const c_void,
    pub mapSetFloatArray: *const c_void,
    pub mapGetData: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> *const c_char,
    pub mapGetDataSize: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> c_int,
    pub mapGetDataTypeHint: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> c_int,
    pub mapSetData: unsafe extern "C" fn(
        map: *mut VSMap,
        key: *const c_char,
        data: *const c_char,
        size: c_int,
        ty: c_int,
        append: c_int,
    ) -> c_int,
    pub mapGetNode: unsafe extern "C" fn(
        map: *const VSMap,
        key: *const c_char,
        index: c_int,
        error: *mut c_int,
    ) -> *mut VSNode,
    pub mapSetNode: unsafe extern "C" fn(
        map: *mut VSMap,
        key: *const c_char,
        node: *mut VSNode,
        append: c_int,
    ) -> c_int,
    pub mapConsumeNode: *const c_void,
    pub mapGetFrame: *const c_void,
    pub mapSetFrame: *const c_void,
    pub mapConsumeFrame: *const c_void,
    pub mapGetFunction: *const c_void,
    pub mapSetFunction: *const c_void,
    pub mapConsumeFunction: *const c_void,

    // Plugins (15)
    pub registerFunction: *const c_void,
    pub getPluginByID:
        unsafe extern "C" fn(identifier: *const c_char, core: *mut VSCore) -> *mut VSPlugin,
    pub getPluginByNamespace:
        unsafe extern "C" fn(ns: *const c_char, core: *mut VSCore) -> *mut VSPlugin,
    pub getNextPlugin:
        unsafe extern "C" fn(plugin: *mut VSPlugin, core: *mut VSCore) -> *mut VSPlugin,
    pub getPluginName: unsafe extern "C" fn(plugin: *mut VSPlugin) -> *const c_char,
    pub getPluginID: unsafe extern "C" fn(plugin: *mut VSPlugin) -> *const c_char,
    pub getPluginNamespace: unsafe extern "C" fn(plugin: *mut VSPlugin) -> *const c_char,
    pub getNextPluginFunction: unsafe extern "C" fn(
        func: *mut VSPluginFunction,
        plugin: *mut VSPlugin,
    ) -> *mut VSPluginFunction,
    pub getPluginFunctionByName: unsafe extern "C" fn(
        name: *const c_char,
        plugin: *mut VSPlugin,
    ) -> *mut VSPluginFunction,
    pub getPluginFunctionName: unsafe extern "C" fn(func: *mut VSPluginFunction) -> *const c_char,
    pub getPluginFunctionArguments:
        unsafe extern "C" fn(func: *mut VSPluginFunction) -> *const c_char,
    pub getPluginFunctionReturnType:
        unsafe extern "C" fn(func: *mut VSPluginFunction) -> *const c_char,
    pub getPluginPath: unsafe extern "C" fn(plugin: *const VSPlugin) -> *const c_char,
    pub getPluginVersion: unsafe extern "C" fn(plugin: *const VSPlugin) -> c_int,
    pub invoke: unsafe extern "C" fn(
        plugin: *mut VSPlugin,
        name: *const c_char,
        args: *const VSMap,
    ) -> *mut VSMap,

    // Core (6)
    pub createCore: unsafe extern "C" fn(flags: c_int) -> *mut VSCore,
    pub freeCore: unsafe extern "C" fn(core: *mut VSCore),
    pub setMaxCacheSize: unsafe extern "C" fn(bytes: i64, core: *mut VSCore) -> i64,
    pub setThreadCount: unsafe extern "C" fn(threads: c_int, core: *mut VSCore) -> c_int,
    pub getCoreInfo: unsafe extern "C" fn(core: *mut VSCore, info: *mut VSCoreInfo),
    pub getAPIVersion: unsafe extern "C" fn() -> c_int,

    // Logging (3)
    pub logMessage: *const c_void,
    pub addLogHandler: *const c_void,
    pub removeLogHandler: *const c_void,

    // API 4.1+ (10)
    pub clearNodeCache: unsafe extern "C" fn(node: *mut VSNode),
    pub clearCoreCaches: unsafe extern "C" fn(core: *mut VSCore),
    pub getNodeName: unsafe extern "C" fn(node: *mut VSNode) -> *const c_char,
    pub getNodeFilterMode: unsafe extern "C" fn(node: *mut VSNode) -> c_int,
    pub getNumNodeDependencies: unsafe extern "C" fn(node: *mut VSNode) -> c_int,
    pub getNodeDependency:
        unsafe extern "C" fn(node: *mut VSNode, index: c_int) -> *const VSFilterDependency,
    pub getCoreNodeTiming: unsafe extern "C" fn(core: *mut VSCore) -> c_int,
    pub setCoreNodeTiming: unsafe extern "C" fn(core: *mut VSCore, enable: c_int),
    pub getNodeProcessingTime: unsafe extern "C" fn(node: *mut VSNode, reset: c_int) -> i64,
    pub getFreedNodeProcessingTime: unsafe extern "C" fn(core: *mut VSCore, reset: c_int) -> i64,

    // API 4.2+ (1)
    pub getCoreInfo2: unsafe extern "C" fn(core: *mut VSCore, info: *mut VSCoreInfo2),

    // API 4.3+ (5)
    pub createVideoFilterEx: *const c_void,
    pub createVideoFilterEx2: *const c_void,
    pub getVulkanAPI: unsafe extern "C" fn() -> *const VSVULKANAPI,
    pub getNodeResidency: unsafe extern "C" fn(node: *mut VSNode) -> c_int,
    pub getFrameResidency: unsafe extern "C" fn(frame: *const VSFrame) -> c_int,
}

pub type GetVSScriptAPIFn = unsafe extern "C" fn(version: c_int) -> *const VSSCRIPTAPI;
pub type GetVSScriptAPILastErrorFn = unsafe extern "C" fn() -> *const c_char;
