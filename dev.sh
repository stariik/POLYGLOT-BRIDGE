#!/usr/bin/env bash
# POLYGLOT BRIDGE — build everything and launch a headless local mesh.
# The WPF frontend is Windows-only; elsewhere this script launches workers +
# scheduler and offers the benchmark as the demo.
#
#   ./dev.sh [workers]         build + launch N workers (default 3) + scheduler
#   ./dev.sh --conformance     run the cross-language conformance suite first
#   ./dev.sh --bench           run the benchmark matrix instead of idling
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
workers=3
mode=run
for a in "$@"; do
    case "$a" in
        --conformance) "$root/conformance/run.sh" ;;
        --bench) mode=bench ;;
        *) workers="$a" ;;
    esac
done

echo '== building =='
(cd "$root/apps/worker-rust" && cargo build --release)
(cd "$root/bridge-java" && javac --release 21 -d out src/bridge/*.java)
(cd "$root/apps/scheduler-java" && javac --release 21 -cp ../../bridge-java/out -d out src/scheduler/*.java)

cp="$root/bridge-java/out:$root/apps/scheduler-java/out"
pids=()
cleanup() { kill "${pids[@]}" 2>/dev/null || true; }
trap cleanup EXIT

if [ "$mode" = bench ]; then
    for i in $(seq 1 "$workers"); do
        "$root/apps/worker-rust/target/release/worker" --name "worker-$i" &
        pids+=($!)
    done
    java -cp "$cp" scheduler.Scheduler --bench "$workers" --size 2048 --effect 1 --repeat 3
    exit 0
fi

for i in $(seq 1 "$workers"); do
    "$root/apps/worker-rust/target/release/worker" --name "worker-$i" &
    pids+=($!)
done
echo "mesh: $workers worker(s) + scheduler. Kill a worker pid mid-job to watch rescheduling. Ctrl-C stops everything."
java -cp "$cp" scheduler.Scheduler
