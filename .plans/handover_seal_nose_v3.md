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
- [ ] **Phase 2:** 5 lamella families, `Macro/` 2-fluid porous-media solver, `FanCurve`, 6–8 V3 calibration slices + Trust Gate (`Spearman ρ ≥ 0.7`).
- [ ] **Phase 3:** Runde A optimization (`Bayes`/ParEGO), random baseline benchmark, `DiverseTopK`, hull previews, visual Sketch-Check.
- [ ] **Phase 4:** Runde B spatial-freedom optimization (`Pymoo`/`BoTorch`), Top-6 CFD validation + recalibration, gentle O8 `FieldFeedback`.
- [ ] **Phase 5:** Mesh pilot (23 GiB RAM check), 3a core CHT (3 finalists + `plates_y` @ 2 flow rates), 3b full-part CHT (winner).
- [ ] **Phase 6:** Hi-res export (`render/`, `print/`, `coupons/`), watertightness, STL-measured dimensions, direct STL renders + macros.
- [ ] **Phase 7:** Docs (`README.md`, `design_summary.md`, `parts_list.md`, `PRINT_AND_ASSEMBLY.md`, `HULL_STYLE.md`), V2 cleanup, full test suite, final push.

## 4. Risks & Watchdog Notes
- 23 GiB RAM cap for OpenFOAM CHT → mandatory mesh-only pilot before Phase 5 3a/3b.
- Keep `src/FluidForge/` strictly untouched (verified via `git diff src/FluidForge/`).
- Clean up OpenFOAM processor/timestep raw data immediately after metric extraction; kill any orphaned WSL child processes after timeouts.
