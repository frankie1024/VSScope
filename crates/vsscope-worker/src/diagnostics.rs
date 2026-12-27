use std::collections::{HashMap, HashSet};

use rustpython_parser::{Mode, Tok, lexer, parse};
use vsscope_proto::ScriptDiagnostic;
use vsscope_vs_sys::PluginInfo;

struct FuncSigInfo {
    params: HashSet<String>,
    accepts_any_kwarg: bool,
}

pub struct PluginSigIndex {
    plugins: HashMap<String, HashMap<String, FuncSigInfo>>,
}

impl PluginSigIndex {
    pub fn build(plugins: &[PluginInfo]) -> Self {
        let mut map: HashMap<String, HashMap<String, FuncSigInfo>> = HashMap::with_capacity(plugins.len());
        for p in plugins {
            let funcs = map.entry(p.namespace.clone()).or_default();
            for f in &p.functions {
                funcs.insert(f.name.clone(), parse_vsapi_args(&f.arguments));
            }
        }
        Self { plugins: map }
    }
}

#[cfg(test)]
pub fn diagnose_script(
    content: &str,
    filename: &str,
    plugins: &[PluginInfo],
) -> Vec<ScriptDiagnostic> {
    let index = PluginSigIndex::build(plugins);
    diagnose_script_with_index(content, filename, &index)
}

pub fn diagnose_script_with_index(
    content: &str,
    filename: &str,
    index: &PluginSigIndex,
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
            quick_fix_label: None,
            quick_fix_replacement: None,
        });
        return diagnostics;
    }

    let plugin_map = &index.plugins;

    // Token-level check automatically ignores comments and non-logical newlines inside parentheses.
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

    // Track assigned/imported/defined identifiers for simple variable flow check on set_output(...)
    let defined_names = collect_defined_identifiers(&tokens);

    let mut has_set_output = false;
    let mut i = 0;
    while i < tokens.len() {
        if let Tok::Name { name } = &tokens[i].0 {
            if name == "set_output" {
                has_set_output = true;
                // Check `<var>.set_output(...)` or `set_output(<var>, ...)` for undefined variable
                if i >= 2
                    && matches!(tokens[i - 1].0, Tok::Dot)
                    && let Tok::Name { name: var_name } = &tokens[i - 2].0
                    && !(i >= 3 && matches!(tokens[i - 3].0, Tok::Dot))
                    && !defined_names.contains(var_name.as_str())
                {
                    let (line, col) = offset_to_line_col(content, &line_starts, tokens[i - 2].1);
                    let (_, end_col) = offset_to_line_col(content, &line_starts, tokens[i - 2].2);
                    diagnostics.push(ScriptDiagnostic {
                        line,
                        column: col,
                        end_column: end_col.max(col + 1),
                        severity: "warning".into(),
                        message: format!("Undefined variable '{var_name}' passed to set_output()."),
                        quick_fix_label: None,
                        quick_fix_replacement: None,
                    });
                } else if i + 2 < tokens.len()
                    && matches!(tokens[i + 1].0, Tok::Lpar)
                    && let Tok::Name { name: var_name } = &tokens[i + 2].0
                    && (i + 3 >= tokens.len()
                        || matches!(tokens[i + 3].0, Tok::Comma | Tok::Rpar))
                    && !defined_names.contains(var_name.as_str())
                {
                    let (line, col) = offset_to_line_col(content, &line_starts, tokens[i + 2].1);
                    let (_, end_col) = offset_to_line_col(content, &line_starts, tokens[i + 2].2);
                    diagnostics.push(ScriptDiagnostic {
                        line,
                        column: col,
                        end_column: end_col.max(col + 1),
                        severity: "warning".into(),
                        message: format!("Undefined variable '{var_name}' passed to set_output()."),
                        quick_fix_label: None,
                        quick_fix_replacement: None,
                    });
                }
            }

            // Match `core.<ns>[.<func>]` or `vs.core.<ns>[.<func>]`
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
                        {
                            if let Some(sig) = funcs.get(func_name.as_str()) {
                                if i + 5 < tokens.len() && matches!(tokens[i + 5].0, Tok::Lpar) {
                                    inspect_call_kwargs(
                                        content,
                                        &line_starts,
                                        &tokens,
                                        i + 5,
                                        ns,
                                        func_name,
                                        sig,
                                        &mut diagnostics,
                                    );
                                }
                            } else {
                                let (line, col) = offset_to_line_col(content, &line_starts, tokens[i + 4].1);
                                let (_, end_col) = offset_to_line_col(content, &line_starts, tokens[i + 4].2);
                                let suggestion = find_closest_match(func_name, funcs.keys().map(String::as_str));
                                diagnostics.push(ScriptDiagnostic {
                                    line,
                                    column: col,
                                    end_column: end_col.max(col + 1),
                                    severity: "warning".into(),
                                    message: format!("Unknown VapourSynth function 'core.{ns}.{func_name}'"),
                                    quick_fix_label: suggestion.as_ref().map(|s| format!("Replace with '{s}'")),
                                    quick_fix_replacement: suggestion,
                                });
                            }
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
                            quick_fix_label: None,
                            quick_fix_replacement: None,
                        });
                    }
                }
            } else if preceded_by_dot
                && !plugin_map.is_empty()
                && let Some(funcs) = plugin_map.get(name.as_str())
                && !(i >= 2
                    && matches!(
                        &tokens[i - 2].0,
                        Tok::Name { name: prev } if prev == "core" || prev == "self" || prev == "cls"
                    ))
                && i + 2 < tokens.len()
                && matches!(tokens[i + 1].0, Tok::Dot)
                && let Tok::Name { name: func_name } = &tokens[i + 2].0
                && i + 3 < tokens.len()
                && matches!(tokens[i + 3].0, Tok::Lpar)
                && !is_common_python_method(func_name)
            {
                if let Some(sig) = funcs.get(func_name.as_str()) {
                    inspect_call_kwargs(
                        content,
                        &line_starts,
                        &tokens,
                        i + 3,
                        name,
                        func_name,
                        sig,
                        &mut diagnostics,
                    );
                } else {
                    let (line, col) = offset_to_line_col(content, &line_starts, tokens[i + 2].1);
                    let (_, end_col) = offset_to_line_col(content, &line_starts, tokens[i + 2].2);
                    let suggestion = find_closest_match(func_name, funcs.keys().map(String::as_str));
                    diagnostics.push(ScriptDiagnostic {
                        line,
                        column: col,
                        end_column: end_col.max(col + 1),
                        severity: "warning".into(),
                        message: format!("Unknown VapourSynth function '{name}.{func_name}'"),
                        quick_fix_label: suggestion.as_ref().map(|s| format!("Replace with '{s}'")),
                        quick_fix_replacement: suggestion,
                    });
                }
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
            message: "No set_output() call found.".into(),
            quick_fix_label: None,
            quick_fix_replacement: None,
        });
    }

    diagnostics
}

fn parse_vsapi_args(arg_spec: &str) -> FuncSigInfo {
    let mut params = HashSet::new();
    let mut accepts_any = false;
    for part in arg_spec.split(';') {
        let trimmed = part.trim();
        if trimmed.is_empty() {
            continue;
        }
        if trimmed == "any" || trimmed.starts_with("any:") {
            accepts_any = true;
            continue;
        }
        let name = trimmed.split(':').next().unwrap_or("").trim();
        if !name.is_empty() {
            params.insert(name.to_string());
        }
    }
    FuncSigInfo {
        params,
        accepts_any_kwarg: accepts_any,
    }
}

#[allow(clippy::too_many_arguments)]
fn inspect_call_kwargs(
    content: &str,
    line_starts: &[usize],
    tokens: &[(Tok, usize, usize)],
    lpar_idx: usize,
    ns: &str,
    func_name: &str,
    sig: &FuncSigInfo,
    diagnostics: &mut Vec<ScriptDiagnostic>,
) {
    let is_crop_fn = ns == "std" && matches!(func_name, "Crop" | "CropRel" | "CropAbs");
    let mut depth = 0i32;
    let mut k = lpar_idx;
    while k < tokens.len() {
        match &tokens[k].0 {
            Tok::Lpar | Tok::Lsqb | Tok::Lbrace => depth += 1,
            Tok::Rpar | Tok::Rsqb | Tok::Rbrace => {
                depth -= 1;
                if depth <= 0 {
                    break;
                }
            }
            Tok::Name { name: kw }
                if depth == 1
                    && k + 1 < tokens.len()
                    && matches!(tokens[k + 1].0, Tok::Equal)
                    && (k == lpar_idx + 1 || matches!(tokens[k - 1].0, Tok::Comma | Tok::Lpar)) =>
            {
                if !sig.accepts_any_kwarg && !sig.params.is_empty() && !sig.params.contains(kw.as_str()) {
                    let (line, col) = offset_to_line_col(content, line_starts, tokens[k].1);
                    let (_, end_col) = offset_to_line_col(content, line_starts, tokens[k].2);
                    let suggestion = find_closest_match(kw, sig.params.iter().map(|s| s.as_str()));
                    diagnostics.push(ScriptDiagnostic {
                        line,
                        column: col,
                        end_column: end_col.max(col + 1),
                        severity: "warning".into(),
                        message: format!("Unknown argument '{kw}' for '{ns}.{func_name}'"),
                        quick_fix_label: suggestion.as_ref().map(|s| format!("Rename to '{s}'")),
                        quick_fix_replacement: suggestion,
                    });
                }

                // Check standalone odd integer crop literals on std.Crop / CropRel / CropAbs (YUV 4:2:0 advisory)
                if is_crop_fn
                    && matches!(kw.as_str(), "left" | "right" | "top" | "bottom" | "width" | "height")
                    && k + 2 < tokens.len()
                    && matches!(tokens.get(k + 3).map(|t| &t.0), Some(Tok::Comma | Tok::Rpar))
                    && let Tok::Int { value } = &tokens[k + 2].0
                    && let Ok(v) = value.to_string().parse::<i64>()
                    && v > 0
                    && (v & 1) == 1
                    && let Some(even) = v.checked_add(1)
                {
                    let (line, col) = offset_to_line_col(content, line_starts, tokens[k + 2].1);
                    let (_, end_col) = offset_to_line_col(content, line_starts, tokens[k + 2].2);
                    let even_val = even.to_string();
                    diagnostics.push(ScriptDiagnostic {
                        line,
                        column: col,
                        end_column: end_col.max(col + 1),
                        severity: "info".into(),
                        message: format!(
                            "Odd crop value '{kw}={v}' in '{ns}.{func_name}': YUV 4:2:0 requires even (mod2) values."
                        ),
                        quick_fix_label: Some(format!("Round to {even_val}")),
                        quick_fix_replacement: Some(even_val),
                    });
                }
            }
            _ => {}
        }
        k += 1;
    }
}

fn is_common_python_method(name: &str) -> bool {
    matches!(
        name,
        "strip"
            | "lstrip"
            | "rstrip"
            | "split"
            | "rsplit"
            | "splitlines"
            | "replace"
            | "lower"
            | "upper"
            | "format"
            | "join"
            | "startswith"
            | "endswith"
            | "encode"
            | "decode"
            | "read"
            | "write"
            | "close"
            | "append"
            | "extend"
            | "insert"
            | "pop"
            | "remove"
            | "clear"
            | "copy"
            | "get"
            | "items"
            | "keys"
            | "values"
            | "update"
            | "find"
            | "index"
            | "count"
    )
}

fn collect_defined_identifiers(tokens: &[(Tok, usize, usize)]) -> HashSet<&str> {
    let mut defined: HashSet<&str> = HashSet::from([
        "True", "False", "None", "vs", "core", "vapoursynth", "set_output",
    ]);
    let mut i = 0;
    while i < tokens.len() {
        match &tokens[i].0 {
            Tok::Name { name } => {
                // Direct assignment, annotated assignment (`clip: vs.VideoNode = ...`), or walrus (`:=`)
                if i + 1 < tokens.len() && matches!(tokens[i + 1].0, Tok::Equal | Tok::ColonEqual) {
                    defined.insert(name.as_str());
                } else if i + 1 < tokens.len() && matches!(tokens[i + 1].0, Tok::Colon) {
                    // Check if followed by `=` before newline/semi (type-annotated assignment)
                    let mut j = i + 2;
                    while j < tokens.len() && !matches!(tokens[j].0, Tok::Newline | Tok::Semi) {
                        if matches!(tokens[j].0, Tok::Equal) {
                            defined.insert(name.as_str());
                            break;
                        }
                        j += 1;
                    }
                }
                // Tuple / list unpacking (`a, b = ...`, `(a, b) = ...`, `[a, b] = ...`)
                if i + 1 < tokens.len()
                    && matches!(tokens[i + 1].0, Tok::Comma | Tok::Rpar | Tok::Rsqb)
                {
                    let mut j = i + 2;
                    let mut valid_lhs = true;
                    while j < tokens.len() && !matches!(tokens[j].0, Tok::Equal | Tok::Newline | Tok::Semi) {
                        if !matches!(tokens[j].0, Tok::Name { .. } | Tok::Comma | Tok::Lpar | Tok::Rpar | Tok::Lsqb | Tok::Rsqb | Tok::Star) {
                            valid_lhs = false;
                            break;
                        }
                        j += 1;
                    }
                    if valid_lhs && j < tokens.len() && matches!(tokens[j].0, Tok::Equal) {
                        defined.insert(name.as_str());
                    }
                }
                if i > 0 && matches!(tokens[i - 1].0, Tok::As | Tok::Class | Tok::Import) {
                    defined.insert(name.as_str());
                }
            }
            Tok::Def => {
                // Capture function name + all parameter names inside `def name(a, b=1, *args, **kwargs):`
                if i + 1 < tokens.len()
                    && let Tok::Name { name: fn_name } = &tokens[i + 1].0
                {
                    defined.insert(fn_name.as_str());
                }
                if i + 2 < tokens.len() && matches!(tokens[i + 2].0, Tok::Lpar) {
                    let mut j = i + 3;
                    let mut depth = 1i32;
                    let mut expect_param = true;
                    while j < tokens.len() && depth > 0 {
                        match &tokens[j].0 {
                            Tok::Lpar | Tok::Lsqb | Tok::Lbrace => depth += 1,
                            Tok::Rpar | Tok::Rsqb | Tok::Rbrace => depth -= 1,
                            Tok::Comma if depth == 1 => expect_param = true,
                            Tok::Colon | Tok::Equal if depth == 1 => expect_param = false,
                            Tok::Name { name: param } if depth == 1 && expect_param => {
                                defined.insert(param.as_str());
                                expect_param = false;
                            }
                            _ => {}
                        }
                        j += 1;
                    }
                }
            }
            Tok::For => {
                // Capture all loop variables up to `in` (`for i, clip in enumerate(...):`)
                let mut j = i + 1;
                while j < tokens.len() && !matches!(tokens[j].0, Tok::In | Tok::Newline | Tok::Semi) {
                    if let Tok::Name { name } = &tokens[j].0 {
                        defined.insert(name.as_str());
                    }
                    j += 1;
                }
            }
            Tok::Import => {
                // Capture all top-level imported modules (`import a, b as c, pkg.sub`)
                let mut j = i + 1;
                let mut expect_mod = true;
                while j < tokens.len() && !matches!(tokens[j].0, Tok::Newline | Tok::Semi) {
                    match &tokens[j].0 {
                        Tok::Name { name } if expect_mod => {
                            defined.insert(name.as_str());
                            expect_mod = false;
                        }
                        Tok::As => {
                            if j + 1 < tokens.len()
                                && let Tok::Name { name: alias } = &tokens[j + 1].0
                            {
                                defined.insert(alias.as_str());
                                j += 1;
                            }
                            expect_mod = false;
                        }
                        Tok::Comma => {
                            expect_mod = true;
                        }
                        _ => {}
                    }
                    j += 1;
                }
            }
            Tok::From => {
                let mut j = i + 1;
                let mut in_import = false;
                while j < tokens.len() && !matches!(tokens[j].0, Tok::Newline | Tok::Semi) {
                    if matches!(tokens[j].0, Tok::Import) {
                        in_import = true;
                    } else if in_import && let Tok::Name { name } = &tokens[j].0 {
                        defined.insert(name.as_str());
                    }
                    j += 1;
                }
            }
            _ => {}
        }
        i += 1;
    }
    defined
}

fn find_closest_match<'a>(needle: &str, candidates: impl Iterator<Item = &'a str>) -> Option<String> {
    let lower_n = needle.to_ascii_lowercase();
    let mut best: Option<(usize, &str)> = None;
    for cand in candidates {
        let lower_c = cand.to_ascii_lowercase();
        if lower_c == lower_n {
            return Some(cand.to_string());
        }
        let d = edit_distance(&lower_n, &lower_c);
        if d <= 2 && best.is_none_or(|(bd, _)| d < bd) {
            best = Some((d, cand));
        }
    }
    best.map(|(_, s)| s.to_string())
}

fn edit_distance(a: &str, b: &str) -> usize {
    let a: Vec<char> = a.chars().collect();
    let b: Vec<char> = b.chars().collect();
    if a.len().abs_diff(b.len()) > 2 {
        return 99;
    }
    let mut prev: Vec<usize> = (0..=b.len()).collect();
    let mut curr = vec![0usize; b.len() + 1];
    for (i, &ca) in a.iter().enumerate() {
        curr[0] = i + 1;
        for (j, &cb) in b.iter().enumerate() {
            let cost = usize::from(ca != cb);
            curr[j + 1] = (prev[j + 1] + 1).min(curr[j] + 1).min(prev[j] + cost);
        }
        std::mem::swap(&mut prev, &mut curr);
    }
    prev[b.len()]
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
    // Report UTF-16 code-unit columns to match C# / AvaloniaEdit `string` & `TextDocument` indexing.
    let col = content[start..end].encode_utf16().count() + 1;
    ((idx + 1) as u32, col as u32)
}

#[cfg(test)]
mod tests {
    use super::*;
    use vsscope_vs_sys::PluginFunctionInfo;

    #[test]
    fn odd_crop_i64_max_does_not_overflow() {
        let plugins = vec![PluginInfo {
            namespace: "std".into(),
            identifier: "com.vapoursynth.std".into(),
            name: "std".into(),
            functions: vec![PluginFunctionInfo {
                name: "Crop".into(),
                arguments: "clip:vnode;left:int:opt;right:int:opt;top:int:opt;bottom:int:opt;".into(),
                return_type: "clip:vnode;".into(),
            }],
        }];
        let script = format!(
            "import vapoursynth as vs\ncore = vs.core\nc = core.std.Crop(clip, left={})\nc.set_output(0)\n",
            i64::MAX
        );
        // Must not panic on i64::MAX + 1
        let diags = diagnose_script(&script, "max_crop.vpy", &plugins);
        assert!(diags.is_empty(), "unexpected diagnostics: {diags:?}");
    }
}
