//! Decides whether a release on GitHub is an update for this copy of the
//! app, and which of its files to download.

use crate::ffi::{arg_str, CallResult};
use serde_json::{json, Value};
use std::cmp::Ordering;

/// A version such as 0.3.0 or 1.2: one to four numbers with dots between.
fn parse_version(text: &str) -> Option<Vec<u64>> {
    let parts: Vec<&str> = text.split('.').collect();
    if parts.len() > 4 {
        return None;
    }
    parts
        .iter()
        .map(|p| if p.bytes().all(|b| b.is_ascii_digit()) { p.parse().ok() } else { None })
        .collect()
}

/// Compares number by number; a part that is missing counts as zero.
fn compare(a: &[u64], b: &[u64]) -> Ordering {
    (0..a.len().max(b.len()))
        .map(|i| a.get(i).copied().unwrap_or(0).cmp(&b.get(i).copied().unwrap_or(0)))
        .find(|o| *o != Ordering::Equal)
        .unwrap_or(Ordering::Equal)
}

/// The checksum in a digest such as "sha256:0fe7…", in lower case.
fn sha256(digest: &Value) -> Option<String> {
    let hex = digest.as_str()?.strip_prefix("sha256:")?;
    (hex.len() == 64 && hex.bytes().all(|b| b.is_ascii_hexdigit())).then(|| hex.to_ascii_lowercase())
}

/// Takes `release` (a release as GitHub's API describes it, as an object or
/// as text) and `current` (this copy's version). Replies with `status`
/// "newer" or "current", the release's `version`, and for a newer one its
/// `tag`, `title`, `notes`, `page` and the `asset` to download.
pub fn offer(a: &Value) -> CallResult {
    let parsed;
    let release = match a.get("release") {
        Some(Value::String(text)) => {
            parsed = serde_json::from_str::<Value>(text).unwrap_or(Value::Null);
            &parsed
        }
        Some(other) => other,
        None => return Err("missing argument 'release'".into()),
    };
    let tag = release
        .get("tag_name")
        .and_then(Value::as_str)
        .ok_or("GitHub's reply did not describe a release")?;
    let version = tag.strip_prefix('v').unwrap_or(tag);
    let theirs = parse_version(version)
        .ok_or_else(|| format!("The newest release is tagged “{tag}”, which is not a version number"))?;
    let current = arg_str(a, "current")?;
    let ours = parse_version(current)
        .ok_or_else(|| format!("This copy's version, “{current}”, is not a version number"))?;

    let flag = |key: &str| release.get(key).and_then(Value::as_bool).unwrap_or(false);
    if compare(&theirs, &ours) != Ordering::Greater || flag("draft") || flag("prerelease") {
        return Ok(json!({ "status": "current", "version": version }));
    }

    // The name is the one the release script gives the notarized app.
    let wanted = format!("Utopia-{version}-mac.zip");
    let asset = release
        .get("assets")
        .and_then(Value::as_array)
        .and_then(|assets| {
            assets.iter().find(|x| {
                x.get("name").and_then(Value::as_str) == Some(wanted.as_str())
                    && x.get("state").and_then(Value::as_str).map_or(true, |s| s == "uploaded")
            })
        })
        .ok_or_else(|| format!("Utopia {version} is out, but its release has no download for this Mac ({wanted})"))?;

    Ok(json!({
        "status": "newer",
        "version": version,
        "tag": tag,
        "title": release.get("name").and_then(Value::as_str).filter(|s| !s.is_empty()).unwrap_or(tag),
        "notes": release.get("body").and_then(Value::as_str).unwrap_or(""),
        "page": release.get("html_url").and_then(Value::as_str).unwrap_or(""),
        "asset": {
            "id": asset.get("id").and_then(Value::as_u64).unwrap_or(0),
            "name": wanted,
            "size": asset.get("size").and_then(Value::as_u64).unwrap_or(0),
            "sha256": asset.get("digest").and_then(sha256),
            "url": asset.get("browser_download_url").and_then(Value::as_str).unwrap_or(""),
        },
    }))
}

#[cfg(test)]
mod tests {
    use serde_json::{json, Value};

    const DIGEST: &str = "0fe7279b586f133646f67d8b55a9e049b1536e05b92b3ba3c9b20201651eece8";

    fn release(tag: &str) -> Value {
        let version = tag.trim_start_matches('v');
        json!({
            "tag_name": tag,
            "name": format!("Utopia {version}"),
            "draft": false,
            "prerelease": false,
            "html_url": format!("https://github.com/someone/utopia/releases/tag/{tag}"),
            "body": "What is new.",
            "assets": [
                {
                    "id": 3,
                    "name": "notes.txt",
                    "size": 12,
                    "state": "uploaded",
                    "digest": "sha256:1111111111111111111111111111111111111111111111111111111111111111",
                    "browser_download_url": format!("https://github.com/someone/utopia/releases/download/{tag}/notes.txt"),
                },
                {
                    "id": 7,
                    "name": format!("Utopia-{version}-mac.zip"),
                    "size": 6052729,
                    "state": "uploaded",
                    "digest": format!("sha256:{DIGEST}"),
                    "browser_download_url": format!("https://github.com/someone/utopia/releases/download/{tag}/Utopia-{version}-mac.zip"),
                },
            ],
        })
    }

    fn offer(release: Value, current: &str) -> Result<Value, String> {
        super::offer(&json!({ "release": release, "current": current }))
    }

    #[test]
    fn a_higher_version_is_offered_with_its_download() {
        let o = offer(release("v0.3.0"), "0.2.0").unwrap();
        assert_eq!(o["status"], "newer");
        assert_eq!(o["version"], "0.3.0");
        assert_eq!(o["tag"], "v0.3.0");
        assert_eq!(o["title"], "Utopia 0.3.0");
        assert_eq!(o["notes"], "What is new.");
        assert_eq!(o["page"], "https://github.com/someone/utopia/releases/tag/v0.3.0");
        assert_eq!(o["asset"]["id"], 7);
        assert_eq!(o["asset"]["name"], "Utopia-0.3.0-mac.zip");
        assert_eq!(o["asset"]["size"], 6052729);
        assert_eq!(
            o["asset"]["url"],
            "https://github.com/someone/utopia/releases/download/v0.3.0/Utopia-0.3.0-mac.zip"
        );
    }

    #[test]
    fn the_same_version_is_current() {
        let o = offer(release("v0.3.0"), "0.3.0").unwrap();
        assert_eq!(o["status"], "current");
        assert_eq!(o["version"], "0.3.0");
        assert!(o.get("asset").map_or(true, Value::is_null));
    }

    #[test]
    fn an_older_release_is_not_offered() {
        assert_eq!(offer(release("v0.2.0"), "0.3.0").unwrap()["status"], "current");
    }

    #[test]
    fn versions_compare_by_number_not_by_text() {
        assert_eq!(offer(release("v0.10.0"), "0.9.0").unwrap()["status"], "newer");
        assert_eq!(offer(release("v0.9.0"), "0.10.0").unwrap()["status"], "current");
    }

    #[test]
    fn a_missing_part_of_a_version_counts_as_zero() {
        assert_eq!(offer(release("v1.0"), "1.0.0").unwrap()["status"], "current");
        assert_eq!(offer(release("v1.0.1"), "1.0").unwrap()["status"], "newer");
    }

    #[test]
    fn a_tag_without_the_v_is_read_the_same_way() {
        let o = offer(release("0.3.0"), "0.2.0").unwrap();
        assert_eq!(o["status"], "newer");
        assert_eq!(o["version"], "0.3.0");
        assert_eq!(o["asset"]["name"], "Utopia-0.3.0-mac.zip");
    }

    #[test]
    fn a_draft_is_not_offered() {
        let mut r = release("v0.3.0");
        r["draft"] = json!(true);
        assert_eq!(offer(r, "0.2.0").unwrap()["status"], "current");
    }

    #[test]
    fn a_prerelease_is_not_offered() {
        let mut r = release("v0.3.0");
        r["prerelease"] = json!(true);
        assert_eq!(offer(r, "0.2.0").unwrap()["status"], "current");
    }

    #[test]
    fn a_tag_that_is_not_a_version_is_an_error() {
        let e = offer(release("nightly"), "0.2.0").unwrap_err();
        assert!(e.contains("nightly"), "{e}");
        assert!(offer(release("v0.3.0-beta1"), "0.2.0").is_err());
        assert!(offer(release("v0..3"), "0.2.0").is_err());
    }

    #[test]
    fn a_current_version_that_is_not_a_version_is_an_error() {
        let e = offer(release("v0.3.0"), "dev").unwrap_err();
        assert!(e.contains("dev"), "{e}");
    }

    #[test]
    fn a_newer_release_without_this_macs_download_is_an_error() {
        let mut r = release("v0.3.0");
        r["assets"].as_array_mut().unwrap().pop();
        let e = offer(r, "0.2.0").unwrap_err();
        assert!(e.contains("Utopia-0.3.0-mac.zip"), "{e}");
    }

    #[test]
    fn a_download_that_has_not_finished_uploading_is_not_used() {
        let mut r = release("v0.3.0");
        r["assets"][1]["state"] = json!("starter");
        let e = offer(r, "0.2.0").unwrap_err();
        assert!(e.contains("Utopia-0.3.0-mac.zip"), "{e}");
    }

    #[test]
    fn the_checksum_comes_from_the_digest_in_lower_case() {
        let mut r = release("v0.3.0");
        r["assets"][1]["digest"] = json!(format!("sha256:{}", DIGEST.to_uppercase()));
        assert_eq!(offer(r, "0.2.0").unwrap()["asset"]["sha256"], DIGEST);
    }

    #[test]
    fn a_download_without_a_usable_digest_has_no_checksum() {
        for digest in [json!(null), json!("sha512:abcdef"), json!("sha256:xyz"), json!("sha256:abc123")] {
            let mut r = release("v0.3.0");
            r["assets"][1]["digest"] = digest.clone();
            let o = offer(r, "0.2.0").unwrap();
            assert!(o["asset"]["sha256"].is_null(), "{digest} gave {}", o["asset"]["sha256"]);
        }
    }

    #[test]
    fn a_release_given_as_text_is_parsed() {
        let text = release("v0.3.0").to_string();
        let o = super::offer(&json!({ "release": text, "current": "0.2.0" })).unwrap();
        assert_eq!(o["status"], "newer");
    }

    #[test]
    fn something_that_is_not_a_release_is_an_error() {
        let e = offer(json!({"message": "Not Found"}), "0.2.0").unwrap_err();
        assert!(e.contains("did not describe a release"), "{e}");
        let e = super::offer(&json!({ "release": "<html>", "current": "0.2.0" })).unwrap_err();
        assert!(e.contains("did not describe a release"), "{e}");
    }

    #[test]
    fn the_core_answers_update_offer() {
        let o = crate::ffi::dispatch("update.offer", &json!({ "release": release("v0.3.0"), "current": "0.2.0" })).unwrap();
        assert_eq!(o["status"], "newer");
    }
}
