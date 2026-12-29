using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record WorkerReadyInfo(
    string VsVersion,
    int VsApiVersion,
    int VsScriptApiVersion,
    string? GpuName,
    byte[]? GpuLuid,
    bool ExternalMemorySupported,
    string? VsLibraryPath = null);

public sealed record SharedSurfaceInfo(
    [property: JsonPropertyName("surface_id")] ulong SurfaceId,
    [property: JsonPropertyName("handle")] ulong Handle,
    [property: JsonPropertyName("width")] uint Width,
    [property: JsonPropertyName("height")] uint Height,
    [property: JsonPropertyName("keyed_mutex")] bool KeyedMutex);

public sealed record FrameColorProps(
    [property: JsonPropertyName("matrix")] int? Matrix,
    [property: JsonPropertyName("color_range")] int? ColorRange,
    [property: JsonPropertyName("transfer")] int? Transfer,
    [property: JsonPropertyName("primaries")] int? Primaries,
    [property: JsonPropertyName("chroma_location")] int? ChromaLocation,
    [property: JsonPropertyName("field_based")] int? FieldBased,
    [property: JsonPropertyName("sar_num")] long? SarNum,
    [property: JsonPropertyName("sar_den")] long? SarDen,
    [property: JsonPropertyName("pict_type")] string? PictType,
    [property: JsonPropertyName("max_cll")] float? MaxCll,
    [property: JsonPropertyName("max_fall")] float? MaxFall,
    [property: JsonPropertyName("mastering_max_luminance")] float? MasteringMaxLuminance,
    [property: JsonPropertyName("mastering_min_luminance")] float? MasteringMinLuminance,
    [property: JsonPropertyName("has_dolby_vision_rpu")] bool HasDolbyVisionRpu);

public sealed record OutputDescriptor(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("width")] uint Width,
    [property: JsonPropertyName("height")] uint Height,
    [property: JsonPropertyName("num_frames")] uint NumFrames,
    [property: JsonPropertyName("fps_num")] long FpsNum,
    [property: JsonPropertyName("fps_den")] long FpsDen,
    [property: JsonPropertyName("format_name")] string FormatName,
    [property: JsonPropertyName("bits_per_sample")] uint BitsPerSample,
    [property: JsonPropertyName("subsampling_w")] uint SubsamplingW,
    [property: JsonPropertyName("subsampling_h")] uint SubsamplingH,
    [property: JsonPropertyName("has_alpha")] bool HasAlpha,
    [property: JsonPropertyName("is_gpu_resident")] bool IsGpuResident,
    [property: JsonPropertyName("initial_color")] FrameColorProps InitialColor);

public sealed record RenderViewParams(
    [property: JsonPropertyName("chroma_kernel")] string ChromaKernel = "bicubic",
    [property: JsonPropertyName("tone_map_mode")] string ToneMapMode = "passthrough",
    [property: JsonPropertyName("target_peak_nits")] float TargetPeakNits = 203.0f,
    [property: JsonPropertyName("plane_mode")] string PlaneMode = "color",
    [property: JsonPropertyName("display_filter")] string DisplayFilter = "none",
    [property: JsonPropertyName("dither_mode")] string DitherMode = "ordered",
    [property: JsonPropertyName("separate_fields")] bool SeparateFields = false,
    [property: JsonPropertyName("subpixel_offset_x")] float SubpixelOffsetX = 0.0f,
    [property: JsonPropertyName("subpixel_offset_y")] float SubpixelOffsetY = 0.0f,
    [property: JsonPropertyName("alpha_mode")] string AlphaMode = "none",
    [property: JsonPropertyName("filter_gain")] float FilterGain = 1.0f);

public sealed record CompareParams(
    [property: JsonPropertyName("mode")] string Mode = "wipe",
    [property: JsonPropertyName("split_ratio")] float SplitRatio = 0.5f,
    [property: JsonPropertyName("diff_style")] string DiffStyle = "absolute",
    [property: JsonPropertyName("diff_gain")] float DiffGain = 4.0f,
    [property: JsonPropertyName("blink_show_b")] bool BlinkShowB = false,
    [property: JsonPropertyName("size_align")] string SizeAlign = "uniform_fit");

public sealed record SnapshotPinnedResult(uint Width, uint Height);

public sealed record PatchSampleResult(uint Width, uint Height, byte[] Rgba);

public sealed record ComparePatchesResult(
    uint Width,
    uint Height,
    byte[] RgbaA,
    byte[] RgbaB,
    byte[] CenterA,
    byte[] CenterB);

public sealed record PngExportResult(
    string Path,
    uint Width,
    uint Height,
    double ElapsedMs,
    string? PictType = null,
    byte BitDepth = 8,
    string? ColorWarning = null);

public sealed record AutoCropResult(CropRect Crop, uint SampledFrames, double ElapsedMs);

public sealed record WorstFrameEntry(
    [property: JsonPropertyName("frame_a")] uint FrameA,
    [property: JsonPropertyName("frame_b")] uint FrameB,
    [property: JsonPropertyName("psnr_db")] double PsnrDb,
    [property: JsonPropertyName("mae")] double Mae,
    [property: JsonPropertyName("max_diff")] double MaxDiff,
    [property: JsonPropertyName("ssim")] double Ssim = 1.0);

public sealed record WorstFramesResult(
    uint SampledFrames,
    double AvgPsnrDb,
    double ElapsedMs,
    IReadOnlyList<WorstFrameEntry> Worst,
    double AvgSsim = 1.0);

public sealed record AlignClipsResult(
    int FrameOffsetB,
    float ShiftX,
    float ShiftY,
    double MaeBefore,
    double MaeAfter,
    double ElapsedMs,
    double DriftFramesPer1000 = 0.0);

public sealed record ScriptDiagnostic(
    [property: JsonPropertyName("line")] uint Line,
    [property: JsonPropertyName("column")] uint Column,
    [property: JsonPropertyName("end_column")] uint EndColumn,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("quick_fix_label")] string? QuickFixLabel = null,
    [property: JsonPropertyName("quick_fix_replacement")] string? QuickFixReplacement = null);

public sealed record ScriptDiagnosticsResult(
    double ElapsedMs,
    IReadOnlyList<ScriptDiagnostic> Diagnostics);

public sealed record PluginFunctionDescriptor(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments,
    [property: JsonPropertyName("return_type")] string ReturnType);

public sealed record PluginDescriptor(
    [property: JsonPropertyName("namespace")] string Namespace,
    [property: JsonPropertyName("identifier")] string Identifier,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("functions")] IReadOnlyList<PluginFunctionDescriptor> Functions);

public sealed record PluginsIntrospectedResult(
    int PluginCount,
    double ElapsedMs,
    IReadOnlyList<PluginDescriptor> Plugins);

public sealed record FramePropertyEntry(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("value")] string Value);

public sealed record FrameHistogramData(
    [property: JsonPropertyName("is_rgb")] bool IsRgb,
    [property: JsonPropertyName("is_gray")] bool IsGray,
    [property: JsonPropertyName("is_full_range")] bool IsFullRange,
    [property: JsonPropertyName("bits_per_sample")] uint BitsPerSample,
    [property: JsonPropertyName("bins_p0")] uint[] BinsP0,
    [property: JsonPropertyName("bins_p1")] uint[]? BinsP1,
    [property: JsonPropertyName("bins_p2")] uint[]? BinsP2,
    [property: JsonPropertyName("min_p0")] float MinP0,
    [property: JsonPropertyName("max_p0")] float MaxP0,
    [property: JsonPropertyName("mean_p0")] float MeanP0,
    [property: JsonPropertyName("under_legal_pct")] float UnderLegalPct,
    [property: JsonPropertyName("over_legal_pct")] float OverLegalPct,
    [property: JsonPropertyName("is_float")] bool IsFloat = false);

public sealed record PlaneSample(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("raw")] double Raw,
    [property: JsonPropertyName("normalized")] double Normalized);

public sealed record PixelSample(
    [property: JsonPropertyName("x")] uint X,
    [property: JsonPropertyName("y")] uint Y,
    [property: JsonPropertyName("color_family")] string ColorFamily,
    [property: JsonPropertyName("bits_per_sample")] uint BitsPerSample,
    [property: JsonPropertyName("is_float")] bool IsFloat,
    [property: JsonPropertyName("planes")] IReadOnlyList<PlaneSample> Planes,
    [property: JsonPropertyName("alpha")] PlaneSample? Alpha);

public sealed record SampleTarget(
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("frame_offset")] int FrameOffset);

public sealed record SampledComparisonFrame(
    [property: JsonPropertyName("frame_number")] uint FrameNumber,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("pict_type")] string? PictType,
    [property: JsonPropertyName("avg_luma")] double AvgLuma);

public sealed record ComparisonFramesSampledResult(
    uint ProbedCount,
    double ElapsedMs,
    IReadOnlyList<SampledComparisonFrame> Frames);

public sealed record DirtyEdgeReport(
    [property: JsonPropertyName("crop")] CropRect Crop,
    [property: JsonPropertyName("dirty_left")] uint DirtyLeft,
    [property: JsonPropertyName("dirty_right")] uint DirtyRight,
    [property: JsonPropertyName("dirty_top")] uint DirtyTop,
    [property: JsonPropertyName("dirty_bottom")] uint DirtyBottom,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("sampled_frames")] uint SampledFrames,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("variable_crop")] bool VariableCrop = false,
    [property: JsonPropertyName("variable_crop_delta")] uint VariableCropDelta = 0,
    [property: JsonPropertyName("variable_crop_frames")] IReadOnlyList<uint>? VariableCropFrames = null,
    [property: JsonPropertyName("interlace_detected")] bool InterlaceDetected = false,
    [property: JsonPropertyName("interlace_recommendation")] string? InterlaceRecommendation = null,
    [property: JsonPropertyName("combing_score")] double CombingScore = 0.0,
    [property: JsonPropertyName("combing_frames")] IReadOnlyList<uint>? CombingFrames = null,
    [property: JsonPropertyName("aliasing_detected")] bool AliasingDetected = false,
    [property: JsonPropertyName("aliasing_score")] uint AliasingScore = 0,
    [property: JsonPropertyName("aliasing_frames")] IReadOnlyList<uint>? AliasingFrames = null);

public sealed record DirtyEdgesScannedResult(
    double ElapsedMs,
    DirtyEdgeReport Report);

public sealed record MarkerFoundResult(
    uint? FrameNumber,
    string? Label,
    uint ScannedFrames,
    double ElapsedMs);

public sealed record ScriptEvalResult(
    double EvalMs,
    IReadOnlyList<OutputDescriptor> Outputs);

public sealed record FrameRenderResult(
    int OutputIndex,
    uint FrameNumber,
    uint Width,
    uint Height,
    bool CacheHit,
    double VsDecodeMs,
    double GpuRenderMs,
    double TotalMs,
    SharedSurfaceInfo? ExternalSurface,
    int? ShmBytesWritten,
    FrameColorProps Color,
    IReadOnlyList<FramePropertyEntry> Properties,
    IReadOnlyList<FramePropertyEntry>? PropertiesA = null,
    FrameColorProps? ColorA = null,
    FrameHistogramData? Histogram = null);

internal sealed record WorkerInitRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("preferred_luid")] int[]? PreferredLuid,
    [property: JsonPropertyName("ui_pid")] uint? UiPid,
    [property: JsonPropertyName("cache_budget_mb")] uint CacheBudgetMb);

internal sealed record WorkerEvalScriptRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("script_path")] string? ScriptPath,
    [property: JsonPropertyName("working_dir")] string? WorkingDir);

internal sealed record WorkerRenderFrameRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("frame_number")] uint FrameNumber,
    [property: JsonPropertyName("view")] RenderViewParams View,
    [property: JsonPropertyName("use_external_surface")] bool UseExternalSurface,
    [property: JsonPropertyName("reset_external_surface")] bool ResetExternalSurface,
    [property: JsonPropertyName("shm_name")] string? ShmName,
    [property: JsonPropertyName("shm_capacity")] int? ShmCapacity,
    [property: JsonPropertyName("include_all_props")] bool IncludeAllProps,
    [property: JsonPropertyName("include_histogram")] bool IncludeHistogram = false);

internal sealed record WorkerPinSnapshotRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("frame_number")] uint FrameNumber,
    [property: JsonPropertyName("view")] RenderViewParams View);

internal sealed record WorkerRenderCompareRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("slot_a_pinned")] bool SlotAPinned,
    [property: JsonPropertyName("output_a")] int OutputA,
    [property: JsonPropertyName("frame_a")] uint FrameA,
    [property: JsonPropertyName("view_a")] RenderViewParams ViewA,
    [property: JsonPropertyName("output_b")] int OutputB,
    [property: JsonPropertyName("frame_b")] uint FrameB,
    [property: JsonPropertyName("view_b")] RenderViewParams ViewB,
    [property: JsonPropertyName("compare")] CompareParams Compare,
    [property: JsonPropertyName("use_external_surface")] bool UseExternalSurface,
    [property: JsonPropertyName("reset_external_surface")] bool ResetExternalSurface,
    [property: JsonPropertyName("shm_name")] string? ShmName,
    [property: JsonPropertyName("shm_capacity")] int? ShmCapacity,
    [property: JsonPropertyName("include_all_props")] bool IncludeAllProps = false,
    [property: JsonPropertyName("include_histogram")] bool IncludeHistogram = false);

internal sealed record WorkerSamplePixelRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("frame_number")] uint FrameNumber,
    [property: JsonPropertyName("x")] uint X,
    [property: JsonPropertyName("y")] uint Y);

internal sealed record WorkerSamplePatchRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("cx")] uint Cx,
    [property: JsonPropertyName("cy")] uint Cy,
    [property: JsonPropertyName("radius")] uint Radius);

internal sealed record WorkerSampleComparePatchesRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("cx")] uint Cx,
    [property: JsonPropertyName("cy")] uint Cy,
    [property: JsonPropertyName("radius")] uint Radius,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("size_align")] string SizeAlign,
    [property: JsonPropertyName("slot_a_pinned")] bool SlotAPinned);

internal sealed record WorkerExportPngRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("frame_number")] uint FrameNumber,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("crop")] CropRect? Crop,
    [property: JsonPropertyName("view")] RenderViewParams? View = null,
    [property: JsonPropertyName("burn_frame_info")] bool BurnFrameInfo = false,
    [property: JsonPropertyName("frame_info_label")] string? FrameInfoLabel = null,
    [property: JsonPropertyName("bit_depth")] string BitDepth = "auto",
    [property: JsonPropertyName("chroma_kernel")] string ChromaKernel = "bicubic",
    [property: JsonPropertyName("error_diffusion_dither")] bool ErrorDiffusionDither = true);

internal sealed record WorkerExportCompositePngRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("path")] string Path);

internal sealed record WorkerAutoCropRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("sample_count")] uint SampleCount);

internal sealed record WorkerScanWorstFramesRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_a")] int OutputA,
    [property: JsonPropertyName("output_b")] int OutputB,
    [property: JsonPropertyName("offset_b")] int OffsetB,
    [property: JsonPropertyName("sample_count")] uint SampleCount,
    [property: JsonPropertyName("top_k")] uint TopK,
    [property: JsonPropertyName("skip_intro_pct")] float SkipIntroPct = 0.0f,
    [property: JsonPropertyName("skip_outro_pct")] float SkipOutroPct = 0.0f,
    [property: JsonPropertyName("metric")] string Metric = "psnr");

internal sealed record WorkerAlignClipsRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_a")] int OutputA,
    [property: JsonPropertyName("output_b")] int OutputB,
    [property: JsonPropertyName("frame_a")] uint FrameA,
    [property: JsonPropertyName("max_temporal_offset")] int MaxTemporalOffset,
    [property: JsonPropertyName("max_spatial_shift")] int MaxSpatialShift);

internal sealed record WorkerSampleComparisonFramesRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("primary_output")] int PrimaryOutput,
    [property: JsonPropertyName("targets")] SampleTarget[] Targets,
    [property: JsonPropertyName("start_frame")] uint StartFrame,
    [property: JsonPropertyName("end_frame")] uint EndFrame,
    [property: JsonPropertyName("normal_count")] uint NormalCount,
    [property: JsonPropertyName("dark_count")] uint DarkCount,
    [property: JsonPropertyName("light_count")] uint LightCount,
    [property: JsonPropertyName("picture_types")] string[] PictureTypes,
    [property: JsonPropertyName("require_same_pict_type")] bool RequireSamePictType,
    [property: JsonPropertyName("skip_combed")] bool SkipCombed,
    [property: JsonPropertyName("seed")] ulong? Seed = null,
    [property: JsonPropertyName("min_spacing")] uint MinSpacing = 0,
    [property: JsonPropertyName("exclude_frames")] uint[]? ExcludeFrames = null,
    [property: JsonPropertyName("time_sync")] bool TimeSync = false,
    [property: JsonPropertyName("pict_type_scope")] string PictTypeScope = "primary",
    [property: JsonPropertyName("motion_count")] uint MotionCount = 0,
    [property: JsonPropertyName("max_i_frame_pct")] byte? MaxIFramePct = null);

internal sealed record WorkerScanDirtyEdgesRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("sample_count")] uint SampleCount,
    [property: JsonPropertyName("max_edge_lines")] uint MaxEdgeLines);

internal sealed record WorkerFindNextMarkerRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("output_index")] int OutputIndex,
    [property: JsonPropertyName("start_frame")] uint StartFrame,
    [property: JsonPropertyName("direction")] int Direction,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("max_scan")] uint MaxScan);

internal sealed record WorkerIntrospectPluginsRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId);

internal sealed record WorkerDiagnoseScriptRequest(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("filename")] string? Filename);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkerInitRequest))]
[JsonSerializable(typeof(WorkerEvalScriptRequest))]
[JsonSerializable(typeof(WorkerRenderFrameRequest))]
[JsonSerializable(typeof(WorkerPinSnapshotRequest))]
[JsonSerializable(typeof(WorkerRenderCompareRequest))]
[JsonSerializable(typeof(WorkerSamplePixelRequest))]
[JsonSerializable(typeof(WorkerSamplePatchRequest))]
[JsonSerializable(typeof(WorkerSampleComparePatchesRequest))]
[JsonSerializable(typeof(WorkerExportPngRequest))]
[JsonSerializable(typeof(WorkerExportCompositePngRequest))]
[JsonSerializable(typeof(WorkerAutoCropRequest))]
[JsonSerializable(typeof(WorkerScanWorstFramesRequest))]
[JsonSerializable(typeof(WorkerAlignClipsRequest))]
[JsonSerializable(typeof(WorkerSampleComparisonFramesRequest))]
[JsonSerializable(typeof(WorkerScanDirtyEdgesRequest))]
[JsonSerializable(typeof(WorkerFindNextMarkerRequest))]
[JsonSerializable(typeof(WorkerIntrospectPluginsRequest))]
[JsonSerializable(typeof(WorkerDiagnoseScriptRequest))]
[JsonSerializable(typeof(CropRect))]
[JsonSerializable(typeof(DirtyEdgeReport))]
[JsonSerializable(typeof(SampleTarget[]))]
[JsonSerializable(typeof(SampledComparisonFrame[]))]
[JsonSerializable(typeof(OutputDescriptor[]))]
[JsonSerializable(typeof(SharedSurfaceInfo))]
[JsonSerializable(typeof(FrameColorProps))]
[JsonSerializable(typeof(FramePropertyEntry[]))]
[JsonSerializable(typeof(FrameHistogramData))]
[JsonSerializable(typeof(PixelSample))]
[JsonSerializable(typeof(PluginDescriptor[]))]
[JsonSerializable(typeof(WorstFrameEntry[]))]
[JsonSerializable(typeof(ScriptDiagnostic[]))]
internal sealed partial class WorkerJsonContext : JsonSerializerContext;
