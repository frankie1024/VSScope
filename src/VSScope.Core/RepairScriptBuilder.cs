namespace VSScope.Core;

public enum DirtyEdgeRepairMode
{
    EdgeFixerContinuity,
    FillBorders,
    CropOnly,
    AwsmfuncBbmod
}

public enum RepairAaPreset
{
    None,
    Eedi3,
    Nnedi3
}

public enum RepairDebandPreset
{
    None,
    F3kDeband,
    Placebo
}

public enum RepairDeinterlacePreset
{
    None,
    VivtcIvtc,
    Bwdif,
    Qtgmc
}

public sealed record RepairWizardOptions(
    DirtyEdgeReport? EdgeReport,
    DirtyEdgeRepairMode EdgeMode = DirtyEdgeRepairMode.EdgeFixerContinuity,
    RepairAaPreset Aa = RepairAaPreset.None,
    RepairDebandPreset Deband = RepairDebandPreset.None,
    RepairDeinterlacePreset Deinterlace = RepairDeinterlacePreset.None,
    uint SubsamplingW = 1,
    uint SubsamplingH = 1);

public static class RepairScriptBuilder
{
    public static bool HasRepairableFindings(DirtyEdgeReport report) =>
        !report.Crop.IsEmpty || report.DirtyLeft > 0 || report.DirtyRight > 0 || report.DirtyTop > 0 || report.DirtyBottom > 0;

    public static string FormatReportSummary(DirtyEdgeReport r, bool isChinese)
    {
        if (r.SampledFrames == 0 && r.Crop.IsEmpty)
        {
            return isChinese ? "画面尺寸过小或为空，无法分析" : "Clip too small or empty to analyze";
        }
        var parts = new List<string>(5);
        if (!r.Crop.IsEmpty)
        {
            parts.Add(isChinese
                ? $"黑边 L={r.Crop.Left} R={r.Crop.Right} T={r.Crop.Top} B={r.Crop.Bottom}"
                : $"Crop L={r.Crop.Left} R={r.Crop.Right} T={r.Crop.Top} B={r.Crop.Bottom}");
        }
        if (r.VariableCrop)
        {
            parts.Add(isChinese
                ? $"可变黑边（Δ≥{r.VariableCropDelta}px）"
                : $"Variable borders (Δ≥{r.VariableCropDelta}px)");
        }
        if (r.DirtyLeft > 0 || r.DirtyRight > 0 || r.DirtyTop > 0 || r.DirtyBottom > 0)
        {
            var hasChroma = r.Summary?.Contains("U/V", StringComparison.OrdinalIgnoreCase) == true;
            var tag = hasChroma ? (isChinese ? "（含 U/V）" : " (incl. U/V)") : string.Empty;
            parts.Add(isChinese
                ? $"脏边{tag} L={r.DirtyLeft} R={r.DirtyRight} T={r.DirtyTop} B={r.DirtyBottom}"
                : $"Dirty edges{tag} L={r.DirtyLeft} R={r.DirtyRight} T={r.DirtyTop} B={r.DirtyBottom}");
        }
        if (r.InterlaceDetected)
        {
            var rec = string.Equals(r.InterlaceRecommendation, "vivtc", StringComparison.OrdinalIgnoreCase)
                ? (isChinese ? "推荐 IVTC" : "Recommended: IVTC")
                : (isChinese ? "推荐反交错" : "Recommended: Deinterlace");
            parts.Add(isChinese ? $"检测到交错/拉丝（{rec}）" : $"Combing/Interlaced ({rec})");
        }
        if (r.AliasingDetected)
        {
            parts.Add(isChinese ? "检测到斜线锯齿（推荐抗锯齿）" : "Aliasing detected (Recommended: AA)");
        }
        if (r.SampledFrames == 0 && !r.Crop.IsEmpty)
        {
            parts.Add(isChinese
                ? "有效区域过小，未完成脏边/交错/锯齿分析"
                : "Active area too small for edge/combing/aliasing analysis");
        }
        if (parts.Count == 0)
        {
            return isChinese
                ? "未检测到黑边、脏边、交错或明显锯齿"
                : "No black bars, dirty edges, combing, or aliasing detected";
        }
        return string.Join(" · ", parts);
    }

    public static string BuildRepairSnippet(DirtyEdgeReport report, bool useFillBorders = true, uint subsamplingW = 1, uint subsamplingH = 1) =>
        BuildRepairSnippet(
            report,
            useFillBorders ? DirtyEdgeRepairMode.FillBorders : DirtyEdgeRepairMode.CropOnly,
            subsamplingW,
            subsamplingH);

    public static string BuildRepairSnippet(
        DirtyEdgeReport report,
        DirtyEdgeRepairMode mode,
        uint subsamplingW = 1,
        uint subsamplingH = 1)
    {
        var lines = new List<string>();
        var cur = "{var}";
        if (mode == DirtyEdgeRepairMode.CropOnly)
        {
            var modX = 1u << (int)Math.Min(subsamplingW, 3);
            var modY = 1u << (int)Math.Min(subsamplingH, 3);
            static uint AlignUp(uint v, uint m) => v == 0 || m <= 1 ? v : ((v + m - 1) / m) * m;
            var totalL = AlignUp(report.Crop.Left + report.DirtyLeft, modX);
            var totalR = AlignUp(report.Crop.Right + report.DirtyRight, modX);
            var totalT = AlignUp(report.Crop.Top + report.DirtyTop, modY);
            var totalB = AlignUp(report.Crop.Bottom + report.DirtyBottom, modY);
            if (totalL > 0 || totalR > 0 || totalT > 0 || totalB > 0)
            {
                lines.Add(CropHelper.BuildStdCropStatement("{target}", cur, new CropRect(totalL, totalR, totalT, totalB)));
            }
            return string.Join('\n', lines);
        }

        if (!report.Crop.IsEmpty)
        {
            lines.Add(CropHelper.BuildStdCropStatement("{target}", cur, report.Crop));
            cur = "{target}";
        }

        if (report.DirtyLeft > 0 || report.DirtyRight > 0 || report.DirtyTop > 0 || report.DirtyBottom > 0)
        {
            if (mode == DirtyEdgeRepairMode.AwsmfuncBbmod)
            {
                lines.Add($"{{target}} = {{alias}}.bbmod({cur}, top={report.DirtyTop}, bottom={report.DirtyBottom}, left={report.DirtyLeft}, right={report.DirtyRight}, thresh=128, blur=20)");
            }
            else if (mode == DirtyEdgeRepairMode.EdgeFixerContinuity)
            {
                lines.Add($"{{target}} = core.edgefixer.Continuity({cur}, left={report.DirtyLeft}, top={report.DirtyTop}, right={report.DirtyRight}, bottom={report.DirtyBottom})");
            }
            else
            {
                lines.Add($"{{target}} = core.fb.FillBorders({cur}, left={report.DirtyLeft}, right={report.DirtyRight}, top={report.DirtyTop}, bottom={report.DirtyBottom}, mode=\"fillmargins\")");
            }
        }

        return string.Join('\n', lines);
    }

    public static (string Snippet, IReadOnlyList<string> Imports) BuildWizardSnippet(RepairWizardOptions opts)
    {
        var lines = new List<string>();
        var imports = new List<string>();
        var cur = "{var}";

        // 1. Deinterlace / IVTC first (must run before crop/edgefix/AA/deband)
        switch (opts.Deinterlace)
        {
            case RepairDeinterlacePreset.VivtcIvtc:
                imports.Add("from vsdeinterlace import vdecimate, vfm");
                lines.Add($"{{target}} = vdecimate(vfm({cur}, tff=True))");
                cur = "{target}";
                break;
            case RepairDeinterlacePreset.Bwdif:
                imports.Add("from vsaa import BWDIF");
                lines.Add($"{{target}} = BWDIF(tff=True, double_rate=False).deinterlace({cur})");
                cur = "{target}";
                break;
            case RepairDeinterlacePreset.Qtgmc:
                imports.Add("from vsdeinterlace import QTempGaussMC");
                lines.Add($"{{target}} = QTempGaussMC().deinterlace({cur}, tff=True)");
                cur = "{target}";
                break;
        }

        // 2. Crop + Dirty edge repair
        if (opts.EdgeReport is { } rep && HasRepairableFindings(rep))
        {
            if (opts.EdgeMode == DirtyEdgeRepairMode.AwsmfuncBbmod
                && (rep.DirtyLeft > 0 || rep.DirtyRight > 0 || rep.DirtyTop > 0 || rep.DirtyBottom > 0))
            {
                imports.Add("import awsmfunc as awf");
            }
            var edgeBlock = BuildRepairSnippet(rep, opts.EdgeMode, opts.SubsamplingW, opts.SubsamplingH);
            if (!string.IsNullOrWhiteSpace(edgeBlock))
            {
                foreach (var l in edgeBlock.Split('\n'))
                {
                    lines.Add(cur == "{target}" ? l.Replace("{var}", "{target}", StringComparison.Ordinal) : l);
                }
                cur = "{target}";
            }
        }

        // 3. Anti-Aliasing (modern vs-jetpack based_aa with explicit NNEDI3 supersampler to avoid ONNX downloads)
        switch (opts.Aa)
        {
            case RepairAaPreset.Eedi3:
                imports.Add("from vsaa import EEDI3, NNEDI3, based_aa");
                lines.Add($"{{target}} = based_aa({cur}, rfactor=2.0, supersampler=NNEDI3(), antialiaser=EEDI3())");
                cur = "{target}";
                break;
            case RepairAaPreset.Nnedi3:
                imports.Add("from vsaa import NNEDI3, based_aa");
                lines.Add($"{{target}} = based_aa({cur}, rfactor=2.0, supersampler=NNEDI3(), antialiaser=NNEDI3())");
                cur = "{target}";
                break;
        }

        // 4. Deband (detail-mask protected placebo_deband or vsdeband.f3k_deband)
        switch (opts.Deband)
        {
            case RepairDebandPreset.F3kDeband:
                imports.Add("from vsdeband import f3k_deband");
                lines.Add($"{{target}} = f3k_deband({cur}, radius=16, thr=[144, 96, 96], grain=0)");
                break;
            case RepairDebandPreset.Placebo:
                imports.Add("from vsdeband import placebo_deband");
                imports.Add("from vsmasktools import detail_mask_neo");
                lines.Add($"_dmask = detail_mask_neo({cur}, sigma=5.0, detail_brz=0.005, lines_brz=0.08)");
                lines.Add($"_debanded = placebo_deband({cur}, radius=16, thr=2.5, iterations=2, grain=4)");
                lines.Add($"{{target}} = core.std.MaskedMerge(_debanded, {cur}, _dmask)");
                break;
        }

        return (string.Join('\n', lines), imports);
    }

    public static SmartScriptEditResult ApplyRepair(string script, int outputIndex, DirtyEdgeReport report, bool useFillBorders = true, uint subsamplingW = 1, uint subsamplingH = 1) =>
        ApplyRepair(script, outputIndex, report, useFillBorders ? DirtyEdgeRepairMode.FillBorders : DirtyEdgeRepairMode.CropOnly, subsamplingW, subsamplingH);

    public static SmartScriptEditResult ApplyRepair(string script, int outputIndex, DirtyEdgeReport report, DirtyEdgeRepairMode mode, uint subsamplingW = 1, uint subsamplingH = 1) =>
        ApplyWizard(script, outputIndex, new RepairWizardOptions(report, mode, SubsamplingW: subsamplingW, SubsamplingH: subsamplingH));

    public static SmartScriptEditResult ApplyWizard(string script, int outputIndex, RepairWizardOptions opts)
    {
        var workingScript = script;
        var workingOpts = opts;
        SmartScriptEditResult? mergedCropResult = null;

        // If the active pipeline already has a mergeable upstream std.Crop and no deinterlace is being prepended,
        // accumulate the detected crop delta directly into that single existing std.Crop(...) call.
        if (opts.Deinterlace == RepairDeinterlacePreset.None
            && opts.EdgeReport is { } rep
            && SmartScriptEditor.HasMergeableUpstreamCrop(workingScript, outputIndex))
        {
            CropRect cropDelta;
            if (opts.EdgeMode == DirtyEdgeRepairMode.CropOnly)
            {
                var modX = 1u << (int)Math.Min(opts.SubsamplingW, 3);
                var modY = 1u << (int)Math.Min(opts.SubsamplingH, 3);
                static uint AlignUp(uint v, uint m) => v == 0 || m <= 1 ? v : ((v + m - 1) / m) * m;
                cropDelta = new CropRect(
                    AlignUp(rep.Crop.Left + rep.DirtyLeft, modX),
                    AlignUp(rep.Crop.Right + rep.DirtyRight, modX),
                    AlignUp(rep.Crop.Top + rep.DirtyTop, modY),
                    AlignUp(rep.Crop.Bottom + rep.DirtyBottom, modY));
            }
            else
            {
                cropDelta = rep.Crop;
            }

            if (!cropDelta.IsEmpty)
            {
                mergedCropResult = SmartScriptEditor.ApplyCrop(
                    workingScript,
                    outputIndex,
                    cropDelta,
                    isAbsolute: false,
                    accumulateExisting: true);
                workingScript = mergedCropResult.UpdatedScript;
                workingOpts = opts.EdgeMode == DirtyEdgeRepairMode.CropOnly
                    ? opts with { EdgeReport = null }
                    : opts with { EdgeReport = rep with { Crop = new CropRect(0, 0, 0, 0) } };
            }
        }

        var (snippet, imports) = BuildWizardSnippet(workingOpts);
        if (string.IsNullOrWhiteSpace(snippet))
        {
            if (mergedCropResult is not null) return mergedCropResult;
            var noop = SmartScriptEditor.ResolveOutputTarget(workingScript, outputIndex);
            return new SmartScriptEditResult(workingScript, Math.Max(1, noop.SetOutputLineIndex), noop.VariableName, false, false);
        }

        var importLine = imports.Count > 0 ? string.Join('\n', imports) : null;
        var applied = SmartScriptEditor.ApplyFilterTemplate(
            workingScript,
            outputIndex,
            snippet,
            importLine: importLine,
            derivedVar: "repaired");
        return mergedCropResult is not null
            ? applied with { AddedImport = applied.AddedImport || mergedCropResult.AddedImport }
            : applied;
    }

    /// <summary>
    /// Builds a VapourSynth script draft for a Blu-ray `.mpls` playlist file by locating referenced `.m2ts`
    /// stream clips (when accessible under `../STREAM`) or falling back to BestSource / L-SMASH direct playlist loading.
    /// </summary>
    public static string BuildMplsSourceDraft(string mplsPath, IReadOnlySet<string>? loadedPlugins = null)
    {
        var m2tsPaths = TryExtractMplsM2tsFiles(mplsPath);
        if (m2tsPaths.Count == 1)
        {
            return ScriptPipeline.BuildDraftForMediaFile(m2tsPaths[0], loadedPlugins);
        }

        static string Esc(string p) => p.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("import vapoursynth as vs");
        sb.AppendLine("try:");
        sb.AppendLine("    from vsview import set_output");
        sb.AppendLine("except ImportError:");
        sb.AppendLine("    def set_output(clip, name=None, index=0, **kw): clip.set_output(index)");
        sb.AppendLine();
        sb.AppendLine("core = vs.core");
        sb.AppendLine($"# Blu-ray Playlist: {Path.GetFileName(mplsPath)}");

        if (m2tsPaths.Count > 1)
        {
            sb.AppendLine("def _open_seg(p):");
            sb.AppendLine("    if hasattr(core, \"lsmas\"): return core.lsmas.LWLibavSource(p)");
            sb.AppendLine("    if hasattr(core, \"bs\"): return core.bs.VideoSource(p, cachemode=3, showprogress=True)");
            sb.AppendLine("    if hasattr(core, \"ffms2\"): return core.ffms2.Source(p)");
            sb.AppendLine("    raise RuntimeError(\"No source plugin found (lsmas / bestsource / ffms2).\")");
            sb.AppendLine();
            sb.AppendLine("segments = [");
            foreach (var seg in m2tsPaths)
            {
                sb.AppendLine($"    _open_seg(\"{Esc(seg)}\"),");
            }
            sb.AppendLine("]");
            sb.AppendLine("src = core.std.Splice(segments, mismatch=False)");
        }
        else
        {
            var esc = Esc(mplsPath);
            sb.AppendLine($"mpls_path = \"{esc}\"");
            sb.AppendLine("if hasattr(core, \"lsmas\"):");
            sb.AppendLine("    src = core.lsmas.LWLibavSource(mpls_path)");
            sb.AppendLine("elif hasattr(core, \"bs\"):");
            sb.AppendLine("    src = core.bs.VideoSource(mpls_path, cachemode=3, showprogress=True)");
            sb.AppendLine("else:");
            sb.AppendLine("    raise RuntimeError(\"No Blu-ray source plugin found (install lsmas or bestsource).\")");
        }
        sb.AppendLine($"set_output(src, \"{Esc(Path.GetFileName(mplsPath))}\")");
        return sb.ToString();
    }

    /// <summary>
    /// Parses a standard Blu-ray MPLS binary header (`MPLS0100`/`0200`/`0300`) PlayList PlayItems
    /// to resolve ordered `XXXXX.m2ts` paths in `../STREAM/`.
    /// </summary>
    public static IReadOnlyList<string> TryExtractMplsM2tsFiles(string mplsPath)
    {
        try
        {
            if (!File.Exists(mplsPath)) return [];
            var bytes = File.ReadAllBytes(mplsPath);
            if (bytes.Length < 40) return [];
            if (bytes[0] != (byte)'M' || bytes[1] != (byte)'P' || bytes[2] != (byte)'L' || bytes[3] != (byte)'S')
            {
                return [];
            }

            static uint ReadBe32(byte[] b, int o) =>
                ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
            static ushort ReadBe16(byte[] b, int o) =>
                (ushort)((b[o] << 8) | b[o + 1]);

            var playListStart = ReadBe32(bytes, 8);
            if (playListStart == 0 || (ulong)playListStart + 10 > (ulong)bytes.Length) return [];
            var plOff = (int)playListStart;
            var numPlayItems = ReadBe16(bytes, plOff + 6);
            var pos = plOff + 10;

            var playlistDir = Path.GetDirectoryName(mplsPath);
            var bdmvDir = playlistDir is not null ? Path.GetDirectoryName(playlistDir) : null;
            var streamDir = FindSubdirectoryCaseInsensitive(bdmvDir, "STREAM");
            if (streamDir is null || numPlayItems == 0) return [];

            var resolved = new List<string>(numPlayItems);
            for (var i = 0; i < numPlayItems && pos + 12 <= bytes.Length; i++)
            {
                var itemLen = ReadBe16(bytes, pos);
                if (itemLen < 9 || pos + 2 + itemLen > bytes.Length) return [];
                var clipName = System.Text.Encoding.ASCII.GetString(bytes, pos + 2, 5);
                var codecId = System.Text.Encoding.ASCII.GetString(bytes, pos + 7, 4);
                pos += 2 + itemLen;

                if (!clipName.All(char.IsAsciiDigit) || !codecId.StartsWith("M2TS", StringComparison.OrdinalIgnoreCase))
                {
                    return [];
                }

                var m2ts = FindFileCaseInsensitive(streamDir, $"{clipName}.m2ts");
                if (m2ts is null)
                {
                    // Abort rather than producing a truncated/corrupted partial splice
                    return [];
                }
                resolved.Add(m2ts);
            }
            return resolved.Count == numPlayItems ? resolved : [];
        }
        catch
        {
            return [];
        }
    }

    private static string? FindSubdirectoryCaseInsensitive(string? parent, string name)
    {
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)) return null;
        var direct = Path.Combine(parent, name);
        if (Directory.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(parent)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindFileCaseInsensitive(string dir, string fileName)
    {
        var direct = Path.Combine(dir, fileName);
        if (File.Exists(direct)) return direct;
        return Directory.EnumerateFiles(dir)
            .FirstOrDefault(f => string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase));
    }
}
