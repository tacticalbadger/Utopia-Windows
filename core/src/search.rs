//! Find in Files: a parallel walk of the workspace that honours .gitignore.

use crate::ffi::{arg_bool, arg_str, arg_u64, CallResult};
use ignore::{WalkBuilder, WalkState};
use regex::RegexBuilder;
use serde_json::{json, Value};
use std::path::Path;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Mutex;

const MAX_FILE_BYTES: u64 = 4 * 1024 * 1024;
const MAX_MATCHES_PER_LINE: usize = 20;

fn utf16_len(s: &str) -> usize {
    s.encode_utf16().count()
}

/// Cuts a long line down to a window round the match. Returns the preview,
/// and where the match sits inside it (start and length in UTF-16 units).
fn snippet(line: &str, start: usize, end: usize) -> (String, usize, usize) {
    let lead = line.len() - line.trim_start().len();
    let mut from = lead.min(start);
    if start - from > 80 {
        from = start - 80;
        while !line.is_char_boundary(from) {
            from += 1;
        }
    }
    let mut to = line.len();
    if to - from > 300 {
        to = (from + 300).max(end).min(line.len());
        while !line.is_char_boundary(to) {
            to -= 1;
        }
    }
    let to = to.max(end);
    (
        line[from..to].to_string(),
        utf16_len(&line[from..start]),
        utf16_len(&line[start..end]),
    )
}

pub fn text(a: &Value) -> CallResult {
    let root = arg_str(a, "root")?;
    let query = arg_str(a, "query")?;
    let max = arg_u64(a, "max", 5000) as usize;
    if query.is_empty() {
        return Ok(json!({"files": [], "matches": 0, "truncated": false}));
    }
    let mut pattern = if arg_bool(a, "regex", false) {
        query.to_string()
    } else {
        regex::escape(query)
    };
    if arg_bool(a, "word", false) {
        pattern = format!(r"\b(?:{pattern})\b");
    }
    let re = RegexBuilder::new(&pattern)
        .case_insensitive(!arg_bool(a, "case", false))
        .build()
        .map_err(|e| format!("That is not a valid pattern: {e}"))?;

    let root_path = Path::new(root);
    let found: Mutex<Vec<(String, String, Vec<Value>)>> = Mutex::new(Vec::new());
    let count = AtomicUsize::new(0);

    let walker = WalkBuilder::new(root)
        .hidden(false)
        .filter_entry(|e| e.file_name() != ".git")
        .build_parallel();
    walker.run(|| {
        let re = re.clone();
        let found = &found;
        let count = &count;
        Box::new(move |entry| {
            if count.load(Ordering::Relaxed) >= max {
                return WalkState::Quit;
            }
            let Ok(entry) = entry else { return WalkState::Continue };
            if !entry.file_type().map_or(false, |t| t.is_file()) {
                return WalkState::Continue;
            }
            if entry.metadata().map_or(true, |m| m.len() > MAX_FILE_BYTES) {
                return WalkState::Continue;
            }
            let Ok(bytes) = std::fs::read(entry.path()) else { return WalkState::Continue };
            if bytes[..bytes.len().min(8000)].contains(&0) {
                return WalkState::Continue;
            }
            let content = String::from_utf8_lossy(&bytes);
            let mut matches = Vec::new();
            for (number, raw) in content.split('\n').enumerate() {
                let line = raw.strip_suffix('\r').unwrap_or(raw);
                for m in re.find_iter(line).take(MAX_MATCHES_PER_LINE) {
                    if m.start() == m.end() {
                        continue;
                    }
                    let (preview, pre, len) = snippet(line, m.start(), m.end());
                    matches.push(json!({
                        "line": number + 1,
                        "col": utf16_len(&line[..m.start()]),
                        "len": utf16_len(m.as_str()),
                        "text": preview,
                        "pre": pre,
                        "mlen": len,
                    }));
                }
            }
            if !matches.is_empty() {
                count.fetch_add(matches.len(), Ordering::Relaxed);
                let path = entry.path();
                let rel = path.strip_prefix(root_path).unwrap_or(path);
                found.lock().unwrap().push((
                    path.to_string_lossy().into_owned(),
                    crate::fsops::slashed(rel),
                    matches,
                ));
            }
            WalkState::Continue
        })
    });

    let mut files = found.into_inner().unwrap();
    files.sort_by(|x, y| x.1.cmp(&y.1));
    let total: usize = files.iter().map(|f| f.2.len()).sum();
    Ok(json!({
        "files": files.iter().map(|(path, rel, m)| json!({"path": path, "rel": rel, "matches": m})).collect::<Vec<_>>(),
        "matches": total,
        "truncated": total >= max,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!("utopia-search-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("src")).unwrap();
        std::fs::write(dir.join("src/a.txt"), "héllo Needle here\nnothing\nneedle again\n").unwrap();
        std::fs::write(dir.join("b.bin"), b"needle\0binary").unwrap();
        dir
    }

    #[test]
    fn finds_matches_and_skips_binary_files() {
        let dir = fixture("basic");
        let out = text(&json!({"root": dir.to_string_lossy(), "query": "needle"})).unwrap();
        assert_eq!(out["matches"], 2);
        let file = &out["files"][0];
        assert_eq!(file["rel"], "src/a.txt");
        assert_eq!(file["matches"][0]["line"], 1);
        assert_eq!(file["matches"][0]["col"], 6);
        assert_eq!(file["matches"][1]["line"], 3);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn case_and_word_options_narrow_the_search() {
        let dir = fixture("opts");
        let root = dir.to_string_lossy().into_owned();
        let cased = text(&json!({"root": root, "query": "needle", "case": true})).unwrap();
        assert_eq!(cased["matches"], 1);
        let word = text(&json!({"root": root, "query": "need", "word": true})).unwrap();
        assert_eq!(word["matches"], 0);
        let bad = text(&json!({"root": root, "query": "(", "regex": true}));
        assert!(bad.is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn snippet_windows_long_lines() {
        let line = format!("{}needle{}", "x".repeat(500), "y".repeat(500));
        let (preview, pre, len) = snippet(&line, 500, 506);
        assert!(preview.len() <= 300);
        assert_eq!(pre, 80);
        assert_eq!(len, 6);
    }
}
