//! Mesh node runtime: TCP peer connections, UDP discovery, heartbeats,
//! eviction, request dispatch. Threads + blocking sockets, stdlib only.
//!
//! Concurrency model, in one paragraph: every TCP connection gets a reader
//! thread; a read timeout of 3.5 s doubles as the eviction clock (peers
//! heartbeat every 1 s, so a timed-out read IS the "no frame for 3.5 s" rule
//! from PROTOCOL.md §3.2 — no separate watchdog needed). Writes go through a
//! per-peer mutex so frames from different threads never interleave. Request
//! handling runs on a fixed thread pool; the pool's queue depth feeds the
//! load figure that heartbeats advertise, which is what the scheduler routes
//! on. Backpressure is the blocking `write_all`: if a peer stops draining its
//! socket, our writer thread parks on the kernel buffer instead of buffering
//! unboundedly in userspace.

use crate::rng;
use crate::wire::{self, Frame, Message};
use std::collections::HashMap;
use std::io::Write;
use std::net::{SocketAddr, TcpListener, TcpStream, UdpSocket};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{mpsc, Arc, Mutex};
use std::time::{Duration, Instant};

pub const DISCOVERY_PORT: u16 = 47700;
pub const HEARTBEAT_EVERY: Duration = Duration::from_secs(1);
pub const ANNOUNCE_EVERY: Duration = Duration::from_secs(2);
pub const EVICT_AFTER: Duration = Duration::from_millis(3500);

pub type Handler = Box<dyn Fn(&[u8]) -> Result<Vec<u8>, (u16, String)> + Send + Sync>;

#[derive(Debug, Clone)]
pub enum RpcError {
    Remote(u16, String),
    Disconnected,
    Timeout,
}

impl std::fmt::Display for RpcError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            RpcError::Remote(c, m) => write!(f, "remote error {c}: {m}"),
            RpcError::Disconnected => write!(f, "peer disconnected"),
            RpcError::Timeout => write!(f, "request timed out"),
        }
    }
}

pub struct Config {
    pub kind: u8,
    pub name: String,
    pub services: Vec<String>,
    /// accept inbound TCP (workers, scheduler); port 0 = OS-assigned
    pub listen: bool,
    /// broadcast ANNOUNCE frames over UDP
    pub announce: bool,
    /// services this node wants to consume: hearing an ANNOUNCE offering one
    /// of these triggers an outbound connection
    pub wanted: Vec<String>,
    pub pool_size: usize, // 0 = available_parallelism
    pub discovery_port: u16,
}

#[derive(Clone, Copy, Debug, Default)]
pub struct HeartbeatStats {
    pub load: u16,
    pub inflight: u16,
    pub done: u32,
}

pub struct Peer {
    pub id: [u8; 16],
    pub kind: u8,
    pub name: String,
    pub addr: SocketAddr,
    /// id of whoever initiated this connection — used to break duplicate-
    /// connection ties deterministically on both ends (PROTOCOL.md §6)
    initiator: [u8; 16],
    writer: Mutex<TcpStream>,
    pending: Mutex<HashMap<u64, mpsc::Sender<Result<Vec<u8>, RpcError>>>>,
    next_corr: AtomicU64,
    pub services: Mutex<Vec<String>>,
    pub hb: Mutex<HeartbeatStats>,
    pub outstanding: AtomicU32,
    alive: AtomicBool,
}

impl Peer {
    /// Blocking RPC. Correlation-id lifecycle (PROTOCOL.md §5): the id is
    /// registered in `pending` BEFORE the request bytes hit the socket —
    /// registering after would race a responder that answers between our
    /// write and our insert. The entry is removed by exactly one of: the
    /// reader thread delivering a RESPONSE/ERROR, this thread giving up
    /// (timeout), or eviction failing all pending entries.
    pub fn call(&self, service: &str, payload: Vec<u8>, timeout: Duration) -> Result<Vec<u8>, RpcError> {
        let corr = self.next_corr.fetch_add(1, Ordering::SeqCst);
        let (tx, rx) = mpsc::channel();
        self.pending.lock().unwrap().insert(corr, tx);
        self.outstanding.fetch_add(1, Ordering::SeqCst);
        let frame = Frame { corr, msg: Message::Request { service: service.into(), payload } };
        let write_ok = {
            let mut w = self.writer.lock().unwrap();
            wire::write_frame(&mut *w, &frame).is_ok()
        };
        let result = if !write_ok {
            self.pending.lock().unwrap().remove(&corr);
            Err(RpcError::Disconnected)
        } else {
            match rx.recv_timeout(timeout) {
                Ok(r) => r,
                Err(_) => {
                    // Late responses to this id will find no pending entry and
                    // be dropped with a warning — that is by design, not a leak.
                    self.pending.lock().unwrap().remove(&corr);
                    Err(RpcError::Timeout)
                }
            }
        };
        self.outstanding.fetch_sub(1, Ordering::SeqCst);
        result
    }

    pub fn is_alive(&self) -> bool {
        self.alive.load(Ordering::SeqCst)
    }

    fn send(&self, f: &Frame) -> std::io::Result<()> {
        let mut w = self.writer.lock().unwrap();
        wire::write_frame(&mut *w, f)
    }
}

struct Job {
    peer: Arc<Peer>,
    corr: u64,
    service: String,
    payload: Vec<u8>,
}

pub struct Node {
    pub id: [u8; 16],
    pub kind: u8,
    pub name: String,
    pub listen_port: u16,
    services: Vec<String>,
    wanted: Vec<String>,
    discovery_port: u16,
    peers: Mutex<HashMap<[u8; 16], Arc<Peer>>>,
    handlers: HashMap<String, Handler>,
    pool_tx: Mutex<mpsc::Sender<Job>>,
    pool_size: usize,
    inflight: AtomicU32,
    queued: AtomicU32,
    done: AtomicU32,
}

impl Node {
    pub fn start(cfg: Config, handlers: HashMap<String, Handler>) -> std::io::Result<Arc<Node>> {
        let pool_size = if cfg.pool_size == 0 {
            std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4)
        } else {
            cfg.pool_size
        };
        let listener = if cfg.listen {
            Some(TcpListener::bind(("0.0.0.0", 0))?)
        } else {
            None
        };
        let listen_port = listener.as_ref().map(|l| l.local_addr().unwrap().port()).unwrap_or(0);
        let (tx, rx) = mpsc::channel::<Job>();
        let node = Arc::new(Node {
            id: rng::node_id(),
            kind: cfg.kind,
            name: cfg.name.clone(),
            listen_port,
            services: cfg.services.clone(),
            wanted: cfg.wanted.clone(),
            discovery_port: cfg.discovery_port,
            peers: Mutex::new(HashMap::new()),
            handlers,
            pool_tx: Mutex::new(tx),
            pool_size,
            inflight: AtomicU32::new(0),
            queued: AtomicU32::new(0),
            done: AtomicU32::new(0),
        });
        log(&format!("node {} '{}' up, tcp port {}, pool {}", rng::hex(&node.id), node.name, listen_port, pool_size));

        // handler pool — shared job queue, fixed threads
        let rx = Arc::new(Mutex::new(rx));
        for _ in 0..pool_size {
            let node2 = node.clone();
            let rx2 = rx.clone();
            std::thread::spawn(move || loop {
                let job = match rx2.lock().unwrap().recv() {
                    Ok(j) => j,
                    Err(_) => return,
                };
                node2.queued.fetch_sub(1, Ordering::SeqCst);
                node2.inflight.fetch_add(1, Ordering::SeqCst);
                node2.run_job(job);
                node2.inflight.fetch_sub(1, Ordering::SeqCst);
                node2.done.fetch_add(1, Ordering::SeqCst);
            });
        }

        if let Some(listener) = listener {
            let node2 = node.clone();
            std::thread::spawn(move || {
                for stream in listener.incoming().flatten() {
                    let node3 = node2.clone();
                    std::thread::spawn(move || {
                        if let Err(e) = node3.handshake(stream, None) {
                            log(&format!("inbound handshake failed: {e}"));
                        }
                    });
                }
            });
        }

        // heartbeat ticker: 1 s cadence to every live peer. A send error is
        // an eviction (the reader thread may also notice first; both paths
        // funnel into evict(), which is idempotent via the `alive` flag).
        {
            let node2 = node.clone();
            std::thread::spawn(move || loop {
                std::thread::sleep(HEARTBEAT_EVERY);
                let hb = Frame { corr: 0, msg: Message::Heartbeat {
                    load: node2.load_permille(),
                    inflight: node2.inflight.load(Ordering::SeqCst) as u16,
                    done: node2.done.load(Ordering::SeqCst),
                } };
                for peer in node2.peer_list() {
                    if peer.send(&hb).is_err() {
                        node2.evict(&peer, "heartbeat write failed");
                    }
                }
            });
        }

        if cfg.announce {
            let node2 = node.clone();
            std::thread::spawn(move || node2.announce_loop());
        }
        if !cfg.wanted.is_empty() {
            let node2 = node.clone();
            std::thread::spawn(move || node2.discovery_loop());
        }
        Ok(node)
    }

    // ---------------------------------------------------------- handshake --

    /// Runs on the connection's own thread; becomes the reader loop on
    /// success. `dialed` is Some(addr) for outbound connections.
    fn handshake(self: &Arc<Self>, stream: TcpStream, dialed: Option<SocketAddr>) -> std::io::Result<()> {
        stream.set_nodelay(true).ok();
        // The read timeout is the eviction clock — see module docs.
        stream.set_read_timeout(Some(EVICT_AFTER))?;
        let mut reader = stream.try_clone()?;
        let outbound = dialed.is_some();

        let hello = Frame { corr: 0, msg: Message::Hello {
            node_id: self.id, kind: self.kind, name: self.name.clone(), port: self.listen_port,
        } };
        let announce = Frame { corr: 0, msg: self.announce_msg() };

        // connector speaks first (PROTOCOL.md §4); acceptor answers
        if outbound {
            wire::write_frame(&mut &stream, &hello)?;
        }
        let (peer_id, peer_kind, peer_name) = match wire::read_frame(&mut reader)? {
            Frame { msg: Message::Hello { node_id, kind, name, .. }, .. } => (node_id, kind, name),
            _ => return Err(std::io::Error::new(std::io::ErrorKind::InvalidData, "expected HELLO")),
        };
        if !outbound {
            wire::write_frame(&mut &stream, &hello)?;
        }
        wire::write_frame(&mut &stream, &announce)?;

        let peer = Arc::new(Peer {
            id: peer_id,
            kind: peer_kind,
            name: peer_name,
            addr: dialed.unwrap_or_else(|| stream.peer_addr().unwrap()),
            initiator: if outbound { self.id } else { peer_id },
            writer: Mutex::new(stream),
            pending: Mutex::new(HashMap::new()),
            next_corr: AtomicU64::new(1),
            services: Mutex::new(Vec::new()),
            hb: Mutex::new(HeartbeatStats::default()),
            outstanding: AtomicU32::new(0),
            alive: AtomicBool::new(true),
        });

        // duplicate-connection tie-break: if both sides dialed each other at
        // once we now hold two links to the same node. Both ends keep the one
        // whose INITIATOR has the lower id — same rule, same data, same
        // outcome on both machines, no coordination needed.
        {
            let mut peers = self.peers.lock().unwrap();
            if let Some(existing) = peers.get(&peer_id) {
                if existing.is_alive() && existing.initiator <= peer.initiator {
                    log(&format!("dropping duplicate connection to {}", peer.name));
                    return Ok(()); // stream drops, remote sees EOF and does the same
                }
            }
            peers.insert(peer_id, peer.clone());
        }
        log(&format!("peer up: {} '{}' kind={}", rng::hex(&peer_id), peer.name, peer_kind));

        self.read_loop(peer.clone(), reader);
        self.evict(&peer, "connection closed");
        Ok(())
    }

    fn read_loop(self: &Arc<Self>, peer: Arc<Peer>, mut reader: TcpStream) {
        loop {
            let frame = match wire::read_frame(&mut reader) {
                Ok(f) => f,
                Err(_) => return, // timeout (= eviction), EOF, or protocol error
            };
            match frame.msg {
                Message::Heartbeat { load, inflight, done } => {
                    *peer.hb.lock().unwrap() = HeartbeatStats { load, inflight, done };
                }
                Message::Announce { services, .. } => {
                    *peer.services.lock().unwrap() = services;
                }
                Message::Request { service, payload } => {
                    self.queued.fetch_add(1, Ordering::SeqCst);
                    let job = Job { peer: peer.clone(), corr: frame.corr, service, payload };
                    if self.pool_tx.lock().unwrap().send(job).is_err() {
                        return;
                    }
                }
                Message::Response { payload } => {
                    complete(&peer, frame.corr, Ok(payload));
                }
                Message::Error { code, message } => {
                    complete(&peer, frame.corr, Err(RpcError::Remote(code, message)));
                }
                Message::Hello { .. } => return, // protocol error after handshake
            }
        }
    }

    fn run_job(&self, job: Job) {
        let reply = match self.handlers.get(&job.service) {
            None => Frame { corr: job.corr, msg: Message::Error {
                code: wire::ERR_NO_SUCH_SERVICE,
                message: format!("no such service: {}", job.service),
            } },
            Some(h) => match h(&job.payload) {
                Ok(payload) => Frame { corr: job.corr, msg: Message::Response { payload } },
                Err((code, message)) => Frame { corr: job.corr, msg: Message::Error { code, message } },
            },
        };
        if job.peer.send(&reply).is_err() {
            // caller is gone; its scheduler will reassign the work
        }
    }

    // ---------------------------------------------------------- discovery --

    fn announce_msg(&self) -> Message {
        Message::Announce {
            node_id: self.id,
            kind: self.kind,
            name: self.name.clone(),
            port: self.listen_port,
            services: self.services.clone(),
        }
    }

    fn announce_loop(self: Arc<Self>) {
        let sock = match UdpSocket::bind(("0.0.0.0", 0)) {
            Ok(s) => s,
            Err(e) => return log(&format!("announce disabled: {e}")),
        };
        sock.set_broadcast(true).ok();
        let dest = (std::net::Ipv4Addr::BROADCAST, self.discovery_port);
        loop {
            let bytes = wire::encode(&Frame { corr: 0, msg: self.announce_msg() });
            sock.send_to(&bytes, dest).ok();
            std::thread::sleep(ANNOUNCE_EVERY);
        }
    }

    fn discovery_loop(self: Arc<Self>) {
        // Plain bind: Rust's std cannot set SO_REUSEADDR before binding, so
        // only one Rust process per machine can listen on the discovery port.
        // In the demo mesh only the (Java) scheduler and (C#) frontend listen —
        // both of those stdlibs do expose address reuse. Documented limitation.
        let sock = match UdpSocket::bind(("0.0.0.0", self.discovery_port)) {
            Ok(s) => s,
            Err(e) => return log(&format!("discovery listen disabled: {e}")),
        };
        let mut buf = vec![0u8; 65536];
        loop {
            let (n, from) = match sock.recv_from(&mut buf) {
                Ok(x) => x,
                Err(_) => continue,
            };
            // unknown/garbage datagrams are ignored on UDP (PROTOCOL.md §1)
            let Ok(frame) = wire::decode(&buf[..n]) else { continue };
            let Message::Announce { node_id, port, services, .. } = frame.msg else { continue };
            if node_id == self.id || port == 0 {
                continue;
            }
            let interesting = services.iter().any(|s| self.wanted.contains(s));
            let known = self.peers.lock().unwrap().get(&node_id).map(|p| p.is_alive()).unwrap_or(false);
            if interesting && !known {
                let addr = SocketAddr::new(from.ip(), port);
                let node = self.clone();
                std::thread::spawn(move || match TcpStream::connect_timeout(&addr, Duration::from_secs(3)) {
                    Ok(stream) => {
                        if let Err(e) = node.handshake(stream, Some(addr)) {
                            log(&format!("outbound handshake to {addr} failed: {e}"));
                        }
                    }
                    Err(e) => log(&format!("connect to {addr} failed: {e}")),
                });
            }
        }
    }

    // ------------------------------------------------------------ helpers --

    fn evict(&self, peer: &Arc<Peer>, why: &str) {
        if !peer.alive.swap(false, Ordering::SeqCst) {
            return; // already evicted by the other path
        }
        log(&format!("evicting peer '{}': {why}", peer.name));
        {
            let mut peers = self.peers.lock().unwrap();
            // only remove if the map still holds THIS connection (a reconnect
            // may already have replaced the entry)
            if peers.get(&peer.id).map(|p| Arc::ptr_eq(p, peer)).unwrap_or(false) {
                peers.remove(&peer.id);
            }
        }
        if let Ok(w) = peer.writer.lock() {
            w.shutdown(std::net::Shutdown::Both).ok();
        }
        // fail every in-flight request now — callers get UNAVAILABLE-style
        // Disconnected immediately instead of waiting out their timeouts
        let pending: Vec<_> = peer.pending.lock().unwrap().drain().collect();
        for (_, tx) in pending {
            tx.send(Err(RpcError::Disconnected)).ok();
        }
    }

    pub fn peer_list(&self) -> Vec<Arc<Peer>> {
        self.peers.lock().unwrap().values().cloned().collect()
    }

    /// Least-loaded routing (PROTOCOL.md §6): smallest advertised load wins,
    /// fewest locally-tracked outstanding requests breaks ties (the local
    /// count reacts instantly; heartbeat load is up to 1 s stale).
    pub fn least_loaded(&self, service: &str) -> Option<Arc<Peer>> {
        self.peer_list()
            .into_iter()
            .filter(|p| p.is_alive() && p.services.lock().unwrap().iter().any(|s| s == service))
            .min_by_key(|p| (p.hb.lock().unwrap().load, p.outstanding.load(Ordering::SeqCst)))
    }

    pub fn load_permille(&self) -> u16 {
        let busy = self.inflight.load(Ordering::SeqCst) + self.queued.load(Ordering::SeqCst);
        let capacity = (2 * self.pool_size) as u32; // queue up to 2× the pool before "full"
        (busy * 1000 / capacity).min(1000) as u16
    }

    pub fn stats(&self) -> HeartbeatStats {
        HeartbeatStats {
            load: self.load_permille(),
            inflight: self.inflight.load(Ordering::SeqCst) as u16,
            done: self.done.load(Ordering::SeqCst),
        }
    }
}

fn complete(peer: &Peer, corr: u64, result: Result<Vec<u8>, RpcError>) {
    match peer.pending.lock().unwrap().remove(&corr) {
        Some(tx) => {
            tx.send(result).ok();
        }
        None => log(&format!("response for unknown corr {corr} (late after timeout?) — dropped")),
    }
}

fn log(msg: &str) {
    let t = Instant::now(); // relative timestamps keep logs terse
    let _ = t;
    eprintln!("[bridge] {msg}");
    let _ = std::io::stderr().flush();
}
