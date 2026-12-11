#!/usr/bin/env bash
# Filesystem account/directory configuration seeding for the boot image.
#
# This helper holds the ONLY copy of the passwd.txt / sudoers.txt / populate.txt
# generation logic. It is sourced by build.sh (production image build) and by
# tests/unit/FileGenerationTests.sh (regression tests), so a test cannot pass
# while the production generation logic is broken.
#
# Usage:
#   source "$SCRIPT_DIR/scripts/generate-fs-accounts.sh"
#   generate_fs_config <OBJ_DIR> <WITH_TESTS>
#
#   OBJ_DIR      - the obj/kernel directory (fs/ subdir receives the files)
#   WITH_TESTS   - "1" to seed tester/sudoer accounts and home directories;
#                  anything else ships the default (root-only) image.
#
# printf '%s\n' is used for every emitted line so that backslashes in the
# Windows-style paths (A:\OSB\...) are written literally and only the format
# string's \n produces a real newline.

generate_fs_config() {
    local obj_dir="$1"
    local with_tests="${2:-0}"
    local fs_dir="$obj_dir/fs"

    mkdir -p "$fs_dir"

    # Directory tree seeded into the ext4 image (drive A:).
    printf '%s\n' 'mkdir /OSB' > "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/BIN' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/CONF' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/HELP' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/HOME' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/TEMP' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/APPS' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/ROOT' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/ROOT/TRASH' >> "$fs_dir/populate.txt"
    printf '%s\n' 'mkdir /OSB/I18N' >> "$fs_dir/populate.txt"

    # Login system seeds: PASSWD and SUDOERS.
    # Default image ships root only. WITH_TESTS=1 additionally seeds a
    # non-root non-sudoer (tester, uid 1) and a non-root sudoer (sudoer, uid 2)
    # for the 1c security tests (I5).
    if [[ "$with_tests" == "1" ]]; then
        printf '%s\n' 'root::0:A:\OSB\ROOT' > "$fs_dir/passwd.txt"
        printf '%s\n' 'tester:pw:1:A:\OSB\HOME\tester' >> "$fs_dir/passwd.txt"
        printf '%s\n' 'sudoer:pw:2:A:\OSB\HOME\sudoer' >> "$fs_dir/passwd.txt"
        printf '%s\n' 'abcdefghijklmno:pw:3:A:\OSB\HOME\abcdefghijklmno' >> "$fs_dir/passwd.txt"
        printf '%s\n' 'root' > "$fs_dir/sudoers.txt"
        printf '%s\n' 'sudoer' >> "$fs_dir/sudoers.txt"
        printf '%s\n' 'mkdir /OSB/HOME/tester' >> "$fs_dir/populate.txt"
        printf '%s\n' 'mkdir /OSB/HOME/sudoer' >> "$fs_dir/populate.txt"
        printf '%s\n' 'mkdir /OSB/HOME/abcdefghijklmno' >> "$fs_dir/populate.txt"
        printf '%s\n' 'mkdir /OSB/tester' >> "$fs_dir/populate.txt"
        printf '%s\n' 'mkdir /OSB/sudoer' >> "$fs_dir/populate.txt"
        printf '%s\n' 'mkdir /OSB/abcdefghijklmno' >> "$fs_dir/populate.txt"
    else
        printf '%s\n' 'root::0:A:\OSB\ROOT' > "$fs_dir/passwd.txt"
        printf '%s\n' 'root' > "$fs_dir/sudoers.txt"
    fi
}
