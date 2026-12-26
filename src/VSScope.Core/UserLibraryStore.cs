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
        new("builtin-src-lsmas", "L-SMASH (lsmas.LWLibavSource)", "{target} = core.lsmas.LWLibavSource(r\"video.mkv\")", "src", null, false, "Source", "L-SMASH 视频源 (lsmas.LWLibavSource)", ["lsmas"],
            "L-SMASH 解码：适合 MKV/MP4/AVC/HEVC；遇帧率异常可加 fpsnum=24000, fpsden=1001",
            "L-SMASH decoder for MKV/MP4/raw streams; add fpsnum/fpsden to force CFR"),
        new("builtin-src-bs", "BestSource (bs.VideoSource, Frame-Accurate)", "{target} = core.bs.VideoSource(r\"video.mkv\")", "src", null, false, "Source", "BestSource 帧精确源 (bs.VideoSource)", ["bs"],
            "BestSource 帧精确解码：首次索引稍慢但随机跳转绝对精准；可加 cachemode=3 缓存索引",
            "Frame-accurate BestSource loader; set cachemode=3 to persist index"),
        new("builtin-src-ffms2", "FFMS2 (ffms2.Source)", "{target} = core.ffms2.Source(r\"video.mkv\")", "src", null, false, "Source", "FFMS2 视频源 (ffms2.Source)", ["ffms2"],
            "FFMS2 解码：适合常规容器；可加 cache=False 避免在源目录生成 .ffindex",
            "FFMS2 loader; add cache=False to avoid writing .ffindex sidecar"),
        new("builtin-src-d2v", "DVD Source (d2v.Source)", "{target} = core.d2v.Source(r\"VTS_01_1.d2v\")", "src", null, false, "Source", "DVD 源 (d2v.Source)", ["d2v"],
            "DVD 索引源：先用 DGIndex 生成 .d2v；交错源通常接 IVTC（vfm+vdecimate）或 QTempGaussMC",
            "DVD .d2v loader (from DGIndex); usually followed by IVTC or QTempGaussMC"),
        new("builtin-src-dgi", "DGDecNV (dgdecodenv.DGSource)", "{target} = core.dgdecodenv.DGSource(r\"video.dgi\")", "src", null, false, "Source", "DGDecNV 硬件解码源 (dgdecodenv.DGSource)", ["dgdecodenv"],
            "DGDecNV 硬件解码：需先生成 .dgi 索引，适合 NVIDIA 硬件解码 AVC/HEVC/MPEG-2/VC-1 等源",
            "NVIDIA DGDecNV hardware source; requires pre-indexed .dgi file"),

        // Crop, Border Fix, Resize & Bit-Depth (Doom9 / JET Standard)
        new("builtin-crop", "Crop (std.Crop)", "{target} = core.std.Crop({var}, top=0, bottom=0, left=0, right=0)", "cropped", null, false, "Geometry", "相对裁切 (std.Crop)", ["std"],
            "裁切黑边：top/bottom/left/right 按像素填写，4:2:0 片源保持偶数；剩余 1px 残边交由补边处理",
            "Crop borders: top/bottom/left/right in pixels (keep even for 4:2:0); fix remaining 1px via FillBorders/bbmod"),
        new("builtin-fb-zresize", "1px Dirty Edge Fix (FillBorders + awf.zresize)", "_fb = {var}.fb.FillBorders(top=1, bottom=1, mode=\"fillmargins\")\n{target} = {alias}.zresize(_fb, top=1, bottom=1)", "resized", "import awsmfunc as awf", false, "Geometry", "1px 脏边修复+缩放还原 (FillBorders + awf.zresize)", ["fb"],
            "1px 残边处理：先用 FillBorders(mode=\"fillmargins\") 复制邻行填充 1px 脏边，再用 zresize 裁切并缩放还原分辨率",
            "1px dirty-edge fix: fillmargins replicates adjacent edge pixels, then zresize crops and rescales back"),
        new("builtin-rektlvls", "Multi-Edge Luma Fix (rekt.rektlvls)", "{target} = rektlvls({var}, rownum=[0, 1078, 1079], rowval=[6, -1, 6])", "fix", "from rekt import rektlvls", false, "Geometry", "多脏边亮度修复 (rekt.rektlvls)", null,
            "多脏边亮度修补：rownum/colnum 从 0 计数指定行/列索引（按实际分辨率调整），rowval/colval 按同顺序填亮度偏移（正增亮/负压暗）",
            "Edge brightness repair: 0-based rownum/colnum indices (adjust to clip size) with matching signed rowval/colval luma offsets"),
        new("builtin-bbmod", "BalanceBorders Edge Fix (awsmfunc.bbmod)", "{target} = {alias}.bbmod({var}, top=2, bottom=2, left=0, right=0, thresh=128, blur=20)", "fixed", "import awsmfunc as awf", false, "Geometry", "边缘亮度均衡 / 脏边修复 (awsmfunc.bbmod)", ["std"],
            "边缘亮度/色度均衡修复：top/bottom/left/right 填修复行数；thresh 越大允许修正幅度越大，blur 越大过渡越柔和",
            "BalanceBorders edge fix: lines per side; thresh caps max correction, blur controls transition smoothness"),
        new("builtin-edgefix", "EdgeFixer (edgefixer.Continuity)", "{target} = core.edgefixer.Continuity({var}, left=2, top=2, right=2, bottom=2)", "fixed", null, false, "Geometry", "脏边修复 (edgefixer.Continuity)", ["edgefixer"],
            "连续性修边：left/top/right/bottom 指定各边修复行数，不改变分辨率；可加 radius 限制参考范围",
            "Continuity edge fixer: pixels per side without changing resolution; optional radius limits reference span"),
        new("builtin-resize-720", "Downscale 720p (awsmfunc.zresize, Auto AR)", "{target} = {alias}.zresize({var}, preset=720)", "resized", "import awsmfunc as awf", false, "Geometry", "保比例降采样 720p (awf.zresize，推荐)", ["resize"],
            "保比例降采样：preset=720 自动按画面比例计算宽高并 mod2 对齐；可选 kernel=\"spline36\"/\"bicubic\"",
            "Aspect-preserving 720p downscale (mod2 aligned); optional kernel=\"spline36\"/\"bicubic\""),
        new("builtin-resize-1080", "Downscale 1080p (awsmfunc.zresize, Auto AR)", "{target} = {alias}.zresize({var}, preset=1080)", "resized", "import awsmfunc as awf", false, "Geometry", "保比例缩放 1080p (awf.zresize，4K→1080p)", ["resize"],
            "保比例 1080p 降采样：适合 4K→1080p，自动按画面比例计算宽高并 mod2 对齐；可选 kernel=\"spline36\"",
            "Aspect-preserving 1080p downscale (4K->1080p, mod2 aligned); optional kernel=\"spline36\""),
        new("builtin-resize-hermite", "Downscale Linear Hermite (Auto AR)", "{target} = Hermite(linear=True).scale({var}, 1280, get_h(1280, {var}))", "resized", "from vstools import get_h\nfrom vskernels import Hermite", false, "Geometry", "线性光无振铃降采样 (Hermite + get_h)", ["resize"],
            "线性光无振铃降采样：get_h(1280, clip) 自动计算高度防拉伸（4:3 片源可改 get_w(720, clip), 720）；未标记传输特性的 HDR 源慎用 linear=True",
            "Zero-ringing linear-light downscale: get_h preserves AR (use get_w(720, clip), 720 for 4:3); avoid linear=True on untagged HDR"),
        new("builtin-depth-16", "Promote to 16-bit (depth NONE)", "{target} = depth({var}, 16, dither_type=DitherType.NONE)", "src16", "from vstools import DitherType, depth", false, "Geometry", "升 16-bit (depth, DitherType.NONE)", ["resize"],
            "升 16-bit：滤镜处理前升位深减少量化舍入误差，升位深无需抖动（DitherType.NONE）",
            "Promote to 16-bit before heavy filtering to avoid rounding loss; up-conversion needs no dithering (DitherType.NONE)"),
        new("builtin-dither-10", "Dither to 10-bit (depth ERROR_DIFFUSION)", "{target} = depth({var}, 10, dither_type=DitherType.ERROR_DIFFUSION)", "out10", "from vstools import DitherType, depth", false, "Geometry", "降 10-bit (depth, ERROR_DIFFUSION)", ["resize"],
            "降 10-bit 输出：x265/SVT-AV1 10-bit 压制前用误差扩散抖动（ERROR_DIFFUSION）抑制色带",
            "Down-convert to 10-bit for x265/AV1 using error-diffusion dithering to suppress banding"),
        new("builtin-dither-8", "Dither to 8-bit (depth ERROR_DIFFUSION)", "{target} = depth({var}, 8, dither_type=DitherType.ERROR_DIFFUSION)", "out8", "from vstools import DitherType, depth", false, "Geometry", "降 8-bit (depth, ERROR_DIFFUSION)", ["resize"],
            "降 8-bit 输出：x264 8-bit 压制前用误差扩散抖动（ERROR_DIFFUSION）减轻位深降低带来的色带",
            "Down-convert to 8-bit for x264 using error-diffusion dithering to reduce quantization banding"),

        // Denoise, Deband, Dehalo & Grain (Doom9 / JET Standard)
        new("builtin-denoise-nlm-light", "Light Denoise (vsdenoise.nl_means)", "{target} = nl_means({var}, h=0.8, tr=1)", "nr16", "from vsdenoise import nl_means", false, "Denoise & Deband", "轻度降噪 (nl_means, 自动后端)", null,
            "NLMeans 轻度降噪：h 越大越强（建议 0.4~1.2）；tr=1 参考前后各 1 帧（运动拖影改 0）；仅去色噪加 planes=[1, 2]",
            "Light NLMeans denoise (auto GPU/CPU backend): h=strength (0.4-1.2), tr=temporal radius (0 if motion smear), planes=[1, 2] for chroma-only"),
        new("builtin-denoise-nlm-strong", "Strong Denoise (nl_means BISQUARE_HR)", "{target} = nl_means({var}, h=2.0, tr=0, wmode=nl_means.WeightMode.BISQUARE_HR)", "nr16", "from vsdenoise import nl_means", false, "Denoise & Deband", "中强空域降噪 (nl_means BISQUARE_HR)", null,
            "空域降噪（BISQUARE_HR 更保边缘）：h 控制强度，线条柔化或细节模糊时调低 h；厚重胶片噪点更推荐 mc_degrain 或 bm3d",
            "Spatial NLMeans (edge-preserving BISQUARE_HR): lower h if lineart softens; prefer mc_degrain/bm3d for heavy film grain"),
        new("builtin-denoise-mv", "Denoise MC (vsdenoise.mc_degrain + DFTTest)", "{target} = mc_degrain({var}, prefilter=Prefilter.DFTTEST, preset=MVToolsPreset.HQ_SAD, thsad=120, tr=2)", "denoised", "from vsdenoise import MVToolsPreset, Prefilter, mc_degrain", false, "Denoise & Deband", "运动补偿降噪 (mc_degrain + DFTTest 预滤波)", null,
            "运动补偿降噪（实拍/厚噪点推荐）：thsad 越大降噪越强（建议 80~200），tr 为时域半径（1~3），追求速度可换 Prefilter.MINBLUR",
            "Motion-compensated denoise: thsad controls strength (80-200), tr=temporal radius (1-3), Prefilter.MINBLUR for faster prefiltering"),
        new("builtin-denoise-bm3d", "Denoise BM3D (vsdenoise.bm3d, Auto 32-bit)", "{target} = depth(bm3d(depth({var}, 32), sigma=1.2, tr=2), {var})", "denoised", "from vstools import depth\nfrom vsdenoise import bm3d", false, "Denoise & Deband", "BM3D 降噪 (自动 32-bit 浮点位深转换)", null,
            "BM3D 高精度降噪：sigma 控制强度（轻度 0.6~1.2 / 中度 1.5~2.5，可传 [Y, U, V] 列表），tr 为时域半径（1~2），自动进行 32-bit 浮点位深转换",
            "BM3D denoise (auto 32-bit float conversion): sigma=strength (0.6-2.5 or [Y, U, V]), tr=temporal radius (1-2)"),
        new("builtin-denoise-dft", "Denoise DFTTest (vsdenoise.DFTTest)", "{target} = DFTTest(sloc={0.0: 2.0, 1.0: 2.0}, tr=1).denoise({var})", "denoised", "from vsdenoise import DFTTest", false, "Denoise & Deband", "频域降噪 (vsdenoise.DFTTest)", null,
            "频域降噪：sloc 按频率 0.0(低频)~1.0(高频) 分段设强度（如 {0.0: 1.0, 0.5: 2.0, 1.0: 4.0}），tr 为时域半径（0~2）",
            "Frequency-domain denoise: sloc maps frequency 0.0 (low) to 1.0 (high) -> sigma strength, tr=temporal radius (0-2)"),
        new("builtin-deband", "Deband (vsdeband.f3k_deband)", "{target} = f3k_deband({var}, radius=16, thr=[144, 96, 96], grain=0)", "dbed", "from vsdeband import f3k_deband", false, "Denoise & Deband", "经典去色带 (f3k_deband / vszip.Deband)", ["vszip"],
            "去色带（vszip.Deband）：radius 搜索半径（12~24），thr=[Y, U, V] 为 16-bit 标度阈值（默认 96，144≈旧版 f3kdb 36），grain 可补微颗粒",
            "Deband via vszip.Deband: radius (12-24), thr=[Y, U, V] on 16-bit scale (96 default, 144≈legacy f3kdb 36), grain adds post-grain"),
        new("builtin-deband-masked", "Masked Deband (placebo_deband + detail_mask_neo)", "_dmask = detail_mask_neo({var}, sigma=5.0, detail_brz=0.005, lines_brz=0.08)\n_debanded = placebo_deband({var}, radius=16, thr=2.5, iterations=2, grain=4)\n{target} = core.std.MaskedMerge(_debanded, {var}, _dmask)", "dbed", "from vsdeband import placebo_deband\nfrom vsmasktools import detail_mask_neo", false, "Denoise & Deband", "细节遮罩去色带 (placebo_deband + detail_mask_neo)", ["placebo"],
            "细节遮罩去色带（JET 推荐）：detail_brz/lines_brz 越小保护纹理越多；thr 越大去色带越强（2.0~4.0），iterations 迭代次数（1~4）",
            "Detail-masked deband (JET recommended): lower detail_brz/lines_brz keeps more texture; thr (2.0-4.0) & iterations (1-4) control strength"),
        new("builtin-deband-placebo", "Deband (vsdeband.placebo_deband)", "{target} = placebo_deband({var}, radius=16, thr=2.5, iterations=2, grain=4)", "dbed", "from vsdeband import placebo_deband", false, "Denoise & Deband", "GPU 去色带 (placebo_deband)", ["placebo"],
            "libplacebo 去色带：radius 搜索半径（12~24），thr 阈值（2.0~4.0），iterations 迭代次数（1~4），grain=0 可交由 Grainer 单独加颗粒",
            "libplacebo deband: radius (12-24), thr (2.0-4.0), iterations (1-4); set grain=0 when using external Grainer"),
        new("builtin-limitfilter", "LimitFilter (vszip.LimitFilter)", "{target} = core.vszip.LimitFilter({var}, ref, dark_thr=0.4, bright_thr=0.4, elast=1.8, planes=[0, 1, 2])", "limited", null, false, "Denoise & Deband", "限幅保护细节 (vszip.LimitFilter)", ["vszip"],
            "限幅保护：把 ref 改为滤镜前参考帧；dark_thr/bright_thr 越小越保守（0.3~1.0），elast 控制软限幅过渡弹性",
            "Limit filter changes against ref clip: smaller dark_thr/bright_thr (0.3-1.0) is more conservative, elast controls soft-knee"),
        new("builtin-dehalo", "Dehalo (vsdehalo.fine_dehalo)", "{target} = fine_dehalo({var}, rx=2, brightstr=0.75, darkstr=0.0)", "dehalo", "from vsdehalo import fine_dehalo", false, "Denoise & Deband", "去光晕 (vsdehalo.fine_dehalo)", null,
            "去光晕：rx/ry 控制光晕半径（常用 2~3），brightstr 压制亮边（0.5~1.0），darkstr 压制暗边（默认 0 以避免损伤暗部线条，按需调至 0.2~0.5）",
            "Halo removal: rx/ry halo radius (2-3), brightstr suppresses bright halos (0.5-1.0), darkstr suppresses dark halos (keep 0 unless needed)"),
        new("builtin-dering", "Dering (vsdehalo.hq_dering)", "{target} = hq_dering({var}, mrad=1, dark_thr=8, bright_thr=4)", "dering", "from vsdehalo import hq_dering", false, "Denoise & Deband", "去振铃 (vsdehalo.hq_dering)", null,
            "去振铃：mrad 边缘范围（细纹较远时改 2），dark_thr/bright_thr 限制暗/亮修正强度；强振铃可传 smooth=Prefilter.BILATERAL",
            "Edge deringing: mrad mask radius (1-2), dark_thr/bright_thr cap changes; pass smooth=Prefilter.BILATERAL for stronger deringing"),
        new("builtin-grain-simplex", "Dynamic Grain (Grainer.FBM_SIMPLEX)", "{target} = Grainer.FBM_SIMPLEX({var}, strength=(1.5, 0.0), size=1.2, static=False)", "grained", "from vsdeband import Grainer", false, "Denoise & Deband", "动态胶片颗粒 (Grainer.FBM_SIMPLEX)", ["noise"],
            "动态胶片颗粒防止编码后色带重现：strength=(亮度, 色度) 强度，size 颗粒粗细（1.0~1.6），static=False 为逐帧动态颗粒",
            "Dynamic film grain to prevent post-encode banding: strength=(luma, chroma), size (1.0-1.6), static=False for temporal grain"),
        new("builtin-sharpen-cas", "Sharpen (cas.CAS)", "{target} = core.cas.CAS({var}, sharpness=0.35)", "sharpened", null, false, "Denoise & Deband", "对比度自适应锐化 (cas.CAS)", ["cas"],
            "自适应锐化：sharpness 取值 0.0~1.0（建议 0.2~0.5），过高易放大噪点或产生边缘振铃",
            "Contrast Adaptive Sharpening: sharpness 0.0-1.0 (0.2-0.5 recommended); avoid high values on noisy/ringy sources"),

        // AA, Deinterlace, IVTC & Mask (Doom9 / JET Standard)
        new("builtin-aa-nnedi3", "Based AA (vsaa.based_aa + NNEDI3)", "{target} = based_aa({var}, rfactor=2.0, supersampler=NNEDI3(), antialiaser=NNEDI3())", "aa", "from vsaa import NNEDI3, based_aa", false, "AA / IVTC / Mask", "边缘遮罩抗锯齿 (based_aa + NNEDI3，推荐)", null,
            "边缘遮罩抗锯齿（平衡推荐）：rfactor 超采倍率（1.5~2.0），mask_thr（默认 60）越低覆盖边缘越广；显式指定 NNEDI3 避免触发 ONNX 模型下载",
            "Edge-masked AA (balanced): rfactor (1.5-2.0), lower mask_thr (default 60) catches softer edges; explicit NNEDI3 avoids ONNX download"),
        new("builtin-aa-eedi3", "Based AA Strong (vsaa.based_aa + EEDI3)", "{target} = based_aa({var}, rfactor=2.0, supersampler=NNEDI3(), antialiaser=EEDI3())", "aa", "from vsaa import EEDI3, NNEDI3, based_aa", false, "AA / IVTC / Mask", "强效边缘导向抗锯齿 (based_aa + EEDI3)", null,
            "强效抗锯齿：NNEDI3 超采 + EEDI3 边缘导向插值，适用于严重锯齿斜线；rfactor 可在 1.5~2.0 间权衡速度与精度",
            "Strong edge-directed AA for severe stair-stepping: NNEDI3 supersampling + EEDI3 antialiaser; tune rfactor (1.5-2.0) for speed vs quality"),
        new("builtin-aa-light", "Luma AA Blend (NNEDI3 + Merge 0.5)", "_aa = NNEDI3(nns=3, qual=2).antialias({var}.std.SetFieldBased(0), planes=[0])\n{target} = core.std.Merge({var}, _aa, weight=0.5)", "aa", "from vsaa import NNEDI3", false, "AA / IVTC / Mask", "亮度轻度抗锯齿 (NNEDI3 + Merge 0.5)", null,
            "亮度轻度抗锯齿：仅处理 Y 平面；nns=3/qual=2 保证线条平滑（提速可降为 nns=2, qual=1），线条柔化时调低 weight（0.3~0.6）",
            "Light luma-only AA: nns=3/qual=2 for clean edges (nns=2/qual=1 for speed); lower Merge weight (0.3-0.6) if lines soften"),
        new("builtin-mask-detail", "Detail Mask Merge (vsmasktools.detail_mask_neo)", "_dmask = detail_mask_neo({var}, sigma=5.0, detail_brz=0.005, lines_brz=0.08)\n{target} = core.std.MaskedMerge(flt, {var}, _dmask)", "merged", "from vsmasktools import detail_mask_neo", false, "AA / IVTC / Mask", "细节保护遮罩融合 (detail_mask_neo)", ["std"],
            "细节保护遮罩：把 flt 替换为滤镜后变量；detail_brz/lines_brz 越低保留越多细节与线条，sigma 控制预平滑强度",
            "Detail protection mask: replace flt with filtered clip; lower detail_brz/lines_brz preserves more fine detail & lineart"),
        new("builtin-deint-qtgmc", "Deinterlace HQ (vsdeinterlace.QTempGaussMC)", "{target} = QTempGaussMC().deinterlace({var}, tff=True)", "deint", "from vsdeinterlace import QTempGaussMC", false, "AA / IVTC / Mask", "高质量运动补偿反交错 (QTempGaussMC)", null,
            "高质量运动补偿反交错（QTGMC）：tff=True 顶场优先（BFF 片源改 False）；默认 Bob 双倍帧率，如需原帧率可后接 [::2]",
            "High-quality QTempGaussMC deinterlacer: tff=True for TFF (False for BFF); double-rate Bob by default (append [::2] for single-rate)"),
        new("builtin-deint-bwdif", "Deinterlace Fast (vsaa.BWDIF)", "{target} = BWDIF(tff=True, double_rate=False).deinterlace({var})", "deint", "from vsaa import BWDIF", false, "AA / IVTC / Mask", "快速运动自适应反交错 (vsaa.BWDIF)", ["bwdif"],
            "快速反交错：tff=True 顶场优先（BFF 改 False），double_rate=False 保持原帧率，True 输出双倍帧率",
            "Fast BWDIF deinterlacing: tff=True for TFF (False for BFF), double_rate=True for 50p/59.94p Bob output"),
        new("builtin-ivtc-vivtc", "IVTC (vsdeinterlace vfm + vdecimate)", "{target} = vdecimate(vfm({var}, tff=True))", "ivtc", "from vsdeinterlace import vdecimate, vfm", false, "AA / IVTC / Mask", "反胶片过带 IVTC (vfm + vdecimate)", ["vivtc"],
            "反胶片过带（29.97i→23.976p）：tff=True 顶场优先，5 帧周期自动场匹配并抽除重复帧；残留交错/梳状伪影可调整 vfm 的 cthresh/mi",
            "Inverse Telecine (29.97i->23.976p): tff=True for TFF; tune vfm cthresh/mi if residual combing remains"),

        // Color Props & Utilities
        new("builtin-select-every", "CRF Sample (awf.SelectRangeEvery)", "{target} = {alias}.SelectRangeEvery({var}, every=3000, length=50, offset=[5000, 5000])", "sample", "import awsmfunc as awf", false, "Color & Utility", "CRF 试压分段采样 (awf.SelectRangeEvery)", ["std"],
            "CRF 试压分段采样：every 采样间隔，length 每段帧数（UHD 常用 200~300），offset=[片头跳过帧, 片尾跳过帧]；正式压制前请关闭或移除",
            "CRF interval sampling: every=interval, length=frames per slice, offset=[skip_intro, skip_outro]; disable or remove before final encode"),
        new("builtin-replace-ranges", "Replace Ranges (vstools.replace_ranges)", "{target} = replace_ranges({var}, flt, [(0, 100)], exclusive=False)", "ranged", "from vstools import replace_ranges", false, "Color & Utility", "按帧区间替换 (replace_ranges 含尾帧)", null,
            "分段替换滤镜：把 flt 换为处理后的片段，[(起, 止), ...] 填写帧段，exclusive=False 表示包含结束帧",
            "Per-scene filter replacement: replace flt with processed clip, [(start, end), ...] ranges, exclusive=False includes end frame"),
        new("builtin-props-709", "Tag BT.709 SDR Props", "{target} = core.std.SetFrameProps({var}, _Matrix=1, _Transfer=1, _Primaries=1, _Range=0, _ChromaLocation=0)", "tagged", null, false, "Color & Utility", "标记 BT.709 SDR 色彩属性", ["std"],
            "修正缺失的 BT.709 元数据：1=BT.709，_Range=0 有限范围 (Limited/TV) / 1 全范围 (Full/PC)，_ChromaLocation=0 (Left)",
            "Tag BT.709 SDR metadata: 1=BT.709, _Range=0 Limited (TV) / 1 Full (PC), _ChromaLocation=0 (Left)"),
        new("builtin-props-hdr10", "Tag BT.2020 HDR10 PQ Props", "{target} = core.std.SetFrameProps({var}, _Matrix=9, _Transfer=16, _Primaries=9, _Range=0, _ChromaLocation=2)", "hdr", null, false, "Color & Utility", "标记 BT.2020 HDR10 PQ 属性", ["std"],
            "修正 HDR10 元数据：9=BT.2020，_Transfer=16 (PQ/ST 2084，HLG 用 18)，_Range=0 有限范围 (Limited/TV)，_ChromaLocation=2 (Top-Left)",
            "Tag HDR10 metadata: 9=BT.2020, _Transfer=16 (PQ; 18 for HLG), _Range=0 Limited (TV), _ChromaLocation=2 (Top-Left)"),
        new("builtin-scxvid", "Scene Change Detect (scxvid.Scxvid)", "{target} = core.scxvid.Scxvid({var})", "sc", null, false, "Color & Utility", "场景切换标记 (scxvid.Scxvid)", ["scxvid"],
            "场景切点检测：自动写入 _SceneChangePrev=1 帧属性，用于预览切点跳转或配合分段压制",
            "Scene-change detection: attaches _SceneChangePrev=1 frame property for scene navigation or segmented encoding"),
        new("builtin-masked-merge", "MaskedMerge (Clip + Mask)", "{target} = core.std.MaskedMerge({var}, flt, mask)", "merged", null, false, "Color & Utility", "遮罩混合 (std.MaskedMerge)", ["std"],
            "遮罩混合：mask 越亮处越取第二个参数 flt，mask 越暗处越保留第一个参数原片；加 first_plane=True 可用单通道遮罩控制全平面",
            "Masked merge: brighter mask selects 2nd clip (flt), darker keeps 1st clip; add first_plane=True to apply luma mask to all planes")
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
