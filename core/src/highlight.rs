//! Syntax highlighting with Sublime Text grammars (syntect), coloured by the
//! current theme's rules.

use crate::ffi::{arg_str, CallResult};
use crate::theme;
use serde_json::{json, Value};
use std::path::Path;
use std::sync::OnceLock;
use syntect::easy::HighlightLines;
use syntect::highlighting::FontStyle;
use syntect::parsing::{SyntaxReference, SyntaxSet};
use syntect::util::LinesWithEndings;

/// Lines longer than this are left uncoloured: they are almost always
/// minified code, and grammars crawl on them.
const MAX_LINE_BYTES: usize = 4000;

pub fn syntaxes() -> &'static SyntaxSet {
    static SET: OnceLock<SyntaxSet> = OnceLock::new();
    SET.get_or_init(two_face::syntax::extra_newlines)
}

/// Extensions the grammars do not list, mapped to one they do.
const ALIASES: &[(&str, &str)] = &[
    ("mjs", "js"), ("cjs", "js"), ("jsonc", "json"), ("json5", "json"), ("webmanifest", "json"),
    ("code-workspace", "json"), ("zsh", "sh"), ("bash", "sh"), ("zshrc", "sh"), ("bashrc", "sh"),
    ("zprofile", "sh"), ("bash_profile", "sh"), ("profile", "sh"), ("plist", "xml"), ("xib", "xml"),
    ("storyboard", "xml"), ("entitlements", "xml"), ("svg", "xml"), ("csproj", "xml"),
    ("props", "xml"), ("targets", "xml"), ("xaml", "xml"), ("mm", "m"), ("hh", "hpp"),
    ("cxx", "cpp"), ("hxx", "hpp"), ("ino", "cpp"), ("pyi", "py"), ("pyw", "py"),
    ("gemspec", "rb"), ("podspec", "rb"), ("rake", "rb"), ("lock", "toml"), ("mdx", "md"),
    ("markdown", "md"), ("yml", "yaml"), ("gitignore", "sh"), ("gitattributes", "sh"),
    ("env", "sh"), ("editorconfig", "ini"), ("conf", "ini"), ("cfg", "ini"), ("tf", "hcl"),
    ("tfvars", "hcl"), ("gd", "py"), ("mts", "ts"), ("cts", "ts"), ("htm", "html"),
];

pub fn find_syntax(path: &str, first_line: &str) -> &'static SyntaxReference {
    let set = syntaxes();
    let p = Path::new(path);
    let name = p.file_name().and_then(|s| s.to_str()).unwrap_or("");
    let ext = p.extension().and_then(|s| s.to_str()).unwrap_or("");
    let bare = name.trim_start_matches('.');
    let lower_ext = ext.to_lowercase();
    let alias = |key: &str| {
        ALIASES
            .iter()
            .find(|(from, _)| *from == key)
            .and_then(|(_, to)| set.find_syntax_by_extension(to))
    };
    set.find_syntax_by_extension(name)
        .or_else(|| set.find_syntax_by_extension(ext))
        .or_else(|| set.find_syntax_by_extension(&lower_ext))
        .or_else(|| alias(&lower_ext))
        .or_else(|| alias(&bare.to_lowercase()))
        .or_else(|| set.find_syntax_by_first_line(first_line))
        .unwrap_or_else(|| set.find_syntax_plain_text())
}

fn utf16_len(s: &str) -> u32 {
    if s.is_ascii() {
        s.len() as u32
    } else {
        s.encode_utf16().count() as u32
    }
}

/// Colour spans for the whole text; see `utopia_highlight` for the layout.
pub fn spans(text: &str, path: &str, theme_id: &str) -> Vec<u32> {
    let Some(theme) = theme::syntect_theme(theme_id) else { return vec![] };
    let set = syntaxes();
    let syntax = find_syntax(path, text.lines().next().unwrap_or(""));
    if syntax.name == "Plain Text" {
        return vec![];
    }
    let default_fg = theme.settings.foreground;
    let mut highlighter = HighlightLines::new(syntax, &theme);
    let mut out: Vec<u32> = Vec::with_capacity(text.len() / 3);
    let mut offset = 0u32;
    for line in LinesWithEndings::from(text) {
        if line.len() > MAX_LINE_BYTES {
            offset += utf16_len(line);
            continue;
        }
        let Ok(pieces) = highlighter.highlight_line(line, set) else {
            offset += utf16_len(line);
            continue;
        };
        for (style, piece) in pieces {
            let n = utf16_len(piece);
            let mut flags = 0u32;
            if style.font_style.contains(FontStyle::BOLD) {
                flags |= 1;
            }
            if style.font_style.contains(FontStyle::ITALIC) {
                flags |= 2;
            }
            if style.font_style.contains(FontStyle::UNDERLINE) {
                flags |= 4;
            }
            let fg = style.foreground;
            let is_default = flags == 0
                && default_fg.map_or(false, |d| d.r == fg.r && d.g == fg.g && d.b == fg.b);
            if !is_default && !piece.trim().is_empty() {
                let rgb = ((fg.r as u32) << 16) | ((fg.g as u32) << 8) | fg.b as u32;
                let len = out.len();
                if len >= 4
                    && out[len - 4] + out[len - 3] == offset
                    && out[len - 2] == rgb
                    && out[len - 1] == flags
                {
                    out[len - 3] += n;
                } else {
                    out.extend_from_slice(&[offset, n, rgb, flags]);
                }
            }
            offset += n;
        }
    }
    out
}

/// `{path, first_line}` → the language's name, for the status bar.
pub fn detect(a: &Value) -> CallResult {
    let path = arg_str(a, "path")?;
    let first = a.get("first_line").and_then(Value::as_str).unwrap_or("");
    Ok(json!(find_syntax(path, first).name))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finds_languages_by_name_extension_alias_and_first_line() {
        assert_eq!(find_syntax("src/main.rs", "").name, "Rust");
        assert_eq!(find_syntax("App.swift", "").name, "Swift");
        assert_eq!(find_syntax("index.ts", "").name, "TypeScript");
        assert_eq!(find_syntax("Cargo.toml", "").name, "TOML");
        assert_eq!(find_syntax("Makefile", "").name, "Makefile");
        assert_eq!(find_syntax("settings.jsonc", "").name, "JSON");
        assert_eq!(find_syntax("run", "#!/bin/bash").name, "Bourne Again Shell (bash)");
        assert_eq!(find_syntax("notes.unknown", "").name, "Plain Text");
    }

    #[test]
    fn colours_code_and_counts_in_utf16_units() {
        // The comment holds a character outside the BMP: two UTF-16 units.
        let text = "// é😀\nfn main() { let s = \"hi\"; }\n";
        let out = spans(text, "a.rs", "builtin:utopia-dark");
        assert!(!out.is_empty() && out.len() % 4 == 0);
        // The comment is the first span and covers "// é😀" and its line
        // ending: 3 + 1 + 2 + 1 units (it would be 10 in bytes, 6 in characters).
        assert_eq!(out[0], 0);
        assert_eq!(out[1], 7);
        assert_eq!(out[2], 0x6b7385);
        assert_eq!(out[3] & 2, 2);
        // The string literal starts after the first line (7 units) plus 20.
        let string = out.chunks(4).find(|c| c[2] == 0x9ece6a).expect("a string span");
        assert_eq!(string[0], 7 + 20);
        // Spans never run past the end of the text.
        let total: u32 = text.encode_utf16().count() as u32;
        assert!(out.chunks(4).all(|c| c[0] + c[1] <= total));
    }

    #[test]
    fn plain_text_and_unknown_themes_give_no_spans() {
        assert!(spans("hello", "a.unknownext", "builtin:utopia-dark").is_empty());
        assert!(spans("fn main() {}", "a.rs", "builtin:missing").is_empty());
    }
}
