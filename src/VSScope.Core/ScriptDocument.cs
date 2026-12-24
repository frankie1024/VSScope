using System.Text;

namespace VSScope.Core;

public sealed class ScriptDocument
{
    public Guid Id { get; }
    public string Title { get; set; }
    public string? FilePath { get; set; }
    public string Content { get; set; }
    public string SavedContent { get; set; }
    public bool IsPinned { get; set; }
    public int ActiveOutputIndex { get; set; }
    public uint CurrentFrame { get; set; }
    public int CaretLine { get; set; } = 1;
    public int CaretColumn { get; set; } = 1;
    public DateTime? LastDiskWriteUtc { get; set; }
    public DateTime? LastNotifiedDiskWriteUtc { get; set; }

    private readonly StringBuilder _log = new();

    public bool IsDirty => !string.Equals(Content, SavedContent, StringComparison.Ordinal);

    public string DisplayTitle =>
        FilePath is { Length: > 0 } ? Path.GetFileName(FilePath) : Title;

    public string LogText => _log.ToString();

    public ScriptDocument(string title, string content, string? filePath = null, Guid? id = null, string? savedContent = null)
    {
        Id = id ?? Guid.NewGuid();
        Title = title;
        Content = content;
        SavedContent = savedContent ?? content;
        FilePath = filePath;
        RefreshDiskTimestamp();
    }

    public void MarkSaved(string? path = null)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            FilePath = path;
            var name = Path.GetFileName(path);
            if (!string.IsNullOrWhiteSpace(name))
            {
                Title = name;
            }
        }
        SavedContent = Content;
        RefreshDiskTimestamp();
    }

    public void RefreshDiskTimestamp()
    {
        if (!string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath))
        {
            try
            {
                LastDiskWriteUtc = File.GetLastWriteTimeUtc(FilePath);
                LastNotifiedDiskWriteUtc = null;
            }
            catch { }
        }
    }

    public DateTime? TryGetExternalDiskWriteUtc()
    {
        if (string.IsNullOrWhiteSpace(FilePath) || LastDiskWriteUtc is null || !File.Exists(FilePath))
        {
            return null;
        }
        try
        {
            var current = File.GetLastWriteTimeUtc(FilePath);
            return Math.Abs((current - LastDiskWriteUtc.Value).TotalMilliseconds) > 500 ? current : null;
        }
        catch
        {
            return null;
        }
    }

    public bool HasExternalDiskChange() => TryGetExternalDiskWriteUtc() is not null;

    public void AppendLog(string line)
    {
        if (_log.Length > 32768)
        {
            _log.Remove(0, _log.Length - 16384);
        }
        _log.AppendLine(line);
    }

    public void ClearLog() => _log.Clear();
}
