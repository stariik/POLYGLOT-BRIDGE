using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Bridge;

/// <summary>
/// Mesh node runtime — C# port with identical semantics to the Rust and Java
/// implementations: 1 s heartbeats, 3.5 s eviction (a per-read cancellation
/// deadline doubles as the eviction clock: peers heartbeat every second, so a
/// timed-out read IS the "no frame for 3.5 s" rule), per-peer write locks so
/// frames never interleave, and the lower-initiator-id rule for duplicate
/// connections. Async/await instead of threads — same protocol, the runtime
/// each language would actually use.
/// </summary>
public sealed class Node
{
    public const int DiscoveryPortDefault = 47700;
    public const int HeartbeatEveryMs = 1000;
    public const int AnnounceEveryMs = 2000;
    public const int EvictAfterMs = 3500;

    public delegate byte[] Handler(byte[] payload); // throw RpcException to send ERROR

    public sealed class RpcException : Exception
    {
        public ushort Code { get; }
        public RpcException(ushort code, string message) : base(message) => Code = code;
    }

    public sealed record Config(byte Kind, string Name, List<string> Services, bool Listen,
        bool Announce, List<string> Wanted, int Capacity = 0, int DiscoveryPort = DiscoveryPortDefault);

    public sealed record HeartbeatStats(ushort Load, ushort Inflight, uint Done);

    /// <summary>One live TCP connection to a remote node.</summary>
    public sealed class Peer
    {
        public required byte[] Id { get; init; }
        public required byte Kind { get; init; }
        public required string Name { get; init; }
        public required IPEndPoint Addr { get; init; }
        public required byte[] Initiator { get; init; }
        public required TcpClient Client { get; init; }
        public required NetworkStream Stream { get; init; }

        internal readonly SemaphoreSlim WriteLock = new(1, 1);
        internal readonly ConcurrentDictionary<ulong, TaskCompletionSource<byte[]>> Pending = new();
        internal long NextCorr = 1;
        public volatile List<string> Services = new();
        public volatile HeartbeatStats Hb = new(0, 0, 0);
        internal int OutstandingCount;
        internal volatile bool AliveFlag = true;

        public bool IsAlive => AliveFlag;
        public int Outstanding => Volatile.Read(ref OutstandingCount);

        internal async Task SendAsync(Wire.Frame f)
        {
            await WriteLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await Wire.WriteFrameAsync(Stream, f, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                WriteLock.Release();
            }
        }

        /// <summary>
        /// RPC call. Correlation-id lifecycle (PROTOCOL.md §5): the id goes
        /// into Pending BEFORE the bytes hit the socket — registering after
        /// would race a fast responder. Exactly one of reader-delivery /
        /// timeout / eviction removes the entry.
        /// </summary>
        public async Task<byte[]> CallAsync(string service, byte[] payload, int timeoutMs)
        {
            ulong corr = (ulong)Interlocked.Increment(ref NextCorr) - 1;
            var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Pending[corr] = tcs;
            Interlocked.Increment(ref OutstandingCount);
            try
            {
                try
                {
                    await SendAsync(new Wire.Frame(corr, new Wire.Request(service, payload))).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    Pending.TryRemove(corr, out _);
                    throw new RpcException(Wire.ErrUnavailable, "peer disconnected");
                }
                var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
                if (done != tcs.Task)
                {
                    // late responses now find no entry and are dropped — by design
                    Pending.TryRemove(corr, out _);
                    throw new RpcException(Wire.ErrTimeout, "request timed out");
                }
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref OutstandingCount);
            }
        }
    }

    public byte[] Id { get; } = Guid.NewGuid().ToByteArray(); // note: MS mixed-endian GUID bytes are fine — ids only need uniqueness
    public byte Kind { get; }
    public string Name { get; }
    public ushort ListenPort { get; }

    /// <summary>Fires on peer connect/evict and log-worthy events — the WPF app surfaces these.</summary>
    public event Action<string>? OnLog;
    public event Action? PeersChanged;

    private readonly List<string> _services;
    private readonly List<string> _wanted;
    private readonly int _capacity;
    private readonly int _discoveryPort;
    private readonly ConcurrentDictionary<string, Peer> _peers = new(); // key: hex id
    private readonly Dictionary<string, Handler> _handlers;
    private int _inflight;
    private uint _done;
    private readonly TcpListener? _listener;

    public Node(Config cfg, Dictionary<string, Handler> handlers)
    {
        Kind = cfg.Kind;
        Name = cfg.Name;
        _services = new(cfg.Services);
        _wanted = new(cfg.Wanted);
        _capacity = cfg.Capacity > 0 ? cfg.Capacity : Environment.ProcessorCount;
        _discoveryPort = cfg.DiscoveryPort;
        _handlers = new(handlers);

        if (cfg.Listen)
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
            ListenPort = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }
        Log($"node {Wire.Hex(Id)} '{Name}' up, tcp port {ListenPort}");

        _ = HeartbeatLoopAsync();
        if (cfg.Announce) _ = AnnounceLoopAsync();
        if (_wanted.Count > 0) _ = DiscoveryLoopAsync();
    }

    // -------------------------------------------------------------- accept --

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            _ = HandshakeAsync(client, dialed: null);
        }
    }

    // ----------------------------------------------------------- handshake --

    private async Task HandshakeAsync(TcpClient client, IPEndPoint? dialed)
    {
        bool outbound = dialed != null;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();

            var hello = new Wire.Frame(0, new Wire.Hello(Id, Kind, Name, ListenPort));
            var announce = new Wire.Frame(0, AnnounceMsg());

            using var hsCts = new CancellationTokenSource(5000);
            if (outbound) await Wire.WriteFrameAsync(stream, hello, hsCts.Token); // connector speaks first (§4)
            var first = await Wire.ReadFrameAsync(stream, hsCts.Token);
            if (first.Msg is not Wire.Hello ph) throw new Wire.WireException("expected HELLO");
            if (!outbound) await Wire.WriteFrameAsync(stream, hello, hsCts.Token);
            await Wire.WriteFrameAsync(stream, announce, hsCts.Token);

            var peer = new Peer
            {
                Id = ph.NodeId,
                Kind = ph.Kind,
                Name = ph.Name,
                Addr = dialed ?? (IPEndPoint)client.Client.RemoteEndPoint!,
                Initiator = outbound ? Id : ph.NodeId,
                Client = client,
                Stream = stream,
            };

            // duplicate-connection tie-break (§6): keep the link whose
            // INITIATOR has the lower id — deterministic on both ends
            string key = Wire.Hex(peer.Id);
            lock (_peers)
            {
                if (_peers.TryGetValue(key, out var existing) && existing.IsAlive
                    && UnsignedCompare(existing.Initiator, peer.Initiator) <= 0)
                {
                    Log($"dropping duplicate connection to {peer.Name}");
                    client.Close();
                    return;
                }
                _peers[key] = peer;
            }
            Log($"peer up: {key} '{peer.Name}' kind={peer.Kind}");
            PeersChanged?.Invoke();

            await ReadLoopAsync(peer);
            Evict(peer, "connection closed");
        }
        catch (Exception e)
        {
            Log($"{(outbound ? "outbound" : "inbound")} handshake failed: {e.Message}");
            client.Close();
        }
    }

    private async Task ReadLoopAsync(Peer peer)
    {
        while (true)
        {
            Wire.Frame frame;
            try
            {
                // per-read deadline = the eviction clock (see class docs)
                using var cts = new CancellationTokenSource(EvictAfterMs);
                frame = await Wire.ReadFrameAsync(peer.Stream, cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return; // timeout (= eviction), EOF, or protocol error
            }
            switch (frame.Msg)
            {
                case Wire.Heartbeat m:
                    peer.Hb = new HeartbeatStats(m.Load, m.Inflight, m.Done);
                    break;
                case Wire.Announce m:
                    peer.Services = new List<string>(m.Services);
                    break;
                case Wire.Request m:
                    _ = Task.Run(() => RunJobAsync(peer, frame.Corr, m));
                    break;
                case Wire.Response m:
                    Complete(peer, frame.Corr, m.Payload, null);
                    break;
                case Wire.Error m:
                    Complete(peer, frame.Corr, null, new RpcException(m.Code, m.Message));
                    break;
                case Wire.Hello:
                    return; // protocol error after handshake
            }
        }
    }

    private async Task RunJobAsync(Peer peer, ulong corr, Wire.Request req)
    {
        Interlocked.Increment(ref _inflight);
        Wire.Frame reply;
        try
        {
            if (!_handlers.TryGetValue(req.Service, out var h))
            {
                reply = new Wire.Frame(corr, new Wire.Error(Wire.ErrNoSuchService, $"no such service: {req.Service}"));
            }
            else
            {
                try
                {
                    reply = new Wire.Frame(corr, new Wire.Response(h(req.Payload)));
                }
                catch (RpcException e)
                {
                    reply = new Wire.Frame(corr, new Wire.Error(e.Code, e.Message));
                }
                catch (Exception e)
                {
                    reply = new Wire.Frame(corr, new Wire.Error(Wire.ErrInternal, e.ToString()));
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inflight);
        }
        Interlocked.Increment(ref _done);
        try
        {
            await peer.SendAsync(reply).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // caller vanished; its own scheduler handles reassignment
        }
    }

    // ----------------------------------------------------------- discovery --

    private Wire.Announce AnnounceMsg() => new(Id, Kind, Name, ListenPort, _services);

    private async Task AnnounceLoopAsync()
    {
        using var udp = new UdpClient { EnableBroadcast = true };
        var dest = new IPEndPoint(IPAddress.Broadcast, _discoveryPort);
        while (true)
        {
            try
            {
                byte[] bytes = Wire.Encode(new Wire.Frame(0, AnnounceMsg()));
                await udp.SendAsync(bytes, dest).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log($"announce failed: {e.Message}");
            }
            await Task.Delay(AnnounceEveryMs).ConfigureAwait(false);
        }
    }

    private async Task DiscoveryLoopAsync()
    {
        UdpClient udp;
        try
        {
            udp = new UdpClient();
            // reuse: scheduler + frontend both listen on this port on one machine
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
        }
        catch (Exception e)
        {
            Log($"discovery listen disabled: {e.Message}");
            return;
        }
        while (true)
        {
            UdpReceiveResult packet;
            try
            {
                packet = await udp.ReceiveAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                continue;
            }
            Wire.Frame frame;
            try
            {
                frame = Wire.Decode(packet.Buffer);
            }
            catch (Exception)
            {
                continue; // garbage datagrams are ignored on UDP (§1)
            }
            if (frame.Msg is not Wire.Announce ann) continue;
            if (ann.NodeId.AsSpan().SequenceEqual(Id) || ann.Port == 0) continue;
            bool interesting = ann.Services.Any(_wanted.Contains);
            bool known = _peers.TryGetValue(Wire.Hex(ann.NodeId), out var p) && p.IsAlive;
            if (interesting && !known)
            {
                var addr = new IPEndPoint(packet.RemoteEndPoint.Address, ann.Port);
                _ = ConnectToAsync(addr);
            }
        }
    }

    private async Task ConnectToAsync(IPEndPoint addr)
    {
        var client = new TcpClient();
        try
        {
            using var cts = new CancellationTokenSource(3000);
            await client.ConnectAsync(addr.Address, addr.Port, cts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"connect to {addr} failed: {e.Message}");
            client.Close();
            return;
        }
        await HandshakeAsync(client, addr).ConfigureAwait(false);
    }

    private async Task HeartbeatLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(HeartbeatEveryMs));
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            var hb = new Wire.Frame(0, new Wire.Heartbeat(LoadPermille(),
                (ushort)Math.Min(Volatile.Read(ref _inflight), ushort.MaxValue), _done));
            foreach (var peer in PeerList())
            {
                try
                {
                    await peer.SendAsync(hb).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    Evict(peer, "heartbeat write failed");
                }
            }
        }
    }

    // ------------------------------------------------------------- helpers --

    private void Evict(Peer peer, string why)
    {
        lock (peer)
        {
            if (!peer.AliveFlag) return; // both eviction paths funnel here; run once
            peer.AliveFlag = false;
        }
        Log($"evicting peer '{peer.Name}': {why}");
        _peers.TryRemove(new KeyValuePair<string, Peer>(Wire.Hex(peer.Id), peer));
        try { peer.Client.Close(); } catch { }
        // fail in-flight requests now rather than letting callers wait out
        // their timeouts
        foreach (var kv in peer.Pending)
        {
            if (peer.Pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(new RpcException(Wire.ErrUnavailable, "peer disconnected"));
        }
        PeersChanged?.Invoke();
    }

    private void Complete(Peer peer, ulong corr, byte[]? payload, RpcException? err)
    {
        if (!peer.Pending.TryRemove(corr, out var tcs))
        {
            Log($"response for unknown corr {corr} (late after timeout?) — dropped");
        }
        else if (err != null)
        {
            tcs.TrySetException(err);
        }
        else
        {
            tcs.TrySetResult(payload!);
        }
    }

    public List<Peer> PeerList() => _peers.Values.ToList();

    /// <summary>Least-loaded routing (§6): smallest advertised load, then
    /// fewest locally-tracked outstanding requests.</summary>
    public Peer? LeastLoaded(string service) =>
        PeerList()
            .Where(p => p.IsAlive && p.Services.Contains(service))
            .OrderBy(p => p.Hb.Load)
            .ThenBy(p => p.Outstanding)
            .FirstOrDefault();

    public ushort LoadPermille() =>
        (ushort)Math.Min(1000, Volatile.Read(ref _inflight) * 1000 / (2 * _capacity));

    public HeartbeatStats Stats() =>
        new(LoadPermille(), (ushort)Math.Min(Volatile.Read(ref _inflight), ushort.MaxValue), _done);

    private static int UnsignedCompare(byte[] a, byte[] b)
    {
        for (int i = 0; i < 16; i++)
        {
            int d = a[i] - b[i];
            if (d != 0) return d;
        }
        return 0;
    }

    private void Log(string msg)
    {
        Console.Error.WriteLine($"[bridge] {msg}");
        OnLog?.Invoke(msg);
    }
}
