use std::collections::{HashMap, HashSet};

use rustpython_parser::{Mode, Tok, lexer, parse};
use vsscope_proto::ScriptDiagnostic;
use vsscope_vs_sys::PluginInfo;

pub fn diagnose_script(
    content: &str,
    filename: &str,
    plugins: &[PluginInfo],
) -> Vec<ScriptDiagnostic> {
    if content.trim().is_empty() {
        return Vec::new();
    }

    let line_starts = build_line_starts(content);
    let mut diagnostics = Vec::new();

    if let Err(err) = parse(content, Mode::Module, filename) {
        let byte_off = usize::from(err.offset).min(content.len());
        let (line, col) = offset_to_line_col(content, &line_starts, byte_off);
        diagnostics.push(ScriptDiagnostic {
            line,
            column: col,
            end_column: col + 1,
            severity: "error".into(),
            message: format!("SyntaxError: {}", err.error),
        });
        return diagnostics;
    }

    // Build lookup map of loaded VSAPI plugin namespaces -> function names.
    let mut plugin_map: HashMap<&str, HashSet<&str>> = HashMap::with_capacity(plugins.len());
    for p in plugins {
        let funcs = plugin_map.entry(p.namespace.as_str()).or_default();
        for f in &p.functions {
            funcs.insert(f.name.as_str());
        }
    }

    // Token-level check automatically ignores comments and string literals.
    let tokens: Vec<(Tok, usize, usize)> = lexer::lex(content, Mode::Module)
        .filter_map(|res| {
            res.ok()
                .map(|(tok, range)| (tok, usize::from(range.start()), usize::from(range.end())))
        })
        .collect();

    // Collect namespaces explicitly guarded by hasattr(core, "ns") or hasattr(vs.core, "ns").
    let mut guarded_ns: HashSet<&str> = HashSet::new();
    for w in tokens.windows(6) {
        if let (
            Tok::Name { name: fn_name },
            Tok::Lpar,
            Tok::Name { name: obj },
            Tok::Comma,
            Tok::String { value: ns, .. },
            Tok::Rpar,
        ) = (&w[0].0, &w[1].0, &w[2].0, &w[3].0, &w[4].0, &w[5].0)
            && fn_name == "hasattr"
            && obj == "core"
        {
            guarded_ns.insert(ns.as_str());
        }
    }
    for w in tokens.windows(8) {
        if let (
            Tok::Name { name: fn_name },
            Tok::Lpar,
            Tok::Name { .. },
            Tok::Dot,
            Tok::Name { name: obj },
            Tok::Comma,
            Tok::String { value: ns, .. },
            Tok::Rpar,
        ) = (
            &w[0].0, &w[1].0, &w[2].0, &w[3].0, &w[4].0, &w[5].0, &w[6].0, &w[7].0,
        )
            && fn_name == "hasattr"
            && obj == "core"
        {
            guarded_ns.insert(ns.as_str());
        }
    }

    let mut has_set_output = false;
    let mut i = 0;
    while i < tokens.len() {
        if let Tok::Name { name } = &tokens[i].0 {
            if name == "set_output" {
                has_set_output = true;
            }
            // Match `core.<ns>[.<func>]` or `vs.core.<ns>[.<func>]`, but skip unrelated `obj.core.<attr>`.
            let preceded_by_dot = i > 0 && matches!(tokens[i - 1].0, Tok::Dot);
            let is_vs_core = preceded_by_dot
                && i >= 2
                && matches!(&tokens[i - 2].0, Tok::Name { name: n } if n == "vs" || n == "vapoursynth");
            if name == "core"
                && (!preceded_by_dot || is_vs_core)
                && !plugin_map.is_empty()
                && i + 2 < tokens.len()
                && matches!(tokens[i + 1].0, Tok::Dot)
                && let Tok::Name { name: ns } = &tokens[i + 2].0
            {
                // Ignore standard VSCore built-in attributes / methods.
                let is_core_builtin = matches!(
                    ns.as_str(),
                    "version"
                        | "version_number"
                        | "num_threads"
                        | "max_cache_size"
                        | "flags"
                        | "plugins"
                        | "get_plugins"
                        | "query_video_format"
                        | "register_format"
                        | "add_log_handler"
                        | "remove_log_handler"
                        | "log_message"
                        | "clear_cache"
                        | "list_functions"
                );
                if !is_core_builtin {
                    if let Some(funcs) = plugin_map.get(ns.as_str()) {
                        if i + 4 < tokens.len()
                            && matches!(tokens[i + 3].0, Tok::Dot)
                            && let Tok::Name { name: func_name } = &tokens[i + 4].0
                            && !funcs.contains(func_name.as_str())
                        {
                            let (line, col) = offset_to_line_col(content, &line_starts, tokens[i + 4].1);
                            let (_, end_col) = offset_to_line_col(content, &line_starts, tokens[i + 4].2);
                            diagnostics.push(ScriptDiagnostic {
                                line,
                                column: col,
                                end_column: end_col.max(col + 1),
                                severity: "warning".into(),
                                message: format!(
                                    "Unknown VapourSynth function 'core.{ns}.{func_name}'"
                                ),
                            });
                        }
                    } else if !guarded_ns.contains(ns.as_str()) {
                        let (line, col) = offset_to_line_col(content, &line_starts, tokens[i + 2].1);
                        let (_, end_col) = offset_to_line_col(content, &line_starts, tokens[i + 2].2);
                        diagnostics.push(ScriptDiagnostic {
                            line,
                            column: col,
                            end_column: end_col.max(col + 1),
                            severity: "warning".into(),
                            message: format!("Unknown VapourSynth plugin namespace 'core.{ns}'"),
                        });
                    }
                }
            } else if preceded_by_dot
                && !plugin_map.is_empty()
                && let Some(funcs) = plugin_map.get(name.as_str())
                && !(i >= 2 && matches!(&tokens[i - 2].0, Tok::Name { name: prev } if prev == "core"))
                && i + 2 < tokens.len()
                && matches!(tokens[i + 1].0, Tok::Dot)
                && let Tok::Name { name: func_name } = &tokens[i + 2].0
                && i + 3 < tokens.len()
                && matches!(tokens[i + 3].0, Tok::Lpar)
                && !funcs.contains(func_name.as_str())
            {
                let (line, col) = offset_to_line_col(content, &line_starts, tokens[i + 2].1);
                let (_, end_col) = offset_to_line_col(content, &line_starts, tokens[i + 2].2);
                diagnostics.push(ScriptDiagnostic {
                    line,
                    column: col,
                    end_column: end_col.max(col + 1),
                    severity: "warning".into(),
                    message: format!("Unknown VapourSynth function '{name}.{func_name}'"),
                });
            }
        }
        i += 1;
    }

    if !has_set_output {
        let last_line = line_starts.len().max(1) as u32;
        diagnostics.push(ScriptDiagnostic {
            line: last_line,
            column: 1,
            end_column: 1,
            severity: "info".into(),
            message: "No set_output(...) call detected yet.".into(),
        });
    }

    diagnostics
}

fn build_line_starts(s: &str) -> Vec<usize> {
    let mut starts = vec![0usize];
    for (idx, b) in s.bytes().enumerate() {
        if b == b'\n' {
            starts.push(idx + 1);
        }
    }
    starts
}

fn offset_to_line_col(content: &str, line_starts: &[usize], byte_offset: usize) -> (u32, u32) {
    let idx = match line_starts.binary_search(&byte_offset) {
        Ok(i) => i,
        Err(i) => i.saturating_sub(1),
    };
    let start = line_starts[idx].min(content.len());
    let mut end = byte_offset.min(content.len()).max(start);
    while end > start && !content.is_char_boundary(end) {
        end -= 1;
    }
    let col = content[start..end].chars().count() + 1;
    ((idx + 1) as u32, col as u32)
}
