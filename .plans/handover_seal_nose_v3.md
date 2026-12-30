# Handover: `SealNoseHeatExchanger` v3 — X-Crossflow Autonomous Rebuild

- **Started:** 2026-12-27
- **Branch:** `feat/seal-nose-heat-exchanger` (V2 tagged locally as `seal-nose-v2` at `53bd9cd`)
- **Plan:** `.plans/plan_seal_nose_v3_x_crossflow.md`
- **Sketch:** `.plans/assets/seal_nose_v3_skizze.png`
- **Mode:** Fully autonomous `/delegate` (no HITL). Primary workers & Peer Reviewer: **Claude Code CLI** (Claude Pro subscription — Opus 5.6 `medium` for Reviewer, Opus 5.6 `low`/`medium` for implementation, Sonnet 5.6 `low`/`medium` for mechanical/read-only tasks).
- **User overrides vs. plan §8:**
  1. Periodic `git commit` (NO Claude Co-Author line!) AND `git push origin feat/seal-nose-heat-exchanger` (still no merge to `main`).
  2. Always use 5-hour watchdog timers if Claude CLI hits its usage window so work is delayed rather than aborted.
  3. Build, test, calibrate, verify everything, and launch/run the full optimization loop cleanly so either all phases complete or a resilient long-running chain is prepared for direct analysis by a future AI agent.
  4. Do NOT touch existing uncommitted user changes in `.plans/` (e.g. `.plans/Kommentare.txt`).

## 1. Environment & Phase 0 Verification
- **V2 Tag:** `seal-nose-v2` → `53bd9cd` (local only).
- **V2 Calibration Data:** `.old/results/SealNoseHeatExchanger_v2/phase3/slice_cfd_results.json` (8 converged 40 mm CHT slices, readable).
- **OpenFOAM:** `/usr/lib/openfoam/openfoam2506`, 16 CPU cores, 23 GiB RAM, 884 GiB free disk.
- **Python Optimizers (`opt-py`):** `/home/leonardo/miniconda/envs/opt-py/bin/python` verified live: `pymoo 0.6.2`, `botorch 0.18.1` (`torch 2.15.0+cpu`). Automatically resolved by `ExternalProcessOptimizer.cs`.
- **Custom Solver Registration (Zero Core Changes):** Audited `SolverStageFactory.cs`, `WorkflowCommand.cs`, `WorkflowValidator`, `schemas/workflow.schema.json`. Confirmed `SolverStageFactory.Default.Register("SealNoseMacro", ...)` in `SealNoseHeatExchangerProject` static constructor resolves natively in `workflow.json` (`Solver` is unrestricted `string` in schema) with **0 changes under `src/FluidForge/`**.
- **Reference Sources:**
  - **DN100 Spigot (EN 1506):** Spiral duct nominal ID = `100 mm`, male spigot OD per EN 1506 tolerance = `98.5–99.3 mm` → `99.0 mm` nominal OD with O-ring/lip seal groove.
  - **Reference Fan (Arctic P12 PWM PST, 1800 RPM):** Official ARCTIC CFD P-Q curve (`P_max = 2.20 mmH2O = 21.57 Pa` @ `0 CFM`, `Q_max = 56.3 CFM = 95.7 m³/h` @ `0 Pa`, intermediate points: `(12.59 CFM, 2.10 mmH2O)`, `(13.79, 2.00)`, `(16.25, 1.90)`, `(18.67, 1.80)`, `(20.30, 1.70)`, `(20.56, 1.60)`, `(20.81, 1.50)` ... `56.30 @ 0.00`). Independent Cybenetics report (`AC12000067`) also noted as conservative comparison (`1.76 mmAq = 17.26 Pa`, `52.15 CFM = 88.6 m³/h`). Noctua NF-A12x25 PWM (`22.9 Pa`, `102.1 m³/h`) stored as secondary profile in `fan_curves.json`.

## 2. Architecture & Decisions (Pre-Decision Consensus — Opus `medium`, `session_id=51a7a0a3-4f13-46d1-9b41-5d903edf32ea`)
- **Pre-Decision Vote:** `RECONSIDER` → all findings resolved & locked into V3 design:
  1. **Width budget & joint center bridge:** Fan & DN100 centers stay at `x = ±62 mm` (120 mm frames = 244 mm ≤ 246 mm). At the split planes `z = ±H_core/2`, duct centers shift inward to `x_joint = ±56 mm` with `W_j ≤ 78 mm` (inner edges `±17 mm`, outer edges `±95 mm`, 20 mm flange lip → **`230 mm` total flange width ≤ `240 mm` ≤ `250 mm` bed**). Center bridge = **`34 mm`**: `2×(2.5 mm inner land + 4.2 mm groove + 2.5 mm outer land) = 18.4 mm`, leaving **`15.6 mm`** clear center strip (`±7.8 mm`)!
  2. **Center-bridge clamping & vent slot:** M4 DIN 912 + DIN 125 (Ø9.0 mm) + DIN 934 (7.3 mm AF hex pocket) bolts placed along `x = 0` at `≤ 60 mm` pitch (Ø10.0 mm bosses, `r = 5.0 mm`), with a **`2.2 × 2.2 mm` open vent groove** splitting cleanly around every bolt boss (`r ∈ [5.2, 7.4] mm < 7.8 mm`) and exiting openly to `±y`.
  3. **O-ring groove fill ratio:** Widened to **`4.2 mm` wide × `2.3 mm` deep** for Ø3.0 mm silicone/EPDM cord → nominal `73.2 %` fill (`≤ 84 %` at ±0.2 mm FDM tolerance) so flanges always close cleanly.
  4. **Symmetry scope:** `SymmetricDucts` couples **only Part B** (`(x,y,z) → (x,-y,-z)`, 180° rotation around `x` swapping Warm ↔ Cold while preserving `±StrandOffsetY`). Part A (fans) and Part C (DN100 spigots) remain independent (`HeadHeightMm`, `FootHeightMm`).
  5. **Workflow primary geometry path:** In fast `SealNoseMacro` mode, `GenerateAndExport` writes a lightweight primary file (`variant_spec.json` / minimal marker) and sets `GeometryResult.StlPath` so `WorkflowController.ResolveStageGeometryPath` succeeds cleanly without PicoGK overhead.
  6. **Anisotropic Macro Model & Full-Family Calibration:** `MacroClosure` uses an **anisotropic 3D permeability/Forchheimer tensor** (critical for `plates_y` and `chevron_lamella` in the crossing flow). Calibrate with `≥ 2` OpenFOAM CFD slices for **every one of the 5 families** (`plates_y`, `chevron_lamella`, `macro_tpms_hybrid`, `hybrid_morph`, `free_lattice`) + 2nd flow rate + oblique cross-flow slice, validated via Leave-One-Out CV + within-family rank checks.
  7. **Fan curve stall protection:** `FanCurve.cs` handles the Arctic P12 PWM PST stall knee cleanly (monotonic stable branch / unique physical root + `InFanStallZone` diagnostic flag).
  8. **True voxel/STL verification for Top-K:** Fast SDF gates screen during optimization; every round's Top-K candidates run full voxel/STL checks (islands, EDT wall, overhang & floating starts **including the outer hull style**, open vent exits).

## 3. Work Log & Worker Proof
- [x] **Phase 0:** Created local tag `seal-nose-v2` (`53bd9cd`), verified V2 calibration dataset, verified OpenFOAM 2506 & `opt-py` (`pymoo 0.6.2`, `botorch 0.18.1`), audited FluidForge stage/optimizer/two-fluid APIs — Worker: `Claude CLI (model=sonnet, effort=medium, session_id=e7c7243a-7dbb-45dc-b048-80788ff8ba7c)`.
- [x] **Phase 1:** X-Cross manifold (`XCross/XCrossDucts.cs`, `XCrossManifoldField.cs`, `JointsAndFasteners.cs`), swappable hull styles (`HullStyles/`, `hull_style.json`: `intertwined` + `smooth`), 13/13 `SealNoseV3Phase1Tests` + `96/96` suite green (`0` core edits), visual renders verified (`v3_phase1_section_y0.png`, `intertwined_iso`, `smooth_iso`, `parts_abc`, `hull_preview`). Key verified numbers: `0` leaks, `MeasuredMinWallMm = 1.20 mm`, `2/2` open joint rings, `0` floating starts & `0` overhang voxels at honest 0.5 mm isotropic gate (`CoreMaxSurfaceAngleDeg`: `46.9°` intertwined / `45.0°` smooth; Parts A/C `≤ 45.1°`), `KeelDepthMm = 31.5 mm` (`0.86 %` blockage, `SF = 14.3` bridge / `9.99` overall, `δ = 0.0655 ≤ 0.069 mm`), `10` M4×25 per joint + `8` M4×40 fans (144/144 tool-access rays + 26/26 open-port rays pass), `intertwined ↔ smooth` bit-identical fluids at 10,000 points, `StrandOffsetYMm = 0` default + exterior `StrandReliefMm = 6.0 mm`. — Worker: `Claude CLI (model=opus, effort=low, session_id=8f5033d0-e198-4676-b3ca-1a2dd2f63e2d)` | Reviewer: `APPROVE` (`opus/medium`, `51a7a0a3-4f13-46d1-9b41-5d903edf32ea`). Carry-forward to Phase 2: add negative floating-island test (`FineSupported`), enforce flange mechanics (`SF ≥ 3`, `DeflectionOk`) as hard optimizer gates, keep `StrandOffsetYMm` search tight (`0..4 mm` or fixed `0` unless 3D-supported).
- [x] **Phase 2A:** 5 V3 families (`Fields/ChevronLamellaField.cs`, `Fields/MonotoneAxisWarp.cs`, `XCross/SealNoseV3Families.cs`), `Macro/` (`FanCurve.cs`, `MacroClosure.cs`, `TwoFluidMacroSolver.cs`), `fan_curves.json`, `macro_calibration.json`, `Tests/SealNoseV3Phase2Tests.cs`, negative floating-island test (`FineSupported_CatchesRealFloatingIslands`). All `107/107` tests green (`0` core edits): Darcy `0.31/0.42 %`, Counterflow `≤ 0.73 pp`, Crossflow `≤ 1.06 pp`, Symmetry `0.0008 %`, EB `≤ 6e-8 %`, full-part runtime **`1.6–3.2 s`/variant**. — Worker: `Claude CLI (model=opus, effort=low, session_id=96e9e79e-d106-4ae2-ae65-6721e7dc23c0)` | Reviewer: `RECONSIDER` (`opus/medium`, `51a7a0a3-4f13-46d1-9b41-5d903edf32ea` — solver verified analytically; low initial `plates_y` HR was physical due to coarse `Pitch=6mm` + bypass; requested opening `PitchMm` down to `3.6 mm`, family alias mapping, bypass/NTU diagnostics, and V2 slice anchor test).
- [x] **Phase 2B (FluidForge Wiring & Pipeline Code — Phases 2B–6):**
  - Fixed `MacroClosure.SampleCell` coarse-gradient bug (0.15 mm analytic normal probe + direct hot/cold SDFs → `plates_baseline_s006` Δp ratio `5.50× → 0.71×`, V2 8-slice Spearman `Δp = 1.000`, `HR = 0.952`).
  - Implemented FluidForge custom solver stage `"SealNoseMacro"` (`Macro/SealNoseMacroStage.cs`), V3 `project.json` / `workflow.json` / `simulation.json` / `solvers/openfoam.json` (`--check` VALID: 6 steps, 0 warnings, 0 errors; `--explain-workflow` OK; `0` core edits).
  - Replaced `PitchMm` clamped plateau with `GapMm ∈ [2.4, 7.5] mm`, added `JointHasLamellae <= 0`, strict `ResolveSpec`, `ClearCaches()`, `IntertwinedHullStyle` in gates, `free_lattice` 6 principal modes in Runde A, and fixed DN100 `PipeBead` outer-bulge bug (`Ø101.09 mm → Ø99.000 mm` nominal / `99.08 mm` max on 0.35 mm coupon STL; fan pattern measured `105.000 × 105.000 mm`).
  - Implemented `Exploration/SealNoseV3CalibrationRunner.cs` (11 resumable OpenFOAM slices + `MacroCalibrator`), `Exploration/SealNoseV3OptimizerRunner.cs` (Runde A `Bayes` 5×100 + Random 5×100 + `DiverseTopK` + 0.5 mm exact-gate rejection/backfill + Sketch-Check PNGs + Runde B `Pymoo` NSGA-II via `opt-py` + bound expansion + Top-6 OpenFOAM recalibration + O8 `FieldFeedback` `StepSize=0.06` with hard Δp abort), `Exploration/plot_v3_optimization.py`, `Exploration/SealNoseV3CfdAndExportRunner.cs` (RAM-safe mesh pilot w/ wall-clock & separate child-RSS watchdogs, Stage 3a 4×2-flow CHT + quadratic fan-curve fit, Stage 3b full-part + 15 m³/h V2 comparison w/ `keepLatestTime: true`, Phase 6 hi-res `render/`/`print/`/`coupons/` + direct STL measurement & direct STL 30 mm macros), and `HULL_STYLE.md`.
  - **Worker proof:** Phase 2B (`Claude CLI model=opus, effort=low, session_id=8689be2c-7555-4660-ad2d-83e210663fb2`), Phase 3/4 (`Claude CLI model=opus, effort=low, session_id=dc977ebf-2e59-4ad8-a20e-e3791ca9c7e4`), Phase 5/6 + hardening (`Claude CLI model=opus, effort=low, session_id=2273d93a-c5fa-44f4-9cbe-634f0cfae7e6`) | **Reviewer:** `APPROVE` (`opus/medium`, `51a7a0a3-4f13-46d1-9b41-5d903edf32ea`).
- [x] **Phase 2C (11 V3 OpenFOAM Calibration Slices + 19-Slice Fit & Trust Gate PASS):**
  - All `11/11` V3 OpenFOAM 2506 CHT slices (`4h 22m`, `1.35–1.84M` cells, `0` orphans, `EB = 0.091–0.247 %`, `11/11` watertight) converged with zero errors:
    - `v3_plates_y_fine` (`2.074 Pa`, `HR 26.29 %`), `v3_plates_y_coarse` (`0.790 Pa`, `13.39 %`)
    - `v3_chevron_fine` (`2.257 Pa`, `25.74 %`), `v3_chevron_coarse` (`1.851 Pa`, `16.04 %`), `v3_chevron_fine_q25` @ 25 m³/h (`4.404 Pa`, `18.78 %`)
    - `v3_tpms_large` (`3.393 Pa`, `24.49 %`), `v3_tpms_oblique35` 35° tilted (`16.968 Pa`, `29.57 %`)
    - `v3_hybrid_m0` (`5.615 Pa`, `29.21 %`), `v3_hybrid_m2` (`4.649 Pa`, `32.26 %`)
    - `v3_lattice_s1` (`0.854 Pa`, `12.53 %`), `v3_lattice_s2` (`0.666 Pa`, `8.79 %`)
  - Fixed rotational-invariance bug in `MacroClosure` (full symmetric 6-component 3×3 structure tensor `M` → exact largest eigenvalue `λ_max` for `tau = 1 + 2*(1 - λ_max)` + `CC ≤ 1.5` regularization on single-flow families) — Worker: `Claude CLI (model=opus, effort=low, session_id=8689be2c-7555-4660-ad2d-83e210663fb2)`.
  - **19-Slice Trust Gate PASSED (`8 V2 + 11 V3`):** **`SpearmanDeltaP = 0.960`** (`LOO = 0.861`), **`SpearmanHeatRecovery = 0.833`** (`LOO = 0.653`, will tighten further with Top-6 Runde B recalibration), V2 `plates_baseline` anchor Spearman `+1.000` (`0.85× / 0.95× / 1.02×`). Full Release test suite: **`123/123` GREEN (`37 s`, `0` core edits)**!
- [x] **Phase 3 (Runde A — Bayes/ParEGO vs. Random Baseline + Visual Sketch-Check PASSED):**
  - Fixed REV Moiré aliasing (`TwoFluidMacroSolver.BuildFullPart` now uses REV-filtered `c.EpsHot`/`c.EpsCold`), isotropic 50° overhang gate (45° diagonal surfaces pass cleanly, 60° caught), and zero-width `StrandOffsetYMm = 0` filtering in `FamilyProject` (`0` edits to `src/FluidForge/` or `scripts/`; `123/123` Release tests + `--check` VALID; commit `cfdce78`).
  - **Runde A Results (`5×100 Bayes/ParEGO` vs `5×100 Random`, 1h 41m):**
    - **Optimizer beats Random in `5/5` families!** Total feasible Hypervolume: **`40.10` (Bayes/ParEGO) vs `25.50` (Random, `+57.3 %`)**!
    - **`macro_tpms_hybrid`:** `70/100` feasible (Random: `0/100`), up to **`65.4 %` HR** & `60.3 W` feasible!
    - **`hybrid_morph`:** `54/100` feasible (Random: `1/100`), leads the high-wattage feasible Pareto front up to **`63.9 W` @ `50.4 %` HR** (`60.5 W @ 54.9 %`, `55.3 W @ 57.8 %`)!
    - **`chevron_lamella`:** up to `100.8 W` (`37.8 %` HR, `0` overhang voxels, only `3` floating rim voxels).
    - **`plates_y`:** up to `98.7 W` (`43.6 %` HR).
    - **`free_lattice`:** up to `74.9 W` (`37.7 %` HR).
    - **Top-3 families advancing to Runde B:** `macro_tpms_hybrid`, `hybrid_morph`, `chevron_lamella` (with `plates_y` carried as CFD reference).
  - **Visual Sketch-Check PASSED (Plan §8):** Inspected `y = 0` longitudinal sections, `z = 0` cross-sections, and 3D `intertwined` renders (`hybrid_morph_opt_g09v08`, `macro_tpms_hybrid_opt_g06v10`, `chevron_lamella_opt_g06v05`, `plates_y_opt_g01v03`) — all show clear X-crossing, 4 correct ports, central diamond lamellae, smooth curved ducts, and twin intertwined exterior strands. Key PNGs archived in `src/projects/SealNoseHeatExchanger/logbook/media/v3/`.
  - **Honest printability note (0.5 mm exact gate):** All checked designs pass `0` leaks, `≥ 1.20 mm` wall, open joint rings, and printer bed envelope; `chevron_lamella` has `0` overhang voxels and `3` tiny rim floating voxels, `hybrid_morph` has `30–76` overhang/floating voxels in its inner TPMS core, and `macro_tpms_hybrid` has `~1300` TPMS saddle overhang/floating voxels. Reported honestly in `round_a_selection.json` and carried forward into Runde B & coupon test print instructions.
- [x] **Phase 4a (Runde B — `Pymoo 0.6.2` NSGA-II Spatial Freedom + Bound Expansion + Top-6 — DONE & VERIFIED):**
  - First run exposed unseeded wild bounds (`CrossShape ±25 mm`, `Bias ±1.5 mm`, `Warp 0.5–2.0`) and non-pooled/mixed-feasibility Top-6 selection (`0/600` feasible). Fixed cleanly via Worker `Claude CLI (model=opus, effort=low, session_id=dc977ebf-2e59-4ad8-a20e-e3791ca9c7e4)` + Opus `medium` Delta Review `APPROVE` (`51a7a0a3-4f13-46d1-9b41-5d903edf32ea`) with calibration-fingerprint guard (`93/93` Release tests + CLI `--check VALID`, `0` core edits).
  - **Clean Phase 4a Results (`1h 57m`, 100 % real `Pymoo 0.6.2` via `opt-py`, `0` fallbacks, `45–50` free parameters):**
    - **Hypervolume strictly improved over Runde A:** **`40.10` (Runde A) → `40.76` (Runde B) → `40.92` (Pooled)**!
    - **`macro_tpms_hybrid`:** **`111/200` feasible**, up to **`61.2 W` @ `50.4 %` HR** and **`65.5 %` HR** (`34.5 W`)!
    - **`hybrid_morph`:** **`77/200` feasible**, up to **`65.1 W` @ `50.2 %` HR** and **`55.2 W` @ `59.8 %` HR** (utilizing real `Warp_Z0 = 0.90` + local `Bias` spatial grading)!
    - **`chevron_lamella`:** `200` + `100` bound-expansion evals, up to `110.0 W` (`41.1 %` HR, `0` overhang voxels).
    - **Top-6 exported for Phase 4b OpenFOAM core-sample recalibration (`6/6` `0` leaks, `wall ≥ 1.20 mm`, joint-clean, bed-safe):**
      1. `hybrid_morph_spatial_nsga2_g08v06` (`hybrid_morph`, feasible, `65.1 W`, `50.2 %` HR, `Δp 20.23 Pa`)
      2. `macro_tpms_hybrid_spatial_nsga2_g10v04` (`macro_tpms_hybrid`, feasible, `61.2 W`, `50.4 %` HR, `Δp 20.38 Pa`)
      3. `hybrid_morph_spatial_nsga2_g09v17` (`hybrid_morph`, feasible, `55.2 W`, `59.8 %` HR, `Δp 20.85 Pa`)
      4. `macro_tpms_hybrid_spatial_nsga2_g07v07` (`macro_tpms_hybrid`, feasible, `34.5 W`, `65.5 %` HR, `wall 1.44 mm`)
      5. `chevron_lamella_spatial_nsga2_g03v13` (`chevron_lamella`, `107.5 W`, `39.6 %` HR, `ovh = 0`)
      6. `plates_y_opt_g01v01` (`plates_y` reference, `91.9 W`, `29.6 %` HR, `ovh = 0`)
    - Archived `pareto_round_b.png` in `src/projects/SealNoseHeatExchanger/logbook/media/v3/`.
- [x] **Phase 4b (Top-6 OpenFOAM Core-Sample Recalibration + Post-Recal + O8 — DONE & VERIFIED):**
  - All **6/6** Top-6 40 mm OpenFOAM slices converged (`err = None`, `30–37 min` for TPMS/hybrid, `0 %` trapped for chevron/plates).
  - **25-Slice Trust Gate IMPROVED:** `Spearman Δp = 0.951` (`LOO = 0.875`), **`Spearman HR = 0.878`** (`LOO = 0.764`, up from `0.653`!). Updated `macro_calibration.json` committed.
  - **Recalibrated Finalists (all `feasible = True`):**
    1. `hybrid_morph_spatial_nsga2_g08v06`: **`58.9 W` / `55.7 %` HR / `20.65 Pa`** (`O8`: `59.22 → 59.25 W`, `aborted=False`)
    2. `macro_tpms_hybrid_spatial_postrecal_g01v02`: **`56.9 W` / `53.6 %` HR / `20.65 Pa`**
    3. `hybrid_morph_spatial_postrecal_g02v01`: **`48.1 W` / `62.4 %` HR / `21.05 Pa`**
    4. Ref `plates_y_opt_g01v01`: `90.5 W` / `28.8 %` HR / `11.28 Pa`
- [x] **Phase 5a (Mesh Pilot) & Phase 5b Upgrade (Option 2a — Full `1.4 mm / 0.70 mm` Resolution + Validated `y >= 0` Half-Model + Mesh-Reuse):**
  - Mesh Pilot verified `1.4 mm` (`0.70 mm` surface cell) as coarsest physically admissible cell size (`1.6 mm` < `5 gap / 1 wall` cells), activating `UseSplitHeadFootFallback = True` (`§6.2`).
  - `plates_y_opt_g01v01` completed **2/2** full-core Stage-3a runs cleanly (`29.07 m³/h`: `6.33 Pa`, `27.01 %` HR, `EB 0.135 %`; `39.34 m³/h`: `9.76 Pa`, `22.94 %` HR, `EB 0.194 %`).
  - First full-core Stage-3a pass showed `hybrid_morph_g08v06` meshed cleanly (`10.10M` cells, `< 18 GiB`) but hit the 4 h solver watchdog, while `macro_tpms_hybrid_g01v02` & `hybrid_morph_g02v01` hit the `22 GiB` OOM limit during `snappyHexMesh`.
  - **User-approved Option 2a + Peer-Reviewer safeguards implemented** — Worker: `Claude CLI (model=opus, effort=low, session_id=2273d93a-c5fa-44f4-9cbe-634f0cfae7e6)` + Opus `medium` Pre-Decision (`RECONSIDER`) & Post-Implementation (`APPROVE`) (`51a7a0a3-4f13-46d1-9b41-5d903edf32ea`):
    - `#1` finalist (`hybrid_morph_g08v06`): **FULL core** (`1.4 mm / 0.70 mm`, `9 h` timeout + **Mesh-Reuse** Flow 1 → Flow 2) **plus** direct **`3a_core_halfY_validation`** point at `q1` measuring exact `DeltaHrPctPts` & `DeltaDpRelPct`!
    - `#2`/`#3` finalists (`macro_tpms_hybrid_g01v02`, `hybrid_morph_g02v01`): **`y >= 0` half-model** (`ApplyYMinSymmetry` patching `ymin` to `type symmetry;` across `constant/*/polyMesh/boundary` and ALL `0/<region>/*` fields, `Q/2`, `TotalHeatW × 2`, `5 h` timeout + **Mesh-Reuse**) at **full `1.4 mm / 0.70 mm` resolution**!
    - Silent `plates_y` winner promotion blocked (`InvalidOperationException` if no non-plates finalist has 2 valid points); `RankingUncertain` error-band flag added to `winner_3a.json`.
    - Stage 3b: `10 h` timeout + Mesh-Reuse (directly reuses 3a full-core winner mesh when available) + automatic `CoreHalfYSymmetryFallback` only on OOM + separate Head A / Foot C (`§6.2`).
    - Verified: `90/90` Release tests + `--check VALID`, `0` edits outside `src/projects/SealNoseHeatExchanger/`.
- [x] **Phase 5b, 5c & 6 — COMPLETED CLEANLY (`2026-12-30T19:03:52+01:00`, `"State": "COMPLETED"`):**
  - **Stage 3a (`9/9` converged, `0` OOMs, `0` timeouts, `EB = 0.09–1.37 %`):**
    - **Undisputed Full-Core Winner (`Gates Met = True`, `RankingUncertain = False`):** **`hybrid_morph_spatial_nsga2_g08v06`** (`10.10M` cells, `0.70 mm` surface cell) → Arctic P12 operating point **`Q_op = 10.61 m³/h`**, **`Δp_op = 20.77 Pa`**, **`HR_op = 50.58 %`**, **`49.32 W`**.
    - **Measured Half-vs-Full Validation (`g08v06` @ `9.58 m³/h`):** Full `51.76 % HR / 17.61 Pa / 45.64 W` vs Half `51.99 % HR / 19.15 Pa / 45.47 W` → **`ΔHR = +0.23 pp`, `ΔΔp = +8.73 %`**.
    - Runner-ups (`halfY`, `0.70 mm`): `macro_tpms_hybrid_g01v02` (`53.7 / 101.9 Pa`, `58.2 / 53.0 % HR`), `hybrid_morph_g02v01` (`45.6 / 109.2 Pa`, `65.8 / 59.9 % HR`) — choked by 2.5–3.5× higher Δp on Arctic P12; `plates_y_opt_g01v01` (Full Core): `6.33 / 9.76 Pa`, `27.0 / 22.9 % HR`.
  - **Stage 3b (`6/6` converged, §6.2 split Core + Head A + Foot C, `0` orphans):**
    - **Fan Operating Point (`10.61 m³/h`):** Core **`HR = 50.32 %`** (`49.06 W`, `EB = 0.71 %`), **`Δp_total = 20.93 Pa`** (`Core 20.79 + Head A 0.044 + Foot C 0.093 Pa`).
    - **15 m³/h V2 Comparison Point:** **`HR = 45.96 %`** (`63.27 W`, `EB = 0.79 %`), **`Δp_total = 37.39 Pa`** (`Core 37.12 + Head A 0.083 + Foot C 0.180 Pa` — **`33 %` lower Δp than V2's `55.5 Pa`!**).
  - **Phase 6 Hi-Res STL Export & Audit (`"Passed": true`, `"Violations": []`):**
    - **16/16 STLs watertight** (`OpenEdges = 0, NonManifoldEdges = 0`), incl. `print/{A_head,B_core,C_foot}.stl`, `render/{full,cut,parts/*,fluid_hot,fluid_cold}.stl`, and 4 test coupons (`coupons/*.stl`).
    - Direct STL measurements: Fan pattern **`105.0000 × 105.0000 mm`**, DN100 OD **`Ø99.0000 mm`** (max `99.012 mm`), Pin play **`0.3000 mm`**, Core solid fraction Hi-Res vs CFD **`35.872 %` vs `35.884 %` (`0.035 %` dev)**, `PartsFitEnvelope = true`, `AssemblyInterferenceFree = true`.
    - Synced `parts_list.md` & all 5 direct STL renders to `src/projects/SealNoseHeatExchanger/logbook/media/v3/`.
- [ ] **Phase 7 (Optional Final Docs & V2 Cleanup):** Ready for final `README.md` / `design_summary.md` polish & legacy V2 file removal per `ANALYSIS_HANDOVER_FOR_NEXT_AGENT.md`.
- [ ] **Phase 7 (Post-Chain Finalization by Next AI Agent):** Inspect final direct STL renders & `winner_summary.json`, finalize `README.md` / `design_summary.md` with real Phase 5/6 numbers, remove legacy V2 files, verify tests + 0 core diff, commit & push.

## 4. Risks & Watchdog Notes
- 23 GiB RAM cap for OpenFOAM CHT → mandatory mesh-only pilot before Phase 5 3a/3b.
- Keep `src/FluidForge/` strictly untouched (verified via `git diff src/FluidForge/`).
- Clean up OpenFOAM processor/timestep raw data immediately after metric extraction; kill any orphaned WSL child processes after timeouts.
