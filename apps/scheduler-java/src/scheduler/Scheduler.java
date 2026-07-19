package scheduler;

import bridge.Node;
import bridge.Wire;

import java.io.ByteArrayOutputStream;
import java.io.DataOutputStream;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * The scheduler node: accepts whole images over `job.submit`, splits them
 * into tiles (expanded by each effect's kernel margin so workers see real
 * neighbour pixels), routes every tile to the least-loaded live worker,
 * reassembles the result, and — the interesting part — survives workers
 * dying mid-job: eviction fails the tile's in-flight RPC immediately and the
 * tile goes back on the queue for the survivors.
 *
 * Also serves `mesh.topology`, the frontend's window into the mesh.
 */
public final class Scheduler {
    static final int TILE = 256;          // multiple of the halftone cell (8) so dot grids align across tiles
    static final int PER_WORKER_CAP = 8;  // outstanding tiles per worker (PROTOCOL.md §6 backpressure)
    static final int TILE_TIMEOUT_MS = 60_000;

    // margin of neighbour pixels each effect's kernel needs around a tile
    static int margin(int effect) {
        return switch (effect) {
            case 1 -> 6;  // blur radius
            case 2 -> 1;  // sobel
            default -> 0; // pixelsort (full-width bands), halftone (grid-aligned)
        };
    }

    record Tile(int x, int y, int w, int h,          // output rect in the image
                int ix, int iy, int iw, int ih) {}   // input rect incl. margin

    /** One running job; topology reporting reads the counters. */
    static final class Job {
        final int effect, width, height;
        final byte[] src, dst;
        final ConcurrentLinkedQueue<Tile> queue = new ConcurrentLinkedQueue<>();
        final AtomicInteger done = new AtomicInteger();
        final int total;
        final CountDownLatch finished;

        Job(int effect, int width, int height, byte[] src) {
            this.effect = effect;
            this.width = width;
            this.height = height;
            this.src = src;
            this.dst = new byte[src.length];
            for (Tile t : split(effect, width, height)) queue.add(t);
            this.total = queue.size();
            this.finished = new CountDownLatch(total);
        }
    }

    /**
     * Tiling. Pixel-sort works on whole rows (sorting runs must not break at
     * tile seams), so it gets full-width bands; everything else gets TILE²
     * squares. Input rects are the output rect grown by the margin, clamped
     * to the image — workers never know where their tile sits.
     */
    static List<Tile> split(int effect, int w, int h) {
        var tiles = new ArrayList<Tile>();
        int m = margin(effect);
        int tw = effect == 3 ? w : TILE;
        for (int y = 0; y < h; y += TILE) {
            for (int x = 0; x < w; x += tw) {
                int ow = Math.min(tw, w - x), oh = Math.min(TILE, h - y);
                int ix = Math.max(0, x - m), iy = Math.max(0, y - m);
                int ix2 = Math.min(w, x + ow + m), iy2 = Math.min(h, y + oh + m);
                tiles.add(new Tile(x, y, ow, oh, ix, iy, ix2 - ix, iy2 - iy));
            }
        }
        return tiles;
    }

    final Node node;
    volatile Job current; // newest job, for topology reporting (null when idle)

    Scheduler(String name) throws Exception {
        node = Node.start(new Node.Config(Wire.KIND_SCHEDULER, name,
                        List.of("job.submit", "mesh.topology"), true, true,
                        List.of("img.process"), 0, Node.DISCOVERY_PORT),
                Map.of("job.submit", this::jobSubmit, "mesh.topology", this::meshTopology));
    }

    // ------------------------------------------------------------- job.submit --

    byte[] jobSubmit(byte[] payload) throws Node.RpcException {
        // request: u8 effect, u32 w, u32 h, bytes rgba  (PROTOCOL.md §7.2)
        ByteBuffer b = ByteBuffer.wrap(payload);
        if (b.remaining() < 13) throw new Node.RpcException(Wire.ERR_BAD_REQUEST, "job.submit payload too short");
        int effect = b.get() & 0xFF;
        long w = Integer.toUnsignedLong(b.getInt());
        long h = Integer.toUnsignedLong(b.getInt());
        long n = Integer.toUnsignedLong(b.getInt());
        if (w == 0 || h == 0 || w * h * 4 != n || b.remaining() != n)
            throw new Node.RpcException(Wire.ERR_BAD_REQUEST, "bad image dimensions");
        if (effect == 3 && w > 0xFFFF)
            throw new Node.RpcException(Wire.ERR_BAD_REQUEST, "pixelsort needs width <= 65535 (full-width bands)");
        byte[] src = new byte[(int) n];
        b.get(src);

        var job = new Job(effect, (int) w, (int) h, src);
        current = job;
        log("job: effect=" + effect + " " + w + "x" + h + " -> " + job.total + " tiles");
        long t0 = System.nanoTime();

        // One virtual thread per tile-slot? Simpler and just as effective: one
        // dispatcher pulls tiles and hands each to a virtual thread; the
        // per-worker cap (not thread count) is what actually limits flight.
        for (Tile t; (t = job.queue.poll()) != null; ) {
            final Tile tile = t;
            Thread.ofVirtual().start(() -> runTile(job, tile));
        }
        try {
            job.finished.await();
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            throw new Node.RpcException(Wire.ERR_INTERNAL, "interrupted");
        }
        double secs = (System.nanoTime() - t0) / 1e9;
        log(String.format("job done: %d tiles in %.2fs (%.1f tiles/s)", job.total, secs, job.total / secs));
        if (current == job) current = null;

        var out = new ByteArrayOutputStream(13 + src.length);
        var d = new DataOutputStream(out);
        try {
            d.writeByte(effect);
            d.writeInt((int) w);
            d.writeInt((int) h);
            d.writeInt(job.dst.length);
            d.write(job.dst);
        } catch (Exception e) {
            throw new Node.RpcException(Wire.ERR_INTERNAL, e.toString());
        }
        return out.toByteArray();
    }

    /**
     * Drive one tile to completion, surviving worker death. Every failure
     * path loops back to worker selection, so a tile whose worker was killed
     * mid-crunch simply lands on a survivor ~instantly (eviction fails the
     * pending RPC without waiting for the timeout).
     */
    void runTile(Job job, Tile t) {
        byte[] req = encodeTileRequest(job, t);
        while (true) {
            Node.Peer worker = pickWorker();
            if (worker == null) {
                sleep(100); // no workers right now — wait for the mesh to heal
                continue;
            }
            try {
                byte[] resp = worker.call("img.process", req, TILE_TIMEOUT_MS);
                pasteTile(job, t, resp);
                job.done.incrementAndGet();
                job.finished.countDown();
                return;
            } catch (Node.RpcException e) {
                log("tile (" + t.x() + "," + t.y() + ") failed on '" + worker.name + "': "
                        + e.getMessage() + " — rescheduling");
            }
        }
    }

    /** Least-loaded live worker that has spare in-flight budget. */
    Node.Peer pickWorker() {
        return node.peerList().stream()
                .filter(p -> p.isAlive() && p.services.contains("img.process"))
                .filter(p -> p.outstanding.get() < PER_WORKER_CAP)
                .min(java.util.Comparator.comparingInt((Node.Peer p) -> p.hb.load())
                        .thenComparingInt(p -> p.outstanding.get()))
                .orElse(null);
    }

    static byte[] encodeTileRequest(Job job, Tile t) {
        // img.process request: u8 effect, u16 w, u16 h, bytes rgba (§7.1) —
        // the INPUT rect (tile + margin); the worker sees a small standalone image
        byte[] rgba = new byte[t.iw() * t.ih() * 4];
        for (int row = 0; row < t.ih(); row++) {
            System.arraycopy(job.src, ((t.iy() + row) * job.width + t.ix()) * 4,
                    rgba, row * t.iw() * 4, t.iw() * 4);
        }
        ByteBuffer b = ByteBuffer.allocate(9 + rgba.length);
        b.put((byte) job.effect).putShort((short) t.iw()).putShort((short) t.ih())
         .putInt(rgba.length).put(rgba);
        return b.array();
    }

    /** Crop the margin back off and paste the output rect into the result. */
    void pasteTile(Job job, Tile t, byte[] resp) {
        ByteBuffer b = ByteBuffer.wrap(resp);
        long n = Integer.toUnsignedLong(b.getInt());
        if (n != (long) t.iw() * t.ih() * 4)
            throw new IllegalStateException("worker returned wrong tile size");
        int offX = t.x() - t.ix(), offY = t.y() - t.iy(); // where the real tile sits inside the margined input
        for (int row = 0; row < t.h(); row++) {
            System.arraycopy(resp, 4 + ((offY + row) * t.iw() + offX) * 4,
                    job.dst, ((t.y() + row) * job.width + t.x()) * 4, t.w() * 4);
        }
        // distinct tiles write distinct dst indices, so no locking is needed —
        // the JMM guarantees no tearing on disjoint byte[] elements
    }

    // ---------------------------------------------------------- mesh.topology --

    byte[] meshTopology(byte[] ignored) throws Node.RpcException {
        // response layout: PROTOCOL.md §7.3
        Job job = current;
        var peers = node.peerList().stream().filter(p -> p.isAlive()).toList();
        var out = new ByteArrayOutputStream();
        var d = new DataOutputStream(out);
        try {
            d.writeInt(job == null ? 0 : job.total);
            d.writeInt(job == null ? 0 : job.done.get());
            d.writeByte(peers.size() + 1);
            // self first
            var self = node.stats();
            d.write(node.id);
            d.writeByte(node.kind);
            writeStr(d, node.name);
            d.writeShort(self.load());
            d.writeShort(self.inflight());
            d.writeInt((int) self.done());
            for (var p : peers) {
                d.write(p.id);
                d.writeByte(p.kind);
                writeStr(d, p.name);
                d.writeShort(p.hb.load());
                d.writeShort(p.hb.inflight());
                d.writeInt((int) p.hb.done());
            }
        } catch (Exception e) {
            throw new Node.RpcException(Wire.ERR_INTERNAL, e.toString());
        }
        return out.toByteArray();
    }

    static void writeStr(DataOutputStream d, String s) throws Exception {
        byte[] raw = s.getBytes(java.nio.charset.StandardCharsets.UTF_8);
        d.writeShort(raw.length);
        d.write(raw);
    }

    // ------------------------------------------------------------------ bench --

    /** Headless benchmark: wait for N workers, push a synthetic image through
     *  the normal job path, report tiles/sec. Used by the README numbers and
     *  the kill-a-worker integration test. */
    void bench(int workers, int size, int effect, int repeat) throws Exception {
        log("bench: waiting for " + workers + " worker(s)...");
        while (node.peerList().stream().filter(p -> p.isAlive() && p.services.contains("img.process")).count() < workers)
            sleep(200);
        byte[] img = syntheticImage(size, size);
        ByteBuffer req = ByteBuffer.allocate(13 + img.length);
        req.put((byte) effect).putInt(size).putInt(size).putInt(img.length).put(img);
        // warm-up run primes JIT, worker pools, and TCP windows
        jobSubmit(req.array());
        double best = 0;
        for (int i = 0; i < repeat; i++) {
            long t0 = System.nanoTime();
            jobSubmit(req.array());
            double secs = (System.nanoTime() - t0) / 1e9;
            double tps = Math.ceil((double) size / TILE) * Math.ceil((double) size / TILE) / secs;
            if (effect == 3) tps = Math.ceil((double) size / TILE) / secs;
            best = Math.max(best, tps);
        }
        System.out.println(String.format(java.util.Locale.ROOT,
                "BENCH workers=%d effect=%d size=%d tiles_per_sec=%.1f", workers, effect, size, best));
    }

    static byte[] syntheticImage(int w, int h) {
        byte[] img = new byte[w * h * 4];
        for (int y = 0; y < h; y++) {
            for (int x = 0; x < w; x++) {
                int i = (y * w + x) * 4;
                img[i] = (byte) (x * 255 / w);
                img[i + 1] = (byte) (y * 255 / h);
                img[i + 2] = (byte) ((x ^ y) & 0xFF);
                img[i + 3] = (byte) 0xFF;
            }
        }
        return img;
    }

    static void sleep(long ms) {
        try { Thread.sleep(ms); } catch (InterruptedException e) { Thread.currentThread().interrupt(); }
    }

    static void log(String s) {
        System.err.println("[scheduler] " + s);
    }

    public static void main(String[] args) throws Exception {
        String name = "scheduler";
        int bench = 0, size = 2048, effect = 1, repeat = 3;
        for (int i = 0; i < args.length; i++) {
            switch (args[i]) {
                case "--name" -> name = args[++i];
                case "--bench" -> bench = Integer.parseInt(args[++i]);
                case "--size" -> size = Integer.parseInt(args[++i]);
                case "--effect" -> effect = Integer.parseInt(args[++i]);
                case "--repeat" -> repeat = Integer.parseInt(args[++i]);
                default -> {
                    System.err.println("usage: scheduler [--name N] [--bench WORKERS] [--size PX] [--effect 1-4] [--repeat N]");
                    System.exit(2);
                }
            }
        }
        var s = new Scheduler(name);
        if (bench > 0) {
            s.bench(bench, size, effect, repeat);
            System.exit(0);
        }
        log("ready — waiting for workers and frontends");
        Thread.currentThread().join();
    }
}
