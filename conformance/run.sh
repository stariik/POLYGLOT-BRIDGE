#!/usr/bin/env bash
# Conformance harness — POSIX twin of run.ps1. See that file for the contract.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
vectors="$root/spec/vectors"

echo '== regenerating vectors from spec =='
python3 "$root/spec/gen_vectors.py"

echo '== building =='
(cd "$root/bridge-rust" && cargo build --release --quiet)
(cd "$root/bridge-java" && javac --release 21 -d out src/bridge/*.java)
dotnet build "$root/bridge-cs/Bridge.Conformance" -c Release --nologo -v q

fail=0
check() { # name, command...
    local name="$1"; shift
    # tr strips \r so Windows-built binaries compare clean on bash
    if "$@" | tr -d '\r' | diff -u "$vectors/expected.txt" - >/tmp/conf_diff.txt; then
        echo "PASS $name"
    else
        echo "FAIL $name"; cat /tmp/conf_diff.txt; fail=1
    fi
}

check rust "$root"/bridge-rust/target/release/conformance* "$vectors"
check java java -cp "$root/bridge-java/out" bridge.Conformance "$vectors"
check c#   dotnet "$root/bridge-cs/Bridge.Conformance/bin/Release/net8.0/Bridge.Conformance.dll" "$vectors"

[ "$fail" -eq 0 ] && echo 'all implementations speak the same wire format'
exit "$fail"
