#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../../.."
if [[ "$(uname -s)" != Darwin ]]; then
    echo "The Native120Probe verification suite requires macOS." >&2
    exit 1
fi
root="$PWD"
build_root="$root/.codex-build-tmp"
mkdir -p "$build_root"
build="$(mktemp -d "$build_root/ios-batch1.XXXXXX")"
fixture_pid=""
cleanup() {
    if [[ -n "$fixture_pid" ]]; then
        kill "$fixture_pid" 2>/dev/null || true
        wait "$fixture_pid" 2>/dev/null || true
    fi
    rm -rf "$build"
    rmdir "$build_root" 2>/dev/null || true
}
trap cleanup EXIT
export TMPDIR="$build"
app=mobile/ios/Native120Probe
tests=mobile/ios/Native120ProbeTests

xcrun swiftc -parse-as-library -module-cache-path "$build/modules" \
    "$app/NativeTimeAlignment.swift" "$app/NativeReplayTimeline.swift" "$tests/AlignmentBatch1.swift" \
    -o "$build/alignment-batch1"
"$build/alignment-batch1"

node scripts/native120-tests/network/fixture.mjs "$build/fixture" &
fixture_pid=$!
for _ in $(seq 1 100); do
    [[ -f "$build/fixture/port.txt" ]] && break
    sleep 0.1
done
test -f "$build/fixture/port.txt"
xcrun swiftc -parse-as-library -D NATIVE_BATCH1_TESTS -module-cache-path "$build/modules" \
    "$app/Native120Support.swift" "$app/NativeTimeAlignment.swift" "$app/NativeTimyLink.swift" \
    "$app/NativeOriginalUploader.swift" "$tests/NetworkBatch1.swift" -o "$build/network-batch1"
"$build/network-batch1" "$build/fixture"
