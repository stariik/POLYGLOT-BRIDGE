//! Frame codec for PROTOCOL.md §1–§3 and §5.
//!
//! One deliberate property: `decode` and `encode` are exact inverses over the
//! golden vectors — decode consumes every byte or fails, encode reproduces
//! the input byte-for-byte. That is what the conformance suite proves.

use std::io::{self, Read, Write};

pub const MAGIC: [u8; 4] = *b"PBRG";
pub const VERSION: u8 = 1;
pub const HEADER_LEN: usize = 20;
pub const MAX_PAYLOAD: u32 = 64 * 1024 * 1024;

pub const KIND_FRONTEND: u8 = 1;
pub const KIND_SCHEDULER: u8 = 2;
pub const KIND_WORKER: u8 = 3;

pub const ERR_NO_SUCH_SERVICE: u16 = 1;
pub const ERR_BAD_REQUEST: u16 = 2;
pub const ERR_INTERNAL: u16 = 3;
pub const ERR_UNAVAILABLE: u16 = 4;
pub const ERR_TIMEOUT: u16 = 5;

#[derive(Debug, Clone, PartialEq)]
pub enum Message {
    Hello { node_id: [u8; 16], kind: u8, name: String, port: u16 },
    Heartbeat { load: u16, inflight: u16, done: u32 },
    Announce { node_id: [u8; 16], kind: u8, name: String, port: u16, services: Vec<String> },
    Request { service: String, payload: Vec<u8> },
    Response { payload: Vec<u8> },
    Error { code: u16, message: String },
}

#[derive(Debug, Clone, PartialEq)]
pub struct Frame {
    pub corr: u64,
    pub msg: Message,
}

#[derive(Debug)]
pub struct WireError(pub String);

impl std::fmt::Display for WireError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "wire error: {}", self.0)
    }
}
impl std::error::Error for WireError {}

fn err<T>(m: impl Into<String>) -> Result<T, WireError> {
    Err(WireError(m.into()))
}

// ---------------------------------------------------------------- reading --

/// Cursor over a payload slice. Every take_* is bounds-checked so a malicious
/// length prefix (vector 97_inner_overrun) fails cleanly instead of panicking.
struct Reader<'a> {
    buf: &'a [u8],
    pos: usize,
}

impl<'a> Reader<'a> {
    fn new(buf: &'a [u8]) -> Self {
        Reader { buf, pos: 0 }
    }

    fn take(&mut self, n: usize) -> Result<&'a [u8], WireError> {
        if self.buf.len() - self.pos < n {
            return err("payload truncated");
        }
        let s = &self.buf[self.pos..self.pos + n];
        self.pos += n;
        Ok(s)
    }

    fn u8(&mut self) -> Result<u8, WireError> {
        Ok(self.take(1)?[0])
    }
    fn u16(&mut self) -> Result<u16, WireError> {
        Ok(u16::from_be_bytes(self.take(2)?.try_into().unwrap()))
    }
    fn u32(&mut self) -> Result<u32, WireError> {
        Ok(u32::from_be_bytes(self.take(4)?.try_into().unwrap()))
    }
    fn uuid(&mut self) -> Result<[u8; 16], WireError> {
        Ok(self.take(16)?.try_into().unwrap())
    }
    fn str(&mut self) -> Result<String, WireError> {
        let n = self.u16()? as usize;
        match std::str::from_utf8(self.take(n)?) {
            Ok(s) => Ok(s.to_owned()),
            Err(_) => err("invalid utf-8 in string"),
        }
    }
    fn bytes(&mut self) -> Result<Vec<u8>, WireError> {
        let n = self.u32()?;
        if n > MAX_PAYLOAD {
            return err("bytes field exceeds MAX_PAYLOAD");
        }
        Ok(self.take(n as usize)?.to_vec())
    }
    fn done(&self) -> Result<(), WireError> {
        // Vector 98_inner_underrun: payload longer than its content is as
        // wrong as one that is shorter — both hide framing bugs.
        if self.pos != self.buf.len() {
            return err("payload has trailing bytes");
        }
        Ok(())
    }
}

/// Decode one complete frame from `bytes`, which must contain exactly one
/// frame (used by conformance over vector files; sockets use `read_frame`).
pub fn decode(bytes: &[u8]) -> Result<Frame, WireError> {
    if bytes.len() < HEADER_LEN {
        return err("short header");
    }
    let (header, payload) = bytes.split_at(HEADER_LEN);
    let payload_len = validate_header(header)?;
    if payload.len() as u32 != payload_len {
        return err("payload length mismatch");
    }
    let corr = u64::from_be_bytes(header[8..16].try_into().unwrap());
    decode_body(header[5], corr, payload)
}

/// Header checks shared by slice- and socket-decoding. Returns payload_len.
pub fn validate_header(h: &[u8]) -> Result<u32, WireError> {
    if h[0..4] != MAGIC {
        return err("bad magic");
    }
    if h[4] != VERSION {
        return err(format!("unsupported version {}", h[4]));
    }
    if h[6] != 0 || h[7] != 0 {
        // v1 peers must not guess at future flag semantics (PROTOCOL.md §1)
        return err("non-zero flags");
    }
    let payload_len = u32::from_be_bytes(h[16..20].try_into().unwrap());
    if payload_len > MAX_PAYLOAD {
        return err("payload_len exceeds MAX_PAYLOAD");
    }
    Ok(payload_len)
}

pub fn decode_body(msg_type: u8, corr: u64, payload: &[u8]) -> Result<Frame, WireError> {
    // §5: corr=0 is reserved for fire-and-forget types, and only for them.
    match msg_type {
        1..=3 if corr != 0 => return err("non-zero corr on fire-and-forget frame"),
        4..=6 if corr == 0 => return err("corr=0 on request/response/error"),
        _ => {}
    }
    let mut r = Reader::new(payload);
    let msg = match msg_type {
        1 => Message::Hello { node_id: r.uuid()?, kind: r.u8()?, name: r.str()?, port: r.u16()? },
        2 => Message::Heartbeat { load: r.u16()?, inflight: r.u16()?, done: r.u32()? },
        3 => {
            let (node_id, kind, name, port) = (r.uuid()?, r.u8()?, r.str()?, r.u16()?);
            let n = r.u8()?;
            let mut services = Vec::with_capacity(n as usize);
            for _ in 0..n {
                services.push(r.str()?);
            }
            Message::Announce { node_id, kind, name, port, services }
        }
        4 => Message::Request { service: r.str()?, payload: r.bytes()? },
        5 => Message::Response { payload: r.bytes()? },
        6 => Message::Error { code: r.u16()?, message: r.str()? },
        t => return err(format!("unknown msg_type {t}")),
    };
    r.done()?;
    Ok(Frame { corr, msg })
}

// ---------------------------------------------------------------- writing --

struct Writer {
    buf: Vec<u8>,
}

impl Writer {
    fn u8(&mut self, v: u8) {
        self.buf.push(v);
    }
    fn u16(&mut self, v: u16) {
        self.buf.extend_from_slice(&v.to_be_bytes());
    }
    fn u32(&mut self, v: u32) {
        self.buf.extend_from_slice(&v.to_be_bytes());
    }
    fn str(&mut self, s: &str) {
        debug_assert!(s.len() <= u16::MAX as usize);
        self.u16(s.len() as u16);
        self.buf.extend_from_slice(s.as_bytes());
    }
    fn bytes(&mut self, b: &[u8]) {
        self.u32(b.len() as u32);
        self.buf.extend_from_slice(b);
    }
}

pub fn encode(f: &Frame) -> Vec<u8> {
    let mut w = Writer { buf: Vec::with_capacity(64) };
    let msg_type = match &f.msg {
        Message::Hello { node_id, kind, name, port } => {
            w.buf.extend_from_slice(node_id);
            w.u8(*kind);
            w.str(name);
            w.u16(*port);
            1
        }
        Message::Heartbeat { load, inflight, done } => {
            w.u16(*load);
            w.u16(*inflight);
            w.u32(*done);
            2
        }
        Message::Announce { node_id, kind, name, port, services } => {
            w.buf.extend_from_slice(node_id);
            w.u8(*kind);
            w.str(name);
            w.u16(*port);
            w.u8(services.len() as u8);
            for s in services {
                w.str(s);
            }
            3
        }
        Message::Request { service, payload } => {
            w.str(service);
            w.bytes(payload);
            4
        }
        Message::Response { payload } => {
            w.bytes(payload);
            5
        }
        Message::Error { code, message } => {
            w.u16(*code);
            w.str(message);
            6
        }
    };
    let payload = w.buf;
    let mut out = Vec::with_capacity(HEADER_LEN + payload.len());
    out.extend_from_slice(&MAGIC);
    out.push(VERSION);
    out.push(msg_type);
    out.extend_from_slice(&[0, 0]); // flags
    out.extend_from_slice(&f.corr.to_be_bytes());
    out.extend_from_slice(&(payload.len() as u32).to_be_bytes());
    out.extend_from_slice(&payload);
    out
}

// ---------------------------------------------------------------- sockets --

/// Read one frame from a stream. `read_exact` loops over short reads for us —
/// TCP hands back arbitrary chunk sizes, so a 20-byte header may well arrive
/// as 7+13; anything not looping until the exact count is a framing bug.
pub fn read_frame(stream: &mut impl Read) -> io::Result<Frame> {
    let mut header = [0u8; HEADER_LEN];
    stream.read_exact(&mut header)?;
    let payload_len =
        validate_header(&header).map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
    let mut payload = vec![0u8; payload_len as usize];
    stream.read_exact(&mut payload)?;
    let corr = u64::from_be_bytes(header[8..16].try_into().unwrap());
    decode_body(header[5], corr, &payload)
        .map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))
}

pub fn write_frame(stream: &mut impl Write, f: &Frame) -> io::Result<()> {
    // One write per frame: interleaving header/payload writes from multiple
    // threads would corrupt the stream, so callers hold a write lock and we
    // hand the kernel a single contiguous buffer.
    stream.write_all(&encode(f))
}

// ------------------------------------------------------------- canonical ---

/// Canonical text rendering used by the conformance suite. Must match
/// spec/gen_vectors.py `esc()` byte-for-byte: printable ASCII except '"' and
/// '\' verbatim, every other UTF-8 byte as \xNN.
pub fn canonical(f: &Frame) -> String {
    fn esc(s: &str) -> String {
        let mut out = String::new();
        for b in s.as_bytes() {
            if (0x20..=0x7e).contains(b) && *b != b'"' && *b != b'\\' {
                out.push(*b as char);
            } else {
                out.push_str(&format!("\\x{b:02x}"));
            }
        }
        out
    }
    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02x}")).collect()
    }
    let corr = f.corr;
    match &f.msg {
        Message::Hello { node_id, kind, name, port } => format!(
            "type=HELLO corr={corr} node_id={} kind={kind} name=\"{}\" port={port}",
            hex(node_id),
            esc(name)
        ),
        Message::Heartbeat { load, inflight, done } => {
            format!("type=HEARTBEAT corr={corr} load={load} inflight={inflight} done={done}")
        }
        Message::Announce { node_id, kind, name, port, services } => format!(
            "type=ANNOUNCE corr={corr} node_id={} kind={kind} name=\"{}\" port={port} services=[{}]",
            hex(node_id),
            esc(name),
            services.iter().map(|s| esc(s)).collect::<Vec<_>>().join(",")
        ),
        Message::Request { service, payload } => format!(
            "type=REQUEST corr={corr} service=\"{}\" payload={}",
            esc(service),
            hex(payload)
        ),
        Message::Response { payload } => {
            format!("type=RESPONSE corr={corr} payload={}", hex(payload))
        }
        Message::Error { code, message } => {
            format!("type=ERROR corr={corr} code={code} message=\"{}\"", esc(message))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn roundtrip_all_types() {
        let frames = [
            Frame { corr: 0, msg: Message::Hello { node_id: [7; 16], kind: 3, name: "wörker".into(), port: 9 } },
            Frame { corr: 0, msg: Message::Heartbeat { load: 500, inflight: 2, done: 77 } },
            Frame { corr: 0, msg: Message::Announce { node_id: [1; 16], kind: 2, name: "s".into(), port: 1, services: vec!["a".into(), "b".into()] } },
            Frame { corr: 5, msg: Message::Request { service: "img.process".into(), payload: vec![0, 255] } },
            Frame { corr: 5, msg: Message::Response { payload: vec![] } },
            Frame { corr: 5, msg: Message::Error { code: 3, message: "boom".into() } },
        ];
        for f in &frames {
            assert_eq!(&decode(&encode(f)).unwrap(), f);
        }
    }

    #[test]
    fn rejects_reserved_corr_misuse() {
        let mut hb = encode(&Frame { corr: 0, msg: Message::Heartbeat { load: 0, inflight: 0, done: 0 } });
        hb[15] = 1; // corr = 1 on a heartbeat
        assert!(decode(&hb).is_err());
        let req = Frame { corr: 0, msg: Message::Request { service: "x".into(), payload: vec![] } };
        assert!(decode(&encode(&req)).is_err());
    }
}
