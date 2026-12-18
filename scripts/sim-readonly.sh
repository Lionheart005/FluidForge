#!/bin/bash
# FluidForge read-only SSH access for an AI agent (K5): watch runs on the server, never change them.
#
# Install as the FORCED COMMAND of a dedicated agent key in ~/.ssh/authorized_keys on the server
# (one line; see scripts/README.md, "Read-only key for an agent"):
#
#   command="bash ~/Documents/FluidForge/scripts/sim-readonly.sh",restrict ssh-ed25519 AAAA... fluidforge-agent
#
# sshd then runs this script for EVERY connection made with that key and passes what the client asked for in
# SSH_ORIGINAL_COMMAND. The request is matched against a fixed list and never evaluated as shell code:
#
#   status [N] | log [N] [no] | results [N] | running | hash | projects | lastproject   (sim-runner.sh, read-only)
#   pack-stream <Project> meta    metadata archive (scripts/sync/meta-filter.rules) written to stdout:
#                                 ssh -i <agent-key> <server> "pack-stream TwoTierRing meta" > meta.tar.gz
#
# Every request may carry SIM_PROJECT=<Name> in front, and the "cd '<dir>' && bash scripts/sim-runner.sh" prefix that
# sim.ps1 and the Control Room send. Everything else -- start, stop, delete, build, shells, scp, sftp, port forwarding
# (restrict) -- is refused. Your own key stays unrestricted; only the agent's key is limited.
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
request="${SSH_ORIGINAL_COMMAND:-}"

refuse() {
    echo "[READ-ONLY] Refused: ${1}. This key may only watch runs (status, log, results, running, hash, projects, lastproject, pack-stream <Project> meta)." >&2
    exit 126
}

# Optional prefix sent by sim.ps1 / the Control Room: cd '<anything without quotes>' && bash scripts/sim-runner.sh
prefix_re="^cd '[^']*' && "
[[ "$request" =~ $prefix_re ]] && request="${request#"${BASH_REMATCH[0]}"}"

project=""
project_re="^SIM_PROJECT='?([A-Za-z][A-Za-z0-9_-]{0,63})'? "
if [[ "$request" =~ $project_re ]]; then
    project="${BASH_REMATCH[1]}"
    request="${request#"${BASH_REMATCH[0]}"}"
fi
request="${request#bash scripts/sim-runner.sh }"

num='[0-9]{1,5}'
name='[A-Za-z][A-Za-z0-9_-]{0,63}'
runner=(bash "$REPO_DIR/scripts/sim-runner.sh")
cd "$REPO_DIR"
[ -n "$project" ] && export SIM_PROJECT="$project"

if [[ "$request" =~ ^(status|results)(\ ($num))?$ ]]; then
    exec "${runner[@]}" "${BASH_REMATCH[1]}" ${BASH_REMATCH[3]:+"${BASH_REMATCH[3]}"}
elif [[ "$request" =~ ^log(\ ($num))?(\ (yes|no))?$ ]]; then
    exec "${runner[@]}" log "${BASH_REMATCH[2]:-40}" "${BASH_REMATCH[4]:-no}"
elif [[ "$request" =~ ^(running|hash|projects|lastproject)$ ]]; then
    exec "${runner[@]}" "${BASH_REMATCH[1]}"
elif [[ "$request" =~ ^pack-stream\ \'?($name)\'?\ meta$ ]]; then
    archive="$("${runner[@]}" pack "${BASH_REMATCH[1]}" meta | tail -n 1)"
    case "$archive" in
        "${TMPDIR:-/tmp}"/sim_*_meta_*.tar.gz) ;;
        *) refuse "pack did not return an archive" ;;
    esac
    cat "$archive"
    rm -f "$archive"
else
    refuse "'${SSH_ORIGINAL_COMMAND:-<interactive shell>}'"
fi
