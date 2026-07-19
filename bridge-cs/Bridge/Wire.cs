using System.Buffers.Binary;
using System.Text;

namespace Bridge;

/// <summary>
/// Frame codec for PROTOCOL.md §1–§3 and §5 — native C# implementation.
/// Decode and encode are exact inverses over the golden vectors; the
/// conformance suite proves byte-identity with the Java and Rust ports.
/// </summary>
public static class Wire
{
    public static readonly byte[] Magic = { 0x50, 0x42, 0x52, 0x47 }; // "PBRG"
    public const byte Version = 1;
    public const int HeaderLen = 20;
    public const uint MaxPayload = 64 * 1024 * 1024;

    public const byte KindFrontend = 1, KindScheduler = 2, KindWorker = 3;

    public const ushort ErrNoSuchService = 1, ErrBadRequest = 2, ErrInternal = 3,
        ErrUnavailable = 4, ErrTimeout = 5;

    public abstract record Msg;
    public sealed record Hello(byte[] NodeId, byte Kind, string Name, ushort Port) : Msg;
    public sealed record Heartbeat(ushort Load, ushort Inflight, uint Done) : Msg;
    public sealed record Announce(byte[] NodeId, byte Kind, string Name, ushort Port, List<string> Services) : Msg;
    public sealed record Request(string Service, byte[] Payload) : Msg;
    public sealed record Response(byte[] Payload) : Msg;
    public sealed record Error(ushort Code, string Message) : Msg;

    public sealed record Frame(ulong Corr, Msg Msg);

    public sealed class WireException : IOException
    {
        public WireException(string m) : base("wire error: " + m) { }
    }

    // -------------------------------------------------------------- decode --

    /// <summary>Decode exactly one frame occupying the whole span (conformance path).</summary>
    public static Frame Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderLen) throw new WireException("short header");
        uint payloadLen = ValidateHeader(bytes[..HeaderLen]);
        if ((uint)(bytes.Length - HeaderLen) != payloadLen) throw new WireException("payload length mismatch");
        ulong corr = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..16]);
        return DecodeBody(bytes[5], corr, bytes[HeaderLen..]);
    }

    /// <summary>Shared header checks; returns payload_len.</summary>
    public static uint ValidateHeader(ReadOnlySpan<byte> h)
    {
        if (!h[..4].SequenceEqual(Magic)) throw new WireException("bad magic");
        if (h[4] != Version) throw new WireException($"unsupported version {h[4]}");
        if (h[6] != 0 || h[7] != 0) throw new WireException("non-zero flags"); // §1: v1 must reject
        uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(h[16..20]);
        if (payloadLen > MaxPayload) throw new WireException("payload_len exceeds MAX_PAYLOAD");
        return payloadLen;
    }

    public static Frame DecodeBody(byte msgType, ulong corr, ReadOnlySpan<byte> payload)
    {
        // §5: corr=0 reserved for fire-and-forget types, and only for them
        if (msgType is >= 1 and <= 3 && corr != 0)
            throw new WireException("non-zero corr on fire-and-forget frame");
        if (msgType is >= 4 and <= 6 && corr == 0)
            throw new WireException("corr=0 on request/response/error");

        var r = new Reader(payload);
        Msg msg = msgType switch
        {
            1 => new Hello(r.Uuid(), r.U8(), r.Str(), r.U16()),
            2 => new Heartbeat(r.U16(), r.U16(), r.U32()),
            3 => DecodeAnnounce(ref r),
            4 => new Request(r.Str(), r.Bytes()),
            5 => new Response(r.Bytes()),
            6 => new Error(r.U16(), r.Str()),
            _ => throw new WireException($"unknown msg_type {msgType}"),
        };
        r.Done(); // vector 98: unconsumed payload bytes are as wrong as missing ones
        return new Frame(corr, msg);
    }

    private static Announce DecodeAnnounce(ref Reader r)
    {
        var (id, kind, name, port) = (r.Uuid(), r.U8(), r.Str(), r.U16());
        int n = r.U8();
        var services = new List<string>(n);
        for (int i = 0; i < n; i++) services.Add(r.Str());
        return new Announce(id, kind, name, port, services);
    }

    /// <summary>Bounds-checked cursor: a lying inner length prefix (vector 97)
    /// fails cleanly instead of reading out of bounds.</summary>
    private ref struct Reader
    {
        private ReadOnlySpan<byte> _buf;

        public Reader(ReadOnlySpan<byte> buf) => _buf = buf;

        private ReadOnlySpan<byte> Take(int n)
        {
            if (_buf.Length < n) throw new WireException("payload truncated");
            var s = _buf[..n];
            _buf = _buf[n..];
            return s;
        }

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public byte[] Uuid() => Take(16).ToArray();

        public string Str()
        {
            int n = U16();
            var raw = Take(n);
            try
            {
                // throwOnInvalidBytes: the default Encoding.UTF8 silently
                // substitutes U+FFFD, which would let corrupt frames through
                return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(raw);
            }
            catch (DecoderFallbackException)
            {
                throw new WireException("invalid utf-8 in string");
            }
        }

        public byte[] Bytes()
        {
            uint n = U32();
            if (n > MaxPayload) throw new WireException("bytes field exceeds MAX_PAYLOAD");
            return Take((int)n).ToArray();
        }

        public void Done()
        {
            if (!_buf.IsEmpty) throw new WireException("payload has trailing bytes");
        }
    }

    // -------------------------------------------------------------- encode --

    public static byte[] Encode(Frame f)
    {
        var body = new MemoryStream(64);
        var w = new Writer(body);
        byte msgType;
        switch (f.Msg)
        {
            case Hello m:
                body.Write(m.NodeId); w.U8(m.Kind); w.Str(m.Name); w.U16(m.Port);
                msgType = 1; break;
            case Heartbeat m:
                w.U16(m.Load); w.U16(m.Inflight); w.U32(m.Done);
                msgType = 2; break;
            case Announce m:
                body.Write(m.NodeId); w.U8(m.Kind); w.Str(m.Name); w.U16(m.Port);
                w.U8((byte)m.Services.Count);
                foreach (var s in m.Services) w.Str(s);
                msgType = 3; break;
            case Request m:
                w.Str(m.Service); w.Bytes(m.Payload);
                msgType = 4; break;
            case Response m:
                w.Bytes(m.Payload);
                msgType = 5; break;
            case Error m:
                w.U16(m.Code); w.Str(m.Message);
                msgType = 6; break;
            default:
                throw new InvalidOperationException("unreachable");
        }
        byte[] payload = body.ToArray();
        byte[] outBuf = new byte[HeaderLen + payload.Length];
        Magic.CopyTo(outBuf, 0);
        outBuf[4] = Version;
        outBuf[5] = msgType;
        // bytes 6..7 (flags) stay zero
        BinaryPrimitives.WriteUInt64BigEndian(outBuf.AsSpan(8), f.Corr);
        BinaryPrimitives.WriteUInt32BigEndian(outBuf.AsSpan(16), (uint)payload.Length);
        payload.CopyTo(outBuf, HeaderLen);
        return outBuf;
    }

    private readonly struct Writer
    {
        private readonly MemoryStream _s;
        public Writer(MemoryStream s) => _s = s;

        public void U8(byte v) => _s.WriteByte(v);

        public void U16(ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
            _s.Write(b);
        }

        public void U32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            _s.Write(b);
        }

        public void Str(string s)
        {
            byte[] raw = Encoding.UTF8.GetBytes(s);
            U16(checked((ushort)raw.Length));
            _s.Write(raw);
        }

        public void Bytes(byte[] b)
        {
            U32((uint)b.Length);
            _s.Write(b);
        }
    }

    // ------------------------------------------------------------- sockets --

    /// <summary>
    /// Read one frame. ReadExactlyAsync loops over TCP's arbitrary chunking
    /// (a 20-byte header can arrive as 7+13); anything not reading the exact
    /// count is a framing bug.
    /// </summary>
    public static async Task<Frame> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[HeaderLen];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        uint payloadLen = ValidateHeader(header);
        byte[] payload = new byte[payloadLen];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        ulong corr = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
        return DecodeBody(header[5], corr, payload);
    }

    /// <summary>Callers hold the peer's write lock; one contiguous write per frame.</summary>
    public static async Task WriteFrameAsync(Stream stream, Frame f, CancellationToken ct)
    {
        await stream.WriteAsync(Encode(f), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    // ----------------------------------------------------------- canonical --

    /// <summary>Must match spec/gen_vectors.py esc() byte-for-byte (pure ASCII).</summary>
    public static string Canonical(Frame f)
    {
        string corr = f.Corr.ToString();
        return f.Msg switch
        {
            Hello m => $"type=HELLO corr={corr} node_id={Hex(m.NodeId)} kind={m.Kind} name=\"{Esc(m.Name)}\" port={m.Port}",
            Heartbeat m => $"type=HEARTBEAT corr={corr} load={m.Load} inflight={m.Inflight} done={m.Done}",
            Announce m => $"type=ANNOUNCE corr={corr} node_id={Hex(m.NodeId)} kind={m.Kind} name=\"{Esc(m.Name)}\" port={m.Port} services=[{string.Join(",", m.Services.Select(Esc))}]",
            Request m => $"type=REQUEST corr={corr} service=\"{Esc(m.Service)}\" payload={Hex(m.Payload)}",
            Response m => $"type=RESPONSE corr={corr} payload={Hex(m.Payload)}",
            Error m => $"type=ERROR corr={corr} code={m.Code} message=\"{Esc(m.Message)}\"",
            _ => throw new InvalidOperationException("unreachable"),
        };
    }

    private static string Esc(string s)
    {
        var sb = new StringBuilder();
        foreach (byte b in Encoding.UTF8.GetBytes(s))
        {
            if (b is >= 0x20 and <= 0x7E && b != (byte)'"' && b != (byte)'\\') sb.Append((char)b);
            else sb.Append($"\\x{b:x2}");
        }
        return sb.ToString();
    }

    public static string Hex(byte[] a) => Convert.ToHexString(a).ToLowerInvariant();
}
