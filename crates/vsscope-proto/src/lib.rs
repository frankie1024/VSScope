use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct FrameColorProps {
    pub matrix: Option<i32>,
    /// 0 = limited, 1 = full
    pub color_range: Option<i32>,
    pub transfer: Option<i32>,
    pub primaries: Option<i32>,
    /// 0=left, 1=center, 2=top_left, 3=top, 4=bottom_left, 5=bottom
    pub chroma_location: Option<i32>,
    /// 0=progressive, 1=BFF, 2=TFF
    pub field_based: Option<i32>,
    pub sar_num: Option<i64>,
    pub sar_den: Option<i64>,
    pub pict_type: Option<String>,
    pub max_cll: Option<f32>,
    pub max_fall: Option<f32>,
    pub mastering_max_luminance: Option<f32>,
    pub mastering_min_luminance: Option<f32>,
    pub has_dolby_vision_rpu: bool,
}

impl FrameColorProps {
    pub fn is_hdr_pq(&self) -> bool {
        self.transfer == Some(16)
    }

    pub fn is_hdr_hlg(&self) -> bool {
        self.transfer == Some(18)
    }

    pub fn is_hdr(&self) -> bool {
        self.is_hdr_pq() || self.is_hdr_hlg()
    }

    pub fn effective_matrix(&self, width: u32, height: u32, is_rgb: bool) -> i32 {
        if is_rgb {
            return 0;
        }
        if let Some(m) = self.matrix
            && m != 2
        {
            return m;
        }
        if width > 1920 || height > 1080 || self.is_hdr() {
            9
        } else if width >= 1280 || height >= 720 {
            1
        } else {
            6
        }
    }

    pub fn effective_chroma_location(&self, width: u32, height: u32) -> i32 {
        if let Some(loc) = self.chroma_location {
            return loc;
        }
        // UHD HDR10 HEVC defaults to Top-Left (2); HD/SD defaults to Left (0).
        if (width > 1920 || height > 1080) && self.is_hdr() {
            2
        } else {
            0
        }
    }

    pub fn effective_full_range(&self, is_rgb: bool) -> bool {
        match self.color_range {
            Some(1) => true,
            Some(0) => false,
            _ => is_rgb,
        }
    }

    pub fn effective_primaries(&self, width: u32, height: u32) -> i32 {
        if let Some(p) = self.primaries
            && p != 2
        {
            return p;
        }
        if self.is_hdr() || width > 1920 || height > 1080 {
            9
        } else {
            1
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ChromaKernel {
    Point,
    Bilinear,
    Bicubic,
    Spline36,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ToneMapMode {
    Passthrough,
    Bt2390,
    Mobius,
    Reinhard,
    Clip,
    NitHeatmap,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PlaneViewMode {
    Color,
    Plane0,
    Plane1,
    Plane2,
    Alpha,
    SplitPlanes,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DisplayFilter {
    None,
    ShadowBoost,
    Solar,
    EdgeHighlight,
    LegalRangeAlert,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DitherMode {
    None,
    Ordered,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum AlphaMode {
    #[default]
    None,
    Checkerboard,
    MaskTint,
    AlphaPlane,
}

fn default_filter_gain() -> f32 {
    1.0
}

fn default_true() -> bool {
    true
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PngBitDepth {
    #[default]
    Auto,
    Bit8,
    Bit16,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ExportChromaKernel {
    #[default]
    Bicubic,
    Lanczos,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PictTypeFilterScope {
    #[default]
    Primary,
    AllTargets,
    SecondaryOnly,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RenderViewParams {
    pub chroma_kernel: ChromaKernel,
    pub tone_map_mode: ToneMapMode,
    pub target_peak_nits: f32,
    pub plane_mode: PlaneViewMode,
    pub display_filter: DisplayFilter,
    pub dither_mode: DitherMode,
    pub separate_fields: bool,
    pub subpixel_offset_x: f32,
    pub subpixel_offset_y: f32,
    #[serde(default)]
    pub alpha_mode: AlphaMode,
    #[serde(default = "default_filter_gain")]
    pub filter_gain: f32,
}

impl Default for RenderViewParams {
    fn default() -> Self {
        Self {
            chroma_kernel: ChromaKernel::Bicubic,
            tone_map_mode: ToneMapMode::Passthrough,
            target_peak_nits: 203.0,
            plane_mode: PlaneViewMode::Color,
            display_filter: DisplayFilter::None,
            dither_mode: DitherMode::Ordered,
            separate_fields: false,
            subpixel_offset_x: 0.0,
            subpixel_offset_y: 0.0,
            alpha_mode: AlphaMode::None,
            filter_gain: 1.0,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct OutputDescriptor {
    pub index: i32,
    pub name: String,
    pub width: u32,
    pub height: u32,
    pub num_frames: u32,
    pub fps_num: i64,
    pub fps_den: i64,
    pub format_name: String,
    pub color_family: i32,
    pub sample_type: i32,
    pub bits_per_sample: u32,
    pub bytes_per_sample: u32,
    pub subsampling_w: u32,
    pub subsampling_h: u32,
    pub has_alpha: bool,
    pub is_gpu_resident: bool,
    pub initial_color: FrameColorProps,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FramePropertyEntry {
    pub key: String,
    pub value: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FrameHistogram {
    pub is_rgb: bool,
    pub is_gray: bool,
    pub is_full_range: bool,
    #[serde(default)]
    pub is_float: bool,
    pub bits_per_sample: u32,
    pub bins_p0: Vec<u32>,
    #[serde(default)]
    pub bins_p1: Vec<u32>,
    #[serde(default)]
    pub bins_p2: Vec<u32>,
    pub min_p0: f32,
    pub max_p0: f32,
    pub mean_p0: f32,
    pub under_legal_pct: f32,
    pub over_legal_pct: f32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PixelSample {
    pub x: u32,
    pub y: u32,
    pub color_family: String,
    pub bits_per_sample: u32,
    pub is_float: bool,
    pub planes: Vec<PlaneSample>,
    pub alpha: Option<PlaneSample>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PlaneSample {
    pub name: String,
    pub raw: f64,
    pub normalized: f64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CompareMode {
    Wipe,
    SideBySide,
    Difference,
    Blink,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DiffStyle {
    Absolute,
    Signed,
    Heatmap,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CompareSizeAlign {
    #[default]
    UniformFit,
    #[serde(rename = "center_1to1")]
    Center1To1,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CompareParams {
    pub mode: CompareMode,
    pub split_ratio: f32,
    pub diff_style: DiffStyle,
    pub diff_gain: f32,
    pub blink_show_b: bool,
    #[serde(default)]
    pub size_align: CompareSizeAlign,
}

impl Default for CompareParams {
    fn default() -> Self {
        Self {
            mode: CompareMode::Wipe,
            split_ratio: 0.5,
            diff_style: DiffStyle::Absolute,
            diff_gain: 4.0,
            blink_show_b: false,
            size_align: CompareSizeAlign::UniformFit,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PluginFunctionDescriptor {
    pub name: String,
    pub arguments: String,
    pub return_type: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PluginDescriptor {
    pub namespace: String,
    pub identifier: String,
    pub name: String,
    pub functions: Vec<PluginFunctionDescriptor>,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct CropRect {
    pub left: u32,
    pub right: u32,
    pub top: u32,
    pub bottom: u32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct WorstFrameEntry {
    pub frame_a: u32,
    pub frame_b: u32,
    pub psnr_db: f64,
    pub mae: f64,
    pub max_diff: f64,
    #[serde(default)]
    pub ssim: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SampleTarget {
    pub output_index: i32,
    pub frame_offset: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SampledComparisonFrame {
    pub frame_number: u32,
    pub category: String,
    pub pict_type: Option<String>,
    pub avg_luma: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DirtyEdgeReport {
    pub crop: CropRect,
    pub dirty_left: u32,
    pub dirty_right: u32,
    pub dirty_top: u32,
    pub dirty_bottom: u32,
    pub confidence: f64,
    pub sampled_frames: u32,
    pub summary: String,
    #[serde(default)]
    pub variable_crop: bool,
    #[serde(default)]
    pub variable_crop_delta: u32,
    #[serde(default)]
    pub variable_crop_frames: Vec<u32>,
    #[serde(default)]
    pub interlace_detected: bool,
    #[serde(default)]
    pub interlace_recommendation: Option<String>,
    #[serde(default)]
    pub combing_score: f64,
    #[serde(default)]
    pub combing_frames: Vec<u32>,
    #[serde(default)]
    pub aliasing_detected: bool,
    #[serde(default)]
    pub aliasing_score: u32,
    #[serde(default)]
    pub aliasing_frames: Vec<u32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ScriptDiagnostic {
    pub line: u32,
    pub column: u32,
    pub end_column: u32,
    pub severity: String,
    pub message: String,
    #[serde(default)]
    pub quick_fix_label: Option<String>,
    #[serde(default)]
    pub quick_fix_replacement: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SharedSurfaceInfo {
    pub surface_id: u64,
    pub handle: u64,
    pub width: u32,
    pub height: u32,
    pub keyed_mutex: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "cmd", rename_all = "snake_case")]
pub enum WorkerRequest {
    Init {
        preferred_luid: Option<[u8; 8]>,
        ui_pid: Option<u32>,
        cache_budget_mb: Option<u32>,
    },
    EvalScript {
        request_id: u64,
        content: String,
        script_path: Option<String>,
        working_dir: Option<String>,
    },
    RenderFrame {
        request_id: u64,
        output_index: i32,
        frame_number: u32,
        view: RenderViewParams,
        #[serde(default)]
        use_external_surface: bool,
        #[serde(default)]
        reset_external_surface: bool,
        shm_name: Option<String>,
        shm_capacity: Option<usize>,
        include_all_props: bool,
        #[serde(default)]
        include_histogram: bool,
    },
    PinSnapshot {
        request_id: u64,
        output_index: i32,
        frame_number: u32,
        view: RenderViewParams,
    },
    RenderCompare {
        request_id: u64,
        slot_a_pinned: bool,
        output_a: i32,
        frame_a: u32,
        view_a: RenderViewParams,
        output_b: i32,
        frame_b: u32,
        view_b: RenderViewParams,
        compare: CompareParams,
        #[serde(default)]
        use_external_surface: bool,
        #[serde(default)]
        reset_external_surface: bool,
        shm_name: Option<String>,
        shm_capacity: Option<usize>,
        #[serde(default)]
        include_all_props: bool,
        #[serde(default)]
        include_histogram: bool,
    },
    SamplePixel {
        request_id: u64,
        output_index: i32,
        frame_number: u32,
        x: u32,
        y: u32,
    },
    SamplePatch {
        request_id: u64,
        cx: u32,
        cy: u32,
        radius: u32,
    },
    SampleComparePatches {
        request_id: u64,
        cx: u32,
        cy: u32,
        radius: u32,
        mode: CompareMode,
        #[serde(default)]
        size_align: CompareSizeAlign,
        slot_a_pinned: bool,
    },
    ExportPng {
        request_id: u64,
        output_index: i32,
        frame_number: u32,
        path: String,
        crop: Option<CropRect>,
        #[serde(default)]
        view: Option<RenderViewParams>,
        #[serde(default)]
        burn_frame_info: bool,
        #[serde(default)]
        frame_info_label: Option<String>,
        #[serde(default)]
        bit_depth: PngBitDepth,
        #[serde(default)]
        chroma_kernel: ExportChromaKernel,
        #[serde(default = "default_true")]
        error_diffusion_dither: bool,
    },
    ExportCompositePng {
        request_id: u64,
        path: String,
    },
    AutoCrop {
        request_id: u64,
        output_index: i32,
        sample_count: u32,
    },
    ScanWorstFrames {
        request_id: u64,
        output_a: i32,
        output_b: i32,
        offset_b: i32,
        sample_count: u32,
        top_k: u32,
        #[serde(default)]
        skip_intro_pct: f32,
        #[serde(default)]
        skip_outro_pct: f32,
        #[serde(default)]
        metric: String,
    },
    AlignClips {
        request_id: u64,
        output_a: i32,
        output_b: i32,
        frame_a: u32,
        max_temporal_offset: i32,
        max_spatial_shift: i32,
    },
    SampleComparisonFrames {
        request_id: u64,
        primary_output: i32,
        targets: Vec<SampleTarget>,
        start_frame: u32,
        end_frame: u32,
        normal_count: u32,
        dark_count: u32,
        light_count: u32,
        picture_types: Vec<String>,
        require_same_pict_type: bool,
        skip_combed: bool,
        #[serde(default)]
        seed: Option<u64>,
        #[serde(default)]
        min_spacing: u32,
        #[serde(default)]
        exclude_frames: Vec<u32>,
        #[serde(default)]
        time_sync: bool,
        #[serde(default)]
        pict_type_scope: PictTypeFilterScope,
        #[serde(default)]
        motion_count: u32,
        #[serde(default)]
        max_i_frame_pct: Option<u8>,
    },
    ScanDirtyEdges {
        request_id: u64,
        output_index: i32,
        sample_count: u32,
        max_edge_lines: u32,
    },
    FindNextMarker {
        request_id: u64,
        output_index: i32,
        start_frame: u32,
        direction: i32,
        mode: String,
        max_scan: u32,
    },
    IntrospectPlugins {
        request_id: u64,
    },
    DiagnoseScript {
        request_id: u64,
        content: String,
        filename: Option<String>,
    },
    /// Out-of-band cancellation hint processed immediately by the worker's stdin reader thread
    /// (produces no stdout response so request/response ordering remains 1:1).
    CancelOp {
        #[serde(default)]
        request_id: u64,
    },
    Shutdown,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "event", rename_all = "snake_case")]
pub enum WorkerResponse {
    Ready {
        vs_version: String,
        vs_api_version: i32,
        vsscript_api_version: i32,
        gpu_name: Option<String>,
        gpu_luid: Option<[u8; 8]>,
        external_memory_supported: bool,
        #[serde(default)]
        vs_library_path: Option<String>,
    },
    ScriptEvaluated {
        request_id: u64,
        eval_ms: f64,
        outputs: Vec<OutputDescriptor>,
    },
    FrameRendered {
        request_id: u64,
        output_index: i32,
        frame_number: u32,
        width: u32,
        height: u32,
        cache_hit: bool,
        vs_decode_ms: f64,
        gpu_render_ms: f64,
        total_ms: f64,
        external_surface: Option<SharedSurfaceInfo>,
        shm_bytes_written: Option<usize>,
        color: FrameColorProps,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        color_a: Option<Box<FrameColorProps>>,
        properties: Vec<FramePropertyEntry>,
        #[serde(default)]
        properties_a: Vec<FramePropertyEntry>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        histogram: Option<Box<FrameHistogram>>,
    },
    PixelSampled {
        request_id: u64,
        sample: PixelSample,
    },
    SnapshotPinned {
        request_id: u64,
        width: u32,
        height: u32,
    },
    PatchSampled {
        request_id: u64,
        width: u32,
        height: u32,
        rgba_base64: String,
    },
    ComparePatchesSampled {
        request_id: u64,
        width: u32,
        height: u32,
        rgba_a_base64: String,
        rgba_b_base64: String,
        center_a: [u8; 3],
        center_b: [u8; 3],
    },
    PngExported {
        request_id: u64,
        path: String,
        width: u32,
        height: u32,
        elapsed_ms: f64,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        pict_type: Option<String>,
        #[serde(default)]
        bit_depth: u8,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        color_warning: Option<String>,
    },
    AutoCropDetected {
        request_id: u64,
        crop: CropRect,
        sampled_frames: u32,
        elapsed_ms: f64,
    },
    WorstFramesScanned {
        request_id: u64,
        sampled_frames: u32,
        avg_psnr_db: f64,
        #[serde(default)]
        avg_ssim: f64,
        elapsed_ms: f64,
        worst: Vec<WorstFrameEntry>,
    },
    ClipsAligned {
        request_id: u64,
        frame_offset_b: i32,
        shift_x: f32,
        shift_y: f32,
        mae_before: f64,
        mae_after: f64,
        #[serde(default)]
        drift_frames_per_1000: f64,
        elapsed_ms: f64,
    },
    ComparisonFramesSampled {
        request_id: u64,
        probed_count: u32,
        elapsed_ms: f64,
        frames: Vec<SampledComparisonFrame>,
    },
    DirtyEdgesScanned {
        request_id: u64,
        elapsed_ms: f64,
        report: DirtyEdgeReport,
    },
    MarkerFound {
        request_id: u64,
        frame_number: Option<u32>,
        label: Option<String>,
        scanned_frames: u32,
        elapsed_ms: f64,
    },
    PluginsIntrospected {
        request_id: u64,
        plugin_count: usize,
        elapsed_ms: f64,
        plugins: Vec<PluginDescriptor>,
    },
    ScriptDiagnosed {
        request_id: u64,
        elapsed_ms: f64,
        diagnostics: Vec<ScriptDiagnostic>,
    },
    Error {
        request_id: u64,
        message: String,
    },
}
