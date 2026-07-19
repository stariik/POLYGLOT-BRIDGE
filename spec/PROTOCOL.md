# POLYGLOT BRIDGE — Wire Protocol v1

A compact binary RPC protocol over TCP with UDP-broadcast discovery, implemented
natively (zero third-party dependencies) in C#, Java, and Rust. This document is
the single source of truth; the golden test vectors in `spec/vectors/` are
generated from it by an independent Python script and every implementation must
decode/re-encode them byte-identically.

All multi-byte integers are **big-endian** (network order). There is no padding
or alignment anywhere.

---

## 1. Frame header (20 bytes)

Every message — TCP or UDP — is one *frame*:

| Offset | Size | Field          | Value / meaning                                  |
|-------:|-----:|----------------|--------------------------------------------------|
| 0      | 4    | magic          | `0x50 0x42 0x52 0x47` — ASCII `"PBRG"`           |
| 4      | 1    | version        | `0x01`                                           |
| 5      | 1    | msg_type       | see §2                                           |
| 6      | 2    | flags          | reserved, MUST be `0x0000`                       |
| 8      | 8    | correlation_id | u64; see §5                                      |
| 16     | 4    | payload_len    | u32; number of payload bytes following           |
| 20     | n    | payload        | msg_type-specific, see §3                        |

Rules:

- A receiver that sees a wrong `magic` or unknown `version` MUST close the
  connection. There is no resync: TCP guarantees ordering, so a bad magic means
  a broken peer or corrupted framing, and scanning forward for magic bytes
  would risk interpreting payload data as a header.
- `payload_len` MUST be ≤ `67_108_864` (64 MiB). Larger values are a protocol
  error (close the connection). This bounds memory allocation from untrusted
  input.
- Unknown `msg_type` is a protocol error on TCP; on UDP the datagram is
  silently ignored (forward compatibility for discovery).
- Non-zero `flags` MUST be rejected in v1 (a v2 peer setting a flag must not be
  silently misread by a v1 peer).

## 2. Message types

| Value  | Name      | Direction / transport                 | correlation_id      |
|-------:|-----------|---------------------------------------|---------------------|
| `0x01` | HELLO     | TCP, both directions, once on connect | 0                   |
| `0x02` | HEARTBEAT | TCP, both directions, every 1 s       | 0                   |
| `0x03` | ANNOUNCE  | UDP broadcast, every 2 s              | 0                   |
| `0x04` | REQUEST   | TCP, caller → callee                  | caller-assigned     |
| `0x05` | RESPONSE  | TCP, callee → caller                  | copied from REQUEST |
| `0x06` | ERROR     | TCP, callee → caller                  | copied from REQUEST |

## 3. Payload encodings

Primitive encodings used below:

| Notation | Encoding                                              |
|----------|-------------------------------------------------------|
| `u8` `u16` `u32` `u64` | unsigned big-endian integer             |
| `str`    | `u16` byte-length + that many UTF-8 bytes (no NUL)    |
| `bytes`  | `u32` byte-length + raw bytes                         |
| `uuid`   | 16 raw bytes (RFC 4122 byte order)                    |

Node kinds: `1` = frontend, `2` = scheduler, `3` = worker.

### 3.1 HELLO — `0x01`

Sent by **both** sides immediately after TCP connect (connector first, then
acceptor). Identifies the node. Anything else before HELLO is a protocol error.

```
uuid  node_id
u8    node_kind
str   node_name        (human-readable, ≤ 64 bytes)
u16   listen_port      (this node's TCP listen port; 0 = does not accept)
```

### 3.2 HEARTBEAT — `0x02`

Sent every **1 s** on every open TCP connection, both directions. A peer that
has sent nothing (heartbeat or any other frame counts) for **3.5 s** is
considered dead: the connection is closed and the node evicted (§6).

```
u16   load_permille    (0..=1000: in-flight work / capacity, ×1000)
u16   inflight         (requests currently executing)
u32   done_total       (monotonic count of requests completed since start)
```

`done_total` exists so an observer can animate message traffic without
sniffing: delta over time = throughput.

### 3.3 ANNOUNCE — `0x03`

One whole frame per UDP datagram, broadcast to `255.255.255.255:47700`
every **2 s**. Receivers bind `0.0.0.0:47700` with address-reuse so several
nodes on one machine all hear it. Also sent once over TCP right after HELLO
(so peers learn services even if UDP is filtered).

```
uuid  node_id
u8    node_kind
str   node_name
u16   listen_port
u8    service_count
      service_count × str service_name
```

A node that hears an ANNOUNCE for a capability it needs connects to
`sender_ip:listen_port`. Announces for already-connected node_ids refresh
nothing (liveness comes from TCP heartbeats, not UDP).

### 3.4 REQUEST — `0x04`

```
str   service_name
bytes request_payload      (service-specific, see §7)
```

### 3.5 RESPONSE — `0x05`

```
bytes response_payload
```

### 3.6 ERROR — `0x06`

```
u16   code
str   message
```

| Code | Name            | Meaning                                      |
|-----:|-----------------|----------------------------------------------|
| 1    | NO_SUCH_SERVICE | Callee does not provide `service_name`       |
| 2    | BAD_REQUEST     | Payload failed to decode / invalid arguments |
| 3    | INTERNAL        | Handler threw/panicked                       |
| 4    | UNAVAILABLE     | No live capable node (routing-level)         |
| 5    | TIMEOUT         | Callee-side deadline exceeded                |

## 4. Connection lifecycle

```
connector                 acceptor
   │── TCP connect ──────────▶│
   │── HELLO ────────────────▶│
   │◀──────────────── HELLO ──│
   │── ANNOUNCE ─────────────▶│   (TCP copy, services)
   │◀───────────── ANNOUNCE ──│
   │◀── HEARTBEAT / REQUEST / RESPONSE ... ──▶   (full duplex)
```

Requests are **multiplexed**: either side may send REQUESTs at any time and
responses may arrive out of order — that is what `correlation_id` is for.

## 5. Correlation-id lifecycle

- Scope is **per connection, per direction**. Each side keeps its own counter
  starting at `1`, incremented per REQUEST it sends. `0` is reserved for
  fire-and-forget frames (HELLO, HEARTBEAT, ANNOUNCE) and MUST never appear on
  REQUEST/RESPONSE/ERROR.
- The caller registers the id in a pending map before writing the REQUEST
  (registering after writing races a fast responder).
- Exactly one RESPONSE **or** ERROR carries the id back; the caller removes the
  map entry when it arrives. A RESPONSE/ERROR with an unknown id is ignored
  with a warning (it can legitimately happen after a caller-side timeout
  already removed the entry).
- On disconnect, every pending entry fails immediately with UNAVAILABLE — ids
  never survive a connection, so counters may safely restart at 1 on reconnect.

## 6. Discovery, eviction, routing

- **Discovery**: listen on UDP `47700`; connect to any newly-heard node whose
  services you need. The connector is whoever heard the announce (both may
  connect simultaneously; a duplicate connection to the same node_id is
  detected at HELLO and the connection initiated by the higher node_id
  (bytewise UUID comparison) is dropped).
- **Eviction**: no frame for 3.5 s (§3.2) or TCP error/EOF → connection closed,
  node marked dead, pending requests to it failed with UNAVAILABLE. Callers
  holding retryable work (e.g. the scheduler's image tiles) re-queue it for the
  remaining live nodes.
- **Routing**: when several live connected nodes provide the wanted service,
  pick the one with the smallest `load_permille` from its latest HEARTBEAT,
  tie-broken by fewest locally-tracked outstanding requests. This is
  power-of-all-choices — fine at mesh sizes this protocol targets (tens of
  nodes).
- **Backpressure**: a caller MUST bound its own outstanding requests per callee
  (the demo scheduler caps at 8 in-flight tiles per worker — capacity is not
  negotiated in v1, so the cap is a constant chosen to keep a typical 4–8 core
  worker saturated but its queue short). TCP's window provides the
  transport-level bound; the application-level bound keeps queues short so
  load numbers stay honest and rescheduling after death stays cheap.

## 7. Demo application services

Application-level payloads carried inside `request_payload`/`response_payload`.
Same primitive encodings as §3. Image pixels are 8-bit RGBA, row-major,
top-left origin.

### 7.1 `img.process` — provided by workers

Request:
```
u8    effect          (1=blur, 2=edge, 3=pixelsort, 4=halftone)
u16   width
u16   height
bytes rgba            (width × height × 4 bytes)
```
Response:
```
bytes rgba            (same dimensions)
```

### 7.2 `job.submit` — provided by the scheduler

Request:
```
u8    effect
u32   width
u32   height
bytes rgba
```
Response: same shape as request (processed image).

The scheduler splits the image into ≤ 256×256 tiles (expanded by the effect's
overlap margin so kernels see neighbouring pixels), farms tiles to workers via
`img.process`, and reassembles.

### 7.3 `mesh.topology` — provided by the scheduler

Request: empty (0 bytes).
Response:
```
u32   tiles_total      (current job, 0 if idle)
u32   tiles_done
u8    node_count
      node_count × {
        uuid  node_id
        u8    node_kind
        str   node_name
        u16   load_permille
        u16   inflight
        u32   done_total
      }
```

## 8. Conformance

`spec/vectors/` contains numbered `NN_name.bin` frame files plus
`expected.txt`, one canonical line per vector, generated by
`spec/gen_vectors.py` (deliberately not written in any of the three
implementation languages). Each implementation ships a `conformance` CLI that,
given the vectors directory, must:

1. decode every `.bin` and print its canonical line (format defined by
   `expected.txt` itself),
2. re-encode the decoded frame and verify the bytes equal the file exactly,
3. exit non-zero on any mismatch.

`conformance/run.ps1` / `run.sh` runs all three CLIs and diffs their output
against `expected.txt` — passing means all three provably speak the same wire
format, byte for byte.

## 9. Known limitations (v1, by design)

- No TLS, no authentication: trusts the local network segment. Do not run on
  hostile LANs.
- UDP broadcast discovery does not cross routers/subnets.
- One scheduler; it is a single point of failure (workers are not).
- `str` caps at 64 KiB, frames at 64 MiB, tile dimensions at u16 — plenty for
  the demo, not for arbitrary workloads.
- No streaming/chunked responses: a whole image rides in one frame.
