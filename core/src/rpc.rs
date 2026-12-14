//! Runs helper programs — language servers, debug adapters, the extension
//! host — and carries their messages. Each one is a "session": a process
//! (or a socket) that speaks JSON messages framed with a Content-Length
//! header, as the language-server and debug-adapter protocols do.
//!
//! Messages arriving from a session are handed to one callback, on the
//! session's own reader thread, as JSON text:
//!   {"kind":"message","session":3,"message":{...}}
//!   {"kind":"stderr","session":3,"text":"..."}
//!   {"kind":"exit","session":3,"code":0}

use crate::ffi::{arg_str, arg_strs, arg_u64, CallResult};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{Shutdown, TcpStream};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{channel, Sender};
use std::sync::{Arc, Mutex, OnceLock, RwLock};
use std::thread;
use std::time::Duration;

type Sink = Box<dyn Fn(Value) + Send + Sync>;

fn sink() -> &'static RwLock<Option<Sink>> {
    static SINK: OnceLock<RwLock<Option<Sink>>> = OnceLock::new();
    SINK.get_or_init(|| RwLock::new(None))
}

/// Sets where session events go. `None` drops them.
pub fn set_sink(new: Option<Sink>) {
    *sink().write().unwrap() = new;
}

pub(crate) fn emit(event: Value) {
    if let Some(f) = sink().read().unwrap().as_ref() {
        f(event);
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Framing {
    /// `Content-Length: N`, a blank line, then N bytes of JSON.
    ContentLength,
    /// One JSON message per line.
    Lines,
}

struct Session {
    outbox: Sender<Vec<u8>>,
    child: Mutex<Option<Child>>,
    socket: Option<TcpStream>,
    framing: Framing,
}

fn sessions() -> &'static Mutex<HashMap<u64, Arc<Session>>> {
    static STORE: OnceLock<Mutex<HashMap<u64, Arc<Session>>>> = OnceLock::new();
    STORE.get_or_init(|| Mutex::new(HashMap::new()))
}

pub(crate) fn next_id() -> u64 {
    static NEXT: AtomicU64 = AtomicU64::new(1);
    NEXT.fetch_add(1, Ordering::Relaxed)
}

/// A session whose connection another part of the core owns: an alliance
/// link, once the two copies are allied.
struct Adopted {
    send: Box<dyn Fn(&Value) -> Result<(), String> + Send + Sync>,
    close: Box<dyn Fn() + Send + Sync>,
}

fn adopted() -> &'static Mutex<HashMap<u64, Arc<Adopted>>> {
    static STORE: OnceLock<Mutex<HashMap<u64, Arc<Adopted>>>> = OnceLock::new();
    STORE.get_or_init(|| Mutex::new(HashMap::new()))
}

/// Makes `id` a session that `send` and `stop` serve through these two.
pub(crate) fn adopt(
    id: u64,
    send: Box<dyn Fn(&Value) -> Result<(), String> + Send + Sync>,
    close: Box<dyn Fn() + Send + Sync>,
) {
    adopted().lock().unwrap().insert(id, Arc::new(Adopted { send, close }));
}

/// Passes on a message that arrived for an adopted session.
pub(crate) fn deliver(id: u64, message: Value) {
    emit(json!({"kind": "message", "session": id, "message": message}));
}

/// An adopted session is over.
pub(crate) fn ended(id: u64) {
    let gone = adopted().lock().unwrap().remove(&id);
    drop(gone);
    emit(json!({"kind": "exit", "session": id, "code": null}));
}

fn framing(a: &Value) -> Framing {
    match a.get("framing").and_then(Value::as_str) {
        Some("lines") => Framing::Lines,
        _ => Framing::ContentLength,
    }
}

/// Reads one message. `Ok(None)` is the end of the stream.
fn read_message(reader: &mut impl BufRead, framing: Framing) -> std::io::Result<Option<Vec<u8>>> {
    match framing {
        Framing::Lines => loop {
            let mut line = Vec::new();
            if reader.read_until(b'\n', &mut line)? == 0 {
                return Ok(None);
            }
            if !line.iter().all(|b| b.is_ascii_whitespace()) {
                return Ok(Some(line));
            }
        },
        Framing::ContentLength => {
            let mut length: Option<usize> = None;
            loop {
                let mut line = String::new();
                if reader.read_line(&mut line)? == 0 {
                    return Ok(None);
                }
                let line = line.trim_end();
                if line.is_empty() {
                    if length.is_some() {
                        break;
                    }
                    continue;
                }
                if let Some((name, value)) = line.split_once(':') {
                    if name.trim().eq_ignore_ascii_case("content-length") {
                        length = value.trim().parse().ok();
                    }
                }
            }
            let mut body = vec![0u8; length.unwrap_or(0)];
            reader.read_exact(&mut body)?;
            Ok(Some(body))
        }
    }
}

fn frame(message: &Value, framing: Framing) -> Vec<u8> {
    let body = message.to_string();
    match framing {
        Framing::ContentLength => format!("Content-Length: {}\r\n\r\n{}", body.len(), body).into_bytes(),
        Framing::Lines => format!("{body}\n").into_bytes(),
    }
}

/// Reads messages until the stream ends, passing each one on.
fn pump(id: u64, reader: impl Read, framing: Framing) {
    let mut reader = BufReader::with_capacity(1 << 16, reader);
    loop {
        match read_message(&mut reader, framing) {
            Ok(Some(bytes)) => match serde_json::from_slice::<Value>(&bytes) {
                Ok(message) => emit(json!({"kind": "message", "session": id, "message": message})),
                Err(e) => emit(json!({"kind": "stderr", "session": id, "text": format!("unreadable message: {e}\n")})),
            },
            Ok(None) | Err(_) => break,
        }
    }
}

/// Writes queued messages on a thread of its own, so a slow reader at the
/// other end never holds up the caller.
fn writer_thread(mut out: impl Write + Send + 'static) -> Sender<Vec<u8>> {
    let (tx, rx) = channel::<Vec<u8>>();
    thread::spawn(move || {
        for bytes in rx {
            if out.write_all(&bytes).and_then(|_| out.flush()).is_err() {
                break;
            }
        }
    });
    tx
}

/// Starts a program with no console window of its own. Windows gives one to
/// every console program that an app without a console starts, and it
/// flashes up on screen. Elsewhere this changes nothing.
pub(crate) fn quiet(cmd: &mut Command) -> &mut Command {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        cmd.creation_flags(CREATE_NO_WINDOW);
    }
    cmd
}

/// Ends a program this module started, and on Windows the programs it
/// started in turn: one installed by npm is started through a `.cmd` file,
/// so the child here is the command interpreter and the program itself is
/// that one's child, which ending the interpreter alone would leave running.
fn end(child: &mut Child) {
    #[cfg(windows)]
    {
        let mut kill = Command::new("taskkill");
        kill.args(["/T", "/F", "/PID", &child.id().to_string()])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null());
        let _ = quiet(&mut kill).status();
    }
    let _ = child.kill();
}

/// `{command, args, cwd, env, framing}` → `{session}`. Starts a program and
/// begins reading its messages.
pub fn start(a: &Value) -> CallResult {
    let command = arg_str(a, "command")?;
    let framing = framing(a);
    let mut cmd = Command::new(command);
    cmd.args(arg_strs(a, "args"))
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    if let Some(cwd) = a.get("cwd").and_then(Value::as_str) {
        if !cwd.is_empty() {
            cmd.current_dir(cwd);
        }
    }
    if let Some(env) = a.get("env").and_then(Value::as_object) {
        for (key, value) in env {
            match value.as_str() {
                Some(v) => cmd.env(key, v),
                None => cmd.env_remove(key),
            };
        }
    }
    let mut child = quiet(&mut cmd).spawn().map_err(|e| format!("{command} could not be started: {e}"))?;
    let stdin = child.stdin.take().ok_or("the program has no input")?;
    let stdout = child.stdout.take().ok_or("the program has no output")?;
    let stderr = child.stderr.take();
    let id = next_id();
    let session = Arc::new(Session {
        outbox: writer_thread(stdin),
        child: Mutex::new(Some(child)),
        socket: None,
        framing,
    });
    sessions().lock().unwrap().insert(id, session.clone());

    if let Some(mut stderr) = stderr {
        thread::spawn(move || {
            let mut buffer = [0u8; 8192];
            while let Ok(n) = stderr.read(&mut buffer) {
                if n == 0 {
                    break;
                }
                emit(json!({"kind": "stderr", "session": id, "text": String::from_utf8_lossy(&buffer[..n])}));
            }
        });
    }
    thread::spawn(move || {
        pump(id, stdout, framing);
        // The output closed: collect the exit status and report it.
        let code = session
            .child
            .lock()
            .unwrap()
            .take()
            .and_then(|mut c| c.wait().ok())
            .and_then(|s| s.code());
        sessions().lock().unwrap().remove(&id);
        emit(json!({"kind": "exit", "session": id, "code": code}));
    });
    Ok(json!({ "session": id }))
}

/// `{host, port, framing}` → `{session}`. Talks to a program that is already
/// listening on a socket (some debug adapters work this way).
pub fn connect(a: &Value) -> CallResult {
    let host = a.get("host").and_then(Value::as_str).unwrap_or("127.0.0.1");
    let port = arg_u64(a, "port", 0) as u16;
    let framing = framing(a);
    // The adapter may still be starting, so try for a few seconds.
    let mut stream = None;
    let mut last = String::new();
    for _ in 0..40 {
        match TcpStream::connect((host, port)) {
            Ok(s) => {
                stream = Some(s);
                break;
            }
            Err(e) => {
                last = e.to_string();
                thread::sleep(Duration::from_millis(125));
            }
        }
    }
    let stream = stream.ok_or(format!("{host}:{port} could not be reached: {last}"))?;
    let reader = stream.try_clone().map_err(|e| e.to_string())?;
    let writer = stream.try_clone().map_err(|e| e.to_string())?;
    let id = next_id();
    let session = Arc::new(Session {
        outbox: writer_thread(writer),
        child: Mutex::new(None),
        socket: Some(stream),
        framing,
    });
    sessions().lock().unwrap().insert(id, session);
    thread::spawn(move || {
        pump(id, reader, framing);
        sessions().lock().unwrap().remove(&id);
        emit(json!({"kind": "exit", "session": id, "code": null}));
    });
    Ok(json!({ "session": id }))
}

/// `{session, message}` queues one message for a session.
pub fn send(a: &Value) -> CallResult {
    let id = arg_u64(a, "session", 0);
    let message = a.get("message").ok_or("missing argument 'message'")?;
    let session = sessions().lock().unwrap().get(&id).cloned();
    let Some(session) = session else {
        let other = adopted().lock().unwrap().get(&id).cloned().ok_or("that session has ended")?;
        (other.send)(message)?;
        return Ok(json!(true));
    };
    session
        .outbox
        .send(frame(message, session.framing))
        .map_err(|_| "that session has ended".to_string())?;
    Ok(json!(true))
}

/// `{session}` ends a session: the program is killed, the socket closed.
pub fn stop(a: &Value) -> CallResult {
    let id = arg_u64(a, "session", 0);
    let session = sessions().lock().unwrap().remove(&id);
    if let Some(session) = session {
        if let Some(child) = session.child.lock().unwrap().as_mut() {
            end(child);
        }
        if let Some(socket) = &session.socket {
            let _ = socket.shutdown(Shutdown::Both);
        }
    }
    let other = adopted().lock().unwrap().remove(&id);
    if let Some(other) = other {
        (other.close)();
    }
    Ok(json!(true))
}

/// The environment a terminal would have. Windows gives every program the
/// account's whole environment, however it was started, so it is this
/// program's own.
#[cfg(windows)]
pub fn login_env(_a: &Value) -> CallResult {
    let mut env = serde_json::Map::new();
    for (key, value) in std::env::vars_os() {
        env.insert(key.to_string_lossy().into_owned(), json!(value.to_string_lossy()));
    }
    Ok(Value::Object(env))
}

/// The environment a terminal would have: the user's login shell is asked
/// for it, because an app started from the Dock gets only a bare PATH.
#[cfg(not(windows))]
pub fn login_env(_a: &Value) -> CallResult {
    let shell = std::env::var("SHELL").unwrap_or_else(|_| "/bin/zsh".into());
    let marker = "__UTOPIA_ENV__";
    let mut child = Command::new(&shell)
        .args(["-l", "-i", "-c", &format!("printf '%s' {marker}; /usr/bin/env -0")])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|e| format!("{shell} could not be started: {e}"))?;
    let mut stdout = child.stdout.take().ok_or("no output")?;
    let (tx, rx) = channel();
    thread::spawn(move || {
        let mut out = Vec::new();
        let _ = stdout.read_to_end(&mut out);
        let _ = tx.send(out);
    });
    // A shell profile that waits for input must not hang the app.
    let out = match rx.recv_timeout(Duration::from_secs(8)) {
        Ok(out) => out,
        Err(_) => {
            let _ = child.kill();
            return Err("the login shell did not answer in time".into());
        }
    };
    let _ = child.wait();
    let text = String::from_utf8_lossy(&out);
    let body = text.split_once(marker).map(|(_, rest)| rest).unwrap_or("");
    let mut env = serde_json::Map::new();
    for entry in body.split('\0') {
        if let Some((key, value)) = entry.split_once('=') {
            if !key.is_empty() && !key.contains(char::is_whitespace) {
                env.insert(key.to_string(), json!(value));
            }
        }
    }
    if env.is_empty() {
        return Err("the login shell printed no environment".into());
    }
    Ok(Value::Object(env))
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::io::Cursor;
    use std::sync::mpsc::Receiver;

    #[test]
    fn frames_and_reads_content_length_messages() {
        let a = frame(&json!({"id": 1, "text": "héllo"}), Framing::ContentLength);
        let b = frame(&json!({"id": 2}), Framing::ContentLength);
        let mut reader = Cursor::new([a, b].concat());
        let first: Value = serde_json::from_slice(&read_message(&mut reader, Framing::ContentLength).unwrap().unwrap()).unwrap();
        let second: Value = serde_json::from_slice(&read_message(&mut reader, Framing::ContentLength).unwrap().unwrap()).unwrap();
        assert_eq!(first["text"], "héllo");
        assert_eq!(second["id"], 2);
        assert!(read_message(&mut reader, Framing::ContentLength).unwrap().is_none());
    }

    #[test]
    fn reads_headers_in_any_case_and_skips_others() {
        let raw = b"Content-Type: application/json\r\ncontent-length: 2\r\n\r\n{}";
        let mut reader = Cursor::new(raw.to_vec());
        assert_eq!(read_message(&mut reader, Framing::ContentLength).unwrap().unwrap(), b"{}");
    }

    /// Tests share one sink, so each test listens only for its own session.
    pub(crate) fn listen() -> Receiver<Value> {
        static SENDERS: OnceLock<Mutex<Vec<Sender<Value>>>> = OnceLock::new();
        let senders = SENDERS.get_or_init(|| {
            set_sink(Some(Box::new(|event| {
                for tx in SENDERS.get().unwrap().lock().unwrap().iter() {
                    let _ = tx.send(event.clone());
                }
            })));
            Mutex::new(Vec::new())
        });
        let (tx, rx) = channel();
        senders.lock().unwrap().push(tx);
        rx
    }

    fn next_for(rx: &Receiver<Value>, id: u64, kind: &str) -> Value {
        loop {
            let event = rx.recv_timeout(Duration::from_secs(10)).expect("an event");
            if event["session"] == id && event["kind"] == kind {
                return event;
            }
        }
    }

    /// A program that sends back what it is given, and how the two are
    /// framed for it: `cat` returns bytes as they come; Windows has no such
    /// program, so its command interpreter reads one line and prints it.
    fn echo() -> Value {
        if cfg!(windows) {
            json!({"command": "cmd", "args": ["/d", "/v:on", "/c", "set /p line=&echo(!line!"], "framing": "lines"})
        } else {
            json!({"command": "/bin/cat", "args": []})
        }
    }

    /// A command line for the system's own shell.
    fn shell(unix: &str, windows: &str) -> (&'static str, Vec<String>) {
        if cfg!(windows) {
            ("cmd", vec!["/d".into(), "/c".into(), windows.into()])
        } else {
            ("/bin/sh", vec!["-c".into(), unix.into()])
        }
    }

    #[test]
    fn a_program_echoes_messages_and_reports_its_exit() {
        let rx = listen();
        let started = start(&echo()).unwrap();
        let id = started["session"].as_u64().unwrap();
        send(&json!({"session": id, "message": {"jsonrpc": "2.0", "method": "ping", "params": [1, 2]}})).unwrap();
        let event = next_for(&rx, id, "message");
        assert_eq!(event["message"]["method"], "ping");
        assert_eq!(event["message"]["params"][1], 2);
        stop(&json!({ "session": id })).unwrap();
        assert!(send(&json!({"session": id, "message": {}})).is_err());
    }

    #[test]
    fn stderr_and_exit_codes_are_reported() {
        let rx = listen();
        let (command, args) = shell("echo oops >&2; exit 3", "echo oops 1>&2& exit 3");
        let started = start(&json!({"command": command, "args": args})).unwrap();
        let id = started["session"].as_u64().unwrap();
        let mut saw_stderr = false;
        loop {
            let event = rx.recv_timeout(Duration::from_secs(10)).expect("an event");
            if event["session"] != id {
                continue;
            }
            if event["kind"] == "stderr" {
                saw_stderr = event["text"].as_str().unwrap().contains("oops");
            }
            if event["kind"] == "exit" {
                assert_eq!(event["code"], 3);
                break;
            }
        }
        assert!(saw_stderr);
    }

    #[test]
    fn line_framing_and_the_environment_are_passed_through() {
        let rx = listen();
        // The Windows interpreter cannot be handed a quotation mark inside
        // an argument, so there the variable holds the whole message.
        let (command, args) = shell("printf '{\"value\":\"%s\"}\\n' \"$UTOPIA_TEST\"", "echo %UTOPIA_TEST%");
        let value = if cfg!(windows) { "{\"value\":\"from-env\"}" } else { "from-env" };
        let started = start(&json!({
            "command": command,
            "args": args,
            "env": {"UTOPIA_TEST": value},
            "framing": "lines",
        }))
        .unwrap();
        let id = started["session"].as_u64().unwrap();
        assert_eq!(next_for(&rx, id, "message")["message"]["value"], "from-env");
    }

    #[test]
    fn a_missing_program_is_an_error() {
        assert!(start(&json!({"command": "/nonexistent/utopia-test-program"})).is_err());
    }
}
