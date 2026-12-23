using System.Xml;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;

namespace VSScope.App.Resources;

internal static class PythonHighlighting
{
    private const string Xshd = """
        <SyntaxDefinition name="Python" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
          <Color name="Comment" foreground="#FF6A9955" />
          <Color name="String" foreground="#FFCE9178" />
          <Color name="Keyword" foreground="#FF569CD6" fontWeight="bold" />
          <Color name="Control" foreground="#FFC586C0" fontWeight="bold" />
          <Color name="Number" foreground="#FFB5CEA8" />
          <Color name="Builtin" foreground="#FF4EC9B0" />
          <RuleSet>
            <Span color="Comment" begin="#" />
            <Span color="String" multiline="true" begin="&quot;&quot;&quot;" end="&quot;&quot;&quot;" />
            <Span color="String" multiline="true" begin="'''" end="'''" />
            <Span color="String" begin="&quot;" end="&quot;">
              <RuleSet><Span begin="\\" end="." /></RuleSet>
            </Span>
            <Span color="String" begin="'" end="'">
              <RuleSet><Span begin="\\" end="." /></RuleSet>
            </Span>
            <Keywords color="Control">
              <Word>import</Word><Word>from</Word><Word>as</Word>
              <Word>if</Word><Word>elif</Word><Word>else</Word>
              <Word>for</Word><Word>while</Word><Word>break</Word><Word>continue</Word>
              <Word>return</Word><Word>yield</Word><Word>try</Word><Word>except</Word>
              <Word>finally</Word><Word>raise</Word><Word>with</Word><Word>pass</Word>
            </Keywords>
            <Keywords color="Keyword">
              <Word>def</Word><Word>class</Word><Word>lambda</Word><Word>del</Word>
              <Word>and</Word><Word>or</Word><Word>not</Word><Word>in</Word><Word>is</Word>
              <Word>True</Word><Word>False</Word><Word>None</Word>
            </Keywords>
            <Keywords color="Builtin">
              <Word>core</Word><Word>vs</Word><Word>vapoursynth</Word><Word>vsview</Word><Word>vspreview</Word>
              <Word>set_output</Word><Word>is_preview</Word><Word>len</Word><Word>range</Word><Word>min</Word><Word>max</Word>
            </Keywords>
            <Rule color="Number">\b0[xX][0-9a-fA-F]+\b|\b\d+(\.\d+)?([eE][+-]?\d+)?\b</Rule>
          </RuleSet>
        </SyntaxDefinition>
        """;

    private static IHighlightingDefinition? _cached;

    public static IHighlightingDefinition Definition => _cached ??= Load();

    private static IHighlightingDefinition Load()
    {
        using var sr = new StringReader(Xshd);
        using var reader = XmlReader.Create(sr);
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }
}
