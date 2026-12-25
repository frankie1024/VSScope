namespace VSScope.Core;

public enum DirtyEdgeRepairMode
{
    EdgeFixerContinuity,
    FillBorders,
    CropOnly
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
    NeoF3kdb,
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
                lines.Add($"{{target}} = core.std.CropRel({cur}, left={totalL}, right={totalR}, top={totalT}, bottom={totalB})");
            }
            return string.Join('\n', lines);
        }

        if (!report.Crop.IsEmpty)
        {
            lines.Add($"{{target}} = core.std.CropRel({cur}, left={report.Crop.Left}, right={report.Crop.Right}, top={report.Crop.Top}, bottom={report.Crop.Bottom})");
            cur = "{target}";
        }

        if (report.DirtyLeft > 0 || report.DirtyRight > 0 || report.DirtyTop > 0 || report.DirtyBottom > 0)
        {
            if (mode == DirtyEdgeRepairMode.EdgeFixerContinuity)
            {
                lines.Add($"{{target}} = core.edgefixer.Continuity({cur}, left={report.DirtyLeft}, top={report.DirtyTop}, right={report.DirtyRight}, bottom={report.DirtyBottom})");
            }
            else
            {
                lines.Add($"{{target}} = core.fb.FillBorders({cur}, left={report.DirtyLeft}, right={report.DirtyRight}, top={report.DirtyTop}, bottom={report.DirtyBottom}, mode=\"fixborders\")");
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
                lines.Add($"{{target}} = core.vivtc.VFM({cur}, order=1)");
                lines.Add("{target} = core.vivtc.VDecimate({target})");
                cur = "{target}";
                break;
            case RepairDeinterlacePreset.Bwdif:
                lines.Add($"{{target}} = core.bwdif.Bwdif({cur}, field=1)");
                cur = "{target}";
                break;
            case RepairDeinterlacePreset.Qtgmc:
                imports.Add("import havsfunc as haf");
                lines.Add($"{{target}} = {{alias}}.QTGMC({cur}, Preset=\"Slow\", TFF=True, FPSDivisor=2)");
                cur = "{target}";
                break;
        }

        // 2. Crop + Dirty edge repair
        if (opts.EdgeReport is { } rep && HasRepairableFindings(rep))
        {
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

        // 3. Anti-Aliasing
        switch (opts.Aa)
        {
            case RepairAaPreset.Eedi3:
                imports.Add("from vsaa import Eedi3");
                lines.Add($"{{target}} = Eedi3().aa({cur})");
                cur = "{target}";
                break;
            case RepairAaPreset.Nnedi3:
                imports.Add("from vsaa import Nnedi3");
                lines.Add($"{{target}} = Nnedi3().aa({cur})");
                cur = "{target}";
                break;
        }

        // 4. Deband
        switch (opts.Deband)
        {
            case RepairDebandPreset.NeoF3kdb:
                lines.Add($"{{target}} = core.neo_f3kdb.Deband({cur}, range=15, y=48, cb=32, cr=32, grainy=24, grainc=0, keep_tv_range=True)");
                break;
            case RepairDebandPreset.Placebo:
                lines.Add($"{{target}} = core.placebo.Deband({cur}, iterations=2, threshold=4.0, radius=16.0, grain=6.0)");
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
        var (snippet, imports) = BuildWizardSnippet(opts);
        if (string.IsNullOrWhiteSpace(snippet))
        {
            var noop = SmartScriptEditor.ResolveOutputTarget(script, outputIndex);
            return new SmartScriptEditResult(script, Math.Max(1, noop.SetOutputLineIndex), noop.VariableName, false, false);
        }

        var importLine = imports.Count > 0 ? string.Join('\n', imports) : null;
        return SmartScriptEditor.ApplyFilterTemplate(
            script,
            outputIndex,
            snippet,
            importLine: importLine,
            derivedVar: "repaired");
    }

    /// <summary>
    /// Builds a VapourSynth script draft for a Blu-ray `.mpls` playlist file by locating referenced `.m2ts`
    /// stream clips (when accessible under `../STREAM`) or falling back to BestSource / L-SMASH direct playlist loading.
    /// </summary>
    public static string BuildMplsSourceDraft(string mplsPath)
    {
        var m2tsPaths = TryExtractMplsM2tsFiles(mplsPath);
        if (m2tsPaths.Count == 1)
        {
            return ScriptPipeline.BuildDraftForMediaFile(m2tsPaths[0]);
        }

        static string Esc(string p) => p.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("import vapoursynth as vs");
        sb.AppendLine("from vsview import set_output");
        sb.AppendLine();
        sb.AppendLine("core = vs.core");
        sb.AppendLine($"# Blu-ray Playlist: {Path.GetFileName(mplsPath)}");

        if (m2tsPaths.Count > 1)
        {
            sb.AppendLine("def _open_seg(p):");
            sb.AppendLine("    if hasattr(core, \"bs\"): return core.bs.VideoSource(p)");
            sb.AppendLine("    if hasattr(core, \"lsmas\"): return core.lsmas.LWLibavSource(p)");
            sb.AppendLine("    if hasattr(core, \"ffms2\"): return core.ffms2.Source(p)");
            sb.AppendLine("    raise RuntimeError(\"No source plugin found (bestsource / lsmas / ffms2).\")");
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
            sb.AppendLine("if hasattr(core, \"bs\"):");
            sb.AppendLine("    src = core.bs.VideoSource(mpls_path)");
            sb.AppendLine("elif hasattr(core, \"lsmas\"):");
            sb.AppendLine("    src = core.lsmas.LWLibavSource(mpls_path)");
            sb.AppendLine("else:");
            sb.AppendLine("    raise RuntimeError(\"No Blu-ray source plugin found (install bestsource or lsmas).\")");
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
