using System.Buffers.Binary;
using System.Text;
using Bridge;

namespace Frontend;

public sealed record MeshNodeInfo(string Id, byte Kind, string Name, int Load, int Inflight, uint Done);

public sealed record Topology(uint TilesTotal, uint TilesDone, List<MeshNodeInfo> Nodes);

/// <summary>
/// The frontend's mesh membership: joins as a `frontend` node, discovers the
/// scheduler via UDP announces, and exposes two operations — poll the
/// topology (fast, 10 Hz) and submit an image job (slow, minutes-scale
/// timeout). Both ride the same TCP connection, interleaved; the correlation
/// ids are what keep a 10 Hz poll stream and a 30 s job from tangling.
/// </summary>
public sealed class MeshClient
{
    public readonly Node Node;

    public MeshClient()
    {
        Node = new Node(new Node.Config(Wire.KindFrontend, $"wpf-{Environment.ProcessId}",
            Services: new List<string>(), Listen: false, Announce: false,
            Wanted: new List<string> { "job.submit" }), new Dictionary<string, Node.Handler>());
    }

    public Node.Peer? Scheduler => Node.LeastLoaded("job.submit");

    public async Task<Topology?> PollTopologyAsync()
    {
        var peer = Node.LeastLoaded("mesh.topology");
        if (peer == null) return null;
        byte[] resp;
        try
        {
            resp = await peer.CallAsync("mesh.topology", Array.Empty<byte>(), 2000);
        }
        catch (Node.RpcException)
        {
            return null;
        }
        return ParseTopology(resp);
    }

    /// <summary>Response layout: PROTOCOL.md §7.3.</summary>
    public static Topology ParseTopology(ReadOnlySpan<byte> b)
    {
        uint total = BinaryPrimitives.ReadUInt32BigEndian(b); b = b[4..];
        uint done = BinaryPrimitives.ReadUInt32BigEndian(b); b = b[4..];
        int count = b[0]; b = b[1..];
        var nodes = new List<MeshNodeInfo>(count);
        for (int i = 0; i < count; i++)
        {
            string id = Wire.Hex(b[..16].ToArray()); b = b[16..];
            byte kind = b[0]; b = b[1..];
            int nameLen = BinaryPrimitives.ReadUInt16BigEndian(b); b = b[2..];
            string name = Encoding.UTF8.GetString(b[..nameLen]); b = b[nameLen..];
            int load = BinaryPrimitives.ReadUInt16BigEndian(b); b = b[2..];
            int inflight = BinaryPrimitives.ReadUInt16BigEndian(b); b = b[2..];
            uint nodeDone = BinaryPrimitives.ReadUInt32BigEndian(b); b = b[4..];
            nodes.Add(new MeshNodeInfo(id, kind, name, load, inflight, nodeDone));
        }
        return new Topology(total, done, nodes);
    }

    /// <summary>
    /// Push one RGBA image through the mesh. `job.submit` request/response:
    /// u8 effect, u32 w, u32 h, bytes rgba (PROTOCOL.md §7.2).
    /// </summary>
    public async Task<byte[]> SubmitJobAsync(byte effect, int width, int height, byte[] rgba)
    {
        var peer = Scheduler ?? throw new Node.RpcException(Wire.ErrUnavailable, "no scheduler in the mesh");
        byte[] req = new byte[13 + rgba.Length];
        req[0] = effect;
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(1), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(5), (uint)height);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(9), (uint)rgba.Length);
        rgba.CopyTo(req, 13);

        byte[] resp = await peer.CallAsync("job.submit", req, timeoutMs: 10 * 60 * 1000);

        if (resp.Length < 13) throw new Node.RpcException(Wire.ErrBadRequest, "malformed job response");
        uint rw = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(1));
        uint rh = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(5));
        uint rn = BinaryPrimitives.ReadUInt32BigEndian(resp.AsSpan(9));
        if (rw != (uint)width || rh != (uint)height || rn != (uint)rgba.Length || resp.Length != 13 + rn)
            throw new Node.RpcException(Wire.ErrBadRequest, "job response dimensions do not match request");
        return resp[13..];
    }
}
