#!/usr/bin/env bash
# Optional OS-level read-only protection of the FluidForge core during agent sessions (Phase 6, 6C.3).
#
#   bash scripts/core-lock.sh lock     # remove write permission from the protected sources
#   bash scripts/core-lock.sh unlock   # give the owner write permission back
#   bash scripts/core-lock.sh status   # how many protected files are writable
#
# Protected: every file tracked by git under src/FluidForge/, schemas/ and studio/, plus the directories that contain
# them (so files cannot be added, renamed or deleted there). Build output (bin/, obj/, node_modules/, dist/) is not
# tracked and stays writable, so `dotnet build`, `--check` and `npm` keep working -- build once before locking.
#
# This is hygiene, not a security boundary: the owner (or root) can always unlock. The authority on core integrity is
# the Control Room's independent git check (studio/server/src/git.ts), which works whether or not this lock is used.
set -euo pipefail

cmd="${1:-status}"
repo="$(git -C "$(dirname "$0")/.." rev-parse --show-toplevel)"
cd "$repo"
paths=(src/FluidForge schemas studio)

mapfile -d '' files < <(git ls-files -z -- "${paths[@]}")
if [ "${#files[@]}" -eq 0 ]; then echo "[CORE-LOCK] no tracked files under ${paths[*]}"; exit 1; fi
mapfile -t dirs < <(printf '%s\n' "${files[@]}" | xargs -d '\n' -n 1 dirname | LC_ALL=C sort -u)

case "$cmd" in
    lock)
        printf '%s\0' "${files[@]}" | xargs -0 chmod a-w
        printf '%s\n' "${dirs[@]}" | xargs -d '\n' chmod a-w
        echo "[CORE-LOCK] locked ${#files[@]} files in ${#dirs[@]} directories (${paths[*]}). Unlock: bash scripts/core-lock.sh unlock"
        ;;
    unlock)
        printf '%s\n' "${dirs[@]}" | xargs -d '\n' chmod u+w
        printf '%s\0' "${files[@]}" | xargs -0 chmod u+w
        echo "[CORE-LOCK] unlocked ${#files[@]} files in ${#dirs[@]} directories."
        ;;
    status)
        writable=0
        for f in "${files[@]}"; do [ -w "$f" ] && writable=$((writable + 1)); done
        if [ "$writable" -eq 0 ]; then
            echo "[CORE-LOCK] locked: 0 of ${#files[@]} protected files writable."
        else
            echo "[CORE-LOCK] unlocked: $writable of ${#files[@]} protected files writable."
        fi
        ;;
    *)
        echo "usage: bash scripts/core-lock.sh lock|unlock|status" >&2
        exit 2
        ;;
esac
