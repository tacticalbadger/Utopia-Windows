//! Git, by running the user's own `git`. That keeps their config, hooks,
//! credential helpers and SSH setup working exactly as in a terminal.

use crate::ffi::{arg_bool, arg_str, arg_strs, arg_u64, CallResult};
use crate::graph;
use serde_json::{json, Value};
use std::process::{Command, Stdio};

const MAX_OUTPUT: usize = 6 * 1024 * 1024;

fn command(root: &str) -> Command {
    let mut c = Command::new("git");
    c.current_dir(root);
    // Homebrew's folders, which an app started from the Dock is not given.
    #[cfg(not(windows))]
    {
        let path = std::env::var("PATH").unwrap_or_default();
        c.env("PATH", format!("/opt/homebrew/bin:/usr/local/bin:{path}"));
    }
    crate::rpc::quiet(&mut c);
    c.env("GIT_TERMINAL_PROMPT", "0")
        .env("GIT_OPTIONAL_LOCKS", "0")
        .env("GIT_PAGER", "cat")
        .env("PAGER", "cat")
        .stdin(Stdio::null());
    c
}

struct Output {
    code: i32,
    out: String,
    err: String,
}

fn exec(root: &str, args: &[&str]) -> Result<Output, String> {
    let output = command(root)
        .args(args)
        .output()
        .map_err(|e| format!("git could not be started: {e}"))?;
    let mut stdout = output.stdout;
    let truncated = stdout.len() > MAX_OUTPUT;
    stdout.truncate(MAX_OUTPUT);
    let mut out = String::from_utf8_lossy(&stdout).into_owned();
    if truncated {
        out.push_str("\n… output cut short …\n");
    }
    Ok(Output {
        code: output.status.code().unwrap_or(-1),
        out,
        err: String::from_utf8_lossy(&output.stderr).into_owned(),
    })
}

/// Runs git and returns its output, or its error text when it fails.
fn git(root: &str, args: &[&str]) -> Result<String, String> {
    let o = exec(root, args)?;
    if o.code == 0 {
        Ok(o.out)
    } else {
        Err(if o.err.trim().is_empty() { o.out } else { o.err }.trim().to_string())
    }
}

/// Runs any git command: `{root, args}` gives `{code, out, err}`.
pub fn run(a: &Value) -> CallResult {
    let root = arg_str(a, "root")?;
    let args = arg_strs(a, "args");
    let refs: Vec<&str> = args.iter().map(String::as_str).collect();
    let o = exec(root, &refs)?;
    Ok(json!({"code": o.code, "out": o.out, "err": o.err}))
}

/// Parses `git status --porcelain=v2 --branch -z`.
pub fn parse_status(raw: &str) -> Value {
    let mut branch = String::new();
    let mut oid = String::new();
    let mut upstream = Value::Null;
    let (mut ahead, mut behind) = (0i64, 0i64);
    let mut files = Vec::new();
    let mut tokens = raw.split('\0');
    while let Some(token) = tokens.next() {
        if let Some(header) = token.strip_prefix("# ") {
            if let Some(v) = header.strip_prefix("branch.oid ") {
                oid = v.to_string();
            } else if let Some(v) = header.strip_prefix("branch.head ") {
                branch = v.to_string();
            } else if let Some(v) = header.strip_prefix("branch.upstream ") {
                upstream = json!(v);
            } else if let Some(v) = header.strip_prefix("branch.ab ") {
                for part in v.split(' ') {
                    if let Some(n) = part.strip_prefix('+') {
                        ahead = n.parse().unwrap_or(0);
                    } else if let Some(n) = part.strip_prefix('-') {
                        behind = n.parse().unwrap_or(0);
                    }
                }
            }
        } else if let Some(rest) = token.strip_prefix("1 ") {
            let parts: Vec<&str> = rest.splitn(8, ' ').collect();
            if parts.len() == 8 {
                files.push(file_entry(parts[0], parts[7], None, false));
            }
        } else if let Some(rest) = token.strip_prefix("2 ") {
            let parts: Vec<&str> = rest.splitn(9, ' ').collect();
            let original = tokens.next();
            if parts.len() == 9 {
                files.push(file_entry(parts[0], parts[8], original, false));
            }
        } else if let Some(rest) = token.strip_prefix("u ") {
            let parts: Vec<&str> = rest.splitn(10, ' ').collect();
            if parts.len() == 10 {
                files.push(file_entry(parts[0], parts[9], None, true));
            }
        } else if let Some(path) = token.strip_prefix("? ") {
            files.push(json!({"path": path, "x": "?", "y": "?", "conflict": false}));
        }
    }
    json!({
        "repo": true,
        "branch": branch,
        "oid": oid,
        "upstream": upstream,
        "ahead": ahead,
        "behind": behind,
        "files": files,
    })
}

fn file_entry(xy: &str, path: &str, original: Option<&str>, conflict: bool) -> Value {
    let mut chars = xy.chars();
    let x = chars.next().unwrap_or('.').to_string();
    let y = chars.next().unwrap_or('.').to_string();
    json!({"path": path, "x": x, "y": y, "orig": original, "conflict": conflict})
}

/// `{root}` → the repository's state, or `{repo: false}` outside a repository.
pub fn status(a: &Value) -> CallResult {
    let path = arg_str(a, "root")?;
    let Ok(top) = git(path, &["rev-parse", "--show-toplevel"]) else {
        return Ok(json!({"repo": false}));
    };
    let root = top.trim().to_string();
    let raw = git(&root, &["--no-optional-locks", "status", "--porcelain=v2", "--branch", "-z"])?;
    let mut v = parse_status(&raw);
    v["root"] = json!(root);
    Ok(v)
}

fn parse_decoration(decoration: &str) -> Vec<Value> {
    let mut refs = Vec::new();
    for raw in decoration.split(", ") {
        let raw = raw.trim();
        if raw.is_empty() {
            continue;
        }
        let (is_head, name) = match raw.strip_prefix("HEAD -> ") {
            Some(n) => (true, n),
            None => (false, raw),
        };
        let name = name.strip_prefix("tag: ").unwrap_or(name);
        if name == "HEAD" {
            refs.push(json!({"name": "HEAD", "kind": "detached"}));
        } else if let Some(n) = name.strip_prefix("refs/heads/") {
            refs.push(json!({"name": n, "kind": if is_head { "head" } else { "local" }}));
        } else if let Some(n) = name.strip_prefix("refs/remotes/") {
            if !n.ends_with("/HEAD") {
                refs.push(json!({"name": n, "kind": "remote"}));
            }
        } else if let Some(n) = name.strip_prefix("refs/tags/") {
            refs.push(json!({"name": n, "kind": "tag"}));
        }
    }
    refs
}

/// `{root, limit, wip}` → the commit graph, newest first. With `wip` true a
/// row for the uncommitted changes is put on top of HEAD.
pub fn log(a: &Value) -> CallResult {
    let root = arg_str(a, "root")?;
    let limit = arg_u64(a, "limit", 2000).to_string();
    let head = git(root, &["rev-parse", "HEAD"]).map(|s| s.trim().to_string()).ok();
    let Some(head) = head else {
        return Ok(json!({"rows": [], "maxCols": 1, "head": null}));
    };
    let raw = git(
        root,
        &[
            "log",
            "--exclude=refs/stash",
            "--all",
            "HEAD",
            "--date-order",
            "-n",
            &limit,
            "--decorate=full",
            "--format=%H%x1f%P%x1f%an%x1f%ae%x1f%at%x1f%D%x1f%s%x1e",
        ],
    )?;

    struct Entry {
        id: String,
        parents: Vec<String>,
        author: String,
        email: String,
        time: i64,
        refs: Vec<Value>,
        subject: String,
    }
    let mut entries: Vec<Entry> = Vec::new();
    if arg_bool(a, "wip", false) {
        entries.push(Entry {
            id: "WIP".into(),
            parents: vec![head.clone()],
            author: String::new(),
            email: String::new(),
            time: 0,
            refs: vec![],
            subject: "Uncommitted changes".into(),
        });
    }
    for record in raw.split('\x1e') {
        let record = record.trim_start_matches(['\n', '\r']);
        if record.is_empty() {
            continue;
        }
        let f: Vec<&str> = record.split('\x1f').collect();
        if f.len() < 7 {
            continue;
        }
        entries.push(Entry {
            id: f[0].to_string(),
            parents: f[1].split_whitespace().map(String::from).collect(),
            author: f[2].to_string(),
            email: f[3].to_string(),
            time: f[4].parse().unwrap_or(0),
            refs: parse_decoration(f[5]),
            subject: f[6].to_string(),
        });
    }

    let commits: Vec<graph::Commit> = entries
        .iter()
        .map(|e| graph::Commit { id: e.id.clone(), parents: e.parents.clone() })
        .collect();
    let layout = graph::layout(&commits);
    let mut max_cols = 1u32;
    let rows: Vec<Value> = entries
        .iter()
        .zip(layout.iter())
        .map(|(e, row)| {
            for line in &row.lines {
                max_cols = max_cols.max(line[0] + 1).max(line[2] + 1);
            }
            max_cols = max_cols.max(row.col + 1);
            json!({
                "id": e.id,
                "parents": e.parents,
                "author": e.author,
                "email": e.email,
                "time": e.time,
                "subject": e.subject,
                "refs": e.refs,
                "col": row.col,
                "color": row.color,
                "lines": row.lines,
            })
        })
        .collect();
    Ok(json!({"rows": rows, "maxCols": max_cols, "head": head}))
}

/// `{root}` → local branches, remote branches, tags and stashes.
pub fn refs(a: &Value) -> CallResult {
    let root = arg_str(a, "root")?;
    let raw = git(
        root,
        &[
            "for-each-ref",
            "--format=%(refname)%1f%(objectname)%1f%(upstream:short)%1f%(upstream:track)%1f%(HEAD)%1f%(committerdate:unix)%1f%(subject)",
            "refs/heads",
            "refs/remotes",
            "refs/tags",
        ],
    )
    .unwrap_or_default();
    let (mut local, mut remote, mut tags) = (Vec::new(), Vec::new(), Vec::new());
    for line in raw.lines() {
        let f: Vec<&str> = line.split('\x1f').collect();
        if f.len() < 7 {
            continue;
        }
        let entry = |name: &str| {
            json!({
                "name": name,
                "full": f[0],
                "oid": f[1],
                "upstream": f[2],
                "track": f[3],
                "current": f[4] == "*",
                "time": f[5].parse::<i64>().unwrap_or(0),
                "subject": f[6],
            })
        };
        if let Some(n) = f[0].strip_prefix("refs/heads/") {
            local.push(entry(n));
        } else if let Some(n) = f[0].strip_prefix("refs/remotes/") {
            if !n.ends_with("/HEAD") {
                remote.push(entry(n));
            }
        } else if let Some(n) = f[0].strip_prefix("refs/tags/") {
            tags.push(entry(n));
        }
    }
    let stash_raw = git(root, &["stash", "list", "--format=%gd%x1f%gs%x1f%H"]).unwrap_or_default();
    let stashes: Vec<Value> = stash_raw
        .lines()
        .filter_map(|line| {
            let f: Vec<&str> = line.split('\x1f').collect();
            (f.len() == 3).then(|| json!({"name": f[0], "subject": f[1], "oid": f[2]}))
        })
        .collect();
    Ok(json!({"local": local, "remote": remote, "tags": tags, "stashes": stashes}))
}

/// Parses `--name-status -z` output into `{status, path, orig}` entries.
pub fn parse_name_status(raw: &str) -> Vec<Value> {
    let mut out = Vec::new();
    let mut tokens = raw.split('\0').filter(|t| !t.is_empty());
    while let Some(status) = tokens.next() {
        let status = status.trim();
        let letter = status.chars().next().unwrap_or('M');
        if letter == 'R' || letter == 'C' {
            let (Some(from), Some(to)) = (tokens.next(), tokens.next()) else { break };
            out.push(json!({"status": letter.to_string(), "path": to, "orig": from}));
        } else {
            let Some(path) = tokens.next() else { break };
            out.push(json!({"status": letter.to_string(), "path": path, "orig": null}));
        }
    }
    out
}

/// `{root, commit}` → the files one commit changed (against its first parent).
pub fn commit_files(a: &Value) -> CallResult {
    let root = arg_str(a, "root")?;
    let commit = arg_str(a, "commit")?;
    let raw = git(
        root,
        &["show", "--format=", "--name-status", "-z", "--diff-merges=first-parent", commit],
    )?;
    Ok(json!(parse_name_status(&raw)))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_branch_headers_and_every_entry_kind() {
        let raw = concat!(
            "# branch.oid 1234abcd\0",
            "# branch.head main\0",
            "# branch.upstream origin/main\0",
            "# branch.ab +2 -1\0",
            "1 .M N... 100644 100644 100644 aaa bbb src/with space.rs\0",
            "1 A. N... 000000 100644 100644 aaa bbb new.rs\0",
            "2 R. N... 100644 100644 100644 aaa bbb R100 renamed.rs\0old.rs\0",
            "u UU N... 100644 100644 100644 100644 a b c clash.rs\0",
            "? notes.txt\0",
        );
        let v = parse_status(raw);
        assert_eq!(v["branch"], "main");
        assert_eq!(v["upstream"], "origin/main");
        assert_eq!(v["ahead"], 2);
        assert_eq!(v["behind"], 1);
        let files = v["files"].as_array().unwrap();
        assert_eq!(files.len(), 5);
        assert_eq!(files[0]["path"], "src/with space.rs");
        assert_eq!((files[0]["x"].as_str(), files[0]["y"].as_str()), (Some("."), Some("M")));
        assert_eq!(files[1]["x"], "A");
        assert_eq!(files[2]["path"], "renamed.rs");
        assert_eq!(files[2]["orig"], "old.rs");
        assert_eq!(files[3]["conflict"], true);
        assert_eq!(files[4]["x"], "?");
    }

    #[test]
    fn parses_decorations() {
        let refs = parse_decoration(
            "HEAD -> refs/heads/main, refs/remotes/origin/main, refs/remotes/origin/HEAD, tag: refs/tags/v1.0",
        );
        assert_eq!(refs.len(), 3);
        assert_eq!(refs[0], json!({"name": "main", "kind": "head"}));
        assert_eq!(refs[1], json!({"name": "origin/main", "kind": "remote"}));
        assert_eq!(refs[2], json!({"name": "v1.0", "kind": "tag"}));
    }

    #[test]
    fn parses_name_status_with_renames() {
        let v = parse_name_status("M\0a.rs\0R100\0old.rs\0new.rs\0D\0gone.rs\0");
        assert_eq!(v.len(), 3);
        assert_eq!(v[1]["path"], "new.rs");
        assert_eq!(v[1]["orig"], "old.rs");
        assert_eq!(v[2]["status"], "D");
    }

    fn sh(dir: &std::path::Path, args: &[&str]) {
        let ok = Command::new("git")
            .current_dir(dir)
            .args(["-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false"])
            .args(args)
            .output()
            .unwrap()
            .status
            .success();
        assert!(ok, "git {args:?} failed");
    }

    #[test]
    fn reads_a_real_repository() {
        let dir = std::env::temp_dir().join(format!("utopia-git-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let root = dir.to_string_lossy().into_owned();

        assert_eq!(status(&json!({ "root": root })).unwrap()["repo"], false);

        sh(&dir, &["init", "-q", "-b", "main"]);
        std::fs::write(dir.join("a.txt"), "one\n").unwrap();
        sh(&dir, &["add", "."]);
        sh(&dir, &["commit", "-q", "-m", "first"]);
        sh(&dir, &["checkout", "-q", "-b", "feature"]);
        std::fs::write(dir.join("b.txt"), "two\n").unwrap();
        sh(&dir, &["add", "."]);
        sh(&dir, &["commit", "-q", "-m", "second"]);
        std::fs::write(dir.join("a.txt"), "changed\n").unwrap();

        let st = status(&json!({ "root": root })).unwrap();
        assert_eq!(st["repo"], true);
        assert_eq!(st["branch"], "feature");
        assert_eq!(st["files"][0]["path"], "a.txt");
        assert_eq!(st["files"][0]["y"], "M");

        let lg = log(&json!({"root": root, "wip": true})).unwrap();
        let rows = lg["rows"].as_array().unwrap();
        assert_eq!(rows.len(), 3);
        assert_eq!(rows[0]["id"], "WIP");
        assert_eq!(rows[1]["subject"], "second");
        assert_eq!(rows[1]["refs"][0], json!({"name": "feature", "kind": "head"}));
        assert_eq!(rows[2]["refs"][0], json!({"name": "main", "kind": "local"}));
        assert_eq!(lg["maxCols"], 1);

        let rf = refs(&json!({ "root": root })).unwrap();
        assert_eq!(rf["local"].as_array().unwrap().len(), 2);

        let head = rows[1]["id"].as_str().unwrap();
        let cf = commit_files(&json!({"root": root, "commit": head})).unwrap();
        assert_eq!(cf[0]["path"], "b.txt");
        assert_eq!(cf[0]["status"], "A");

        let _ = std::fs::remove_dir_all(&dir);
    }
}
