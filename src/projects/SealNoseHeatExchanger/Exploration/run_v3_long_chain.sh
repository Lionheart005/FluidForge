#!/usr/bin/env bash
# Autonomous, resumable, checkpointed end-to-end execution script for SealNoseHeatExchanger V3
# Phases 4b -> 5a (Mesh Pilot) -> 5b (Stage 3a Core CHT) -> 5c (Stage 3b Full CHT) -> 6 (Hi-Res STL Export)
#
# Launch detached:
#   nohup bash src/projects/SealNoseHeatExchanger/Exploration/run_v3_long_chain.sh \
#       > results/SealNoseHeatExchanger/v3_chain.log 2>&1 < /dev/null &
#
# Monitor progress:
#   cat results/SealNoseHeatExchanger/v3_chain_status.json
#   tail -n 40 results/SealNoseHeatExchanger/v3_chain.log

set -uo pipefail
export PATH="$HOME/.dotnet:$HOME/.local/bin:$PATH"

REPO="/home/leonardo/Documents/FluidForge"
RESULTS="$REPO/results/SealNoseHeatExchanger"
STATUS_JSON="$RESULTS/v3_chain_status.json"
LOCKFILE="/tmp/sealnose_v3_chain.lock"
PY_OPT="/home/leonardo/miniconda/envs/opt-py/bin/python"

mkdir -p "$RESULTS"
cd "$REPO"

# Single-instance guard
exec 9>"$LOCKFILE"
if ! flock -n 9; then
  echo "[$(date -Is)] ERROR: Another SealNose V3 chain instance is already running ($LOCKFILE)."
  exit 1
fi

write_status() {
  local state="$1"
  local stage="$2"
  local note="$3"
  "$PY_OPT" - "$STATUS_JSON" "$state" "$stage" "$note" "$$" << 'PY'
import json, os, sys, datetime
path, state, stage, note, pid = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4], int(sys.argv[5])
prev = {}
if os.path.exists(path):
    try: prev = json.load(open(path))
    except Exception: prev = {}
history = prev.get("History", [])
now = datetime.datetime.now(datetime.timezone.utc).isoformat()
history.append({"Utc": now, "State": state, "Stage": stage, "Note": note})
payload = {
    "UpdatedUtc": now,
    "Pid": pid,
    "State": state,
    "CurrentStage": stage,
    "Note": note,
    "History": history[-40:],
}
tmp = path + ".tmp"
with open(tmp, "w") as f:
    json.dump(payload, f, indent=2)
os.replace(tmp, path)
PY
}

run_phase() {
  local phase="$1"
  local desc="$2"
  echo ""
  echo "================================================================================"
  echo "[$(date -Is)] STAGE START: $phase — $desc"
  echo "================================================================================"
  write_status "RUNNING" "$phase" "Started: $desc"
  SEALNOSE_PHASE="$phase" dotnet test tests/FluidForge.Tests -c Release --no-build \
    --filter "FullyQualifiedName~SealNoseExplorationRunnerTests" \
    --logger "console;verbosity=normal"
  local rc=$?
  if [ "$rc" -ne 0 ]; then
    echo "[$(date -Is)] STAGE FAILED: $phase (rc=$rc)"
    write_status "FAILED" "$phase" "Exited with rc=$rc — check results/SealNoseHeatExchanger/v3_chain.log"
    return "$rc"
  fi
  echo "[$(date -Is)] STAGE DONE: $phase"
  write_status "STAGE_DONE" "$phase" "Completed cleanly"
  return 0
}

run_plots() {
  echo "[$(date -Is)] Updating matplotlib plots..."
  "$PY_OPT" "$REPO/src/projects/SealNoseHeatExchanger/Exploration/plot_v3_optimization.py" || true
}

echo "[$(date -Is)] SealNoseHeatExchanger V3 autonomous long chain starting (PID=$$)..."
write_status "RUNNING" "init" "Autonomous chain launched"

# Step 1: Ensure Phase 4a (Round B Pymoo) is complete (resumable if already done)
if [ ! -f "$RESULTS/phase4/round_b_summary.json" ]; then
  run_phase "v3_phase4_round_b" "Phase 4a Round B (Pymoo NSGA-II spatial freedom + bound expansion + Top-6)" || exit $?
  run_plots
else
  echo "[$(date -Is)] SKIP v3_phase4_round_b (round_b_summary.json already present)"
fi

# Step 2: Phase 4b — Top-6 OpenFOAM core slice validation + MacroClosure recalibration + short Round B + gentle O8 FieldFeedback
if [ ! -f "$RESULTS/phase4/recal_polish_summary.json" ]; then
  run_phase "v3_phase4_recal_polish" "Phase 4b Top-6 OpenFOAM recalibration + short Round B + O8 FieldFeedback" || exit $?
  run_plots
else
  echo "[$(date -Is)] SKIP v3_phase4_recal_polish (recal_polish_summary.json already present)"
fi

# Step 3: Phase 5a — RAM-safe Mesh Pilot (core 3a + full A+B+C 3b vs 23 GiB limit)
if [ ! -f "$RESULTS/phase5/mesh_pilot.json" ]; then
  run_phase "v3_phase5_mesh_pilot" "Phase 5a RAM-safe OpenFOAM mesh pilot (no solver)" || exit $?
else
  echo "[$(date -Is)] SKIP v3_phase5_mesh_pilot (mesh_pilot.json already present)"
fi

# Step 4: Phase 5b — Stage 3a Core CHT (3 finalists + plates_y reference, 2 flow rates each -> true CFD fan operating point)
if [ ! -f "$RESULTS/phase5/winner_3a.json" ]; then
  run_phase "v3_phase5_cfd_3a" "Phase 5b Stage 3a Core CHT (4 candidates x 2 flows -> CFD fan curve)" || exit $?
else
  echo "[$(date -Is)] SKIP v3_phase5_cfd_3a (winner_3a.json already present)"
fi

# Step 5: Phase 5c — Stage 3b Full-Part A+B+C CHT (winner at fan operating point + 15 m3/h V2 comparison)
if [ ! -f "$RESULTS/phase5/cfd_3b_results.json" ]; then
  run_phase "v3_phase5_cfd_3b" "Phase 5c Stage 3b Full-Part CHT + 15 m3/h V2 comparison" || exit $?
else
  echo "[$(date -Is)] SKIP v3_phase5_cfd_3b (cfd_3b_results.json already present)"
fi

# Step 6: Phase 6 — Hi-Res STL Export (render/, print/, coupons/) + direct STL measurement + direct STL 30 mm macros
if [ ! -f "$RESULTS/final/export-manifest.json" ]; then
  run_phase "v3_phase6_export" "Phase 6 Hi-Res STL export (render/print/coupons) + watertightness & STL dimension audit" || exit $?
else
  echo "[$(date -Is)] SKIP v3_phase6_export (export-manifest.json already present)"
fi

# Step 7: Sync generated BOM & key final renders into project folder for easy review
if [ -f "$RESULTS/final/parts_list_generated.md" ]; then
  cp -f "$RESULTS/final/parts_list_generated.md" "$REPO/src/projects/SealNoseHeatExchanger/parts_list.md"
fi
mkdir -p "$REPO/src/projects/SealNoseHeatExchanger/logbook/media/v3"
for f in "$RESULTS/plots/"*.png "$RESULTS/final/renders/"*.png; do
  [ -f "$f" ] && cp -f "$f" "$REPO/src/projects/SealNoseHeatExchanger/logbook/media/v3/"
done

echo ""
echo "================================================================================"
echo "[$(date -Is)] ALL STAGES COMPLETE! Ready for final analysis & Phase 7 sign-off."
echo "================================================================================"
write_status "COMPLETED" "all_done" "Phases 4b, 5a, 5b, 5c, and 6 completed cleanly! Inspect results/SealNoseHeatExchanger/final/winner_summary.json and export-manifest.json."
