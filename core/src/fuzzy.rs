//! The file index behind Quick Open: every file under a workspace root that
//! git would not ignore, and a fuzzy matcher over those paths.

use crate::ffi::{arg_str, arg_u64, CallResult};
use ignore::WalkBuilder;
use serde_json::{json, Value};
use std::collections::HashMap;
use std::path::Path;
use std::sync::{Arc, Mutex, OnceLock};

const MAX_FILES: usize = 300_000;

fn store() -> &'static Mutex<HashMap<String, Arc<Vec<String>>>> {
    static STORE: OnceLock<Mutex<HashMap<String, Arc<Vec<String>>>>> = OnceLock::new();
    STORE.get_or_init(|| Mutex::new(HashMap::new()))
}

pub fn walk_files(root: &str) -> Vec<String> {
    let root_path = Path::new(root);
    let mut files = Vec::new();
    let walker = WalkBuilder::new(root)
        .hidden(false)
        .filter_entry(|e| e.file_name() != ".git")
        .build();
    for entry in walker.flatten() {
        if entry.file_type().map_or(false, |t| t.is_file()) {
            if let Ok(rel) = entry.path().strip_prefix(root_path) {
                files.push(crate::fsops::slashed(rel));
                if files.len() >= MAX_FILES {
                    break;
                }
            }
        }
    }
    files.sort();
    files
}

/// Builds (or rebuilds) the index for `root` and returns how many files it holds.
pub fn index(a: &Value) -> CallResult {
    let root = arg_str(a, "root")?;
    let files = walk_files(root);
    let count = files.len();
    store().lock().unwrap().insert(root.to_string(), Arc::new(files));
    Ok(json!({ "count": count }))
}

/// Returns the best matches for `query` among the indexed files of `root`.
pub fn query(a: &Value) -> CallResult {
    let root = arg_str(a, "root")?;
    let query = arg_str(a, "query")?;
    let limit = arg_u64(a, "limit", 50) as usize;
    let files = store().lock().unwrap().get(root).cloned();
    let files = match files {
        Some(f) => f,
        None => {
            let f = Arc::new(walk_files(root));
            store().lock().unwrap().insert(root.to_string(), f.clone());
            f
        }
    };
    let q: Vec<char> = query
        .chars()
        .filter(|c| !c.is_whitespace())
        .flat_map(|c| c.to_lowercase())
        .collect();
    let mut hits: Vec<(i64, &String)> = if q.is_empty() {
        files.iter().take(limit).map(|f| (0, f)).collect()
    } else {
        files.iter().filter_map(|f| score(&q, f).map(|s| (s, f))).collect()
    };
    hits.sort_by(|x, y| y.0.cmp(&x.0).then_with(|| x.1.len().cmp(&y.1.len())).then_with(|| x.1.cmp(y.1)));
    hits.truncate(limit);
    Ok(json!(hits
        .iter()
        .map(|(s, f)| json!({"path": f, "score": s}))
        .collect::<Vec<_>>()))
}

/// Scores `candidate` against a lower-cased query. A match inside the file
/// name beats a match spread over the folders.
pub fn score(q: &[char], candidate: &str) -> Option<i64> {
    let chars: Vec<char> = candidate.chars().collect();
    let length_cost = chars.len() as i64 / 4;
    let base_start = chars.iter().rposition(|&c| c == '/').map_or(0, |i| i + 1);
    if base_start > 0 {
        if let Some(s) = match_from(q, &chars, base_start) {
            return Some(s + 1000 - length_cost);
        }
    }
    match_from(q, &chars, 0).map(|s| s - length_cost + if base_start == 0 { 1000 } else { 0 })
}

fn lower(c: char) -> char {
    c.to_lowercase().next().unwrap_or(c)
}

fn match_from(q: &[char], chars: &[char], start: usize) -> Option<i64> {
    let mut total = 0i64;
    let mut qi = 0;
    let mut previous: Option<usize> = None;
    for i in start..chars.len() {
        if qi == q.len() {
            break;
        }
        let c = chars[i];
        if lower(c) == q[qi] {
            let mut s = 10;
            if i > 0 && previous == Some(i - 1) {
                s += 15;
            }
            let boundary = i == start
                || matches!(chars[i - 1], '/' | '_' | '-' | '.' | ' ')
                || (chars[i - 1].is_lowercase() && c.is_uppercase());
            if boundary {
                s += 12;
            }
            total += s;
            previous = Some(i);
            qi += 1;
        } else if previous.is_some() {
            total -= 1;
        }
    }
    (qi == q.len()).then_some(total)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn q(s: &str) -> Vec<char> {
        s.chars().collect()
    }

    #[test]
    fn file_name_matches_beat_folder_matches() {
        let in_name = score(&q("main"), "src/main.rs").unwrap();
        let in_folders = score(&q("main"), "maintenance/a/i/n.txt").unwrap();
        assert!(in_name > in_folders);
    }

    #[test]
    fn letters_must_appear_in_order() {
        assert!(score(&q("xyz"), "src/main.rs").is_none());
        assert!(score(&q("mr"), "src/main.rs").is_some());
    }

    #[test]
    fn consecutive_letters_score_higher() {
        let tight = score(&q("dock"), "Dock/DockView.swift").unwrap();
        let loose = score(&q("dock"), "Dock/d_o_c_k.swift").unwrap();
        assert!(tight > loose);
    }

    #[test]
    fn index_then_query_finds_a_file() {
        let dir = std::env::temp_dir().join(format!("utopia-fuzzy-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("src")).unwrap();
        std::fs::create_dir_all(dir.join(".git")).unwrap();
        std::fs::write(dir.join("src/editor_pane.rs"), "x").unwrap();
        std::fs::write(dir.join(".git/config"), "x").unwrap();
        let root = dir.to_string_lossy().into_owned();
        let n = index(&json!({ "root": root })).unwrap();
        assert_eq!(n["count"], 1);
        let hits = query(&json!({"root": root, "query": "edpane"})).unwrap();
        assert_eq!(hits[0]["path"], "src/editor_pane.rs");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
