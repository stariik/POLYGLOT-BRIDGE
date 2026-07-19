package bridge;

import java.io.File;
import java.nio.file.Files;
import java.util.Arrays;

/** Conformance CLI (PROTOCOL.md §8) — see the Rust twin for the contract. */
public final class Conformance {
    public static void main(String[] args) throws Exception {
        if (args.length != 1) {
            System.err.println("usage: conformance <vectors-dir>");
            System.exit(1);
        }
        File[] files = new File(args[0]).listFiles((d, n) -> n.endsWith(".bin"));
        if (files == null) throw new IllegalArgumentException("cannot read vectors dir");
        Arrays.sort(files);

        boolean failed = false;
        var out = new StringBuilder();
        for (File f : files) {
            byte[] bytes = Files.readAllBytes(f.toPath());
            try {
                Wire.Frame frame = Wire.decode(bytes);
                if (!Arrays.equals(Wire.encode(frame), bytes)) {
                    out.append(f.getName()).append(": RE-ENCODE MISMATCH\n");
                    failed = true;
                } else {
                    out.append(f.getName()).append(": ").append(Wire.canonical(frame)).append('\n');
                }
            } catch (Exception e) {
                out.append(f.getName()).append(": REJECTED\n");
            }
        }
        // canonical lines are pure ASCII by construction, so the platform
        // console encoding cannot corrupt the comparison
        System.out.print(out);
        System.exit(failed ? 1 : 0);
    }
}
