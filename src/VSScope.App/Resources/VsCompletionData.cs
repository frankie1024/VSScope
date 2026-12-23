using Avalonia.Media;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using VSScope.Core;

namespace VSScope.App.Resources;

internal sealed class VsCompletionData(CompletionCandidate candidate, int replaceStartOffset) : ICompletionData
{
    public IImage? Image => null;
    public string Text => candidate.Label;
    public object Content => candidate.Label;
    public object Description => candidate.Description;
    public double Priority => candidate.IsFunction ? 1.0 : 0.0;

    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
    {
        var start = Math.Clamp(replaceStartOffset, 0, textArea.Document.TextLength);
        var end = Math.Clamp(completionSegment.EndOffset, start, textArea.Document.TextLength);
        textArea.Document.Replace(start, end - start, candidate.InsertText);
        if (candidate.CaretOffsetFromEnd != 0)
        {
            textArea.Caret.Offset = Math.Clamp(
                start + candidate.InsertText.Length + candidate.CaretOffsetFromEnd,
                0,
                textArea.Document.TextLength);
        }
    }
}
