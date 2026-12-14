//! Alliance: the connection between two copies of Utopia, a prime and a
//! worker. The worker listens; the prime calls. Each copy has a key of its
//! own, and every connection is encrypted with each end proving its key.
//!
//! ```text
//! Frame       2-byte big-endian length, then that many bytes.
//! Handshake   Noise_XX_25519_ChaChaPoly_BLAKE2s, prologue "utopia-alliance/1",
//!             the prime initiates, payloads empty. h = the handshake hash.
//! After it    one frame = one Noise transport message = one JSON value,
//!             at most 60000 bytes of JSON text.
//! Known peer  each side sends {"hello": H} and expects the same; then allied.
//! Forming     P→W {"form":"commit","commit":hex(SHA-256(Np)),"hello":H}   Np: 32 random bytes
//!             W→P {"form":"nonce","nonce":hex(Nw),"hello":H}              Nw: 32 random bytes
//!             P→W {"form":"reveal","nonce":hex(Np)}      W checks the commitment, else closes
//!             code = (first 4 bytes of SHA-256(h ‖ Np ‖ Nw), big-endian) mod 1000000,
//!                    six digits with leading zeros. Both show it.
//!             W→P {"form":"allowed"} → allied;  {"form":"refused"} → closed.
//! ```
//!
//! The six digits are what the owner compares on the two screens. The prime
//! commits to its number before it sees the worker's, so somebody in the
//! middle cannot try numbers until the two codes agree.
//!
//! What happens to a link is reported through the core's event sink:
//!   {"kind":"alliance","link":7,"event":"code","code":"042917","key":"…","hello":{…}}
//!   {"kind":"alliance","link":7,"event":"allied","key":"…","hello":{…}}
//!   {"kind":"alliance","link":7,"event":"refused","reason":"refused"}     (prime)
//!   {"kind":"alliance","link":7,"event":"gone"}                           (worker)
//!   {"kind":"alliance","link":7,"event":"locked","key":"…"}               (worker)
//! "refused" has the reason "refused", "other-worker", "allied-already",
//! "expired" or "closed". "locked" says that three requests to form an
//! alliance did not finish and no more are taken until the port is opened
//! afresh: a caller knows the code before the worker shows it, and could
//! otherwise go on asking until the code was one it wanted.
//! Each also has "side": "prime" or "worker", the side this copy is on.
//! Once allied, the link is session 7: `rpc.send` and `rpc.stop` serve it,
//! and its messages and its end arrive as any session's do.

use crate::ffi::{arg_bool, arg_str, arg_u64, CallResult};
use crate::rpc;
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use snow::{Builder, HandshakeState, TransportState};
use std::collections::HashMap;
use std::io::{self, Read, Write};
use std::net::{Shutdown, TcpListener, TcpStream, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{channel, Receiver, RecvTimeoutError, Sender};
use std::sync::{Arc, Mutex, OnceLock};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const PATTERN: &str = "Noise_XX_25519_ChaChaPoly_BLAKE2s";
const PROLOGUE: &[u8] = b"utopia-alliance/1";
/// The most a frame can hold, which is also the most Noise seals at once.
const MAX_FRAME: usize = 65_535;
/// The most JSON text one message may be.
const MAX_JSON: usize = 60_000;
/// How long `connect` tries before it says the worker is not reachable.
const REACH: Duration = Duration::from_secs(5);
/// How often a listener looks whether it has been told to stop.
const POLL: Duration = Duration::from_millis(100);
/// The most a handshake message may be. Utopia's are under a hundred bytes.
const SHAKE_FRAME: usize = 1024;

/// What a caller is allowed before its request has been shown to the owner.
pub(crate) struct Limits {
    /// How long it has for each message, up to its code, however slowly
    /// the message arrives.
    pub(crate) message: Duration,
    /// How many callers may be at that stage at once.
    pub(crate) callers: usize,
    /// How long a code stays on show before the request is given up.
    pub(crate) asking: Duration,
    /// How many requests to form an alliance may fail to finish before a
    /// worker takes no more. A caller knows the code before the worker
    /// shows it, so without this it could try until the code suited it.
    pub(crate) tries: usize,
}

impl Default for Limits {
    fn default() -> Self {
        Limits { message: Duration::from_secs(10), callers: 8, asking: Duration::from_secs(300), tries: 3 }
    }
}

// ---------------------------------------------------------------- small parts

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

fn unhex(text: &str) -> Option<Vec<u8>> {
    if text.len() % 2 != 0 || !text.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    (0..text.len()).step_by(2).map(|i| u8::from_str_radix(&text[i..i + 2], 16).ok()).collect()
}

/// A key or a nonce: 32 bytes written as 64 hex digits.
fn unhex32(text: &str) -> Option<Vec<u8>> {
    unhex(text).filter(|bytes| bytes.len() == 32)
}

fn sha256(bytes: &[u8]) -> Vec<u8> {
    Sha256::digest(bytes).to_vec()
}

fn random() -> Option<[u8; 32]> {
    let mut bytes = [0u8; 32];
    getrandom::fill(&mut bytes).ok()?;
    Some(bytes)
}

/// The six digits both screens show for one request.
fn code(hash: &[u8], prime_nonce: &[u8], worker_nonce: &[u8]) -> String {
    let mut all = Sha256::new();
    all.update(hash);
    all.update(prime_nonce);
    all.update(worker_nonce);
    let digest = all.finalize();
    let number = u32::from_be_bytes([digest[0], digest[1], digest[2], digest[3]]) % 1_000_000;
    format!("{number:06}")
}

fn commitment_holds(commitment: &[u8], revealed: &[u8]) -> bool {
    sha256(revealed) == commitment
}

fn write_frame(to: &mut impl Write, bytes: &[u8]) -> io::Result<()> {
    let length = u16::try_from(bytes.len()).map_err(|_| io::Error::new(io::ErrorKind::InvalidInput, "too large for a frame"))?;
    let mut frame = Vec::with_capacity(2 + bytes.len());
    frame.extend_from_slice(&length.to_be_bytes());
    frame.extend_from_slice(bytes);
    to.write_all(&frame)
}

/// Reads from a connection with one time limit for everything that is asked
/// for, so that a peer sending a byte now and then does not get longer.
struct Hurried<'a> {
    stream: &'a TcpStream,
    until: Instant,
}

impl Read for Hurried<'_> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        let left = self.until.saturating_duration_since(Instant::now());
        if left.is_zero() {
            return Err(io::ErrorKind::TimedOut.into());
        }
        self.stream.set_read_timeout(Some(left))?;
        let mut stream = self.stream;
        stream.read(buffer)
    }
}

/// Reads one frame, in `limit` at the most when there is one.
fn read_frame_within(stream: &TcpStream, most: usize, limit: Option<Duration>) -> io::Result<Vec<u8>> {
    match limit {
        Some(limit) => read_frame(&mut Hurried { stream, until: Instant::now() + limit }, most),
        None => {
            let mut stream = stream;
            read_frame(&mut stream, most)
        }
    }
}

fn read_frame(from: &mut impl Read, most: usize) -> io::Result<Vec<u8>> {
    let mut length = [0u8; 2];
    from.read_exact(&mut length)?;
    let length = u16::from_be_bytes(length) as usize;
    if length > most {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "too large a frame"));
    }
    let mut bytes = vec![0u8; length];
    from.read_exact(&mut bytes)?;
    Ok(bytes)
}

/// Neither side waits long for the other to take what it sends: a side
/// that stops reading is a side that has gone.
fn hurry(stream: &TcpStream, limit: Duration) {
    let _ = stream.set_write_timeout(Some(limit));
}

/// From its code on, a link may be silent for as long as it likes.
fn settle(secure: &mut Secure) {
    secure.limit = None;
    let _ = secure.stream.set_read_timeout(None);
}

fn noise(private: &[u8]) -> Result<Builder<'_>, snow::Error> {
    Builder::new(PATTERN.parse()?).local_private_key(private)?.prologue(PROLOGUE)
}

/// What the other side says of itself, which must be a JSON object.
fn greeting(message: &Value) -> Option<Value> {
    message.get("hello").filter(|hello| hello.is_object()).cloned()
}


// ---------------------------------------------------------------------- links

enum Signal {
    /// The owner's answer to a request, on the worker.
    Allow(bool),
    /// A message from the other side.
    Peer(Value),
    /// The connection ended.
    Lost,
}

/// One connection between two copies, from its first byte to its end.
struct Link {
    id: u64,
    socket: TcpStream,
    signals: Mutex<Sender<Signal>>,
    /// Whether its code is on show and an answer is wanted.
    asking: AtomicBool,
    /// Whether this side ended it, so that no event blames the other side.
    closed: AtomicBool,
    /// The listener it came in through, on a worker.
    home: Option<Arc<Home>>,
}

fn links() -> &'static Mutex<HashMap<u64, Arc<Link>>> {
    static STORE: OnceLock<Mutex<HashMap<u64, Arc<Link>>>> = OnceLock::new();
    STORE.get_or_init(|| Mutex::new(HashMap::new()))
}

fn new_link(stream: &TcpStream, home: Option<Arc<Home>>) -> io::Result<(Arc<Link>, Receiver<Signal>)> {
    let (signals, inbox) = channel();
    let link = Arc::new(Link {
        id: rpc::next_id(),
        socket: stream.try_clone()?,
        signals: Mutex::new(signals),
        asking: AtomicBool::new(false),
        closed: AtomicBool::new(false),
        home,
    });
    links().lock().unwrap().insert(link.id, link.clone());
    Ok((link, inbox))
}

/// Reports what happened to a link, and on which side of it this copy is.
fn event(link: &Link, name: &str, mut more: Value) {
    more["kind"] = json!("alliance");
    more["link"] = json!(link.id);
    more["event"] = json!(name);
    more["side"] = json!(if link.home.is_some() { "worker" } else { "prime" });
    rpc::emit(more);
}

/// Ends a link from this side. Whatever its thread is waiting for fails.
fn end(link: &Link) {
    link.closed.store(true, Ordering::SeqCst);
    let _ = link.socket.shutdown(Shutdown::Both);
}

/// How a link's thread finished.
enum Over {
    /// It was allied, and its end has been reported as a session's is.
    Done,
    /// It never got as far as a code. Nothing to report.
    Quiet,
    /// This side refused; the answer is still on its way out.
    Answered,
    /// A request on show at the worker ran out of time; the prime is being told.
    Expired,
    /// The prime was turned away, or lost the worker, before being allied.
    Refused(&'static str),
    /// A request that was on show at the worker went away.
    Gone,
}

fn finish(link: &Link, over: Over) {
    links().lock().unwrap().remove(&link.id);
    link.asking.store(false, Ordering::SeqCst);
    if !matches!(over, Over::Answered | Over::Expired) {
        let _ = link.socket.shutdown(Shutdown::Both);
    }
    if link.closed.load(Ordering::SeqCst) {
        return;
    }
    match over {
        Over::Refused(reason) => event(link, "refused", json!({ "reason": reason })),
        Over::Gone | Over::Expired => event(link, "gone", json!({})),
        Over::Done | Over::Quiet | Over::Answered => {}
    }
}

/// A connection after its handshake, while one thread still reads and writes it.
struct Secure {
    stream: TcpStream,
    noise: TransportState,
    /// How long the other side has for each message, while it has a limit.
    limit: Option<Duration>,
}

impl Secure {
    fn say(&mut self, message: &Value) -> Option<()> {
        let text = message.to_string();
        let mut sealed = vec![0u8; text.len() + 64];
        let length = self.noise.write_message(text.as_bytes(), &mut sealed).ok()?;
        write_frame(&mut self.stream, &sealed[..length]).ok()
    }

    fn hear(&mut self) -> Option<Value> {
        let sealed = read_frame_within(&self.stream, MAX_FRAME, self.limit).ok()?;
        let mut plain = vec![0u8; sealed.len()];
        let length = self.noise.read_message(&sealed, &mut plain).ok()?;
        serde_json::from_slice(&plain[..length]).ok()
    }
}

struct Shaken {
    secure: Secure,
    /// The other side's public key, which the handshake has made it prove.
    key: Vec<u8>,
    hash: Vec<u8>,
}

fn shaken(stream: TcpStream, state: HandshakeState, limit: Duration) -> Option<Shaken> {
    let key = state.get_remote_static()?.to_vec();
    let hash = state.get_handshake_hash().to_vec();
    let secure = Secure { stream, noise: state.into_transport_mode().ok()?, limit: Some(limit) };
    Some(Shaken { secure, key, hash })
}

/// The prime's half of the handshake. `worker` is the key of the worker this
/// prime means to reach, when it knows one.
fn shake_as_prime(
    mut stream: TcpStream,
    private: &[u8],
    worker: Option<&[u8]>,
    limit: Duration,
) -> Result<Shaken, &'static str> {
    const CLOSED: &str = "closed";
    let mut state = noise(private).and_then(Builder::build_initiator).map_err(|_| CLOSED)?;
    let mut scratch = [0u8; SHAKE_FRAME];
    let length = state.write_message(&[], &mut scratch).map_err(|_| CLOSED)?;
    write_frame(&mut stream, &scratch[..length]).map_err(|_| CLOSED)?;
    let second = read_frame_within(&stream, SHAKE_FRAME, Some(limit)).map_err(|_| CLOSED)?;
    state.read_message(&second, &mut scratch).map_err(|_| CLOSED)?;
    // The other side has now proved its key. If it is not the worker this
    // prime knows, it is told nothing more, not even the prime's own key.
    if let (Some(known), Some(shown)) = (worker, state.get_remote_static()) {
        if known != shown {
            return Err("other-worker");
        }
    }
    let length = state.write_message(&[], &mut scratch).map_err(|_| CLOSED)?;
    write_frame(&mut stream, &scratch[..length]).map_err(|_| CLOSED)?;
    shaken(stream, state, limit).ok_or(CLOSED)
}

fn shake_as_worker(mut stream: TcpStream, private: &[u8], limit: Duration) -> Option<Shaken> {
    let mut state = noise(private).and_then(Builder::build_responder).ok()?;
    let mut scratch = [0u8; SHAKE_FRAME];
    let first = read_frame_within(&stream, SHAKE_FRAME, Some(limit)).ok()?;
    state.read_message(&first, &mut scratch).ok()?;
    let length = state.write_message(&[], &mut scratch).ok()?;
    write_frame(&mut stream, &scratch[..length]).ok()?;
    let third = read_frame_within(&stream, SHAKE_FRAME, Some(limit)).ok()?;
    state.read_message(&third, &mut scratch).ok()?;
    shaken(stream, state, limit)
}

/// Hands the connection to two threads of its own: one opens what arrives and
/// passes it to the link's thread, one seals and sends what is queued here.
/// When the queue's last sender is dropped, what is queued still goes out and
/// then the connection is closed.
fn carry(secure: Secure, link: &Link) -> Option<Sender<Vec<u8>>> {
    let Secure { stream, noise, .. } = secure;
    let mut incoming = stream.try_clone().ok()?;
    let mut outgoing = stream;
    let noise = Arc::new(Mutex::new(noise));
    let opener = noise.clone();
    let to = link.signals.lock().unwrap().clone();
    thread::spawn(move || {
        let mut plain = vec![0u8; MAX_FRAME];
        loop {
            let Ok(sealed) = read_frame(&mut incoming, MAX_FRAME) else { break };
            let Ok(length) = opener.lock().unwrap().read_message(&sealed, &mut plain) else { break };
            let Ok(message) = serde_json::from_slice::<Value>(&plain[..length]) else { break };
            if to.send(Signal::Peer(message)).is_err() {
                break;
            }
        }
        let _ = incoming.shutdown(Shutdown::Both);
        let _ = to.send(Signal::Lost);
    });
    let (out, queue) = channel::<Vec<u8>>();
    thread::spawn(move || {
        let mut sealed = vec![0u8; MAX_FRAME];
        for text in queue {
            let Ok(length) = noise.lock().unwrap().write_message(&text, &mut sealed) else { break };
            if write_frame(&mut outgoing, &sealed[..length]).is_err() {
                break;
            }
        }
        let _ = outgoing.shutdown(Shutdown::Both);
    });
    Some(out)
}

/// The link is allied: from here it is a session like any other, until it ends.
fn allied(link: &Arc<Link>, out: Sender<Vec<u8>>, inbox: &Receiver<Signal>, key: &[u8], hello: Value) -> Over {
    let id = link.id;
    let closer = link.clone();
    rpc::adopt(
        id,
        Box::new(move |message| {
            let text = message.to_string();
            if text.len() > MAX_JSON {
                return Err(format!("that message is too large to send to the other machine ({} bytes)", text.len()));
            }
            out.send(text.into_bytes()).map_err(|_| "that session has ended".to_string())
        }),
        Box::new(move || end(&closer)),
    );
    event(link, "allied", json!({"key": hex(key), "hello": hello}));
    for signal in inbox.iter() {
        match signal {
            Signal::Peer(message) => rpc::deliver(id, message),
            Signal::Lost => break,
            Signal::Allow(_) => {}
        }
    }
    rpc::ended(id);
    Over::Done
}

// ------------------------------------------------------------------ the prime

/// The prime's side of one link, on the link's own thread.
fn ask(
    link: &Arc<Link>,
    stream: TcpStream,
    inbox: &Receiver<Signal>,
    private: &[u8],
    hello: &Value,
    worker: Option<&[u8]>,
    limits: &Limits,
) -> Over {
    const CLOSED: Over = Over::Refused("closed");
    let Shaken { mut secure, key, hash } = match shake_as_prime(stream, private, worker, limits.message) {
        Ok(shaken) => shaken,
        Err(reason) => return Over::Refused(reason),
    };
    if worker.is_some() {
        if secure.say(&json!({ "hello": hello })).is_none() {
            return CLOSED;
        }
        let Some(theirs) = secure.hear().as_ref().and_then(greeting) else { return CLOSED };
        settle(&mut secure);
        let Some(out) = carry(secure, link) else { return CLOSED };
        return allied(link, out, inbox, &key, theirs);
    }
    let Some(mine) = random() else { return CLOSED };
    if secure.say(&json!({"form": "commit", "commit": hex(&sha256(&mine)), "hello": hello})).is_none() {
        return CLOSED;
    }
    let Some(reply) = secure.hear() else { return CLOSED };
    if reply["form"] == "refused" && reply["reason"] == "allied-already" {
        return Over::Refused("allied-already");
    }
    if reply["form"] != "nonce" {
        return CLOSED;
    }
    let (Some(theirs), Some(nonce)) = (greeting(&reply), reply["nonce"].as_str().and_then(unhex32)) else { return CLOSED };
    if secure.say(&json!({"form": "reveal", "nonce": hex(&mine)})).is_none() {
        return CLOSED;
    }
    settle(&mut secure);
    event(link, "code", json!({"code": code(&hash, &mine, &nonce), "key": hex(&key), "hello": theirs}));
    let Some(out) = carry(secure, link) else { return CLOSED };
    // The code does not stay on show for ever: the longer it does, the
    // longer somebody has to get a worker to show the same one.
    let until = Instant::now() + limits.asking;
    loop {
        match inbox.recv_timeout(until.saturating_duration_since(Instant::now())) {
            Ok(Signal::Peer(message)) if message["form"] == "allowed" => return allied(link, out, inbox, &key, theirs),
            Ok(Signal::Peer(message)) if message["form"] == "refused" => {
                return Over::Refused(if message["reason"] == "expired" { "expired" } else { "refused" });
            }
            Ok(Signal::Allow(_)) => {}
            Err(RecvTimeoutError::Timeout) => return Over::Refused("expired"),
            _ => return CLOSED,
        }
    }
}

/// Finds the worker and connects to it, in `REACH` at the most.
fn reach(host: &str, port: u16) -> Result<TcpStream, String> {
    let until = Instant::now() + REACH;
    // Looking a name up has no time limit of its own, so it gets a thread.
    let (found, wait) = channel();
    let name = host.to_string();
    thread::spawn(move || {
        let _ = found.send((name.as_str(), port).to_socket_addrs().map(|all| all.collect::<Vec<_>>()));
    });
    let addresses = match wait.recv_timeout(REACH) {
        Ok(Ok(addresses)) => addresses,
        Ok(Err(e)) => return Err(format!("{host} could not be found: {e}")),
        Err(_) => return Err(format!("{host} could not be found in time")),
    };
    let mut last = "it has no address this copy can call".to_string();
    // A worker listens on IPv4 only.
    for address in addresses.iter().filter(|address| address.is_ipv4()) {
        let left = until.saturating_duration_since(Instant::now());
        if left.is_zero() {
            break;
        }
        match TcpStream::connect_timeout(address, left) {
            Ok(stream) => return Ok(stream),
            Err(e) => last = e.to_string(),
        }
    }
    Err(format!("{host}:{port} could not be reached: {last}"))
}

// ----------------------------------------------------------------- the worker

/// What a listener's links share.
struct Home {
    private: Vec<u8>,
    hello: Value,
    limits: Limits,
    /// The prime this worker is allied to. Set when the owner allows one.
    prime: Mutex<Option<Vec<u8>>>,
    /// Whether a request is before the owner. One is, at the most.
    asked: Mutex<bool>,
    /// How many callers have not yet shown a code or proved to be the prime.
    hearing: AtomicUsize,
    /// How many requests to form an alliance did not end in one.
    unfinished: AtomicUsize,
}

impl Home {
    /// A request to form an alliance has ended without one. At the limit,
    /// the worker takes no more until its port is opened afresh, and says so.
    fn did_not_finish(&self, link: &Link, key: &[u8]) {
        if self.unfinished.fetch_add(1, Ordering::SeqCst) + 1 == self.limits.tries {
            event(link, "locked", json!({ "key": hex(key) }));
        }
    }

    fn takes_no_more(&self) -> bool {
        self.unfinished.load(Ordering::SeqCst) >= self.limits.tries
    }
}

/// A caller's place among those a worker is still hearing out.
struct Hearing(Arc<Home>);

impl Hearing {
    fn take(home: &Arc<Home>) -> Option<Hearing> {
        if home.hearing.fetch_add(1, Ordering::SeqCst) >= home.limits.callers {
            home.hearing.fetch_sub(1, Ordering::SeqCst);
            return None;
        }
        Some(Hearing(home.clone()))
    }
}

impl Drop for Hearing {
    fn drop(&mut self) {
        self.0.hearing.fetch_sub(1, Ordering::SeqCst);
    }
}

/// The one place a worker has for a request to form an alliance.
struct Asked<'a>(&'a Home);

impl<'a> Asked<'a> {
    fn take(home: &'a Home) -> Option<Self> {
        let mut asked = home.asked.lock().unwrap();
        if *asked {
            return None;
        }
        *asked = true;
        Some(Asked(home))
    }
}

impl Drop for Asked<'_> {
    fn drop(&mut self) {
        *self.0.asked.lock().unwrap() = false;
    }
}

pub(crate) struct Listener {
    pub(crate) port: u16,
    stop: AtomicBool,
    thread: Mutex<Option<JoinHandle<()>>>,
    home: Arc<Home>,
}

/// The worker's side of one link, on the link's own thread.
fn answer(link: &Arc<Link>, stream: TcpStream, inbox: &Receiver<Signal>, home: &Home, heard: Hearing) -> Over {
    let Some(Shaken { mut secure, key, hash }) = shake_as_worker(stream, &home.private, home.limits.message) else {
        return Over::Quiet;
    };
    // A worker with a prime answers nobody else, and tells them nothing.
    if home.prime.lock().unwrap().as_ref().is_some_and(|prime| *prime != key) {
        return Over::Quiet;
    }
    let Some(opening) = secure.hear() else { return Over::Quiet };
    let forming = opening["form"] == "commit";
    // Whether the caller is this worker's prime, and whether it may ask to
    // become it, are settled in one look, so two callers cannot both pass.
    let asked = {
        let prime = home.prime.lock().unwrap();
        match prime.as_ref() {
            Some(prime) if *prime != key => return Over::Quiet,
            Some(_) => None,
            None if !forming || home.takes_no_more() => return Over::Quiet,
            None => match Asked::take(home) {
                Some(asked) => Some(asked),
                None => return Over::Quiet,
            },
        }
    };
    let Some(asked) = asked else {
        if forming {
            // Its prime, which has forgotten this worker.
            let _ = secure.say(&json!({"form": "refused", "reason": "allied-already"}));
            return Over::Quiet;
        }
        let Some(theirs) = greeting(&opening) else { return Over::Quiet };
        if secure.say(&json!({ "hello": home.hello })).is_none() {
            return Over::Quiet;
        }
        settle(&mut secure);
        drop(heard);
        let Some(out) = carry(secure, link) else { return Over::Quiet };
        return allied(link, out, inbox, &key, theirs);
    };
    let (Some(theirs), Some(commitment)) = (greeting(&opening), opening["commit"].as_str().and_then(unhex32)) else {
        return Over::Quiet;
    };
    let Some(mine) = random() else { return Over::Quiet };
    if secure.say(&json!({"form": "nonce", "nonce": hex(&mine), "hello": home.hello})).is_none() {
        return Over::Quiet;
    }
    // From here the caller can work the code out for itself. If it goes
    // away now, it may have been looking for one that suited it: every
    // request that does not end in an alliance is counted from this point.
    let revealed = secure
        .hear()
        .filter(|message| message["form"] == "reveal")
        .and_then(|reveal| reveal["nonce"].as_str().and_then(unhex32))
        .filter(|revealed| commitment_holds(&commitment, revealed));
    let Some(revealed) = revealed else {
        home.did_not_finish(link, &key);
        return Over::Quiet;
    };
    settle(&mut secure);
    drop(heard);
    link.asking.store(true, Ordering::SeqCst);
    event(link, "code", json!({"code": code(&hash, &revealed, &mine), "key": hex(&key), "hello": theirs}));
    let Some(out) = carry(secure, link) else {
        home.did_not_finish(link, &key);
        return Over::Gone;
    };
    let answer = inbox.recv_timeout(home.limits.asking);
    link.asking.store(false, Ordering::SeqCst);
    if !matches!(answer, Ok(Signal::Allow(true))) {
        home.did_not_finish(link, &key);
    }
    match answer {
        Ok(Signal::Allow(true)) => {
            if out.send(json!({"form": "allowed"}).to_string().into_bytes()).is_err() {
                return Over::Gone;
            }
            // From here this worker has a prime; only then is its place for
            // a request given up, so nobody else is shown in between.
            *home.prime.lock().unwrap() = Some(key.clone());
            drop(asked);
            allied(link, out, inbox, &key, theirs)
        }
        Ok(Signal::Allow(false)) => {
            let _ = out.send(json!({"form": "refused"}).to_string().into_bytes());
            Over::Answered
        }
        Err(RecvTimeoutError::Timeout) => {
            let _ = out.send(json!({"form": "refused", "reason": "expired"}).to_string().into_bytes());
            Over::Expired
        }
        // The prime gave up, or said something it should not have.
        _ => Over::Gone,
    }
}

fn receive(stream: TcpStream, home: &Arc<Home>) {
    // On some systems a connection takes after the socket it came in on,
    // which does not wait.
    if stream.set_nonblocking(false).is_err() {
        return;
    }
    let _ = stream.set_nodelay(true);
    hurry(&stream, home.limits.message);
    // With too many callers being heard already, this one is hung up on.
    let Some(heard) = Hearing::take(home) else { return };
    let Ok((link, inbox)) = new_link(&stream, Some(home.clone())) else { return };
    let home = home.clone();
    thread::spawn(move || {
        let over = answer(&link, stream, &inbox, &home, heard);
        finish(&link, over);
    });
}

/// Opens the port and answers whoever calls, until `shut`.
pub(crate) fn open(
    port: u16,
    private: Vec<u8>,
    hello: Value,
    prime: Option<Vec<u8>>,
    limits: Limits,
) -> Result<Arc<Listener>, String> {
    let socket = TcpListener::bind(("0.0.0.0", port)).map_err(|e| format!("port {port} could not be opened: {e}"))?;
    let port = socket.local_addr().map_err(|e| e.to_string())?.port();
    socket.set_nonblocking(true).map_err(|e| e.to_string())?;
    let listener = Arc::new(Listener {
        port,
        stop: AtomicBool::new(false),
        thread: Mutex::new(None),
        home: Arc::new(Home {
            private,
            hello,
            limits,
            prime: Mutex::new(prime),
            asked: Mutex::new(false),
            hearing: AtomicUsize::new(0),
            unfinished: AtomicUsize::new(0),
        }),
    });
    let me = listener.clone();
    let accepting = thread::spawn(move || {
        while !me.stop.load(Ordering::SeqCst) {
            match socket.accept() {
                Ok((stream, _)) => receive(stream, &me.home),
                Err(_) => thread::sleep(POLL),
            }
        }
        // The socket is dropped here, which closes the port.
    });
    *listener.thread.lock().unwrap() = Some(accepting);
    Ok(listener)
}

/// Closes the port, and every link that came in through it.
pub(crate) fn shut(listener: &Listener) {
    listener.stop.store(true, Ordering::SeqCst);
    let accepting = listener.thread.lock().unwrap().take();
    if let Some(accepting) = accepting {
        let _ = accepting.join();
    }
    let mine: Vec<Arc<Link>> = links()
        .lock()
        .unwrap()
        .values()
        .filter(|link| link.home.as_ref().is_some_and(|home| Arc::ptr_eq(home, &listener.home)))
        .cloned()
        .collect();
    for link in mine {
        end(&link);
    }
}

fn listener() -> &'static Mutex<Option<Arc<Listener>>> {
    static ONE: OnceLock<Mutex<Option<Arc<Listener>>>> = OnceLock::new();
    ONE.get_or_init(|| Mutex::new(None))
}

// ------------------------------------------------------------ the core's methods

fn key_arg(a: &Value, name: &str) -> Result<Option<Vec<u8>>, String> {
    match a.get(name) {
        None | Some(Value::Null) => Ok(None),
        Some(value) => value
            .as_str()
            .and_then(unhex32)
            .map(Some)
            .ok_or_else(|| format!("argument '{name}' is not a key")),
    }
}

fn private_arg(a: &Value) -> Result<Vec<u8>, String> {
    key_arg(a, "private")?.ok_or_else(|| "missing argument 'private'".to_string())
}

fn hello_arg(a: &Value) -> Result<Value, String> {
    a.get("hello").filter(|hello| hello.is_object()).cloned().ok_or_else(|| "missing argument 'hello'".to_string())
}

fn port_arg(a: &Value) -> Result<u16, String> {
    u16::try_from(arg_u64(a, "port", 0)).map_err(|_| "argument 'port' is not a port".to_string())
}

/// `{}` → `{private, public}`: a new key for this copy, as hex.
pub fn identity(_a: &Value) -> CallResult {
    let words = |e: snow::Error| format!("a key could not be made: {e}");
    let pair = Builder::new(PATTERN.parse().map_err(words)?).generate_keypair().map_err(words)?;
    Ok(json!({"private": hex(&pair.private), "public": hex(&pair.public)}))
}

/// `{port, private, hello, prime?}` → `{port}`. Opens the worker's port on
/// every IPv4 address of this machine; port 0 picks a free one.
pub fn listen(a: &Value) -> CallResult {
    let (port, private, hello, prime) = (port_arg(a)?, private_arg(a)?, hello_arg(a)?, key_arg(a, "prime")?);
    let mut one = listener().lock().unwrap();
    if one.is_some() {
        return Err("this copy is accepting an alliance already".into());
    }
    let opened = open(port, private, hello, prime, Limits::default())?;
    let port = opened.port;
    *one = Some(opened);
    Ok(json!({ "port": port }))
}

/// `{}` closes the worker's port and the links that came in through it.
pub fn unlisten(_a: &Value) -> CallResult {
    let one = listener().lock().unwrap().take();
    if let Some(one) = one {
        shut(&one);
    }
    Ok(json!(true))
}

/// `{host, port, private, hello, worker?}` → `{link}`. Calls a worker. With
/// `worker`, its key, the two are allied at once if the worker agrees it knows
/// this prime; without, a request to form an alliance is made.
pub fn connect(a: &Value) -> CallResult {
    call_with(a, Limits::default())
}

pub(crate) fn call_with(a: &Value, limits: Limits) -> CallResult {
    let (host, port, private, hello) = (arg_str(a, "host")?, port_arg(a)?, private_arg(a)?, hello_arg(a)?);
    let worker = key_arg(a, "worker")?;
    let stream = reach(host, port)?;
    let _ = stream.set_nodelay(true);
    hurry(&stream, limits.message);
    let (link, inbox) = new_link(&stream, None).map_err(|e| e.to_string())?;
    let id = link.id;
    thread::spawn(move || {
        let over = ask(&link, stream, &inbox, &private, &hello, worker.as_deref(), &limits);
        finish(&link, over);
    });
    Ok(json!({ "link": id }))
}

/// `{link, allow}`: the owner's answer, on the worker, to the request whose
/// code is on show.
pub fn allow(a: &Value) -> CallResult {
    let id = arg_u64(a, "link", 0);
    let link = links().lock().unwrap().get(&id).cloned();
    let link = link.filter(|link| link.asking.load(Ordering::SeqCst)).ok_or("that request has gone")?;
    let sent = link.signals.lock().unwrap().send(Signal::Allow(arg_bool(a, "allow", false)));
    sent.map_err(|_| "that request has gone".to_string())?;
    Ok(json!(true))
}

/// `{link}` ends a link, whatever state it is in.
pub fn close(a: &Value) -> CallResult {
    let id = arg_u64(a, "link", 0);
    let link = links().lock().unwrap().get(&id).cloned();
    if let Some(link) = link {
        end(&link);
    }
    Ok(json!(true))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::mpsc::Receiver;
    use std::time::Instant;

    /// Every test shares the core's one event sink, so each keeps what it has
    /// seen and looks through it for the events of its own links.
    struct Events {
        rx: Receiver<Value>,
        seen: Vec<Value>,
    }

    fn listen_for_events() -> Events {
        Events { rx: crate::rpc::tests::listen(), seen: Vec::new() }
    }

    impl Events {
        fn wait(&mut self, what: &str, wanted: impl Fn(&Value) -> bool) -> Value {
            if let Some(at) = self.seen.iter().position(&wanted) {
                return self.seen.remove(at);
            }
            let until = Instant::now() + Duration::from_secs(10);
            loop {
                let left = until.saturating_duration_since(Instant::now());
                let event = self.rx.recv_timeout(left).unwrap_or_else(|_| panic!("no {what}"));
                if wanted(&event) {
                    return event;
                }
                self.seen.push(event);
            }
        }

        fn none(&mut self, what: &str, within: Duration, unwanted: impl Fn(&Value) -> bool) {
            let until = Instant::now() + within;
            loop {
                assert!(!self.seen.iter().any(&unwanted), "there was {what}");
                let left = until.saturating_duration_since(Instant::now());
                match self.rx.recv_timeout(left) {
                    Ok(event) => self.seen.push(event),
                    Err(_) => return,
                }
            }
        }
    }

    fn of_link(link: u64, name: &'static str) -> impl Fn(&Value) -> bool {
        move |e| e["kind"] == "alliance" && e["link"] == link && e["event"] == name
    }

    /// A worker does not choose its link's number, so its events are found by
    /// the key of the prime that called.
    fn from_key<'a>(key: &'a str, name: &'static str) -> impl Fn(&Value) -> bool + 'a {
        move |e| e["kind"] == "alliance" && e["event"] == name && e["key"] == key
    }

    fn of_session(id: u64, kind: &'static str) -> impl Fn(&Value) -> bool {
        move |e| e["session"] == id && e["kind"] == kind
    }

    struct Side {
        private: String,
        public: String,
    }

    fn side() -> Side {
        let made = identity(&json!({})).unwrap();
        Side { private: made["private"].as_str().unwrap().into(), public: made["public"].as_str().unwrap().into() }
    }

    fn worker(me: &Side, prime: Option<&str>) -> Arc<Listener> {
        worker_with(me, prime, Limits::default())
    }

    /// Tests run side by side and each asks the system for a free port. A
    /// test that needs a port to stay closed holds this for writing, so that
    /// no other test is handed the port it has just given up.
    static PORTS: std::sync::RwLock<()> = std::sync::RwLock::new(());

    /// Whether a port that has just been closed stops answering. It may
    /// answer for an instant more: a program that another test is starting at
    /// that moment holds a copy of every open socket until it is running.
    /// Nothing is served in that instant; the connection is reset.
    fn closes(port: u16) -> bool {
        let until = Instant::now() + Duration::from_secs(2);
        while TcpStream::connect(("127.0.0.1", port)).is_ok() {
            if Instant::now() > until {
                return false;
            }
            thread::sleep(Duration::from_millis(5));
        }
        true
    }

    fn worker_with(me: &Side, prime: Option<&str>, limits: Limits) -> Arc<Listener> {
        let prime = prime.map(|p| unhex(p).unwrap());
        let _opening = PORTS.read().unwrap();
        open(0, unhex(&me.private).unwrap(), json!({"name": "the worker"}), prime, limits).unwrap()
    }

    fn call(me: &Side, port: u16, worker: Option<&str>) -> u64 {
        let mut a = json!({"host": "127.0.0.1", "port": port, "private": me.private, "hello": {"name": "the prime"}});
        if let Some(worker) = worker {
            a["worker"] = json!(worker);
        }
        connect(&a).unwrap()["link"].as_u64().unwrap()
    }

    /// Calls and waits for both codes. Returns the prime's link and the worker's.
    fn request(events: &mut Events, p: &Side, port: u16) -> (u64, u64, Value, Value) {
        let at_prime = call(p, port, None);
        let shown = events.wait("code on the prime", of_link(at_prime, "code"));
        let asked = events.wait("code on the worker", from_key(&p.public, "code"));
        (at_prime, asked["link"].as_u64().unwrap(), shown, asked)
    }

    fn form(events: &mut Events, p: &Side, port: u16) -> (u64, u64) {
        let (at_prime, at_worker, _, _) = request(events, p, port);
        allow(&json!({"link": at_worker, "allow": true})).unwrap();
        events.wait("allied on the prime", of_link(at_prime, "allied"));
        events.wait("allied on the worker", of_link(at_worker, "allied"));
        (at_prime, at_worker)
    }

    #[test]
    fn an_alliance_forms_when_the_worker_allows() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let (at_prime, at_worker, shown, asked) = request(&mut events, &p, listener.port);

        let code = shown["code"].as_str().unwrap();
        assert_eq!(code.len(), 6);
        assert!(code.bytes().all(|b| b.is_ascii_digit()), "{code}");
        assert_eq!(asked["code"], shown["code"]);
        assert_eq!(shown["key"], w.public.as_str());
        assert_eq!(asked["key"], p.public.as_str());
        assert_eq!(shown["side"], "prime");
        assert_eq!(asked["side"], "worker");
        assert_eq!(shown["hello"], json!({"name": "the worker"}));
        assert_eq!(asked["hello"], json!({"name": "the prime"}));

        allow(&json!({"link": at_worker, "allow": true})).unwrap();
        let on_prime = events.wait("allied on the prime", of_link(at_prime, "allied"));
        let on_worker = events.wait("allied on the worker", of_link(at_worker, "allied"));
        assert_eq!(on_prime["side"], "prime");
        assert_eq!(on_worker["side"], "worker");
        assert_eq!(on_prime["hello"], json!({"name": "the worker"}));
        assert_eq!(on_prime["key"], w.public.as_str());
        assert_eq!(on_worker["hello"], json!({"name": "the prime"}));
        assert_eq!(on_worker["key"], p.public.as_str());

        let question = json!({"jsonrpc": "2.0", "id": 1, "method": "ping", "params": {"text": "héllo"}});
        crate::rpc::send(&json!({"session": at_prime, "message": question})).unwrap();
        assert_eq!(events.wait("the question", of_session(at_worker, "message"))["message"], question);
        let answer = json!({"jsonrpc": "2.0", "id": 1, "result": [1, "two"]});
        crate::rpc::send(&json!({"session": at_worker, "message": answer})).unwrap();
        assert_eq!(events.wait("the answer", of_session(at_prime, "message"))["message"], answer);
        shut(&listener);
    }

    #[test]
    fn a_refusal_ends_the_request() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let (at_prime, at_worker, _, _) = request(&mut events, &p, listener.port);
        allow(&json!({"link": at_worker, "allow": false})).unwrap();
        assert_eq!(events.wait("the refusal", of_link(at_prime, "refused"))["reason"], "refused");
        // The worker is free to be asked again.
        let (again, _, _, _) = request(&mut events, &p, listener.port);
        assert_ne!(again, at_prime);
        shut(&listener);
    }

    #[test]
    fn closing_a_link_tells_the_other_side() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let (at_prime, at_worker) = form(&mut events, &p, listener.port);
        close(&json!({"link": at_prime})).unwrap();
        events.wait("the end on the prime", of_session(at_prime, "exit"));
        events.wait("the end on the worker", of_session(at_worker, "exit"));
        assert!(crate::rpc::send(&json!({"session": at_prime, "message": {}})).is_err());
        shut(&listener);
    }

    #[test]
    fn a_message_too_large_is_refused_and_the_link_stays_up() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let (at_prime, at_worker) = form(&mut events, &p, listener.port);
        let large = "x".repeat(70_000);
        assert!(crate::rpc::send(&json!({"session": at_prime, "message": large})).is_err());
        crate::rpc::send(&json!({"session": at_prime, "message": {"small": true}})).unwrap();
        assert_eq!(events.wait("the small message", of_session(at_worker, "message"))["message"], json!({"small": true}));
        shut(&listener);
    }

    #[test]
    fn the_code_is_six_digits_of_the_three_inputs() {
        let one = code(&[0u8; 32], &[1u8; 32], &[2u8; 32]);
        assert_eq!(one, code(&[0u8; 32], &[1u8; 32], &[2u8; 32]));
        assert_eq!(one.len(), 6);
        assert!(one.bytes().all(|b| b.is_ascii_digit()));
        assert_ne!(one, code(&[0u8; 32], &[1u8; 32], &[3u8; 32]));
    }

    #[test]
    fn a_reveal_that_does_not_match_its_commitment_is_refused() {
        assert!(!commitment_holds(&sha256(b"a"), b"b"));
        assert!(commitment_holds(&sha256(b"a"), b"a"));
    }

    fn any_from<'a>(key: &'a str) -> impl Fn(&Value) -> bool + 'a {
        move |e| e["kind"] == "alliance" && e["key"] == key
    }

    const A_MOMENT: Duration = Duration::from_millis(400);

    #[test]
    fn a_worker_with_a_prime_answers_only_that_prime() {
        let mut events = listen_for_events();
        let (a, b, w) = (side(), side(), side());
        let listener = worker(&w, Some(&a.public));
        // A stranger, whether it claims to know the worker or asks to form.
        let claiming = call(&b, listener.port, Some(&w.public));
        assert_eq!(events.wait("the stranger's refusal", of_link(claiming, "refused"))["reason"], "closed");
        let asking = call(&b, listener.port, None);
        assert_eq!(events.wait("the stranger's second refusal", of_link(asking, "refused"))["reason"], "closed");
        events.none("an event on the worker for the stranger", A_MOMENT, any_from(&b.public));
        // Its prime.
        let known = call(&a, listener.port, Some(&w.public));
        events.wait("allied on the prime", of_link(known, "allied"));
        let at_worker = events.wait("allied on the worker", from_key(&a.public, "allied"))["link"].as_u64().unwrap();
        events.none("a code", A_MOMENT, |e| e["event"] == "code" && (e["link"] == known || e["link"] == at_worker));
        shut(&listener);
    }

    #[test]
    fn a_prime_refuses_a_worker_whose_key_changed() {
        let mut events = listen_for_events();
        let (p, w, other) = (side(), side(), side());
        let listener = worker(&w, Some(&p.public));
        let link = call(&p, listener.port, Some(&other.public));
        assert_eq!(events.wait("the refusal", of_link(link, "refused"))["reason"], "other-worker");
        events.none("an alliance on the worker", A_MOMENT, any_from(&p.public));
        shut(&listener);
    }

    #[test]
    fn a_prime_that_forgot_its_worker_is_told() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, Some(&p.public));
        let link = call(&p, listener.port, None);
        assert_eq!(events.wait("the refusal", of_link(link, "refused"))["reason"], "allied-already");
        events.none("an event on the worker", A_MOMENT, any_from(&p.public));
        shut(&listener);
    }

    #[test]
    fn a_second_request_while_one_waits_is_turned_away() {
        let mut events = listen_for_events();
        let (p, q, w) = (side(), side(), side());
        let listener = worker(&w, None);
        let (first, at_worker, _, _) = request(&mut events, &p, listener.port);
        let second = call(&q, listener.port, None);
        assert_eq!(events.wait("the second's refusal", of_link(second, "refused"))["reason"], "closed");
        events.none("a code for the second", A_MOMENT, any_from(&q.public));
        allow(&json!({"link": at_worker, "allow": true})).unwrap();
        events.wait("allied on the prime", of_link(first, "allied"));
        events.wait("allied on the worker", of_link(at_worker, "allied"));
        // Now it has a prime, and shows nobody else's request.
        let late = call(&q, listener.port, None);
        assert_eq!(events.wait("the late one's refusal", of_link(late, "refused"))["reason"], "closed");
        events.none("a code for the late one", A_MOMENT, any_from(&q.public));
        shut(&listener);
    }

    #[test]
    fn a_request_that_goes_away_is_reported() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let (at_prime, at_worker, _, _) = request(&mut events, &p, listener.port);
        close(&json!({"link": at_prime})).unwrap();
        events.wait("word that it went", of_link(at_worker, "gone"));
        assert!(allow(&json!({"link": at_worker, "allow": true})).is_err());
        // The prime that closed its own request is told nothing, and may ask again.
        events.none("a refusal the prime caused itself", A_MOMENT, of_link(at_prime, "refused"));
        request(&mut events, &p, listener.port);
        shut(&listener);
    }

    #[test]
    fn an_answer_is_taken_only_for_a_request_on_show() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let (at_prime, at_worker, _, _) = request(&mut events, &p, listener.port);
        assert!(allow(&json!({"link": at_prime, "allow": true})).is_err());
        assert!(allow(&json!({"link": 0, "allow": true})).is_err());
        allow(&json!({"link": at_worker, "allow": true})).unwrap();
        events.wait("allied on the worker", of_link(at_worker, "allied"));
        assert!(allow(&json!({"link": at_worker, "allow": true})).is_err());
        shut(&listener);
    }

    fn links_of(listener: &Listener) -> usize {
        let all = links().lock().unwrap();
        all.values().filter(|link| link.home.as_ref().is_some_and(|home| Arc::ptr_eq(home, &listener.home))).count()
    }

    #[test]
    fn a_caller_that_is_not_utopia_is_dropped() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let mut other = TcpStream::connect(("127.0.0.1", listener.port)).unwrap();
        other.set_read_timeout(Some(Duration::from_secs(3))).unwrap();
        other.write_all(&[0x41; 64]).unwrap();
        let mut rest = Vec::new();
        // Dropped with bytes it sent still unread: a Mac reads the end of
        // the stream, Windows says the connection was reset.
        match other.read_to_end(&mut rest) {
            Ok(0) => {}
            Err(e) if matches!(e.kind(), io::ErrorKind::ConnectionReset | io::ErrorKind::ConnectionAborted) => {}
            other => panic!("the caller was not dropped: {other:?}"),
        }
        // Nothing of it is left, so nothing was or will be reported for it.
        let until = Instant::now() + Duration::from_secs(2);
        while links_of(&listener) > 0 && Instant::now() < until {
            thread::sleep(Duration::from_millis(20));
        }
        assert_eq!(links_of(&listener), 0);
        request(&mut events, &p, listener.port);
        shut(&listener);
    }

    #[test]
    fn unlisten_closes_the_port_and_its_links() {
        // The one test that uses the copy's own listener, as the app does.
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let asked = json!({"port": 0, "private": w.private, "hello": {"name": "the worker"}});
        let port = {
            let _opening = PORTS.read().unwrap();
            listen(&asked).unwrap()["port"].as_u64().unwrap() as u16
        };
        assert!(listen(&asked).is_err(), "a second call while listening");
        let (at_prime, at_worker) = form(&mut events, &p, port);
        let _closed = PORTS.write().unwrap();
        unlisten(&json!({})).unwrap();
        events.wait("the end on the worker", of_session(at_worker, "exit"));
        events.wait("the end on the prime", of_session(at_prime, "exit"));
        assert!(closes(port), "the port is still open");
        unlisten(&json!({})).unwrap();
    }

    #[test]
    fn connecting_to_nothing_fails_within_the_time_limit() {
        let _closed = PORTS.write().unwrap();
        let port = TcpListener::bind("127.0.0.1:0").unwrap().local_addr().unwrap().port();
        assert!(closes(port));
        let p = side();
        let started = Instant::now();
        let tried = connect(&json!({"host": "127.0.0.1", "port": port, "private": p.private, "hello": {}}));
        assert!(tried.unwrap_err().contains("could not be reached"));
        assert!(started.elapsed() < Duration::from_secs(6));
    }

    #[test]
    fn a_caller_that_says_nothing_is_dropped() {
        let w = side();
        let listener = worker_with(&w, None, Limits { message: Duration::from_millis(200), ..Limits::default() });
        let mut silent = TcpStream::connect(("127.0.0.1", listener.port)).unwrap();
        silent.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
        let mut rest = Vec::new();
        assert_eq!(silent.read_to_end(&mut rest).expect("the end of the stream"), 0);
        shut(&listener);
    }

    #[test]
    fn only_so_many_callers_are_heard_at_once() {
        let w = side();
        let listener = worker_with(&w, None, Limits { message: Duration::from_secs(4), callers: 2, ..Limits::default() });
        let silent: Vec<TcpStream> = (0..2).map(|_| TcpStream::connect(("127.0.0.1", listener.port)).unwrap()).collect();
        let until = Instant::now() + Duration::from_secs(2);
        while listener.home.hearing.load(Ordering::SeqCst) < 2 && Instant::now() < until {
            thread::sleep(Duration::from_millis(20));
        }
        assert_eq!(listener.home.hearing.load(Ordering::SeqCst), 2);
        // The third is hung up on at once, long before the others run out of time.
        let mut third = TcpStream::connect(("127.0.0.1", listener.port)).unwrap();
        third.set_read_timeout(Some(Duration::from_secs(1))).unwrap();
        let mut rest = Vec::new();
        assert_eq!(third.read_to_end(&mut rest).expect("the end of the stream"), 0);
        drop(silent);
        shut(&listener);
    }

    /// Goes as far as the worker's number and then hangs up, as somebody
    /// trying one code after another would.
    fn abandon(me: &Side, port: u16) {
        let stream = TcpStream::connect(("127.0.0.1", port)).unwrap();
        let limit = Limits::default().message;
        let Shaken { mut secure, .. } = shake_as_prime(stream, &unhex(&me.private).unwrap(), None, limit).unwrap();
        let mine = random().unwrap();
        let commit = json!({"form": "commit", "commit": hex(&sha256(&mine)), "hello": {"name": "somebody"}});
        secure.say(&commit).unwrap();
        assert_eq!(secure.hear().unwrap()["form"], "nonce");
    }

    #[test]
    fn requests_that_do_not_finish_are_counted_and_then_no_more_are_taken() {
        let mut events = listen_for_events();
        let (p, w, other) = (side(), side(), side());
        let listener = worker(&w, None);
        for _ in 0..3 {
            abandon(&other, listener.port);
        }
        events.wait("word that no more are taken", from_key(&other.public, "locked"));
        events.none("anything else about the one who tried", A_MOMENT, |e| {
            e["key"] == other.public.as_str() && e["event"] != "locked"
        });
        // Nobody is shown now, not even the right prime, until the port is opened afresh.
        let late = call(&p, listener.port, None);
        assert_eq!(events.wait("the refusal", of_link(late, "refused"))["reason"], "closed");
        events.none("a code", A_MOMENT, any_from(&p.public));
        shut(&listener);
    }

    #[test]
    fn a_request_that_was_shown_and_went_counts_too() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        for _ in 0..3 {
            let (at_prime, at_worker, _, _) = request(&mut events, &p, listener.port);
            close(&json!({"link": at_prime})).unwrap();
            events.wait("word that it went", of_link(at_worker, "gone"));
        }
        events.wait("word that no more are taken", from_key(&p.public, "locked"));
        let late = call(&p, listener.port, None);
        assert_eq!(events.wait("the refusal", of_link(late, "refused"))["reason"], "closed");
        shut(&listener);
    }

    #[test]
    fn a_refusal_counts_but_an_alliance_does_not() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        for _ in 0..2 {
            let (at_prime, at_worker, _, _) = request(&mut events, &p, listener.port);
            allow(&json!({"link": at_worker, "allow": false})).unwrap();
            events.wait("the refusal", of_link(at_prime, "refused"));
        }
        assert_eq!(listener.home.unfinished.load(Ordering::SeqCst), 2);
        form(&mut events, &p, listener.port);
        assert_eq!(listener.home.unfinished.load(Ordering::SeqCst), 2);
        events.none("word that no more are taken", A_MOMENT, |e| e["event"] == "locked" && e["key"] == p.public.as_str());
        shut(&listener);
    }

    #[test]
    fn a_code_the_worker_shows_runs_out_of_time() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let limits = Limits { asking: Duration::from_millis(400), ..Limits::default() };
        let listener = worker_with(&w, None, limits);
        let (at_prime, at_worker, _, _) = request(&mut events, &p, listener.port);
        events.wait("word that it went", of_link(at_worker, "gone"));
        assert_eq!(events.wait("the prime's word", of_link(at_prime, "refused"))["reason"], "expired");
        assert!(allow(&json!({"link": at_worker, "allow": true})).is_err());
        assert_eq!(listener.home.unfinished.load(Ordering::SeqCst), 1);
        shut(&listener);
    }

    #[test]
    fn a_code_the_prime_shows_runs_out_of_time() {
        let mut events = listen_for_events();
        let (p, w) = (side(), side());
        let listener = worker(&w, None);
        let asked = json!({"host": "127.0.0.1", "port": listener.port, "private": p.private, "hello": {"name": "the prime"}});
        let limits = Limits { asking: Duration::from_millis(400), ..Limits::default() };
        let at_prime = call_with(&asked, limits).unwrap()["link"].as_u64().unwrap();
        let at_worker = events.wait("code on the worker", from_key(&p.public, "code"))["link"].as_u64().unwrap();
        assert_eq!(events.wait("the prime's word", of_link(at_prime, "refused"))["reason"], "expired");
        events.wait("word on the worker that it went", of_link(at_worker, "gone"));
        shut(&listener);
    }

    #[test]
    fn a_caller_that_drips_its_bytes_is_dropped() {
        let w = side();
        let limits = Limits { message: Duration::from_millis(400), ..Limits::default() };
        let listener = worker_with(&w, None, limits);
        let mut slow = TcpStream::connect(("127.0.0.1", listener.port)).unwrap();
        slow.set_read_timeout(Some(Duration::from_millis(50))).unwrap();
        // The length of a message, then the message a byte at a time: each
        // byte arrives well inside the limit, the whole never does.
        slow.write_all(&[0, 32]).unwrap();
        for _ in 0..8 {
            thread::sleep(Duration::from_millis(150));
            let _ = slow.write_all(&[7]);
        }
        // It is still dripping, and three limits have gone by. A byte was
        // sent a moment ago, so only a limit on the whole message ends this.
        let mut rest = [0u8; 1];
        match slow.read(&mut rest) {
            Ok(0) => {}
            Err(e) if matches!(e.kind(), io::ErrorKind::ConnectionReset | io::ErrorKind::ConnectionAborted | io::ErrorKind::BrokenPipe) => {}
            other => panic!("the caller was still being heard: {other:?}"),
        }
        shut(&listener);
    }
}
