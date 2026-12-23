namespace VSScope.Core;

public sealed class ScriptDocument
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; set; }
    public string? FilePath { get; set; }
    public string Content { get; set; }
    public string SavedContent { get; set; }
    public bool IsPinned { get; set; }
    public int ActiveOutputIndex { get; set; }
    public uint CurrentFrame { get; set; }

    public bool IsDirty => !string.Equals(Content, SavedContent, StringComparison.Ordinal);

    public string DisplayTitle =>
        FilePath is { Length: > 0 } ? Path.GetFileName(FilePath) : Title;

    public ScriptDocument(string title, string content, string? filePath = null)
    {
        Title = title;
        Content = content;
        SavedContent = content;
        FilePath = filePath;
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
    }
}
