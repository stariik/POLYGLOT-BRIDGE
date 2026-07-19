package bridge;

import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.UncheckedIOException;
import java.nio.BufferUnderflowException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

/**
 * Frame codec for PROTOCOL.md §1–§3 and §5 — native Java implementation.
 * Decode and encode are exact inverses over the golden vectors; the
 * conformance suite proves it byte-for-byte against the C# and Rust ports.
 */
public final class Wire {
    public static final byte[] MAGIC = {0x50, 0x42, 0x52, 0x47}; // "PBRG"
    public static final int VERSION = 1;
    public static final int HEADER_LEN = 20;
    public static final long MAX_PAYLOAD = 64L * 1024 * 1024;

    public static final int KIND_FRONTEND = 1, KIND_SCHEDULER = 2, KIND_WORKER = 3;

    public static final int T_HELLO = 1, T_HEARTBEAT = 2, T_ANNOUNCE = 3,
            T_REQUEST = 4, T_RESPONSE = 5, T_ERROR = 6;

    public static final int ERR_NO_SUCH_SERVICE = 1, ERR_BAD_REQUEST = 2,
            ERR_INTERNAL = 3, ERR_UNAVAILABLE = 4, ERR_TIMEOUT = 5;

    public sealed interface Msg permits Hello, Heartbeat, Announce, Request, Response, Error {}

    public record Hello(byte[] nodeId, int kind, String name, int port) implements Msg {}
    public record Heartbeat(int load, int inflight, long done) implements Msg {}
    public record Announce(byte[] nodeId, int kind, String name, int port, List<String> services) implements Msg {}
    public record Request(String service, byte[] payload) implements Msg {}
    public record Response(byte[] payload) implements Msg {}
    public record Error(int code, String message) implements Msg {}

    /** corr is a u64 carried in a Java long; render with Long.toUnsignedString. */
    public record Frame(long corr, Msg msg) {}

    public static final class WireException extends IOException {
        public WireException(String m) { super("wire error: " + m); }
    }

    private Wire() {}

    // ------------------------------------------------------------ decode --

    /** Decode exactly one frame occupying the whole array (conformance path). */
    public static Frame decode(byte[] bytes) throws WireException {
        if (bytes.length < HEADER_LEN) throw new WireException("short header");
        long payloadLen = validateHeader(bytes);
        if (bytes.length - HEADER_LEN != payloadLen) throw new WireException("payload length mismatch");
        long corr = ByteBuffer.wrap(bytes, 8, 8).getLong();
        return decodeBody(bytes[5] & 0xFF, corr, ByteBuffer.wrap(bytes, HEADER_LEN, (int) payloadLen));
    }

    /** Shared header checks; returns payload_len. */
    public static long validateHeader(byte[] h) throws WireException {
        for (int i = 0; i < 4; i++)
            if (h[i] != MAGIC[i]) throw new WireException("bad magic");
        if ((h[4] & 0xFF) != VERSION) throw new WireException("unsupported version " + (h[4] & 0xFF));
        if (h[6] != 0 || h[7] != 0) throw new WireException("non-zero flags"); // §1: v1 must reject
        long payloadLen = Integer.toUnsignedLong(ByteBuffer.wrap(h, 16, 4).getInt());
        if (payloadLen > MAX_PAYLOAD) throw new WireException("payload_len exceeds MAX_PAYLOAD");
        return payloadLen;
    }

    public static Frame decodeBody(int msgType, long corr, ByteBuffer b) throws WireException {
        // §5: corr=0 reserved for fire-and-forget types, and only for them
        if (msgType >= 1 && msgType <= 3 && corr != 0)
            throw new WireException("non-zero corr on fire-and-forget frame");
        if (msgType >= 4 && msgType <= 6 && corr == 0)
            throw new WireException("corr=0 on request/response/error");
        b.order(java.nio.ByteOrder.BIG_ENDIAN);
        try {
            Msg msg = switch (msgType) {
                case T_HELLO -> new Hello(uuid(b), u8(b), str(b), u16(b));
                case T_HEARTBEAT -> new Heartbeat(u16(b), u16(b), u32(b));
                case T_ANNOUNCE -> {
                    byte[] id = uuid(b);
                    int kind = u8(b);
                    String name = str(b);
                    int port = u16(b);
                    int n = u8(b);
                    List<String> services = new ArrayList<>(n);
                    for (int i = 0; i < n; i++) services.add(str(b));
                    yield new Announce(id, kind, name, port, services);
                }
                case T_REQUEST -> new Request(str(b), bytes(b));
                case T_RESPONSE -> new Response(bytes(b));
                case T_ERROR -> new Error(u16(b), str(b));
                default -> throw new WireException("unknown msg_type " + msgType);
            };
            if (b.hasRemaining()) throw new WireException("payload has trailing bytes"); // vector 98
            return msg == null ? null : new Frame(corr, msg);
        } catch (BufferUnderflowException e) {
            throw new WireException("payload truncated"); // vector 97: inner length overran payload
        }
    }

    private static int u8(ByteBuffer b) { return b.get() & 0xFF; }
    private static int u16(ByteBuffer b) { return b.getShort() & 0xFFFF; }
    private static long u32(ByteBuffer b) { return Integer.toUnsignedLong(b.getInt()); }

    private static byte[] uuid(ByteBuffer b) {
        byte[] id = new byte[16];
        b.get(id);
        return id;
    }

    private static String str(ByteBuffer b) throws WireException {
        int n = u16(b);
        if (b.remaining() < n) throw new BufferUnderflowException();
        byte[] raw = new byte[n];
        b.get(raw);
        // CodingErrorAction.REPORT via explicit decoder: new String() silently
        // replaces bad sequences, which would let corrupt frames through
        try {
            return StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(raw)).toString();
        } catch (java.nio.charset.CharacterCodingException e) {
            throw new WireException("invalid utf-8 in string");
        }
    }

    private static byte[] bytes(ByteBuffer b) throws WireException {
        long n = u32(b);
        if (n > MAX_PAYLOAD) throw new WireException("bytes field exceeds MAX_PAYLOAD");
        if (b.remaining() < n) throw new BufferUnderflowException();
        byte[] raw = new byte[(int) n];
        b.get(raw);
        return raw;
    }

    // ------------------------------------------------------------ encode --

    public static byte[] encode(Frame f) {
        try {
            var body = new ByteArrayOutputStream(64);
            var w = new DataOutputStream(body);
            int msgType = switch (f.msg()) {
                case Hello m -> {
                    w.write(m.nodeId());
                    w.writeByte(m.kind());
                    wstr(w, m.name());
                    w.writeShort(m.port());
                    yield T_HELLO;
                }
                case Heartbeat m -> {
                    w.writeShort(m.load());
                    w.writeShort(m.inflight());
                    w.writeInt((int) m.done());
                    yield T_HEARTBEAT;
                }
                case Announce m -> {
                    w.write(m.nodeId());
                    w.writeByte(m.kind());
                    wstr(w, m.name());
                    w.writeShort(m.port());
                    w.writeByte(m.services().size());
                    for (String s : m.services()) wstr(w, s);
                    yield T_ANNOUNCE;
                }
                case Request m -> {
                    wstr(w, m.service());
                    w.writeInt(m.payload().length);
                    w.write(m.payload());
                    yield T_REQUEST;
                }
                case Response m -> {
                    w.writeInt(m.payload().length);
                    w.write(m.payload());
                    yield T_RESPONSE;
                }
                case Error m -> {
                    w.writeShort(m.code());
                    wstr(w, m.message());
                    yield T_ERROR;
                }
            };
            byte[] payload = body.toByteArray();
            ByteBuffer out = ByteBuffer.allocate(HEADER_LEN + payload.length);
            out.put(MAGIC).put((byte) VERSION).put((byte) msgType).putShort((short) 0)
               .putLong(f.corr()).putInt(payload.length).put(payload);
            return out.array();
        } catch (IOException e) {
            throw new UncheckedIOException(e); // ByteArrayOutputStream cannot actually throw
        }
    }

    private static void wstr(DataOutputStream w, String s) throws IOException {
        byte[] raw = s.getBytes(StandardCharsets.UTF_8);
        w.writeShort(raw.length);
        w.write(raw);
    }

    // ----------------------------------------------------------- sockets --

    /**
     * Read one frame. readFully loops over TCP's arbitrary chunking (a
     * 20-byte header can arrive as 7+13); returning short would be a framing
     * bug, so everything goes through the exact-count read.
     */
    public static Frame readFrame(InputStream in) throws IOException {
        var din = new DataInputStream(in);
        byte[] header = new byte[HEADER_LEN];
        din.readFully(header);
        long payloadLen = validateHeader(header);
        byte[] payload = new byte[(int) payloadLen];
        din.readFully(payload);
        long corr = ByteBuffer.wrap(header, 8, 8).getLong();
        return decodeBody(header[5] & 0xFF, corr, ByteBuffer.wrap(payload));
    }

    /** Callers synchronize per-connection; one contiguous write per frame. */
    public static void writeFrame(OutputStream out, Frame f) throws IOException {
        out.write(encode(f));
        out.flush();
    }

    // --------------------------------------------------------- canonical --

    /** Must match spec/gen_vectors.py esc() byte-for-byte (pure-ASCII output). */
    public static String canonical(Frame f) {
        String corr = Long.toUnsignedString(f.corr());
        return switch (f.msg()) {
            case Hello m -> "type=HELLO corr=" + corr + " node_id=" + hex(m.nodeId())
                    + " kind=" + m.kind() + " name=\"" + esc(m.name()) + "\" port=" + m.port();
            case Heartbeat m -> "type=HEARTBEAT corr=" + corr + " load=" + m.load()
                    + " inflight=" + m.inflight() + " done=" + m.done();
            case Announce m -> "type=ANNOUNCE corr=" + corr + " node_id=" + hex(m.nodeId())
                    + " kind=" + m.kind() + " name=\"" + esc(m.name()) + "\" port=" + m.port()
                    + " services=[" + String.join(",", m.services().stream().map(Wire::esc).toList()) + "]";
            case Request m -> "type=REQUEST corr=" + corr + " service=\"" + esc(m.service())
                    + "\" payload=" + hex(m.payload());
            case Response m -> "type=RESPONSE corr=" + corr + " payload=" + hex(m.payload());
            case Error m -> "type=ERROR corr=" + corr + " code=" + m.code()
                    + " message=\"" + esc(m.message()) + "\"";
        };
    }

    private static String esc(String s) {
        var sb = new StringBuilder();
        for (byte raw : s.getBytes(StandardCharsets.UTF_8)) {
            int b = raw & 0xFF;
            if (b >= 0x20 && b <= 0x7E && b != '"' && b != '\\') sb.append((char) b);
            else sb.append(String.format("\\x%02x", b));
        }
        return sb.toString();
    }

    public static String hex(byte[] a) {
        var sb = new StringBuilder(a.length * 2);
        for (byte b : a) sb.append(String.format("%02x", b));
        return sb.toString();
    }
}
