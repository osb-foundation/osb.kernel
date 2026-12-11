#!/usr/bin/env bash
# Regression tests for filesystem configuration generation (build.sh account /
# directory seeding).
#
# Exercises the ACTUAL production generation logic -- sourced from
# scripts/generate-fs-accounts.sh -- against a temporary directory. The kernel
# image builder is never invoked and osb.img is never touched.
#
# Usage: bash tests/unit/FileGenerationTests.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=../../scripts/generate-fs-accounts.sh
source "$SCRIPT_DIR/../scripts/generate-fs-accounts.sh"

failures=0

check() {
    local name="$1" actual="$2" expected="$3"
    if [[ "$actual" == "$expected" ]]; then
        echo "PASS: $name"
    else
        failures=$((failures + 1))
        echo "FAIL: $name"
        echo "  expected: $expected"
        echo "  got:      $actual"
    fi
}

# Run the generation logic into a fresh temp obj dir, capturing any stdout /
# stderr leakage. Returns 0 on success.
run_generation() {
    local with_tests="$1"
    local tmp obj_dir fs_dir out rc
    tmp="$(mktemp -d)"
    obj_dir="$tmp/obj/kernel"
    # Capture stdout+stderr: the generation logic must write only to files.
    out="$(generate_fs_config "$obj_dir" "$with_tests" 2>&1)"
    rc=$?
    fs_dir="$obj_dir/fs"
    echo "$tmp" > "$tmp/.tmpdir"  # for cleanup in caller via subshell is awkward; return via stdout instead
    printf '%s\n' "$tmp" "$rc" "$out" "$fs_dir"
}

# Verify a mode (with_tests 0 or 1).
verify_mode() {
    local with_tests="$1"
    local full tmp rc out fs_dir
    full="$(run_generation "$with_tests")"
    tmp="$(printf '%s\n' "$full" | sed -n '1p')"
    rc="$(printf '%s\n' "$full" | sed -n '2p')"
    out="$(printf '%s\n' "$full" | sed -n '3p')"
    fs_dir="$(printf '%s\n' "$full" | sed -n '4p')"

    # Generation logic must not emit anything to stdout/stderr.
    check "WITH_TESTS=$with_tests: no stdout/stderr leakage" "$out" ""
    # Generation logic must exit 0.
    check "WITH_TESTS=$with_tests: generation exits 0" "$rc" "0"

    if [[ "$with_tests" == "1" ]]; then
        # passwd.txt: 4 accounts, each on its own line, in order.
        check "WITH_TESTS=1: passwd.txt root" \
            "$(head -n1 "$fs_dir/passwd.txt")" 'root::0:A:\OSB\ROOT'
        check "WITH_TESTS=1: passwd.txt tester" \
            "$(sed -n '2p' "$fs_dir/passwd.txt")" 'tester:pw:1:A:\OSB\HOME\tester'
        check "WITH_TESTS=1: passwd.txt sudoer" \
            "$(sed -n '3p' "$fs_dir/passwd.txt")" 'sudoer:pw:2:A:\OSB\HOME\sudoer'
        check "WITH_TESTS=1: passwd.txt abcdefghijklmno" \
            "$(sed -n '4p' "$fs_dir/passwd.txt")" 'abcdefghijklmno:pw:3:A:\OSB\HOME\abcdefghijklmno'
        check "WITH_TESTS=1: passwd.txt line count" "$(wc -l < "$fs_dir/passwd.txt" | tr -d ' ')" "4"

        # sudoers.txt: root then sudoer.
        check "WITH_TESTS=1: sudoers.txt root" "$(head -n1 "$fs_dir/sudoers.txt")" "root"
        check "WITH_TESTS=1: sudoers.txt sudoer" "$(sed -n '2p' "$fs_dir/sudoers.txt")" "sudoer"
        check "WITH_TESTS=1: sudoers.txt line count" "$(wc -l < "$fs_dir/sudoers.txt" | tr -d ' ')" "2"

        # populate.txt: 10 base dirs + 6 test dirs = 16 lines.
        check "WITH_TESTS=1: populate.txt line count" "$(wc -l < "$fs_dir/populate.txt" | tr -d ' ')" "16"
        check "WITH_TESTS=1: populate.txt has tester home" \
            "$(grep -c 'mkdir /OSB/HOME/tester' "$fs_dir/populate.txt")" "1"
        check "WITH_TESTS=1: populate.txt has abcdefghijklmno home" \
            "$(grep -c 'mkdir /OSB/HOME/abcdefghijklmno' "$fs_dir/populate.txt")" "1"
    else
        # passwd.txt: root only.
        check "WITH_TESTS=0: passwd.txt line count" "$(wc -l < "$fs_dir/passwd.txt" | tr -d ' ')" "1"
        check "WITH_TESTS=0: passwd.txt root" "$(head -n1 "$fs_dir/passwd.txt")" 'root::0:A:\OSB\ROOT'

        # sudoers.txt: root only.
        check "WITH_TESTS=0: sudoers.txt line count" "$(wc -l < "$fs_dir/sudoers.txt" | tr -d ' ')" "1"
        check "WITH_TESTS=0: sudoers.txt root" "$(head -n1 "$fs_dir/sudoers.txt")" "root"

        # populate.txt: 10 base dirs only.
        check "WITH_TESTS=0: populate.txt line count" "$(wc -l < "$fs_dir/populate.txt" | tr -d ' ')" "10"
    fi

    # Clean up temp dir.
    rm -rf "$tmp"
}

echo "Running filesystem configuration generation regression tests ..."
verify_mode 0
verify_mode 1

echo ""
if [[ $failures -eq 0 ]]; then
    echo "FS-CONFIG: ALL TESTS PASSED"
    exit 0
else
    echo "FS-CONFIG: $failures TEST(S) FAILED"
    exit 1
fi
