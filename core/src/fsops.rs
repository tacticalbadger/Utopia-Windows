use crate::ffi::{arg_bool, arg_str, CallResult};
use serde_json::json;

/// Lists one folder: folders first, then files, each sorted without regard to
/// case. `.git` and `.DS_Store` are always left out.
pub fn list_dir(a: &serde_json::Value) -> CallResult {
    let path = arg_str(a, "path")?;
    let show_hidden = arg_bool(a, "show_hidden", true);
    let mut entries: Vec<(bool, String, String)> = Vec::new();
    for entry in std::fs::read_dir(path).map_err(|e| format!("{path}: {e}"))? {
        let Ok(entry) = entry else { continue };
        let name = entry.file_name().to_string_lossy().into_owned();
        if name == ".git" || name == ".DS_Store" {
            continue;
        }
        if !show_hidden && name.starts_with('.') {
            continue;
        }
        let file_type = entry.file_type().ok();
        let is_dir = match file_type {
            Some(t) if t.is_symlink() => std::fs::metadata(entry.path())
                .map(|m| m.is_dir())
                .unwrap_or(false),
            Some(t) => t.is_dir(),
            None => false,
        };
        entries.push((is_dir, name, entry.path().to_string_lossy().into_owned()));
    }
    entries.sort_by(|x, y| {
        y.0.cmp(&x.0)
            .then_with(|| x.1.to_lowercase().cmp(&y.1.to_lowercase()))
            .then_with(|| x.1.cmp(&y.1))
    });
    Ok(json!(entries
        .iter()
        .map(|(dir, name, path)| json!({"name": name, "path": path, "dir": dir}))
        .collect::<Vec<_>>()))
}

/// A path inside a workspace, written with "/" on every system. That is how
/// git prints one, where the file matcher looks for the file's name, and
/// what the app joins onto the workspace's folder.
pub fn slashed(path: &std::path::Path) -> String {
    let text = path.to_string_lossy();
    if cfg!(windows) {
        text.replace('\\', "/")
    } else {
        text.into_owned()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lists_folders_first_and_hides_git() {
        let dir = std::env::temp_dir().join(format!("utopia-fs-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join(".git")).unwrap();
        std::fs::create_dir_all(dir.join("zeta")).unwrap();
        std::fs::write(dir.join("Alpha.txt"), "a").unwrap();
        std::fs::write(dir.join("beta.txt"), "b").unwrap();
        let v = list_dir(&json!({"path": dir.to_string_lossy()})).unwrap();
        let names: Vec<&str> = v
            .as_array()
            .unwrap()
            .iter()
            .map(|e| e["name"].as_str().unwrap())
            .collect();
        assert_eq!(names, ["zeta", "Alpha.txt", "beta.txt"]);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
