//! Unpacks a VS Code extension package (`.vsix`, a zip file) and reports
//! what it contributes. Nothing in the package is ever run.

use crate::ffi::{arg_str, CallResult};
use crate::jsonc;
use crate::theme;
use serde_json::{json, Value};
use std::fs::File;
use std::path::{Component, Path, PathBuf};

const MAX_TOTAL_BYTES: u64 = 400 * 1024 * 1024;

/// A path from inside the archive, kept only if it stays inside the target.
fn safe_relative(name: &str) -> Option<PathBuf> {
    let rest = name.strip_prefix("extension/")?;
    if rest.is_empty() {
        return None;
    }
    let path = Path::new(rest);
    if path.components().all(|c| matches!(c, Component::Normal(_))) {
        Some(path.to_path_buf())
    } else {
        None
    }
}

fn clean(s: &str) -> String {
    s.chars()
        .map(|c| if c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.') { c } else { '-' })
        .collect()
}

/// `{vsix, dest}` → unpacks into `dest/<publisher>.<name>-<version>` and
/// returns the extension's name and what it contributes.
pub fn install(a: &Value) -> CallResult {
    let vsix = arg_str(a, "vsix")?;
    let dest = Path::new(arg_str(a, "dest")?);
    let file = File::open(vsix).map_err(|e| format!("{vsix}: {e}"))?;
    let mut archive =
        zip::ZipArchive::new(file).map_err(|e| format!("That is not an extension package: {e}"))?;

    // Read the manifest first, to learn where the extension goes.
    let manifest: Value = {
        let mut entry = archive
            .by_name("extension/package.json")
            .map_err(|_| "The package has no extension/package.json".to_string())?;
        let mut text = String::new();
        std::io::Read::read_to_string(&mut entry, &mut text).map_err(|e| e.to_string())?;
        jsonc::parse(&text)?
    };
    let field = |k: &str| manifest.get(k).and_then(Value::as_str).unwrap_or("").to_string();
    let (publisher, name, version) = (clean(&field("publisher")), clean(&field("name")), clean(&field("version")));
    if publisher.is_empty() || name.is_empty() {
        return Err("The package does not say who published it or what it is called".into());
    }
    let id = format!("{publisher}.{name}");
    let target = dest.join(format!("{id}-{version}"));

    // Replace any earlier copy of the same extension.
    std::fs::create_dir_all(dest).map_err(|e| e.to_string())?;
    if let Ok(existing) = std::fs::read_dir(dest) {
        for entry in existing.flatten() {
            let n = entry.file_name().to_string_lossy().into_owned();
            if n.strip_prefix(&format!("{id}-")).map_or(false, |rest| rest.starts_with(|c: char| c.is_ascii_digit())) || n == format!("{id}-") {
                let _ = std::fs::remove_dir_all(entry.path());
            }
        }
    }
    std::fs::create_dir_all(&target).map_err(|e| e.to_string())?;

    let mut written = 0u64;
    for i in 0..archive.len() {
        let mut entry = archive.by_index(i).map_err(|e| e.to_string())?;
        let Ok(entry_name) = entry.name().map(|n| n.into_owned()) else { continue };
        let Some(rel) = safe_relative(&entry_name) else { continue };
        if rel.starts_with("node_modules") {
            continue;
        }
        let out = target.join(&rel);
        if entry.is_dir() {
            std::fs::create_dir_all(&out).map_err(|e| e.to_string())?;
            continue;
        }
        written += entry.size();
        if written > MAX_TOTAL_BYTES {
            let _ = std::fs::remove_dir_all(&target);
            return Err("The package is too large to unpack".into());
        }
        if let Some(parent) = out.parent() {
            std::fs::create_dir_all(parent).map_err(|e| e.to_string())?;
        }
        let mut file = File::create(&out).map_err(|e| format!("{}: {e}", out.display()))?;
        std::io::copy(&mut entry, &mut file).map_err(|e| e.to_string())?;
    }

    let count = |pointer: &str| manifest.pointer(pointer).and_then(Value::as_array).map_or(0, Vec::len);
    Ok(json!({
        "id": id,
        "version": version,
        "name": manifest.get("displayName").and_then(Value::as_str).unwrap_or(&name),
        "path": target.to_string_lossy(),
        "themes": theme::themes_in_extension(&target, "Installed"),
        "grammars": count("/contributes/grammars"),
        "snippets": count("/contributes/snippets"),
        "iconThemes": count("/contributes/iconThemes"),
        "runsCode": manifest.get("main").is_some() || manifest.get("browser").is_some(),
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    #[test]
    fn rejects_paths_that_leave_the_extension_folder() {
        assert_eq!(safe_relative("extension/themes/a.json"), Some(PathBuf::from("themes/a.json")));
        assert_eq!(safe_relative("extension/../../etc/passwd"), None);
        assert_eq!(safe_relative("extension//abs"), None);
        assert_eq!(safe_relative("[Content_Types].xml"), None);
        assert_eq!(safe_relative("extension/"), None);
    }

    #[test]
    fn unpacks_a_theme_extension() {
        let dir = std::env::temp_dir().join(format!("utopia-vsix-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let vsix = dir.join("t.vsix");
        {
            let mut zip = zip::ZipWriter::new(File::create(&vsix).unwrap());
            let opts = zip::write::SimpleFileOptions::default();
            zip.start_file("extension/package.json", opts).unwrap();
            zip.write_all(
                br##"{ "name": "glow", "publisher": "acme", "version": "1.2.0", "displayName": "Glow",
                      "main": "./out/main.js",
                      "contributes": { "themes": [ { "label": "Glow Dark", "uiTheme": "vs-dark", "path": "./themes/glow.json" } ] } }"##,
            )
            .unwrap();
            zip.start_file("extension/themes/glow.json", opts).unwrap();
            zip.write_all(br##"{ "name": "Glow Dark", "colors": { "editor.background": "#000000" } }"##).unwrap();
            zip.start_file("extension/node_modules/x/index.js", opts).unwrap();
            zip.write_all(b"skip me").unwrap();
            zip.finish().unwrap();
        }
        let dest = dir.join("ext");
        let v = install(&json!({"vsix": vsix.to_string_lossy(), "dest": dest.to_string_lossy()})).unwrap();
        assert_eq!(v["id"], "acme.glow");
        assert_eq!(v["name"], "Glow");
        assert_eq!(v["runsCode"], true);
        assert_eq!(v["themes"][0]["name"], "Glow Dark");
        assert!(dest.join("acme.glow-1.2.0/themes/glow.json").is_file());
        assert!(!dest.join("acme.glow-1.2.0/node_modules").exists());
        // Installing again replaces the folder instead of failing.
        assert!(install(&json!({"vsix": vsix.to_string_lossy(), "dest": dest.to_string_lossy()})).is_ok());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
