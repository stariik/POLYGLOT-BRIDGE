#!/usr/bin/env python3
"""Generates the golden conformance vectors for the POLYGLOT BRIDGE protocol.

Written in Python on purpose: none of the three implementations under test
(C#, Java, Rust) produces these bytes, so agreement between them and this
script is meaningful evidence they all match PROTOCOL.md rather than each
other's bugs.

Outputs spec/vectors/NN_name.bin plus expected.txt with one canonical line
per vector. Canonical string rendering: each byte of the UTF-8 encoding is
emitted verbatim if printable ASCII (0x20..0x7E) other than '"' and '\\',
else as \\xNN (lowercase). Keeps every implementation's stdout pure ASCII,
immune to console codepage differences.
"""
import struct
from pathlib import Path

OUT = Path(__file__).parent / "vectors"
MAGIC = b"PBRG"
VERSION = 1
HELLO, HEARTBEAT, ANNOUNCE, REQUEST, RESPONSE, ERROR = 1, 2, 3, 4, 5, 6


def frame(msg_type: int, corr: int, payload: bytes, *, magic=MAGIC, version=VERSION, flags=0, lie_len=None) -> bytes:
    ln = len(payload) if lie_len is None else lie_len
    return magic + struct.pack(">BBHQI", version, msg_type, flags, corr, ln) + payload


def s(text: str) -> bytes:
    b = text.encode("utf-8")
    assert len(b) <= 0xFFFF
    return struct.pack(">H", len(b)) + b


def by(data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + data


def esc(text: str) -> str:
    out = []
    for byte in text.encode("utf-8"):
        if 0x20 <= byte <= 0x7E and byte not in (0x22, 0x5C):
            out.append(chr(byte))
        else:
            out.append(f"\\x{byte:02x}")
    return "".join(out)


UUID_A = bytes.fromhex("00112233445566778899aabbccddeeff")
UUID_B = bytes.fromhex("fedcba98765432100123456789abcdef")

vectors: list[tuple[str, bytes, str]] = []  # (filename, bytes, canonical line)


def add(name, msg_type, corr, payload, desc):
    fn = f"{len(vectors)+1:02d}_{name}.bin"
    vectors.append((fn, frame(msg_type, corr, payload), f"{fn}: {desc}"))


add("hello_frontend", HELLO, 0,
    UUID_A + bytes([1]) + s("wpf-frontend") + struct.pack(">H", 0),
    f'type=HELLO corr=0 node_id={UUID_A.hex()} kind=1 name="wpf-frontend" port=0')

add("hello_worker_utf8", HELLO, 0,
    UUID_B + bytes([3]) + s("wörker-α") + struct.pack(">H", 47811),
    f'type=HELLO corr=0 node_id={UUID_B.hex()} kind=3 name="{esc("wörker-α")}" port=47811')

add("heartbeat_idle", HEARTBEAT, 0, struct.pack(">HHI", 0, 0, 0),
    "type=HEARTBEAT corr=0 load=0 inflight=0 done=0")

add("heartbeat_busy", HEARTBEAT, 0, struct.pack(">HHI", 1000, 16, 123456789),
    "type=HEARTBEAT corr=0 load=1000 inflight=16 done=123456789")

add("announce_scheduler", ANNOUNCE, 0,
    UUID_A + bytes([2]) + s("sched-1") + struct.pack(">H", 47701)
    + bytes([2]) + s("job.submit") + s("mesh.topology"),
    f'type=ANNOUNCE corr=0 node_id={UUID_A.hex()} kind=2 name="sched-1" port=47701 services=[job.submit,mesh.topology]')

add("announce_no_services", ANNOUNCE, 0,
    UUID_B + bytes([1]) + s("watcher") + struct.pack(">H", 0) + bytes([0]),
    f'type=ANNOUNCE corr=0 node_id={UUID_B.hex()} kind=1 name="watcher" port=0 services=[]')

add("request_empty_payload", REQUEST, 1, s("mesh.topology") + by(b""),
    'type=REQUEST corr=1 service="mesh.topology" payload=')

img = bytes([0x00, 0xFF, 0x10, 0x20, 0x30, 0x40, 0x7F, 0x80])
add("request_img", REQUEST, 0xDEADBEEFCAFEBABE, s("img.process") + by(img),
    f'type=REQUEST corr=16045690984503098046 service="img.process" payload={img.hex()}')

add("response", RESPONSE, 1, by(bytes([0xCA, 0xFE, 0x00, 0x01])),
    "type=RESPONSE corr=1 payload=cafe0001")

add("response_empty_maxcorr", RESPONSE, 0xFFFFFFFFFFFFFFFF, by(b""),
    "type=RESPONSE corr=18446744073709551615 payload=")

add("error_no_service", ERROR, 7, struct.pack(">H", 1) + s("no such service: img.process"),
    'type=ERROR corr=7 code=1 message="no such service: img.process"')

add("error_utf8", ERROR, 42, struct.pack(">H", 3) + s("π ≈ 3.14159"),
    f'type=ERROR corr=42 code=3 message="{esc("π ≈ 3.14159")}"')

add("announce_many_services", ANNOUNCE, 0,
    UUID_B + bytes([3]) + s("mega-worker") + struct.pack(">H", 50000)
    + bytes([5]) + b"".join(s(f"svc.{i}") for i in range(5)),
    f'type=ANNOUNCE corr=0 node_id={UUID_B.hex()} kind=3 name="mega-worker" port=50000 services=[svc.0,svc.1,svc.2,svc.3,svc.4]')

# --- invalid frames: every implementation must REJECT these ------------------
invalid: list[tuple[str, bytes]] = [
    ("90_bad_magic.bin", frame(HEARTBEAT, 0, struct.pack(">HHI", 0, 0, 0), magic=b"NOPE")),
    ("91_bad_version.bin", frame(HEARTBEAT, 0, struct.pack(">HHI", 0, 0, 0), version=2)),
    ("92_nonzero_flags.bin", frame(HEARTBEAT, 0, struct.pack(">HHI", 0, 0, 0), flags=1)),
    ("93_unknown_type.bin", frame(0x2A, 0, b"")),
    ("94_truncated_payload.bin", frame(RESPONSE, 1, by(b"abcd")[:4], lie_len=8)),
    ("95_oversize_len.bin", frame(RESPONSE, 1, b"", lie_len=100 * 1024 * 1024)),
    ("96_trailing_garbage.bin", frame(HEARTBEAT, 0, struct.pack(">HHI", 0, 0, 0)) + b"\x00"),
    # header payload_len is truthful but the inner string claims more bytes
    # than the payload holds — must fail payload decoding, not over-read
    ("97_inner_overrun.bin", frame(ERROR, 1, struct.pack(">H", 1) + struct.pack(">H", 50) + b"short")),
    # payload longer than its content: 2 unconsumed bytes after a valid HEARTBEAT body
    ("98_inner_underrun.bin", frame(HEARTBEAT, 0, struct.pack(">HHI", 0, 0, 0) + b"\x00\x00")),
    # REQUEST with non-zero corr required: corr=0 is reserved for fire-and-forget
    ("99_request_corr_zero.bin", frame(REQUEST, 0, s("x") + by(b""))),
]

OUT.mkdir(exist_ok=True)
for old in OUT.glob("*.bin"):
    old.unlink()

lines = []
for fn, data, line in vectors:
    (OUT / fn).write_bytes(data)
    lines.append(line)
for fn, data in invalid:
    (OUT / fn).write_bytes(data)
    lines.append(f"{fn}: REJECTED")

(OUT / "expected.txt").write_text("\n".join(lines) + "\n", newline="\n")
print(f"wrote {len(vectors)} valid + {len(invalid)} invalid vectors to {OUT}")
