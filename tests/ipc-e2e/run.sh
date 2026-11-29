#!/usr/bin/env bash
# Card 3.1 Phase 3D — Ring 3 end-to-end IPC ACL validation.
#
# Builds the kernel WITH_TESTS=1 (stages TIpcOwner.EXE + TIpcPeer.EXE), boots
# TIpcOwner.EXE as the CONF/BOOT program on a throwaway copy of the disk image,
# and drives QEMU over serial (reusing osb.shell/tests/golden/drive.py). The
# controller spawns independent Ring 3 peers and exercises the public ABI v11
# IPC + ACL path. Pass iff the serial transcript contains E2E:PASS (and the
# orphaned sub2 observed ENOENT) and no E2E:FAIL, within the case timeout.
#
# Usage: tests/ipc-e2e/run.sh   (exit 0 = pass, 1 = fail, 2 = build/driver error)
set -uo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"          # osb.kernel
SHELL_ROOT="$ROOT/../osb.shell"
DRIVE="$SHELL_ROOT/tests/golden/drive.py"
ISO="$ROOT/osb.iso"
IMG="$ROOT/osb.img"
CASE="$ROOT/tests/ipc-e2e/case.scm"
LOG="${IPC_E2E_LOG:-/tmp/osb-ipc-e2e.log}"

echo "[1/3] building kernel + ring-3 apps (WITH_TESTS=1) ..."
if ! WITH_TESTS=1 "$ROOT/build.sh" >/tmp/osb-ipc-build.log 2>&1; then
    echo "ERROR: build failed (see /tmp/osb-ipc-build.log)" >&2
    tail -20 /tmp/osb-ipc-build.log >&2
    exit 2
fi
[[ -f "$ISO" && -f "$IMG" ]] || { echo "ERROR: ISO/IMG missing after build" >&2; exit 2; }

echo "[2/3] patching CONF/BOOT -> TIpcOwner.EXE on a throwaway image ..."
WORK="$(mktemp -d /tmp/osb-ipc-e2e-XXXXXX)"
trap 'rm -rf "$WORK"' EXIT
cp "$IMG" "$WORK/img"
bf="$WORK/boot"
printf 'A:\\OSB\\BIN\\TIpcOwner.EXE\n' > "$bf"
debugfs -w -R "rm /OSB/CONF/BOOT" "$WORK/img" >/dev/null 2>&1 || true
if ! debugfs -w -R "write $bf /OSB/CONF/BOOT" "$WORK/img" >/dev/null 2>&1; then
    echo "ERROR: failed to patch CONF/BOOT" >&2
    exit 2
fi
e2fsck -fy "$WORK/img" >/dev/null 2>&1 || true

echo "[3/3] running QEMU (serial captured to $LOG) ..."
python3 "$DRIVE" "$ISO" "$WORK/img" "$CASE" --out "$LOG"
rc=$?

echo "----- serial transcript ($LOG) -----"
cat "$LOG"
echo "------------------------------------"

if grep -q 'E2E:FAIL' "$LOG"; then
    echo "RESULT: FAIL (E2E:FAIL marker)"
    exit 1
fi
if ! grep -q 'E2E:PASS' "$LOG"; then
    echo "RESULT: FAIL (no E2E:PASS marker; driver rc=$rc)"
    exit 1
fi
if ! grep -q 'PEER sub2 .*sub=-4' "$LOG"; then
    echo "RESULT: FAIL (owner-exit topic destruction not observed: missing 'PEER sub2 sub=-4')"
    exit 1
fi
echo "RESULT: PASS"
exit 0