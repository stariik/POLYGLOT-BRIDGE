package bridge;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Comparator;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;

/**
 * Mesh node runtime — Java port with identical semantics to the Rust and C#
 * implementations: 1 s heartbeats, 3.5 s eviction (implemented as the socket
 * read timeout: peers heartbeat every second, so a timed-out read IS the
 * eviction rule), per-peer write locks so frames never interleave, and the
 * lower-initiator-id rule for duplicate connections.
 *
 * One deliberate divergence, worth reading: request handlers run on virtual
 * threads (Java 21), unbounded, instead of the fixed pool the Rust worker
 * uses. The scheduler's handlers are IO-bound orchestration — a job.submit
 * blocks for seconds waiting on workers, and a fixed pool would let a big job
 * starve the frontend's 10 Hz mesh.topology polls. CPU-bound capacity is
 * still bounded where it matters: in the Rust workers' pools. `capacity`
 * here only feeds the advertised load figure.
 */
public final class Node {
    public static final int DISCOVERY_PORT = 47700;
    public static final int HEARTBEAT_EVERY_MS = 1000;
    public static final int ANNOUNCE_EVERY_MS = 2000;
    public static final int EVICT_AFTER_MS = 3500;

    public interface Handler {
        byte[] handle(byte[] payload) throws RpcException;
    }

    public static final class RpcException extends Exception {
        public final int code;
        public RpcException(int code, String message) {
            super(message);
            this.code = code;
        }
    }

    public record Config(int kind, String name, List<String> services, boolean listen,
                         boolean announce, List<String> wanted, int capacity, int discoveryPort) {}

    public record HeartbeatStats(int load, int inflight, long done) {}

    /** One live TCP connection to a remote node. */
    public static final class Peer {
        public final byte[] id;
        public final int kind;
        public final String name;
        public final InetSocketAddress addr;
        final byte[] initiator;
        final Socket socket;
        final OutputStream out; // guarded by writeLock
        final Object writeLock = new Object();
        final ConcurrentHashMap<Long, CompletableFuture<byte[]>> pending = new ConcurrentHashMap<>();
        final AtomicLong nextCorr = new AtomicLong(1);
        public volatile List<String> services = List.of();
        public volatile HeartbeatStats hb = new HeartbeatStats(0, 0, 0);
        public final AtomicInteger outstanding = new AtomicInteger();
        volatile boolean alive = true;

        Peer(byte[] id, int kind, String name, InetSocketAddress addr, byte[] initiator, Socket socket) throws IOException {
            this.id = id;
            this.kind = kind;
            this.name = name;
            this.addr = addr;
            this.initiator = initiator;
            this.socket = socket;
            this.out = socket.getOutputStream();
        }

        public boolean isAlive() { return alive; }

        void send(Wire.Frame f) throws IOException {
            synchronized (writeLock) {
                Wire.writeFrame(out, f);
            }
        }

        /**
         * Blocking RPC. Correlation-id lifecycle (PROTOCOL.md §5): register in
         * `pending` BEFORE writing — registering after would race a fast
         * responder. Exactly one of reader-delivery / timeout / eviction
         * removes the entry.
         */
        public byte[] call(String service, byte[] payload, long timeoutMs) throws RpcException {
            long corr = nextCorr.getAndIncrement();
            var fut = new CompletableFuture<byte[]>();
            pending.put(corr, fut);
            outstanding.incrementAndGet();
            try {
                try {
                    send(new Wire.Frame(corr, new Wire.Request(service, payload)));
                } catch (IOException e) {
                    pending.remove(corr);
                    throw new RpcException(Wire.ERR_UNAVAILABLE, "peer disconnected");
                }
                try {
                    return fut.get(timeoutMs, TimeUnit.MILLISECONDS);
                } catch (TimeoutException e) {
                    // late responses now find no entry and are dropped — by design
                    pending.remove(corr);
                    throw new RpcException(Wire.ERR_TIMEOUT, "request timed out");
                } catch (ExecutionException e) {
                    throw (RpcException) e.getCause();
                } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                    pending.remove(corr);
                    throw new RpcException(Wire.ERR_UNAVAILABLE, "interrupted");
                }
            } finally {
                outstanding.decrementAndGet();
            }
        }
    }

    public final byte[] id = randomId();
    public final int kind;
    public final String name;
    public final int listenPort;
    private final List<String> services;
    private final List<String> wanted;
    private final int capacity;
    private final int discoveryPort;
    private final ConcurrentHashMap<String, Peer> peers = new ConcurrentHashMap<>(); // key: hex id
    private final Map<String, Handler> handlers;
    private final AtomicInteger inflight = new AtomicInteger();
    private final AtomicLong done = new AtomicLong();
    private final ServerSocket serverSocket;

    public static Node start(Config cfg, Map<String, Handler> handlers) throws IOException {
        return new Node(cfg, handlers);
    }

    private Node(Config cfg, Map<String, Handler> handlers) throws IOException {
        this.kind = cfg.kind();
        this.name = cfg.name();
        this.services = List.copyOf(cfg.services());
        this.wanted = List.copyOf(cfg.wanted());
        this.capacity = cfg.capacity() > 0 ? cfg.capacity() : Runtime.getRuntime().availableProcessors();
        this.discoveryPort = cfg.discoveryPort() > 0 ? cfg.discoveryPort() : DISCOVERY_PORT;
        this.handlers = Map.copyOf(handlers);
        this.serverSocket = cfg.listen() ? new ServerSocket(0) : null;
        this.listenPort = serverSocket != null ? serverSocket.getLocalPort() : 0;
        log("node " + Wire.hex(id) + " '" + name + "' up, tcp port " + listenPort);

        if (serverSocket != null) {
            Thread.ofVirtual().start(() -> {
                while (true) {
                    try {
                        Socket s = serverSocket.accept();
                        Thread.ofVirtual().start(() -> handshake(s, null));
                    } catch (IOException e) {
                        return;
                    }
                }
            });
        }

        Thread.ofVirtual().start(this::heartbeatLoop);
        if (cfg.announce()) Thread.ofVirtual().start(this::announceLoop);
        if (!wanted.isEmpty()) Thread.ofVirtual().start(this::discoveryLoop);
    }

    // ------------------------------------------------------------ handshake --

    private void handshake(Socket socket, InetSocketAddress dialed) {
        boolean outbound = dialed != null;
        try {
            socket.setTcpNoDelay(true);
            socket.setSoTimeout(EVICT_AFTER_MS); // the eviction clock — see class docs
            InputStream in = socket.getInputStream();
            OutputStream out = socket.getOutputStream();

            var hello = new Wire.Frame(0, new Wire.Hello(id, kind, name, listenPort));
            var announce = new Wire.Frame(0, announceMsg());

            if (outbound) Wire.writeFrame(out, hello); // connector speaks first (§4)
            Wire.Frame first = Wire.readFrame(in);
            if (!(first.msg() instanceof Wire.Hello ph))
                throw new IOException("expected HELLO");
            if (!outbound) Wire.writeFrame(out, hello);
            Wire.writeFrame(out, announce);

            var addr = dialed != null ? dialed : (InetSocketAddress) socket.getRemoteSocketAddress();
            var peer = new Peer(ph.nodeId(), ph.kind(), ph.name(), addr,
                    outbound ? id : ph.nodeId(), socket);

            // duplicate-connection tie-break (§6): keep the link whose
            // INITIATOR has the lower id — deterministic on both ends
            String key = Wire.hex(peer.id);
            synchronized (peers) {
                Peer existing = peers.get(key);
                if (existing != null && existing.isAlive()
                        && unsignedCompare(existing.initiator, peer.initiator) <= 0) {
                    log("dropping duplicate connection to " + peer.name);
                    socket.close();
                    return;
                }
                peers.put(key, peer);
            }
            log("peer up: " + key + " '" + peer.name + "' kind=" + peer.kind);

            readLoop(peer, in);
            evict(peer, "connection closed");
        } catch (IOException e) {
            log((outbound ? "outbound" : "inbound") + " handshake failed: " + e.getMessage());
            try { socket.close(); } catch (IOException ignored) {}
        }
    }

    private void readLoop(Peer peer, InputStream in) {
        while (true) {
            Wire.Frame frame;
            try {
                frame = Wire.readFrame(in);
            } catch (SocketTimeoutException e) {
                return; // no frame in 3.5 s → eviction (§3.2)
            } catch (IOException e) {
                return; // EOF or protocol error
            }
            switch (frame.msg()) {
                case Wire.Heartbeat m -> peer.hb = new HeartbeatStats(m.load(), m.inflight(), m.done());
                case Wire.Announce m -> peer.services = List.copyOf(m.services());
                case Wire.Request m -> Thread.ofVirtual().start(() -> runJob(peer, frame.corr(), m));
                case Wire.Response m -> complete(peer, frame.corr(), m.payload(), null);
                case Wire.Error m -> complete(peer, frame.corr(), null, new RpcException(m.code(), m.message()));
                case Wire.Hello m -> { return; } // protocol error after handshake
            }
        }
    }

    private void runJob(Peer peer, long corr, Wire.Request req) {
        inflight.incrementAndGet();
        Wire.Frame reply;
        try {
            Handler h = handlers.get(req.service());
            if (h == null) {
                reply = new Wire.Frame(corr, new Wire.Error(Wire.ERR_NO_SUCH_SERVICE,
                        "no such service: " + req.service()));
            } else {
                try {
                    reply = new Wire.Frame(corr, new Wire.Response(h.handle(req.payload())));
                } catch (RpcException e) {
                    reply = new Wire.Frame(corr, new Wire.Error(e.code, e.getMessage()));
                } catch (Exception e) {
                    reply = new Wire.Frame(corr, new Wire.Error(Wire.ERR_INTERNAL, String.valueOf(e)));
                }
            }
        } finally {
            inflight.decrementAndGet();
        }
        done.incrementAndGet();
        try {
            peer.send(reply);
        } catch (IOException e) {
            // caller vanished; its own scheduler handles reassignment
        }
    }

    // ------------------------------------------------------------ discovery --

    private Wire.Announce announceMsg() {
        return new Wire.Announce(id, kind, name, listenPort, services);
    }

    private void announceLoop() {
        try (DatagramSocket sock = new DatagramSocket()) {
            sock.setBroadcast(true);
            var dest = new InetSocketAddress(InetAddress.getByName("255.255.255.255"), discoveryPort);
            while (true) {
                byte[] bytes = Wire.encode(new Wire.Frame(0, announceMsg()));
                sock.send(new DatagramPacket(bytes, bytes.length, dest));
                Thread.sleep(ANNOUNCE_EVERY_MS);
            }
        } catch (Exception e) {
            log("announce loop stopped: " + e);
        }
    }

    private void discoveryLoop() {
        try (DatagramSocket sock = new DatagramSocket(null)) {
            // reuse: the scheduler and the frontend both listen on this port
            // on the same machine during a local demo
            sock.setReuseAddress(true);
            sock.bind(new InetSocketAddress("0.0.0.0", discoveryPort));
            byte[] buf = new byte[65536];
            while (true) {
                var packet = new DatagramPacket(buf, buf.length);
                sock.receive(packet);
                Wire.Frame frame;
                try {
                    frame = Wire.decode(Arrays.copyOf(packet.getData(), packet.getLength()));
                } catch (IOException e) {
                    continue; // garbage datagrams are ignored on UDP (§1)
                }
                if (!(frame.msg() instanceof Wire.Announce ann)) continue;
                if (Arrays.equals(ann.nodeId(), id) || ann.port() == 0) continue;
                boolean interesting = ann.services().stream().anyMatch(wanted::contains);
                Peer known = peers.get(Wire.hex(ann.nodeId()));
                if (interesting && (known == null || !known.isAlive())) {
                    var addr = new InetSocketAddress(packet.getAddress(), ann.port());
                    Thread.ofVirtual().start(() -> {
                        try {
                            Socket s = new Socket();
                            s.connect(addr, 3000);
                            handshake(s, addr);
                        } catch (IOException e) {
                            log("connect to " + addr + " failed: " + e.getMessage());
                        }
                    });
                }
            }
        } catch (IOException e) {
            log("discovery listen disabled: " + e);
        }
    }

    private void heartbeatLoop() {
        while (true) {
            try {
                Thread.sleep(HEARTBEAT_EVERY_MS);
            } catch (InterruptedException e) {
                return;
            }
            var hb = new Wire.Frame(0, new Wire.Heartbeat(loadPermille(), inflight.get(), done.get()));
            for (Peer peer : peerList()) {
                try {
                    peer.send(hb);
                } catch (IOException e) {
                    evict(peer, "heartbeat write failed");
                }
            }
        }
    }

    // -------------------------------------------------------------- helpers --

    private void evict(Peer peer, String why) {
        synchronized (peer) {
            if (!peer.alive) return; // both eviction paths funnel here; run once
            peer.alive = false;
        }
        log("evicting peer '" + peer.name + "': " + why);
        peers.remove(Wire.hex(peer.id), peer);
        try { peer.socket.close(); } catch (IOException ignored) {}
        // fail in-flight requests now rather than letting callers wait out
        // their timeouts — the scheduler reschedules the tiles immediately
        var waiting = new ArrayList<>(peer.pending.values());
        peer.pending.clear();
        for (var fut : waiting)
            fut.completeExceptionally(new RpcException(Wire.ERR_UNAVAILABLE, "peer disconnected"));
    }

    private static void complete(Peer peer, long corr, byte[] payload, RpcException err) {
        CompletableFuture<byte[]> fut = peer.pending.remove(corr);
        if (fut == null) {
            log("response for unknown corr " + Long.toUnsignedString(corr) + " (late after timeout?) — dropped");
        } else if (err != null) {
            fut.completeExceptionally(err);
        } else {
            fut.complete(payload);
        }
    }

    public List<Peer> peerList() {
        return new ArrayList<>(peers.values());
    }

    /** Least-loaded routing (§6): smallest advertised load, then fewest
     *  locally-tracked outstanding requests (reacts instantly; heartbeat load
     *  is up to 1 s stale). */
    public Optional<Peer> leastLoaded(String service) {
        return peerList().stream()
                .filter(p -> p.isAlive() && p.services.contains(service))
                .min(Comparator.comparingInt((Peer p) -> p.hb.load())
                        .thenComparingInt(p -> p.outstanding.get()));
    }

    public int loadPermille() {
        return Math.min(1000, inflight.get() * 1000 / (2 * capacity));
    }

    public HeartbeatStats stats() {
        return new HeartbeatStats(loadPermille(), inflight.get(), done.get());
    }

    private static byte[] randomId() {
        UUID u = UUID.randomUUID();
        return ByteBuffer.allocate(16).putLong(u.getMostSignificantBits())
                .putLong(u.getLeastSignificantBits()).array();
    }

    /** Bytewise unsigned comparison of two 16-byte ids. */
    static int unsignedCompare(byte[] a, byte[] b) {
        for (int i = 0; i < 16; i++) {
            int d = (a[i] & 0xFF) - (b[i] & 0xFF);
            if (d != 0) return d;
        }
        return 0;
    }

    private static void log(String msg) {
        System.err.println("[bridge] " + msg);
    }
}
