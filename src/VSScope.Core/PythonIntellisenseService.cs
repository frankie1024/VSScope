using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace VSScope.Core;

public sealed record PythonHoverInfo(string Title, string? Signature, string? Docstring);

public sealed record PythonDefinitionLocation(string? FilePath, int Line, int Column, string Name, bool IsCurrentBuffer);

/// <summary>
/// Lazy-started, persistent out-of-process Python IntelliSense helper for third-party VapourSynth packages
/// (vsjetpack, vstools, awsmfunc, havsfunc, vsdenoise, vsaa, etc.).
/// Uses Jedi when installed in the user's VapourSynth Python environment, and automatically falls back
/// to Python stdlib `ast` + `importlib` + `inspect` with zero external dependencies.
/// </summary>
public sealed class PythonIntellisenseService : IDisposable
{
    private const string HelperPythonScript = """
import ast
import contextlib
import importlib
import inspect
import json
import os
import re
import sys

try:
    import jedi
except Exception:
    jedi = None

_IDENT_RE = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
_DOTTED_RE = re.compile(r"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*")

def _safe_parse_imports(code, cursor_line):
    lines = code.splitlines()
    attempts = [code]
    if 1 <= cursor_line <= len(lines):
        patched = list(lines)
        patched[cursor_line - 1] = "pass"
        attempts.append("\n".join(patched))
    # Also try keeping only import lines
    import_only = "\n".join(l for l in lines if l.lstrip().startswith(("import ", "from ")))
    if import_only:
        attempts.append(import_only)

    tree = None
    for src in attempts:
        try:
            tree = ast.parse(src)
            break
        except SyntaxError:
            continue

    aliases = {}
    if tree is None:
        return aliases
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for a in node.names:
                key = a.asname or a.name.split(".")[0]
                aliases[key] = (a.name, None)
        elif isinstance(node, ast.ImportFrom) and node.module:
            for a in node.names:
                if a.name == "*":
                    continue
                key = a.asname or a.name
                aliases[key] = (node.module, a.name)
    return aliases

def _resolve_target(expr, aliases, script_dir):
    if script_dir and script_dir not in sys.path:
        sys.path.insert(0, script_dir)
    parts = [p for p in expr.split(".") if p]
    if not parts:
        return None
    root = parts[0]
    if root not in aliases:
        return None
    mod_name, attr_name = aliases[root]
    with contextlib.redirect_stdout(sys.stderr):
        mod = importlib.import_module(mod_name)
    obj = getattr(mod, attr_name, None) if attr_name else mod
    if obj is None:
        return None
    for p in parts[1:]:
        obj = getattr(obj, p, None)
        if obj is None:
            return None
    return obj

def _short_sig(obj, name):
    try:
        if callable(obj):
            return f"{name}{inspect.signature(obj)}"
    except Exception:
        pass
    return name

def _first_doc_line(obj):
    try:
        doc = inspect.getdoc(obj)
        if doc:
            return doc.splitlines()[0][:140]
    except Exception:
        pass
    return ""

def _complete_fallback(code, line, col, path):
    lines = code.splitlines()
    if line < 1 or line > len(lines):
        return {"items": [], "prefix_len": 0}
    before = lines[line - 1][:col]
    script_dir = os.path.dirname(path) if path else None
    aliases = _safe_parse_imports(code, line)

    # Case 1: `from <module> import <prefix>`
    m_from = re.search(r"^\s*from\s+([A-Za-z_][A-Za-z0-9_\.]*)\s+import\s+(?:.*,\s*)?([A-Za-z0-9_]*)$", before)
    if m_from:
        mod_name, prefix = m_from.group(1), m_from.group(2)
        try:
            if script_dir and script_dir not in sys.path:
                sys.path.insert(0, script_dir)
            with contextlib.redirect_stdout(sys.stderr):
                mod = importlib.import_module(mod_name)
            items = []
            for member in sorted(dir(mod)):
                if member.startswith("_"):
                    continue
                if prefix and not member.lower().startswith(prefix.lower()):
                    continue
                val = getattr(mod, member, None)
                is_fn = callable(val)
                desc = _short_sig(val, member)
                doc1 = _first_doc_line(val)
                if doc1:
                    desc = f"{desc} — {doc1}"
                items.append({"label": member, "insert": member, "desc": desc, "is_func": is_fn})
                if len(items) >= 80:
                    break
            return {"items": items, "prefix_len": len(prefix)}
        except Exception:
            return {"items": [], "prefix_len": 0}

    # Case 2: `<expr>.<prefix>`
    m_dot = re.search(r"([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\.([A-Za-z0-9_]*)$", before)
    if m_dot:
        expr, prefix = m_dot.group(1), m_dot.group(2)
        try:
            obj = _resolve_target(expr, aliases, script_dir)
            if obj is None:
                return {"items": [], "prefix_len": 0}
            items = []
            for member in sorted(dir(obj)):
                if member.startswith("_"):
                    continue
                if prefix and not member.lower().startswith(prefix.lower()):
                    continue
                try:
                    val = getattr(obj, member)
                except Exception:
                    val = None
                is_fn = callable(val)
                desc = _short_sig(val, f"{expr}.{member}")
                doc1 = _first_doc_line(val)
                if doc1:
                    desc = f"{desc} — {doc1}"
                items.append({
                    "label": member,
                    "insert": f"{member}()" if is_fn else member,
                    "desc": desc,
                    "is_func": is_fn,
                })
                if len(items) >= 80:
                    break
            return {"items": items, "prefix_len": len(prefix)}
        except Exception:
            return {"items": [], "prefix_len": 0}

    return {"items": [], "prefix_len": 0}

def _extract_dotted_at(line_text, col):
    if not line_text:
        return None
    idx = min(max(col, 0), len(line_text))
    for m in _DOTTED_RE.finditer(line_text):
        if m.start() <= idx <= m.end():
            # Trim any trailing segments strictly after the hovered identifier
            seg_end = m.end()
            for sub in _IDENT_RE.finditer(line_text, m.start(), m.end()):
                if sub.start() <= idx <= sub.end():
                    seg_end = sub.end()
                    break
            return line_text[m.start():seg_end]
    return None

def _hover_fallback(code, line, col, path):
    lines = code.splitlines()
    if line < 1 or line > len(lines):
        return None
    expr = _extract_dotted_at(lines[line - 1], col)
    if not expr:
        return None
    aliases = _safe_parse_imports(code, line)
    script_dir = os.path.dirname(path) if path else None
    try:
        obj = _resolve_target(expr, aliases, script_dir)
        if obj is None:
            return None
        sig = _short_sig(obj, expr)
        doc = inspect.getdoc(obj) or ""
        if doc:
            doc = "\n".join(doc.splitlines()[:10])
        return {"title": expr, "signature": sig, "docstring": doc}
    except Exception:
        return None

def _goto_fallback(code, line, col, path):
    lines = code.splitlines()
    if line < 1 or line > len(lines):
        return None
    expr = _extract_dotted_at(lines[line - 1], col)
    if not expr:
        return None
    aliases = _safe_parse_imports(code, line)
    script_dir = os.path.dirname(path) if path else None
    try:
        obj = _resolve_target(expr, aliases, script_dir)
        if obj is None:
            return None
        if inspect.ismodule(obj):
            fp = getattr(obj, "__file__", None)
            if fp and os.path.isfile(fp):
                return {"file_path": fp, "line": 1, "column": 0, "name": expr}
            return None
        fp = inspect.getsourcefile(obj)
        if not fp or not os.path.isfile(fp):
            return None
        try:
            _, start_line = inspect.getsourcelines(obj)
        except Exception:
            start_line = 1
        return {"file_path": fp, "line": int(start_line), "column": 0, "name": expr}
    except Exception:
        return None

def _handle(req):
    cmd = req.get("cmd")
    code = req.get("code", "")
    line = int(req.get("line", 1))
    col = int(req.get("col", 0))
    path = req.get("path") or None

    if cmd == "complete":
        if jedi is not None:
            try:
                script = jedi.Script(code, path=path)
                comps = script.complete(line, col)
                lines = code.splitlines()
                before = lines[line - 1][:col] if 1 <= line <= len(lines) else ""
                m_pfx = re.search(r"([A-Za-z0-9_]*)$", before)
                pfx_len = len(m_pfx.group(1)) if m_pfx else 0
                items = []
                for c in comps:
                    if c.name.startswith("_"):
                        continue
                    is_fn = c.type in ("function", "class")
                    desc = c.description or c.name
                    try:
                        sigs = c.get_signatures()
                        if sigs:
                            desc = sigs[0].to_string()
                    except Exception:
                        pass
                    items.append({
                        "label": c.name,
                        "insert": f"{c.name}()" if is_fn and not before.lstrip().startswith("from ") else c.name,
                        "desc": desc[:180],
                        "is_func": is_fn,
                    })
                    if len(items) >= 80:
                        break
                if items:
                    return {"items": items, "prefix_len": pfx_len}
            except Exception:
                pass
        return _complete_fallback(code, line, col, path)

    if cmd == "hover":
        if jedi is not None:
            try:
                script = jedi.Script(code, path=path)
                helps = script.help(line, col)
                if helps:
                    h = helps[0]
                    doc = h.docstring(raw=False) or ""
                    doc_lines = "\n".join(doc.splitlines()[:12])
                    return {"hover": {"title": h.full_name or h.name, "signature": h.description, "docstring": doc_lines}}
            except Exception:
                pass
        return {"hover": _hover_fallback(code, line, col, path)}

    if cmd == "goto":
        if jedi is not None:
            try:
                script = jedi.Script(code, path=path)
                defs = script.goto(line, col, follow_imports=True)
                for d in defs:
                    if d.line is not None:
                        fp = str(d.module_path) if d.module_path else None
                        return {"location": {"file_path": fp, "line": int(d.line), "column": int(d.column or 0), "name": d.name}}
            except Exception:
                pass
        return {"location": _goto_fallback(code, line, col, path)}

    return {}

for raw_line in sys.stdin:
    raw_line = raw_line.strip()
    if not raw_line:
        continue
    try:
        req = json.loads(raw_line)
        res = _handle(req)
        sys.stdout.write(json.dumps(res, ensure_ascii=False) + "\n")
        sys.stdout.flush()
    except Exception as exc:
        sys.stdout.write(json.dumps({"error": str(exc)}) + "\n")
        sys.stdout.flush()
""";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _vsLibraryPath;
    private Process? _process;
    private bool _disposed;

    public void SetVapourSynthLibraryPath(string? vsLibraryPath)
    {
        if (string.Equals(_vsLibraryPath, vsLibraryPath, StringComparison.Ordinal)) return;
        _vsLibraryPath = vsLibraryPath;
        ResetProcess();
    }

    public static string? ResolvePythonExecutable(string? vsLibraryPath = null)
    {
        var exeNames = OperatingSystem.IsWindows()
            ? new[] { "python.exe" }
            : new[] { "python3", "python" };

        if (!string.IsNullOrWhiteSpace(vsLibraryPath))
        {
            if (File.Exists(vsLibraryPath)
                && Path.GetFileName(vsLibraryPath).StartsWith("python", StringComparison.OrdinalIgnoreCase))
            {
                return vsLibraryPath;
            }
            var dir = Path.GetDirectoryName(vsLibraryPath);
            for (var depth = 0; depth < 6 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                foreach (var exe in exeNames)
                {
                    var direct = Path.Combine(dir, exe);
                    if (File.Exists(direct)) return direct;
                    var inBin = Path.Combine(dir, "bin", exe);
                    if (File.Exists(inBin)) return inBin;
                    var inScripts = Path.Combine(dir, "Scripts", exe);
                    if (File.Exists(inScripts)) return inScripts;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var cleanDir = rawDir.Trim('"');
                    foreach (var exe in exeNames)
                    {
                        var candidate = Path.Combine(cleanDir, exe);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
                catch { }
            }
        }

        return null;
    }

    public async Task<CompletionQueryResult> CompleteAsync(
        string scriptText,
        int caretOffset,
        string? scriptPath,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrEmpty(scriptText) || caretOffset <= 0)
        {
            return new CompletionQueryResult(Math.Max(0, caretOffset), []);
        }

        var (line, col) = OffsetToLineCol(scriptText, caretOffset);
        var json = await SendRequestAsync("complete", scriptText, line, col, scriptPath, 2200, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new CompletionQueryResult(caretOffset, []);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                return new CompletionQueryResult(caretOffset, []);
            }
            var prefixLen = doc.RootElement.TryGetProperty("prefix_len", out var pfxEl) && pfxEl.TryGetInt32(out var pl)
                ? Math.Clamp(pl, 0, caretOffset)
                : 0;
            var list = new List<CompletionCandidate>();
            foreach (var item in itemsEl.EnumerateArray())
            {
                var label = item.TryGetProperty("label", out var lEl) ? lEl.GetString() : null;
                var insert = item.TryGetProperty("insert", out var iEl) ? iEl.GetString() : label;
                if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(insert)) continue;
                var desc = item.TryGetProperty("desc", out var dEl) ? dEl.GetString() ?? label : label;
                var isFunc = item.TryGetProperty("is_func", out var fEl) && fEl.ValueKind == JsonValueKind.True;
                var caretBack = isFunc && insert.EndsWith("()", StringComparison.Ordinal) ? -1 : 0;
                list.Add(new CompletionCandidate(insert, label, desc, isFunc, caretBack));
            }
            return new CompletionQueryResult(caretOffset - prefixLen, list);
        }
        catch
        {
            return new CompletionQueryResult(caretOffset, []);
        }
    }

    public async Task<PythonHoverInfo?> HoverAsync(
        string scriptText,
        int caretOffset,
        string? scriptPath,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrEmpty(scriptText) || caretOffset < 0) return null;
        var (line, col) = OffsetToLineCol(scriptText, caretOffset);
        var json = await SendRequestAsync("hover", scriptText, line, col, scriptPath, 1400, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("hover", out var hEl) || hEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var title = hEl.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(title)) return null;
            var sig = hEl.TryGetProperty("signature", out var sEl) ? sEl.GetString() : null;
            var docs = hEl.TryGetProperty("docstring", out var dEl) ? dEl.GetString() : null;
            return new PythonHoverInfo(title, sig, docs);
        }
        catch
        {
            return null;
        }
    }

    public async Task<PythonDefinitionLocation?> GotoDefinitionAsync(
        string scriptText,
        int caretOffset,
        string? scriptPath,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrEmpty(scriptText) || caretOffset < 0) return null;

        // Instant local-script definition resolution first (no subprocess needed for local vars/defs)
        var local = CompletionHelper.FindLocalDefinition(scriptText, caretOffset);
        if (local is not null)
        {
            return local;
        }

        var (line, col) = OffsetToLineCol(scriptText, caretOffset);
        var json = await SendRequestAsync("goto", scriptText, line, col, scriptPath, 2200, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("location", out var locEl) || locEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var filePath = locEl.TryGetProperty("file_path", out var fEl) ? fEl.GetString() : null;
            var defLine = locEl.TryGetProperty("line", out var lEl) && lEl.TryGetInt32(out var ln) ? Math.Max(1, ln) : 1;
            var defCol = locEl.TryGetProperty("column", out var cEl) && cEl.TryGetInt32(out var cn) ? Math.Max(0, cn) : 0;
            var name = locEl.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
            var isCurrent = string.IsNullOrWhiteSpace(filePath)
                || (!string.IsNullOrWhiteSpace(scriptPath) && string.Equals(
                    Path.GetFullPath(filePath),
                    Path.GetFullPath(scriptPath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            return new PythonDefinitionLocation(filePath, defLine, defCol, name, isCurrent);
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> SendRequestAsync(
        string cmd,
        string code,
        int line,
        int col,
        string? path,
        int timeoutMs,
        CancellationToken ct)
    {
        if (_disposed) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            var proc = EnsureProcessStarted();
            if (proc is null) return null;

            using var buf = new MemoryStream();
            await using (var writer = new Utf8JsonWriter(buf))
            {
                writer.WriteStartObject();
                writer.WriteString("cmd", cmd);
                writer.WriteString("code", code);
                writer.WriteNumber("line", line);
                writer.WriteNumber("col", col);
                if (!string.IsNullOrWhiteSpace(path)) writer.WriteString("path", path);
                writer.WriteEndObject();
            }
            var payload = Encoding.UTF8.GetString(buf.ToArray());

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            await proc.StandardInput.WriteLineAsync(payload.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            var response = await proc.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
            if (response is null)
            {
                KillProcessLocked();
            }
            return response;
        }
        catch
        {
            KillProcessLocked();
            return null;
        }
        finally
        {
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private Process? EnsureProcessStarted()
    {
        if (_process is { HasExited: false }) return _process;
        KillProcessLocked();

        var pythonExe = ResolvePythonExecutable(_vsLibraryPath);
        if (string.IsNullOrWhiteSpace(pythonExe)) return null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(HelperPythonScript);

            var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                proc.Dispose();
                return null;
            }
            // Drain stderr asynchronously so noisy module imports can never fill the stderr pipe buffer
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { }
                }
                catch { }
            });
            _process = proc;
            return proc;
        }
        catch
        {
            return null;
        }
    }

    private void ResetProcess()
    {
        if (_gate.Wait(200))
        {
            try { KillProcessLocked(); }
            finally { _gate.Release(); }
        }
    }

    private void KillProcessLocked()
    {
        var p = Interlocked.Exchange(ref _process, null);
        if (p is not null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
    }

    public static (int Line, int Column) OffsetToLineCol(string text, int offset)
    {
        var clamped = Math.Clamp(offset, 0, text.Length);
        var line = 1;
        var lastNl = -1;
        for (var i = 0; i < clamped; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lastNl = i;
            }
        }
        return (line, clamped - lastNl - 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_gate.Wait(200))
        {
            try { KillProcessLocked(); }
            finally { _gate.Release(); }
        }
        else
        {
            KillProcessLocked();
        }
        _gate.Dispose();
    }
}
