#!/bin/sh
# Read-only operator preflight. Run as the existing unprivileged application user
# inside the intended isolated acceptance container. Never print filenames or secrets.
set -eu
fail() { printf 'STARTER_CUSTODY_PREFLIGHT_BLOCKED: %s\n' "$1" >&2; exit 1; }
[ "$(id -u)" -ne 0 ] || fail "application user required"
[ -d /data ] && [ ! -L /data ] || fail "safe data directory required"
mountpoint -q /data || fail "separate data mount not verified"
root=/data/starter-package-files
[ -d "$root" ] && [ ! -L "$root" ] || fail "private directory not prepared"
[ "$(stat -c %u "$root")" = "$(id -u)" ] || fail "private directory owner mismatch"
[ "$(stat -c %a "$root")" = 700 ] || fail "private directory must be 0700"
[ -r "$root" ] && [ -w "$root" ] && [ -x "$root" ] || fail "application directory access unavailable"
free=$(df -Pk /data | awk 'END {print $4}')
case "$free" in ''|*[!0-9]*) fail "free space unknown";; esac
[ "$free" -ge 110592 ] || fail "less than 108 MiB free for one maximum-size file plus reserve"
printf 'STARTER_CUSTODY_PREFLIGHT_PASS: mounted path, non-root ownership, mode and minimum free space verified\n'
printf 'Not proof of persistent storage, package upload, tenant isolation, retention, restart or restore acceptance.\n'
