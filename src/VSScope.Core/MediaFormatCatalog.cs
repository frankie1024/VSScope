namespace VSScope.Core;

public enum MediaSourceCategory
{
    Unknown,
    DedicatedIndex,
    Image,
    RawOrUnindexedStream,
    TransportOrProgramStream,
    StandardContainer
}

/// <summary>
/// Single source of truth for media file extension classification and optimal VapourSynth source routing.
/// </summary>
public static class MediaFormatCatalog
{
    /// <summary>Dedicated pre-indexed / Blu-ray playlist formats (.dgi, .d2v, .mpls).</summary>
    public static readonly IReadOnlySet<string> DedicatedIndexExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".dgi", ".d2v", ".mpls"
    };

    /// <summary>Still image formats loaded via imwri.Read (standard, modern, and HDR/cinema high-bit-depth formats).</summary>
    public static readonly IReadOnlySet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Standard raster
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".webp", ".bmp", ".dib", ".tif", ".tiff", ".gif",
        // Modern / next-gen
        ".jxl", ".avif", ".heic", ".heif", ".qoi", ".jp2", ".j2k",
        // Cinema / HDR / Netpbm / CG
        ".exr", ".dpx", ".hdr", ".pfm", ".ppm", ".pgm", ".pbm", ".pnm", ".pam", ".tga", ".psd"
    };

    /// <summary>
    /// Raw elementary bitstreams and minimal unindexed streams lacking a container seek table.
    /// Routed to L-SMASH (.lwi byte-offset index) first to avoid slow linear seeks in BestSource and stalls in FFMS2.
    /// </summary>
    public static readonly IReadOnlySet<string> RawOrUnindexedStreamExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // H.264 / AVC
        ".avc", ".264", ".h264",
        // H.265 / HEVC
        ".hevc", ".265", ".h265",
        // H.266 / VVC
        ".vvc", ".266", ".h266",
        // AV1 / VPx elementary & minimal IVF (ivfdec lacks a global seek table)
        ".obu", ".av1", ".ivf",
        // VC-1 / MPEG-1/2 elementary & uncompressed YUV4MPEG2
        ".vc1", ".m2v", ".m1v", ".mpv", ".es", ".y4m"
    };

    /// <summary>
    /// MPEG transport &amp; program streams (Blu-ray, broadcast, DVD VOB).
    /// Routed to BestSource for frame-accurate single-file encoding, and L-SMASH -> BestSource (never FFMS2 first) for comparison.
    /// </summary>
    public static readonly IReadOnlySet<string> TransportOrProgramStreamExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".m2ts", ".mts", ".ts", ".m2t", ".trp", ".tp",
        ".vob", ".mpg", ".mpeg", ".mpe", ".m2p", ".ps", ".evo"
    };

    /// <summary>
    /// Standard indexed multimedia containers (Cues / moov / idx1).
    /// Routed to BestSource for frame-accurate single-file encoding, and FFMS2 -> L-SMASH -> BestSource for fast comparison.
    /// </summary>
    public static readonly IReadOnlySet<string> StandardContainerExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mk3d", ".mp4", ".m4v", ".mov", ".webm", ".avi",
        ".flv", ".wmv", ".asf", ".ogv", ".ogm", ".rmvb", ".3gp", ".mxf", ".nut"
    };

    /// <summary>All video &amp; dedicated-index extensions recognized by drop handlers and file pickers.</summary>
    public static readonly IReadOnlySet<string> AllVideoAndIndexExtensions = BuildUnion(
        StandardContainerExtensions,
        TransportOrProgramStreamExtensions,
        RawOrUnindexedStreamExtensions,
        DedicatedIndexExtensions);

    /// <summary>All non-playlist media extensions used when scanning scripts for primary source files.</summary>
    public static readonly IReadOnlySet<string> ScriptSourceMediaExtensions = BuildUnion(
        StandardContainerExtensions,
        TransportOrProgramStreamExtensions,
        RawOrUnindexedStreamExtensions,
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".dgi", ".d2v" });

    /// <summary>Ordered file picker wildcard patterns for all video and Blu-ray playlist formats.</summary>
    public static readonly IReadOnlyList<string> VideoPickerPatterns =
        BuildOrderedPatterns(
            StandardContainerExtensions,
            TransportOrProgramStreamExtensions,
            RawOrUnindexedStreamExtensions,
            DedicatedIndexExtensions);

    /// <summary>Ordered file picker wildcard patterns for still image formats.</summary>
    public static readonly IReadOnlyList<string> ImagePickerPatterns =
        BuildOrderedPatterns(ImageExtensions);

    /// <summary>
    /// Python tuple literal of all transport-stream and raw/unindexed suffixes (e.g. <c>(".m2ts", ".avc", ...)</c>)
    /// embedded in generated multi-source / quick-compare scripts so C# and Python routing stay 100% synchronized.
    /// </summary>
    public static readonly string PythonNonStandardContainerTuple =
        "(" + string.Join(", ",
            TransportOrProgramStreamExtensions
                .Concat(RawOrUnindexedStreamExtensions)
                .OrderBy(static e => e, StringComparer.Ordinal)
                .Select(static e => $"\"{e}\"")) + ")";

    public static string NormalizeExtension(string? pathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(pathOrExtension)) return string.Empty;
        var trimmed = pathOrExtension.Trim();
        if (trimmed.StartsWith('.') && !trimmed.Contains(Path.DirectorySeparatorChar) && !trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            return trimmed.ToLowerInvariant();
        }
        return Path.GetExtension(trimmed).ToLowerInvariant();
    }

    public static MediaSourceCategory Classify(string? pathOrExtension)
    {
        var ext = NormalizeExtension(pathOrExtension);
        if (string.IsNullOrEmpty(ext)) return MediaSourceCategory.Unknown;
        if (DedicatedIndexExtensions.Contains(ext)) return MediaSourceCategory.DedicatedIndex;
        if (ImageExtensions.Contains(ext)) return MediaSourceCategory.Image;
        if (RawOrUnindexedStreamExtensions.Contains(ext)) return MediaSourceCategory.RawOrUnindexedStream;
        if (TransportOrProgramStreamExtensions.Contains(ext)) return MediaSourceCategory.TransportOrProgramStream;
        if (StandardContainerExtensions.Contains(ext)) return MediaSourceCategory.StandardContainer;
        return MediaSourceCategory.Unknown;
    }

    public static bool IsImage(string? pathOrExtension) =>
        ImageExtensions.Contains(NormalizeExtension(pathOrExtension));

    public static bool IsVideoOrIndex(string? pathOrExtension) =>
        AllVideoAndIndexExtensions.Contains(NormalizeExtension(pathOrExtension));

    public static bool IsSupportedMediaOrImage(string? pathOrExtension) =>
        IsVideoOrIndex(pathOrExtension) || IsImage(pathOrExtension);

    public static bool IsScriptSourceMedia(string? pathOrExtension) =>
        ScriptSourceMediaExtensions.Contains(NormalizeExtension(pathOrExtension));

    private static IReadOnlySet<string> BuildUnion(params IEnumerable<string>[] sets)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var set in sets)
        {
            foreach (var ext in set) result.Add(ext);
        }
        return result;
    }

    private static IReadOnlyList<string> BuildOrderedPatterns(params IEnumerable<string>[] sets)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var set in sets)
        {
            foreach (var ext in set)
            {
                if (seen.Add(ext)) list.Add("*" + ext);
            }
        }
        return list;
    }
}
