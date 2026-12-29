using System.Text.Json;
using System.Text.Json.Serialization;

namespace VSScope.Core;

public sealed record UserSnippet(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("output_variable")] string? OutputVariable = null,
    [property: JsonPropertyName("import_line")] string? ImportLine = null,
    [property: JsonPropertyName("is_pinned")] bool IsPinned = false,
    [property: JsonPropertyName("category")] string? Category = null,
    [property: JsonPropertyName("name_zh")] string? NameZh = null,
    [property: JsonPropertyName("required_plugins")] string[]? RequiredPlugins = null,
    [property: JsonPropertyName("guide_zh")] string? GuideZh = null,
    [property: JsonPropertyName("guide_en")] string? GuideEn = null);

public sealed record UserScriptTemplate(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("is_pinned")] bool IsPinned = false);

public sealed record UserLibraryDocument(
    [property: JsonPropertyName("snippets")] IReadOnlyList<UserSnippet> Snippets,
    [property: JsonPropertyName("script_templates")] IReadOnlyList<UserScriptTemplate> ScriptTemplates)
{
    public static UserLibraryDocument Empty { get; } = new([], []);
}

internal sealed record FlowEncodeLegacySnippet(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("outputVariable")] string? OutputVariable = null,
    [property: JsonPropertyName("importLine")] string? ImportLine = null,
    [property: JsonPropertyName("isPinned")] bool IsPinned = false);

internal sealed record FlowEncodeLegacyTemplate(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("isPinned")] bool IsPinned = false);

internal sealed record FlowEncodeLegacyLibraryDocument(
    [property: JsonPropertyName("snippets")] IReadOnlyList<FlowEncodeLegacySnippet>? Snippets,
    [property: JsonPropertyName("scriptTemplates")] IReadOnlyList<FlowEncodeLegacyTemplate>? ScriptTemplates);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(UserLibraryDocument))]
[JsonSerializable(typeof(FlowEncodeLegacyLibraryDocument))]
internal sealed partial class UserLibraryJsonContext : JsonSerializerContext;

public static class UserLibraryStore
{
    public static IReadOnlyList<UserSnippet> BuiltInSnippets { get; } =
    [
        // Source Loaders
        new("builtin-src-bs", "BestSource (bs.VideoSource · Containers)", "{target} = core.bs.VideoSource(r\"video.mkv\", cachemode=3, showprogress=True)", "src", null, false, "Source", "BestSource (bs.VideoSource · 容器首选)", ["bs"],
            "容器源帧精确解码（MKV/MP4/M2TS）；cachemode=3 持久化索引；裸流（.avc/.hevc 等）缺少容器寻道表，应改用 L-SMASH 或先封装 MKV",
            "Frame-accurate decoder for containers (MKV/MP4/M2TS); cachemode=3 persists index. Use L-SMASH or remux to MKV for raw elementary streams (.avc/.hevc)"),
        new("builtin-src-ffms2", "FFMS2 (ffms2.Source · Compare)", "{target} = core.ffms2.Source(r\"video.mkv\")", "src", null, false, "Source", "FFMS2 (ffms2.Source · 对比推荐)", ["ffms2"],
            "常规容器快速解码（MKV/MP4），适合画质对比；cache=False 禁用 .ffindex 落盘；M2TS 与裸流建议改用 L-SMASH 或 BestSource",
            "Fast decoder for MKV/MP4 comparison; cache=False disables .ffindex; prefer L-SMASH or BestSource for M2TS and raw streams"),
        new("builtin-src-lsmas", "L-SMASH (lsmas.LWLibavSource · Raw/General)", "{target} = core.lsmas.LWLibavSource(r\"video.mkv\")", "src", null, false, "Source", "L-SMASH (lsmas.LWLibavSource · 裸流首选)", ["lsmas"],
            "裸流（.avc/.264/.hevc/.265）与通用容器解码；.lwi 记录精确字节偏移，支持高速随机寻道；VFR 源可指定 fpsnum/fpsden 强制 CFR",
            "Elementary stream (.avc/.264/.hevc/.265) & general decoder; .lwi indexes exact byte offsets for fast random seek; set fpsnum/fpsden for VFR"),
        new("builtin-src-d2v", "DVD Source (d2v.Source)", "{target} = core.d2v.Source(r\"VTS_01_1.d2v\")", "src", null, false, "Source", "DVD 源 (d2v.Source)", ["d2v"],
            "MPEG-2 / DVD 索引源（需 DGIndex 预生成 .d2v）；交错源通常后接 IVTC 或 QTempGaussMC",
            "MPEG-2/DVD index loader (.d2v via DGIndex); typically followed by IVTC or QTempGaussMC"),
        new("builtin-src-dgi", "DGDecNV (dgdecodenv.DGSource)", "{target} = core.dgdecodenv.DGSource(r\"video.dgi\")", "src", null, false, "Source", "DGDecNV 硬件解码源 (dgdecodenv.DGSource)", ["dgdecodenv"],
            "NVIDIA 硬件解码源（需预生成 .dgi 索引），支持 AVC/HEVC/MPEG-2/VC-1",
            "NVIDIA hardware decoder (requires pre-indexed .dgi); supports AVC/HEVC/MPEG-2/VC-1"),

        // Crop, Border Fix, Resize & Bit-Depth (Doom9 / JET Standard)
        new("builtin-crop", "Crop (std.Crop)", "{target} = core.std.Crop({var}, top=0, bottom=0, left=0, right=0)", "cropped", null, false, "Geometry", "相对裁切 (std.Crop)", ["std"],
            "按像素裁切四边；YUV 4:2:0 须保持偶数（mod2），奇数残边配合 FillBorders / bbmod 处理",
            "Pixel-based border crop; maintain mod2 for 4:2:0 chroma; repair 1px remnants via FillBorders/bbmod"),
        new("builtin-fb-zresize", "1px Dirty Edge Fix (FillBorders + awf.zresize)", "_fb = {var}.fb.FillBorders(top=1, bottom=1, mode=\"fillmargins\")\n{target} = {alias}.zresize(_fb, top=1, bottom=1)", "resized", "import awsmfunc as awf", false, "Geometry", "1px 脏边修复 + 缩放还原 (FillBorders + awf.zresize)", ["fb"],
            "1px 残边修复：FillBorders(fillmargins) 复制邻行像素，再经 zresize 裁切并还原目标分辨率",
            "1px dirty-edge repair: FillBorders(fillmargins) mirrors adjacent line, then zresize crops and restores resolution"),
        new("builtin-rektlvls", "Multi-Edge Luma Fix (rekt.rektlvls)", "{target} = rektlvls({var}, rownum=[0, 1078, 1079], rowval=[6, -1, 6])", "fix", "from rekt import rektlvls", false, "Geometry", "边缘亮度校正 (rekt.rektlvls)", null,
            "逐行/列亮度校正：rownum/colnum 为 0 起始索引，rowval/colval 对应有符号亮度偏移（正增亮/负压暗）",
            "Per-row/column luma adjustment: 0-based rownum/colnum indices with signed rowval/colval offsets"),
        new("builtin-bbmod", "BalanceBorders Edge Fix (awsmfunc.bbmod)", "{target} = {alias}.bbmod({var}, top=2, bottom=2, left=0, right=0, thresh=128, blur=20)", "fixed", "import awsmfunc as awf", false, "Geometry", "边缘均衡修复 (awsmfunc.bbmod)", ["std"],
            "边缘亮度/色度均衡：指定各边修复像素数；thresh 限制最大修正幅度，blur 控制过渡平滑度",
            "Edge luma/chroma balancing: lines per side; thresh caps correction range, blur controls transition smoothness"),
        new("builtin-edgefix", "EdgeFixer (edgefixer.Continuity)", "{target} = core.edgefixer.Continuity({var}, left=2, top=2, right=2, bottom=2)", "fixed", null, false, "Geometry", "连续性修边 (edgefixer.Continuity)", ["edgefixer"],
            "不改变分辨率的连续性修边；参数为各边修复行数，可选 radius 限制参考跨度",
            "Resolution-preserving continuity edge repair; pixels per side, optional radius caps reference span"),
        new("builtin-resize-hermite", "Downscale Linear Hermite (Auto AR)", "{target} = Hermite(linear=True).scale({var}, 1280, get_h(1280, {var}))", "resized", "from vstools import get_h\nfrom vskernels import Hermite", false, "Geometry", "线性光降采样 (Hermite + get_h)", ["resize"],
            "无振铃线性光降采样；1280 可改为 1920（4K→1080p），4:3 可改用 get_w(720, clip)；需确保 _Transfer 属性有效",
            "Zero-ringing linear-light downscale; use 1920 for 4K->1080p or get_w(720, clip) for 4:3; requires valid _Transfer prop"),
        new("builtin-upscale-ewalanczos", "Upscale Align (EwaLanczosSharp)", "{target} = EwaLanczosSharp().scale({var}, 3840, get_h(3840, {var}), antiring=0.6, sigmoid=True)", "upscaled", "from vstools import get_h\nfrom vskernels import EwaLanczosSharp", false, "Geometry", "高质量放大 / 跨分辨率对齐 (EwaLanczosSharp)", ["placebo"],
            "高质量放大与跨分辨率对比对齐（如 1080p→4K）：libplacebo EWA Lanczos Sharp + antiring=0.6 + sigmoid=True",
            "High-quality upscale & cross-resolution alignment (e.g. 1080p->4K) via libplacebo EwaLanczosSharp + antiring + sigmoid"),
        new("builtin-chroma-444", "Chroma Upsample to YUV444P16 (vskernels.Catrom)", "{target} = Catrom().resample({var}, vs.YUV444P16)", "yuv444", "from vskernels import Catrom", false, "Geometry", "色度上采样至 YUV444P16 (Catrom)", ["resize"],
            "将 4:2:0 / 4:2:2 色度上采样至 YUV444P16（Catmull-Rom 低振铃，遵循帧内 _ChromaLocation 属性）",
            "Upsample 4:2:0/4:2:2 chroma to YUV444P16 using Catmull-Rom (respects _ChromaLocation)"),
        new("builtin-resize-720", "Downscale 720p (awsmfunc.zresize)", "{target} = {alias}.zresize({var}, preset=720)", "resized", "import awsmfunc as awf", false, "Geometry", "保比例降采样 720p (awf.zresize)", ["resize"],
            "awsmfunc 720p 预设降采样（自动 mod2 对齐）；高精度降采样优先选用 Hermite(linear=True)",
            "awsmfunc 720p preset downscale (auto mod2); prefer Hermite(linear=True) for reference-grade downscaling"),
        new("builtin-resize-1080", "Downscale 1080p (awsmfunc.zresize)", "{target} = {alias}.zresize({var}, preset=1080)", "resized", "import awsmfunc as awf", false, "Geometry", "保比例降采样 1080p (awf.zresize)", ["resize"],
            "awsmfunc 1080p 预设降采样（自动 mod2 对齐）；高精度降采样优先选用 Hermite(linear=True)",
            "awsmfunc 1080p preset downscale (auto mod2); prefer Hermite(linear=True) for reference-grade downscaling"),
        new("builtin-depth-16", "Promote to 16-bit (depth NONE)", "{target} = depth({var}, 16, dither_type=DitherType.NONE)", "src16", "from vstools import DitherType, depth", false, "Geometry", "升 16-bit (depth, DitherType.NONE)", ["resize"],
            "滤镜链前升位深至 16-bit 以降低量化舍入误差；升位深无需抖动（DitherType.NONE）",
            "Promote to 16-bit prior to filtering to minimize rounding loss; up-conversion uses DitherType.NONE"),
        new("builtin-dither-10", "Dither to 10-bit (depth ERROR_DIFFUSION)", "{target} = depth({var}, 10, dither_type=DitherType.ERROR_DIFFUSION)", "out10", "from vstools import DitherType, depth", false, "Geometry", "降 10-bit (depth, ERROR_DIFFUSION)", ["resize"],
            "x265 / SVT-AV1 10-bit 输出降位深，启用误差扩散抖动（ERROR_DIFFUSION）抑制量化色带",
            "Down-convert to 10-bit for x265/SVT-AV1 with error-diffusion dithering to suppress banding"),
        new("builtin-dither-8", "Dither to 8-bit (depth ERROR_DIFFUSION)", "{target} = depth({var}, 8, dither_type=DitherType.ERROR_DIFFUSION)", "out8", "from vstools import DitherType, depth", false, "Geometry", "降 8-bit (depth, ERROR_DIFFUSION)", ["resize"],
            "x264 8-bit 输出降位深，启用误差扩散抖动（ERROR_DIFFUSION）抑制量化色带",
            "Down-convert to 8-bit for x264 with error-diffusion dithering to suppress banding"),

        // Denoise, Deband, Dehalo & Grain (Doom9 / JET Standard)
        new("builtin-denoise-nlm-light", "Light Denoise (vsdenoise.nl_means)", "{target} = nl_means({var}, h=0.8, tr=1)", "nr16", "from vsdenoise import nl_means", false, "Denoise & Deband", "轻度降噪 (nl_means)", null,
            "NLMeans 轻度降噪（自动后端）：h 为强度（0.4~1.2），tr 为时域半径（0 为纯空域），planes=[1, 2] 仅去色噪",
            "Light NLMeans denoise (auto backend): h=strength (0.4-1.2), tr=temporal radius (0=spatial), planes=[1, 2] for chroma-only"),
        new("builtin-denoise-nlm-strong", "Spatial Denoise (nl_means BISQUARE_HR)", "{target} = nl_means({var}, h=2.0, tr=0, wmode=nl_means.WeightMode.BISQUARE_HR)", "nr16", "from vsdenoise import nl_means", false, "Denoise & Deband", "中强空域降噪 (nl_means BISQUARE_HR)", null,
            "保边空域 NLMeans（BISQUARE_HR 权重）：h 控制强度；重度胶片噪点建议改用 mc_degrain 或 bm3d",
            "Edge-preserving spatial NLMeans (BISQUARE_HR): h controls strength; prefer mc_degrain or bm3d for heavy film grain"),
        new("builtin-denoise-mv", "Denoise MC (vsdenoise.mc_degrain + DFTTest)", "{target} = mc_degrain({var}, prefilter=Prefilter.DFTTEST, preset=MVToolsPreset.HQ_SAD, thsad=120, tr=2)", "denoised", "from vsdenoise import MVToolsPreset, Prefilter, mc_degrain", false, "Denoise & Deband", "运动补偿降噪 (mc_degrain + DFTTest)", null,
            "MVTools 运动补偿降噪：thsad 控制强度（80~200），tr 为时域半径（1~3）；提速可换 Prefilter.MINBLUR",
            "Motion-compensated denoise: thsad=strength (80-200), tr=temporal radius (1-3); use Prefilter.MINBLUR for speed"),
        new("builtin-denoise-bm3d", "Denoise BM3D (vsdenoise.bm3d · 32-bit)", "{target} = depth(bm3d(depth({var}, 32), sigma=1.2, tr=2), {var})", "denoised", "from vstools import depth\nfrom vsdenoise import bm3d", false, "Denoise & Deband", "BM3D 降噪 (自动 32-bit 浮点)", null,
            "BM3D 频域协同降噪（自动 32-bit 浮点往返）：sigma 强度（0.6~2.5 或 [Y, U, V]），tr 时域半径（1~2）",
            "BM3D denoise (auto 32-bit float round-trip): sigma=strength (0.6-2.5 or [Y, U, V]), tr=temporal radius (1-2)"),
        new("builtin-denoise-dft", "Denoise DFTTest (vsdenoise.DFTTest)", "{target} = DFTTest(sloc={0.0: 2.0, 1.0: 2.0}, tr=1).denoise({var})", "denoised", "from vsdenoise import DFTTest", false, "Denoise & Deband", "频域降噪 (vsdenoise.DFTTest)", null,
            "离散傅里叶频域降噪：sloc 按频率 0.0（低频）~1.0（高频）映射滤波强度，tr 为时域半径（0~2）",
            "DFT frequency-domain denoise: sloc maps frequency 0.0 (low) to 1.0 (high) -> sigma, tr=temporal radius (0-2)"),
        new("builtin-deband", "Deband (vsdeband.f3k_deband)", "{target} = f3k_deband({var}, radius=16, thr=[144, 96, 96], grain=0)", "dbed", "from vsdeband import f3k_deband", false, "Denoise & Deband", "经典去色带 (f3k_deband / vszip.Deband)", ["vszip"],
            "vszip.Deband 去色带：radius 搜索半径（12~24），thr=[Y, U, V] 为 16-bit 标度阈值（144≈f3kdb 36），grain 控制后置颗粒",
            "vszip.Deband: radius (12-24), 16-bit scaled thr=[Y, U, V] (144≈legacy f3kdb 36), optional post-grain"),
        new("builtin-deband-masked", "Masked Deband (placebo_deband + detail_mask_neo)", "_dmask = detail_mask_neo({var}, sigma=5.0, detail_brz=0.005, lines_brz=0.08)\n_debanded = placebo_deband({var}, radius=16, thr=2.5, iterations=2, grain=4)\n{target} = core.std.MaskedMerge(_debanded, {var}, _dmask)", "dbed", "from vsdeband import placebo_deband\nfrom vsmasktools import detail_mask_neo", false, "Denoise & Deband", "细节遮罩去色带 (placebo_deband + detail_mask_neo)", ["placebo"],
            "细节保护去色带：detail_brz/lines_brz 越低纹理保护越强；thr（2.0~4.0）与 iterations（1~4）控制去色带强度",
            "Detail-masked deband: lower detail_brz/lines_brz increases texture protection; thr (2.0-4.0) & iterations (1-4)"),
        new("builtin-deband-placebo", "Deband (vsdeband.placebo_deband)", "{target} = placebo_deband({var}, radius=16, thr=2.5, iterations=2, grain=4)", "dbed", "from vsdeband import placebo_deband", false, "Denoise & Deband", "GPU 去色带 (placebo_deband)", ["placebo"],
            "libplacebo 去色带：radius（12~24）、thr（2.0~4.0）、iterations（1~4）；外接 Grainer 时置 grain=0",
            "libplacebo deband: radius (12-24), thr (2.0-4.0), iterations (1-4); set grain=0 when using external Grainer"),
        new("builtin-deband-mpv", "Deband mpv-Matched (placebo.Deband)", "{target} = core.placebo.Deband({var}, planes=1 | 2 | 4, threshold=48 / 16.384, grain=32 / 8.192)", "dbed", null, false, "Denoise & Deband", "对齐 mpv 默认去色带 (placebo.Deband)", ["placebo"],
            "复现 mpv 默认去色带参数（观感模拟）；原盘 vs 压制色带质检阶段不应启用",
            "Replicates mpv default deband parameters for playback simulation; disable during source-vs-encode banding QC"),
        new("builtin-limitfilter", "LimitFilter (vszip.LimitFilter)", "{target} = core.vszip.LimitFilter({var}, ref, dark_thr=0.4, bright_thr=0.4, elast=1.8, planes=[0, 1, 2])", "limited", null, false, "Denoise & Deband", "限幅保护 (vszip.LimitFilter)", ["vszip"],
            "相对参考帧 ref 限制滤波改动幅度：dark_thr/bright_thr 越小越保守（0.3~1.0），elast 控制软限幅弹性",
            "Clamps filter delta against reference clip ref: smaller dark_thr/bright_thr (0.3-1.0) is stricter, elast sets soft-knee"),
        new("builtin-dehalo", "Dehalo (vsdehalo.fine_dehalo)", "{target} = fine_dehalo({var}, rx=2, brightstr=0.75, darkstr=0.0)", "dehalo", "from vsdehalo import fine_dehalo", false, "Denoise & Deband", "去光晕 (vsdehalo.fine_dehalo)", null,
            "精细去光晕：rx/ry 光晕半径（2~3），brightstr 亮边抑制（0.5~1.0），darkstr 暗边抑制（默认 0 以保护暗线）",
            "Fine halo removal: rx/ry radius (2-3), brightstr (0.5-1.0) for bright halos, darkstr (0 default) for dark halos"),
        new("builtin-dering", "Dering (vsdehalo.hq_dering)", "{target} = hq_dering({var}, mrad=1, dark_thr=8, bright_thr=4)", "dering", "from vsdehalo import hq_dering", false, "Denoise & Deband", "去振铃 (vsdehalo.hq_dering)", null,
            "边缘去振铃：mrad 遮罩半径（1~2），dark_thr/bright_thr 限制暗/亮修正上限；强振铃可传 smooth=Prefilter.BILATERAL",
            "Edge deringing: mrad mask radius (1-2), dark_thr/bright_thr cap delta; pass smooth=Prefilter.BILATERAL for strong ringing"),
        new("builtin-grain-simplex", "Dynamic Grain (Grainer.FBM_SIMPLEX)", "{target} = Grainer.FBM_SIMPLEX({var}, strength=(1.5, 0.0), size=1.2, static=False)", "grained", "from vsdeband import Grainer", false, "Denoise & Deband", "动态颗粒 (Grainer.FBM_SIMPLEX)", ["noise"],
            "FBM Simplex 动态颗粒（抑制编码后色带复现）：strength=(Y, C)，size 粒径（1.0~1.6），static=False 为时域动态颗粒",
            "FBM Simplex grain to prevent post-encode banding: strength=(luma, chroma), size (1.0-1.6), static=False for temporal grain"),
        new("builtin-sharpen-cas", "Sharpen (cas.CAS)", "{target} = core.cas.CAS({var}, sharpness=0.35)", "sharpened", null, false, "Denoise & Deband", "对比度自适应锐化 (cas.CAS)", ["cas"],
            "Contrast Adaptive Sharpening：sharpness 取值 0.0~1.0（常用 0.2~0.5），过高易放大噪点与振铃",
            "Contrast Adaptive Sharpening: sharpness 0.0-1.0 (0.2-0.5 typical); high values amplify noise and ringing"),

        // AA, Deinterlace, IVTC & Mask (Doom9 / JET Standard)
        new("builtin-aa-nnedi3", "Based AA (vsaa.based_aa + NNEDI3)", "{target} = based_aa({var}, rfactor=2.0, supersampler=NNEDI3(), antialiaser=NNEDI3())", "aa", "from vsaa import NNEDI3, based_aa", false, "AA / IVTC / Mask", "边缘遮罩抗锯齿 (based_aa + NNEDI3)", null,
            "边缘遮罩抗锯齿：rfactor 超采倍率（1.5~2.0），mask_thr（默认 60）越低覆盖越广；显式指定 NNEDI3 避免下载 ONNX 模型",
            "Edge-masked AA: rfactor (1.5-2.0), lower mask_thr (default 60) widens mask; explicit NNEDI3 avoids ONNX download"),
        new("builtin-aa-eedi3", "Based AA Strong (vsaa.based_aa + EEDI3)", "{target} = based_aa({var}, rfactor=2.0, supersampler=NNEDI3(), antialiaser=EEDI3())", "aa", "from vsaa import EEDI3, NNEDI3, based_aa", false, "AA / IVTC / Mask", "强效边缘导向抗锯齿 (based_aa + EEDI3)", null,
            "NNEDI3 超采 + EEDI3 边缘导向插值，针对重度斜线锯齿；rfactor（1.5~2.0）权衡速度与精度",
            "NNEDI3 supersampling + EEDI3 edge-directed AA for severe aliasing; tune rfactor (1.5-2.0) for speed vs quality"),
        new("builtin-aa-light", "Luma AA Blend (NNEDI3 + Merge 0.5)", "_aa = NNEDI3(nns=3, qual=2).antialias({var}.std.SetFieldBased(0), planes=[0])\n{target} = core.std.Merge({var}, _aa, weight=0.5)", "aa", "from vsaa import NNEDI3", false, "AA / IVTC / Mask", "亮度轻度抗锯齿 (NNEDI3 + Merge)", null,
            "单 Y 平面轻度抗锯齿：nns=3/qual=2 兼顾平滑度，weight（0.3~0.6）控制混合比例",
            "Luma-only light AA: nns=3/qual=2; tune Merge weight (0.3-0.6) to preserve line sharpness"),
        new("builtin-mask-detail", "Detail Mask Merge (vsmasktools.detail_mask_neo)", "_dmask = detail_mask_neo({var}, sigma=5.0, detail_brz=0.005, lines_brz=0.08)\n{target} = core.std.MaskedMerge(flt, {var}, _dmask)", "merged", "from vsmasktools import detail_mask_neo", false, "AA / IVTC / Mask", "细节保护遮罩融合 (detail_mask_neo)", ["std"],
            "纹理与线条保护遮罩：flt 为滤波后节点；detail_brz/lines_brz 越低保留越多高频细节，sigma 控制预平滑",
            "Detail/lineart protection mask: flt=filtered clip; lower detail_brz/lines_brz preserves more detail, sigma=presmooth"),
        new("builtin-deint-qtgmc", "Deinterlace HQ (vsdeinterlace.QTempGaussMC)", "{target} = QTempGaussMC().deinterlace({var}.std.SetFieldBased(2), tff=True)", "deint", "from vsdeinterlace import QTempGaussMC", false, "AA / IVTC / Mask", "高精度反交错 (QTempGaussMC)", null,
            "QTGMC 运动补偿反交错：SetFieldBased(2)+tff=True 顶场优先（BFF 改 1/False）；默认 Bob 双倍帧率，单倍帧率后接 [::2]",
            "QTempGaussMC deinterlace: SetFieldBased(2)+tff=True for TFF (1/False for BFF); Bob double-rate by default (append [::2] for single-rate)"),
        new("builtin-deint-bwdif", "Deinterlace Fast (vsaa.BWDIF)", "{target} = BWDIF(tff=True, double_rate=False).deinterlace({var})", "deint", "from vsaa import BWDIF", false, "AA / IVTC / Mask", "快速反交错 (vsaa.BWDIF)", ["bwdif"],
            "运动自适应反交错：tff=True 顶场优先，double_rate=False 维持原帧率 / True 输出 Bob 双倍帧率",
            "Motion-adaptive BWDIF deinterlace: tff=True (TFF), double_rate=False (single-rate) / True (Bob)"),
        new("builtin-ivtc-vivtc", "IVTC (vsdeinterlace vfm + vdecimate)", "{target} = vdecimate(vfm({var}, tff=True))", "ivtc", "from vsdeinterlace import vdecimate, vfm", false, "AA / IVTC / Mask", "反胶片过带 IVTC (vfm + vdecimate)", ["vivtc"],
            "3:2 Pull-down 反胶片过带（29.97i→23.976p）：tff=True 顶场优先；残留梳状伪影可调 vfm 的 cthresh/mi",
            "3:2 pulldown IVTC (29.97i->23.976p): tff=True (TFF); adjust vfm cthresh/mi for residual combing"),

        // Color Props & Utilities
        new("builtin-select-every", "CRF Sample (awf.SelectRangeEvery)", "{target} = {alias}.SelectRangeEvery({var}, every=3000, length=50, offset=[5000, 5000])", "sample", "import awsmfunc as awf", false, "Color & Utility", "CRF 分段采样 (awf.SelectRangeEvery)", ["std"],
            "码率试压分段采样：every 间隔、length 段长（UHD 常用 200~300）、offset=[首跳帧, 尾跳帧]；正式压制前须移除",
            "CRF test sampling: every=interval, length=slice frames (200-300 for UHD), offset=[head, tail]; remove before final encode"),
        new("builtin-replace-ranges", "Replace Ranges (vstools.replace_ranges)", "{target} = replace_ranges({var}, flt, [(0, 100)], exclusive=False)", "ranged", "from vstools import replace_ranges", false, "Color & Utility", "帧区间替换 (replace_ranges)", null,
            "按帧段替换滤镜节点 flt：[(start, end), ...]；exclusive=False 表示闭区间含尾帧",
            "Per-range clip replacement with flt: [(start, end), ...]; exclusive=False makes end frame inclusive"),
        new("builtin-props-typed", "Tag Color Props (vstools Enums)", "{target} = core.std.SetFrameProps({var}, _Matrix=Matrix.BT709, _Transfer=Transfer.BT709, _Primaries=Primaries.BT709, _Range=ColorRange.LIMITED)", "tagged", "from vstools import ColorRange, Matrix, Primaries, Transfer", false, "Color & Utility", "强类型色彩属性标记 (vstools 枚举)", ["std"],
            "以 vstools H.273 枚举显式标记色彩元数据；HDR10 替换为 BT2020_NC / ST2084 / BT2020",
            "Tag H.273 color props via vstools enums; use BT2020_NC / ST2084 / BT2020 for HDR10"),
        new("builtin-props-709", "Tag BT.709 SDR Props (Raw Ints)", "{target} = core.std.SetFrameProps({var}, _Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)", "tagged", null, false, "Color & Utility", "标记 BT.709 SDR 属性 (零依赖整数)", ["std"],
            "零依赖 H.273 整数标记（BT.709）：_Range=0 Limited / 1 Full，_ChromaLocation=0 (Left)",
            "Zero-dependency H.273 integer BT.709 metadata: _Range=0 Limited / 1 Full, _ChromaLocation=0 (Left)"),
        new("builtin-props-hdr10", "Tag BT.2020 HDR10 PQ Props", "{target} = core.std.SetFrameProps({var}, _Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2)", "hdr", null, false, "Color & Utility", "标记 BT.2020 HDR10 PQ 属性", ["std"],
            "H.273 HDR10 元数据：9=BT.2020，_Transfer=16 (PQ) / 18 (HLG)，_Range=0 Limited，_ChromaLocation=2 (Top-Left)",
            "H.273 HDR10 metadata: 9=BT.2020, _Transfer=16 (PQ) / 18 (HLG), _Range=0 Limited, _ChromaLocation=2 (Top-Left)"),
        new("builtin-scxvid", "Scene Change Detect (scxvid.Scxvid)", "{target} = core.scxvid.Scxvid({var})", "sc", null, false, "Color & Utility", "场景切点检测 (scxvid.Scxvid)", ["scxvid"],
            "需 YUV420P8 输入；写入 _SceneChangePrev=1 帧属性，用于预览切点跳转或分段编码",
            "Requires YUV420P8 input; attaches _SceneChangePrev=1 frame property for scene navigation or segmented encoding"),
        new("builtin-masked-merge", "MaskedMerge (Clip + Mask)", "{target} = core.std.MaskedMerge({var}, flt, mask)", "merged", null, false, "Color & Utility", "遮罩混合 (std.MaskedMerge)", ["std"],
            "按 mask 权重混合原片与 flt（亮处取 flt、暗处保留原片）；first_plane=True 以单通道遮罩作用于全平面",
            "Blends base clip with flt via mask (white=flt, black=base); first_plane=True applies luma mask to all planes")
    ];

    public static IReadOnlyList<string> GetMissingPlugins(UserSnippet snippet, IReadOnlySet<string> loadedNamespaces)
    {
        if (snippet.RequiredPlugins is null || snippet.RequiredPlugins.Length == 0 || loadedNamespaces.Count == 0)
        {
            return [];
        }
        return snippet.RequiredPlugins.Where(ns => !loadedNamespaces.Contains(ns)).ToArray();
    }

    private static readonly Lock SaveSync = new();

    public static string GetDefaultPath() => Path.Combine(AppSettingsStore.GetConfigDirectory(), "user_library.json");

    public static string? GetFlowEncodeLegacyPath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) return null;
        return Path.Combine(localAppData, "FlowEncode", "data", "vapoursynth-user-library.json");
    }

    public static UserLibraryDocument Load(string? filePath = null)
    {
        lock (SaveSync)
        {
            return LoadCore(filePath);
        }
    }

    /// <summary>
    /// Imports snippets and script templates from a FlowEncode camelCase `vapoursynth-user-library.json` file
    /// into VSScope's snake_case `user_library.json` (merging without overwriting existing VSScope items).
    /// </summary>
    public static int TryMigrateFromFlowEncode(string feLibraryPath, string? targetFilePath = null)
    {
        lock (SaveSync)
        {
            var imported = LoadFlowEncodeLegacyFile(feLibraryPath);
            if (imported.Snippets.Count == 0 && imported.ScriptTemplates.Count == 0)
            {
                return 0;
            }

            var targetPath = targetFilePath ?? GetDefaultPath();
            var existing = File.Exists(targetPath) ? LoadExistingNativeFile(targetPath) : UserLibraryDocument.Empty;

            var snippets = existing.Snippets.ToList();
            var seenSnippetIds = new HashSet<string>(snippets.Select(static s => s.Id), StringComparer.Ordinal);
            var seenSnippetNames = new HashSet<string>(snippets.Select(static s => s.Name), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var s in imported.Snippets)
            {
                if (seenSnippetIds.Contains(s.Id) || seenSnippetNames.Contains(s.Name)) continue;
                snippets.Add(s);
                seenSnippetIds.Add(s.Id);
                seenSnippetNames.Add(s.Name);
                added++;
            }

            var templates = existing.ScriptTemplates.ToList();
            var seenTplIds = new HashSet<string>(templates.Select(static t => t.Id), StringComparer.Ordinal);
            var seenTplNames = new HashSet<string>(templates.Select(static t => t.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var t in imported.ScriptTemplates)
            {
                if (seenTplIds.Contains(t.Id) || seenTplNames.Contains(t.Name)) continue;
                templates.Add(t);
                seenTplIds.Add(t.Id);
                seenTplNames.Add(t.Name);
                added++;
            }

            if (added > 0 || !File.Exists(targetPath))
            {
                SaveCore(new UserLibraryDocument(SortSnippets(snippets), SortTemplates(templates)), targetPath);
            }
            return added;
        }
    }

    private static UserLibraryDocument LoadCore(string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return UserLibraryDocument.Empty;
        }

        if (!File.Exists(path))
        {
            if (filePath is null && GetFlowEncodeLegacyPath() is { } fePath && File.Exists(fePath))
            {
                var migrated = LoadFlowEncodeLegacyFile(fePath);
                if (migrated.Snippets.Count > 0 || migrated.ScriptTemplates.Count > 0)
                {
                    try { SaveCore(migrated, path); } catch { }
                    return migrated;
                }
            }
            return UserLibraryDocument.Empty;
        }

        return LoadExistingNativeFile(path);
    }

    private static UserLibraryDocument LoadExistingNativeFile(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize(json, UserLibraryJsonContext.Default.UserLibraryDocument);
            if (parsed is null) return UserLibraryDocument.Empty;

            var snippets = SortSnippets((parsed.Snippets ?? [])
                .Where(static s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Code))
                .Select(static s => s with
                {
                    Id = string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N") : s.Id.Trim(),
                    Name = s.Name.Trim(),
                    Code = s.Code.ReplaceLineEndings("\n").Trim('\n'),
                    OutputVariable = SmartScriptEditor.IsValidIdentifier(s.OutputVariable) ? s.OutputVariable!.Trim() : null,
                    ImportLine = string.IsNullOrWhiteSpace(s.ImportLine) ? null : s.ImportLine.Trim()
                }));

            var templates = SortTemplates((parsed.ScriptTemplates ?? [])
                .Where(static t => !string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(t.Content))
                .Select(static t => t with
                {
                    Id = string.IsNullOrWhiteSpace(t.Id) ? Guid.NewGuid().ToString("N") : t.Id.Trim(),
                    Name = t.Name.Trim(),
                    Content = t.Content.ReplaceLineEndings("\n")
                }));

            return new UserLibraryDocument(snippets, templates);
        }
        catch
        {
            return UserLibraryDocument.Empty;
        }
    }

    private static UserLibraryDocument LoadFlowEncodeLegacyFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return UserLibraryDocument.Empty;
        }
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize(json, UserLibraryJsonContext.Default.FlowEncodeLegacyLibraryDocument);
            if (parsed is null) return UserLibraryDocument.Empty;

            var snippets = SortSnippets((parsed.Snippets ?? [])
                .Where(static s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Code))
                .Select(static s => new UserSnippet(
                    Id: string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N") : s.Id.Trim(),
                    Name: s.Name!.Trim(),
                    Code: s.Code!.ReplaceLineEndings("\n").Trim('\n'),
                    OutputVariable: SmartScriptEditor.IsValidIdentifier(s.OutputVariable) ? s.OutputVariable!.Trim() : null,
                    ImportLine: string.IsNullOrWhiteSpace(s.ImportLine) ? null : s.ImportLine.Trim(),
                    IsPinned: s.IsPinned)));

            var templates = SortTemplates((parsed.ScriptTemplates ?? [])
                .Where(static t => !string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(t.Content))
                .Select(static t => new UserScriptTemplate(
                    Id: string.IsNullOrWhiteSpace(t.Id) ? Guid.NewGuid().ToString("N") : t.Id.Trim(),
                    Name: t.Name!.Trim(),
                    Content: t.Content!.ReplaceLineEndings("\n"),
                    IsPinned: t.IsPinned)));

            return new UserLibraryDocument(snippets, templates);
        }
        catch
        {
            return UserLibraryDocument.Empty;
        }
    }

    public static void Save(UserLibraryDocument document, string? filePath = null)
    {
        lock (SaveSync)
        {
            SaveCore(document, filePath);
        }
    }

    private static void SaveCore(UserLibraryDocument document, string? filePath = null)
    {
        var path = filePath ?? GetDefaultPath();
        var normalized = new UserLibraryDocument(SortSnippets(document.Snippets), SortTemplates(document.ScriptTemplates));
        var json = JsonSerializer.Serialize(normalized, UserLibraryJsonContext.Default.UserLibraryDocument);
        AppSettingsStore.WriteAllTextAtomic(path, json);
    }

    public static UserLibraryDocument AddOrUpdateSnippet(
        string name,
        string code,
        string? outputVariable = null,
        string? importLine = null,
        string? existingId = null,
        string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var trimmedName = name.Trim();
            var list = current.Snippets.ToList();
            var idx = !string.IsNullOrWhiteSpace(existingId)
                ? list.FindIndex(s => string.Equals(s.Id, existingId, StringComparison.Ordinal))
                : -1;
            if (idx < 0)
            {
                idx = list.FindIndex(s => string.Equals(s.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
            }

            var existing = idx >= 0 ? list[idx] : null;
            var entry = new UserSnippet(
                existing?.Id ?? Guid.NewGuid().ToString("N"),
                trimmedName,
                code.ReplaceLineEndings("\n").Trim('\n'),
                SmartScriptEditor.IsValidIdentifier(outputVariable) ? outputVariable!.Trim() : null,
                string.IsNullOrWhiteSpace(importLine) ? null : importLine.Trim(),
                existing?.IsPinned ?? false,
                existing?.Category,
                existing?.NameZh,
                existing?.RequiredPlugins,
                existing?.GuideZh,
                existing?.GuideEn);

            if (idx >= 0) list[idx] = entry;
            else list.Add(entry);

            var updated = current with { Snippets = SortSnippets(list) };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument ToggleSnippetPin(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                Snippets = SortSnippets(current.Snippets.Select(s => s.Id == id ? s with { IsPinned = !s.IsPinned } : s))
            };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument RemoveSnippet(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                Snippets = SortSnippets(current.Snippets.Where(s => s.Id != id))
            };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument AddOrUpdateTemplate(
        string name,
        string content,
        string? existingId = null,
        string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var trimmedName = name.Trim();
            var list = current.ScriptTemplates.ToList();
            var idx = !string.IsNullOrWhiteSpace(existingId)
                ? list.FindIndex(t => string.Equals(t.Id, existingId, StringComparison.Ordinal))
                : -1;
            if (idx < 0)
            {
                idx = list.FindIndex(t => string.Equals(t.Name, trimmedName, StringComparison.OrdinalIgnoreCase));
            }

            var entry = new UserScriptTemplate(
                idx >= 0 ? list[idx].Id : Guid.NewGuid().ToString("N"),
                trimmedName,
                content.ReplaceLineEndings("\n"),
                idx >= 0 && list[idx].IsPinned);

            if (idx >= 0) list[idx] = entry;
            else list.Add(entry);

            var updated = current with { ScriptTemplates = SortTemplates(list) };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument ToggleTemplatePin(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                ScriptTemplates = SortTemplates(current.ScriptTemplates.Select(t => t.Id == id ? t with { IsPinned = !t.IsPinned } : t))
            };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static UserLibraryDocument RemoveTemplate(string id, string? filePath = null)
    {
        lock (SaveSync)
        {
            var current = LoadCore(filePath);
            var updated = current with
            {
                ScriptTemplates = SortTemplates(current.ScriptTemplates.Where(t => t.Id != id))
            };
            SaveCore(updated, filePath);
            return updated;
        }
    }

    public static SmartScriptEditResult ApplySnippet(
        string script,
        UserSnippet snippet,
        int? insertAtLineNumber = null,
        bool isChinese = true,
        bool includeGuideComment = true)
    {
        if (string.Equals(snippet.Category, "Source", StringComparison.OrdinalIgnoreCase)
            || SmartScriptEditor.IsSourceLoaderTemplate(snippet.Code))
        {
            return SmartScriptEditor.ApplySourceTemplate(
                script,
                templateCode: snippet.Code,
                importLine: snippet.ImportLine,
                derivedVar: snippet.OutputVariable,
                insertAtLineNumber: insertAtLineNumber);
        }

        var code = snippet.Code;
        if (includeGuideComment)
        {
            var guide = isChinese
                ? (snippet.GuideZh ?? snippet.GuideEn)
                : (snippet.GuideEn ?? snippet.GuideZh);
            if (!string.IsNullOrWhiteSpace(guide) && !code.TrimStart().StartsWith('#'))
            {
                var commentBlock = string.Join(
                    "\n",
                    guide.ReplaceLineEndings("\n").Trim().Split('\n').Select(static l => $"# {l.TrimEnd()}"));
                code = $"{commentBlock}\n{code}";
            }
        }
        return SmartScriptEditor.ApplyFilterTemplate(
            script,
            outputIndex: 0,
            templateCode: code,
            importLine: snippet.ImportLine,
            derivedVar: snippet.OutputVariable,
            insertAtLineNumber: insertAtLineNumber);
    }

    private static IReadOnlyList<UserSnippet> SortSnippets(IEnumerable<UserSnippet> items) =>
        [.. items.OrderByDescending(static s => s.IsPinned).ThenBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)];

    private static IReadOnlyList<UserScriptTemplate> SortTemplates(IEnumerable<UserScriptTemplate> items) =>
        [.. items.OrderByDescending(static t => t.IsPinned).ThenBy(static t => t.Name, StringComparer.OrdinalIgnoreCase)];
}
