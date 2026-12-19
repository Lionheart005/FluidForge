#!/usr/bin/env bash
# Lists the lightweight metadata files of a results directory, one relative path per line (sorted),
# according to scripts/sync/meta-filter.rules (Phase 6, 6A.4). Skipped oversized files go to stderr.
#
#   bash scripts/sync/select-meta.sh <resultDir> [rulesFile]
#
# The same rules are implemented in studio/server/src/sync/metaFilter.ts; a studio test runs this script
# against a fixture directory and requires both selections to be identical.
set -euo pipefail

root="${1:?usage: select-meta.sh <resultDir> [rulesFile]}"
rules="${2:-$(dirname "$0")/meta-filter.rules}"
[ -d "$root" ] || exit 0

dir_ex=() file_ex=() file_in=()
max_mb=50
while IFS= read -r line || [ -n "$line" ]; do
    case "$line" in
        "# max-file-mb:"*) max_mb="$(echo "${line#*:}" | tr -d '[:space:]')" ;;
        "#"*|"") ;;
        "- "*/) p="${line#- }"; dir_ex+=("${p%/}") ;;
        "- "*) file_ex+=("${line#- }") ;;
        "+ "*) file_in+=("${line#+ }") ;;
    esac
done <"$rules"
max_bytes=$((max_mb * 1024 * 1024))

matches() { # name pattern...
    local name="$1"; shift
    local p
    for p in "$@"; do
        # shellcheck disable=SC2053
        [[ "$name" == $p ]] && return 0
    done
    return 1
}

walk() { # absolute dir, relative prefix
    local dir="$1" rel="$2" entry name
    for entry in "$dir"/* "$dir"/.[!.]*; do
        [ -e "$entry" ] || continue
        name="$(basename "$entry")"
        if [ -d "$entry" ] && [ ! -L "$entry" ]; then
            if [ "${#dir_ex[@]}" -gt 0 ] && matches "$name" "${dir_ex[@]}"; then continue; fi
            walk "$entry" "$rel$name/"
        elif [ -f "$entry" ]; then
            if [ "${#file_ex[@]}" -gt 0 ] && matches "$name" "${file_ex[@]}"; then continue; fi
            if [ "${#file_in[@]}" -gt 0 ] && matches "$name" "${file_in[@]}"; then
                if [ "$(stat -c %s "$entry" 2>/dev/null || wc -c <"$entry")" -gt "$max_bytes" ]; then
                    echo "[SYNC] skipped (> ${max_mb} MB): $rel$name" >&2
                    continue
                fi
                printf '%s\n' "$rel$name"
            fi
        fi
    done
}

walk "${root%/}" "" | LC_ALL=C sort
