# Detailed Implementation Plan: OpenFOAM Meshing, Convergence, Metrics & Lifecycle-Aware Storage Janitor

> **Scope:** Implements [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) Items **3.1**, **3.2**, **3.3**, **3.4**, and **4.1**, plus a **Lifecycle-Aware Workflow Janitor** that incrementally compacts or prunes heavy solver artifacts for dominated/rejected variants while preserving full reproducibility metadata (`results.csv`, `run-journal.jsonl`, `effective-config.json`, `source_snapshot/`) and **strictly protecting artifacts still needed by later stages or downstream workflow steps (e.g., FEM / SIMP)**.  
> **Milestone Position:** Wave 1 (Items 3.1–3.4 can proceed directly, with 3.1 ideally following Item 1.1's junction seam fix) + Wave 2 integration (Item 4.1 + Janitor designed upfront to be multi-stage and multi-step aware).  
> **Implementation Status:** **All code, schemas, docs & local unit tests implemented & green** (`76f8880`, `6283b26`, `db05a43`; `1374/1374` local tests). **Live Linux OpenFOAM server benchmarks (3.1 A/B sweep, 3.4 5× repeatability, 4.1 E2E compaction) are UNTESTED / pending** — `BIC_12` was shut down in the university lab; postponed until evening when a free Linux PC is available (see [`wave1_execution_status.md`](wave1_execution_status.md)).

---

## 1. Item 3.1 — `snappyHexMesh` Boundary-Layer Coverage & $y^+_{P95}$ on Narrow Internal Channels

### 1.1 Problem Diagnosis
Inspection of [`src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs) (lines 1757–1784) and [`OpenFoamSnappyMesher.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamSnappyMesher.cs) (lines 93–133) shows:
- `addLayersControls` currently hardcodes aggressive layer-termination thresholds designed for sharp CAD edges rather than smooth organic internal ducts:
  - `featureAngle 60;` (no `slipFeatureAngle`, causing layers to collapse along curved concave junction fillets and teardrop roof ridges),
  - `minMedialAxisAngle 90;` and `maxThicknessToMedialRatio 0.3;` (causes rapid layer collapse inside narrow channels where opposing walls are close),
  - `nRelaxIter 5;` and no relaxed secondary pass (`nRelaxedIter`), so a single difficult junction face drops layers across an entire neighborhood.
- When coverage falls slightly below the 85% hard gate (78–84.5%), `OpenFoamSnappyMesher` retries via `CoverageRetryRatios = { 0.1f, 0.25f }`, which thickens the first layer globally — sometimes trading coverage for localized $y^+_{P95} > 90$ spikes on narrow high-velocity branches.
- **Hard Rule:** The 85% coverage gate and $y^+$ physical quality thresholds must **never** be weakened.

### 1.2 Target Design & Server Benchmark Protocol
1. **Prerequisite:** Complete Item **1.1** (Thick-Branch Junction Seam Defect in [`plan_backlog_vascular_and_solid_kernel.md`](plan_backlog_vascular_and_solid_kernel.md)) first, so geometric seam steps are removed before tuning mesher controls.
2. **Configurable Organic-Channel Layer Controls (`OpenFoamOptions.cs` & `OpenFoamCaseGenerator.cs`):**
   - Expose curated, optional properties on `OpenFoamOptions` (preserving existing defaults for external bodies while optimizing `Internal3D` defaults after server A/B validation):
     - `LayerFeatureAngleDeg` (default `60` for `External3D`; test `110–130` with `SlipFeatureAngleDeg = 30` for smooth organic `Internal3D` ducts),
     - `MinMedialAxisAngleDeg` (test `90` vs. `120–130` for narrow channels),
     - `MaxThicknessToMedialRatio` (test `0.3` vs. `0.45–0.5` with strict `checkMesh` non-orthogonality/skewness gates unchanged),
     - `LayerRelaxIterations` (`nRelaxIter`, default `5` → test `8`) and optional `nMedialAxisIter 10` + `nRelaxedIter 20` inside `addLayersControls` (standard ESI OpenFOAM `snappyHexMesh` layer-inflation stabilization).
   - **Targeted Junction Refinement Box/Surface Level:** Investigate raising local curvature/gap refinement (`gapLevelIncrement` or `resolveFeatureAngle` + `CellsPerSmallestPort`) on narrow throats so `firstLayerThickness / surfaceCellSize` stays healthy without blowing up global cell count across wide trunks.
3. **Adaptive Layer-Coverage Retry Refinement (`OpenFoamSnappyMesher.cs`):**
   - Before escalating `MinFirstLayerToSurfaceCellRatio` globally (which drives up $y^+_{P95}$), evaluate a finer retry ladder (e.g., `{ 0.06f, 0.10f, 0.18f, 0.25f }`) and record `OpenFoam_LayerRetryStage` in `LastMeshMetrics` for transparent diagnostics.

### 1.3 Work Packages & Files
- [ ] **3.1.A — Baseline Failure Capture (UNTESTED on Linux server — postponed until evening):** Select 5–8 challenging `TwoTierRing` / narrow-channel geometries on a free lab Linux host (`BIC_*`).
- [x] **3.1.B — Parameterized `addLayersControls` & Retry Ladder:** Added 7 layer control properties to `OpenFoamOptions.cs`, emitted in `OpenFoamCaseGenerator.cs`, added finer retry ladder `{0.06, 0.10, 0.18, 0.25}` + `OpenFoam_LayerRetryStage` in `OpenFoamSnappyMesher.cs`, regenerated `schemas/openfoam.schema.json`, updated `docs/config-reference.md`, and added `OpenFoamMeshingControlsTests.cs`. *(Commit `6283b26`)*
- [ ] **3.1.C — Controlled Server A/B Sweep (UNTESTED on Linux server — postponed until evening):** Run the 5–8 benchmark geometries across candidate `addLayersControls` profiles and evaluate layer coverage ($\ge 88\%$), $y^+_{P95} \le 75$, cell count ($\le +15\%$), and `checkMesh` gates.
- [ ] **3.1.D — Preset Default Rollout (pending 3.1.C server results):** Update `Internal3D` preset defaults in `SimulationPresets.cs` only after server A/B validation wins cleanly.

---

## 2. Item 3.2 — Minimum Iteration & Multi-Period Safeguard for `UnsteadyStationary`

### 2.1 Problem Diagnosis
In [`src/FluidForge/Solvers/OpenFoam/OpenFoamConvergenceJudge.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamConvergenceJudge.cs) (lines 227–248) and [`OpenFoamSimpleSolver.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamSimpleSolver.cs) (lines 127–203):
- When `ConvergenceCheckInterval = 1000` (chunked mode), `OpenFoamConvergenceJudge.Judge(...)` checks after the first 1,000 iterations.
- If a metric exhibits a stationary oscillation (vortex shedding / recirculation swirl with period $T \approx 250\text{–}300$ iterations), `BatchStatistics` reports `!trendSignificant`, setting `isUnsteadyStationary = true` and `Converged = true` immediately at `t = 1000` over a 200–300 iteration trailing window — capturing less than a single full oscillation cycle and biasing the reported `TailMean` pressure drop or drag.

### 2.2 Target Design
1. **New Configuration Knobs (`OpenFoamOptions.cs`):**
   - `public int MinUnsteadyIterations { get; set; } = 2000;` — minimum solver iterations required before `UnsteadyStationary` is allowed to trigger early convergence (`0` disables the floor for legacy unit tests).
   - `public float MinUnsteadyPeriods { get; set; } = 2.5f;` — minimum number of estimated full oscillation periods inside the trailing averaging window before accepting `UnsteadyStationary` (with a sensible minimum trailing window length of `400` samples when `UnsteadyStationary` is detected and enough samples exist).
2. **Period Estimator (`ConvergenceStatistics.cs`):**
   - Add a zero-dependency, deterministic helper `EstimateDominantPeriod(IReadOnlyList<float> tail, out int completeCycles)` in [`src/FluidForge/Core/Pipeline/ConvergenceStatistics.cs`](../src/FluidForge/Core/Pipeline/ConvergenceStatistics.cs):
     - Detrend/demean the trailing window,
     - Compute normalized autocorrelation $R(\tau)$ for lags $\tau \in [4, N/2]$ (or mean-crossing half-period analysis as fallback when autocorrelation has no clear positive peak above $0.25$),
     - Return estimated period $\hat{T}$ (in samples/iterations) and `completeCycles = tail.Count / hatT`.
3. **Convergence Judge Guard (`OpenFoamConvergenceJudge.cs`):**
   - When `anyUnsteadyStationary` is detected:
     - Check **both**:
       1. `iterations >= options.MinUnsteadyIterations` (unless `iterations >= options.EndTime`, i.e., budget exhausted — at `EndTime`, report honest status + uncertainty rather than forcing a non-existent chunk), AND
       2. If a periodic cycle is detected ($\hat{T} > 0$), require `tail.Count >= options.MinUnsteadyPeriods * hatT` (and at least `Math.Min(400, iterations / 2)` trailing samples).
     - If the guard is **not yet satisfied**, set `Converged = false` with a clear diagnostic summary (`"Unsteady oscillation detected at t=1000 (< MinUnsteadyIterations 2000 or < 2.5 periods); continuing to extend averaging window"`).
     - In [`OpenFoamSimpleSolver.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamSimpleSolver.cs), chunked execution then naturally advances to the next block (`t = 2000`, `t = 3000`, ...) until the window spans $\ge 2.5$ full periods!
   - When `isUnsteadyStationary` is accepted, recompute the reported trailing-window metrics over the integer-period-aligned or extended window (e.g., $\lfloor N_{\text{cycles}} \rfloor \cdot \hat{T}$ samples) to eliminate phase-truncation bias!

### 2.3 Work Packages & Files
- [x] **3.2.A — Period Estimator:** Implemented `EstimateDominantPeriod` in `ConvergenceStatistics.cs` (with post-zero-crossing ACF guard + mean-crossing fallback). *(Commit `76f8880`)*
- [x] **3.2.B — Judge & Solver Wiring:** Added `MinUnsteadyIterations` & `MinUnsteadyPeriods` to `OpenFoamOptions.cs`, enforced guard + `PeriodAlignedMetrics` in `OpenFoamConvergenceJudge.cs`, wired into `OpenFoamSimpleSolver.cs`. *(Commit `76f8880`)*
- [x] **3.2.C — Tests & Docs:** Added `OpenFoamMetricsAndUnsteadyTests.cs`, regenerated `schemas/openfoam.schema.json`, updated `docs/config-reference.md`. *(Commit `76f8880`)*

---

## 3. Item 3.3 — `FlowDistributionCv` First-Class Objective Metric

### 3.1 Problem Diagnosis
In [`src/FluidForge/Solvers/OpenFoam/OpenFoamPostProcessor.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamPostProcessor.cs) (lines 352–370), `outletFluxes` are already computed for all outlet patches, but only the range-based `FlowImbalance = 100 * (max - min) / mean` is emitted. Because `(max - min)` depends purely on the two extreme outlets, it is substantially noisier than the coefficient of variation `Cv = 100 * std / mean` — and it also differs from `VascularHydraulics1D`, which already computes `FlowImbalanceCv`!

### 3.2 Target Design
1. In `OpenFoamPostProcessor.EvaluateInternalFlow` (right next to `FlowImbalance`, lines 358–370):
   - Compute population standard deviation across `outletFluxes`:
     $$\text{FlowDistributionCv} = 100 \cdot \frac{\sqrt{\frac{1}{N} \sum_{k=1}^{N} (\phi_k - \bar{\phi})^2}}{\max(|\bar{\phi}|,\, 10^{-12})}$$
     (reported in percent, matching `FlowImbalance` units, and `0f` when `outletFluxes.Count < 2`).
   - Emit `metrics["FlowDistributionCv"]` unconditionally alongside `metrics["FlowImbalance"]` (100% backward compatible; existing projects keep using `FlowImbalance`, new/opt-in projects can select `FlowDistributionCv` in `ResultMetrics` and their `IObjectiveEvaluator`).
   - Also build a trailing time series `series["FlowDistributionCv"]` alongside `series["PressureDrop"]` so if a project monitors `FlowDistributionCv` in `ResultMetrics`, `OpenFoamConvergenceJudge` evaluates its convergence drift automatically!
   - Expose `float? FlowDistributionCvPercent` on `OpenFoamPostProcessResult` (optional parameter with default `null` to keep existing constructors compatible).
2. Add a small absolute tolerance default for `FlowDistributionCv` in `MetricTolerance.DefaultAbsolute` (matching `FlowImbalance`, e.g., `0.25f` percentage points).

### 3.3 Work Packages & Files
- [x] **3.3.A — Post-Processor Metric & Series:** Added `FlowDistributionCv` computation and chronological time series in `OpenFoamPostProcessor.cs` and default tolerance `0.25f` in `MetricTolerance.cs`. *(Commit `76f8880`)*
- [x] **3.3.B — Unit Tests & Docs:** Added analytical unit tests in `OpenFoamMetricsAndUnsteadyTests.cs` and updated `docs/config-reference.md`. *(Commit `76f8880`)*

---

## 4. Item 3.4 — Parallel `snappyHexMesh` Cell-Count Non-Determinism

### 4.1 Problem Diagnosis
In [`OpenFoamCaseGenerator.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs) (line 1849), `WriteDecomposeParDict` hardcodes `method scotch;`. Repeated parallel `snappyHexMesh` runs on byte-identical STLs produce ~0.005% cell-count variations due to non-deterministic graph partitioning / MPI face-snapping order across processor patch boundaries.

### 4.2 Target Design
1. **Configurable Decomposition Method (`OpenFoamOptions.cs` & `OpenFoamCaseGenerator.cs`):**
   - Add `public string DecompositionMethod { get; set; } = "scotch";` supporting `"scotch"`, `"hierarchical"`, `"simple"`, and `"kahip"` (with automatic factorized `n (nx ny nz)` calculation from `mpiCores` and geometry bounding-box aspect ratio when `"hierarchical"` or `"simple"` is selected!).
   - Add `public bool SerialSnappyMeshing { get; set; } = false;` (optional strict-determinism mode for A/B benchmarks: runs `snappyHexMesh` serially on 1 core while still running `simpleFoam` in parallel on `MpiCores`, completely eliminating processor-boundary snapping differences).
2. **Server Variance Benchmark:**
   - Run 5 identical repeats of a representative 3D internal case (`PipeBend90` and a `TwoTierRing` candidate) on the Linux server across three modes:
     1. `scotch` parallel (baseline),
     2. `hierarchical` parallel (deterministic processor cuts),
     3. `SerialSnappyMeshing = true` (zero processor cuts during meshing).
   - Measure cell-count variance, $\Delta P$ variance, and wall-clock meshing time penalty.
   - Document the measured trade-off in [`docs/config-reference.md`](../docs/config-reference.md) and keep the fastest deterministic option easy to toggle for tight A/B studies (or default if overhead is negligible).

### 4.3 Work Packages & Files
- [x] **3.4.A — Decomposition Factorizer & Options:** Added `DecompositionMethod` & `SerialSnappyMeshing` to `OpenFoamOptions.cs`, implemented aspect-ratio-aware `FactorizeSubdomains` in `OpenFoamCaseGenerator.cs`, wired `SerialSnappyMeshing` in `OpenFoamSnappyMesher.cs`. *(Commit `6283b26`)*
- [x] **3.4.B (Local) — Unit Tests, Schema & Docs:** Added `OpenFoamMeshingControlsTests.cs`, regenerated `schemas/openfoam.schema.json`, updated `docs/config-reference.md`. *(Commit `6283b26`)*
- [ ] **3.4.B (Server) — 5× Repeatability Study (UNTESTED on Linux server — postponed until evening):** Run 5× `scotch` vs. `hierarchical` vs. `SerialSnappyMeshing` benchmark on a free lab Linux host (`BIC_*`).

---

## 5. Item 4.1 + Lifecycle-Aware Workflow Janitor (Compaction & Safe Pruning)

### 5.1 Vision & Requirements
A full 3D OpenFOAM evaluation uses ~1.3 GB per variant (~130 GB for a 100-variant run). We need **two complementary, composable storage mechanisms** that work seamlessly across single-loop runs AND multi-step workflows (CFD → Solid → SIMP → FEM):

1. **Per-Variant Compaction (`StorageConfig.CompactionMode`):** Shrinks a completed variant's solver directory without losing visual/scientific inspectability:
   - **`"Off"`** *(default for backward compatibility)*: Keeps all files untouched.
   - **`"DeleteProcessors"`** *(recommended lightweight opt-in — ~50% savings)*: After verifying that `reconstructPar -latestTime` produced a valid reconstructed latest time directory and `postProcessing/` metrics were parsed cleanly, removes `processor*` and intermediate time directories (keeping `0/`, `constant/`, `system/`, `postProcessing/`, `case.foam`, and latest reconstructed time). ParaView opens `case.foam` natively with zero format conversion!
   - **`"CompactVtkArchive"`** *(maximum lossless archival — ~85–95% savings)*: Exports binary/compressed VTK/VTU (`foamToVTK -latestTime -useTimeName` or compressed `.tar.zst`/`.zip` archive of the reconstructed case), verifies non-empty archive integrity (checksum / readable header check), and **only after verification succeeds** deletes `processor*`, raw `polyMesh`, and raw OpenFOAM time folders while updating `record.Artifacts["OpenFoamArchive"]`.
2. **Lifecycle-Aware Workflow Janitor (`StorageConfig.RetentionPolicy` — Pruning Non-Selected Variants):**
   - **Core Principle ("Parameters & Reproducibility Forever, Heavy Meshes Only for Winners"):**
     - **NEVER deleted:** `results.csv`, `run-journal.jsonl`, `effective-config.json`, `run-info.json`, `source_snapshot/`, `analysis/` (Pareto/optimizer exchange JSONs, calibration reports, plots), `error_logs/`, and lightweight STLs (optional configurable `KeepAllStls`, default `true` since STLs are only ~1–5 MB and let you inspect every geometry immediately). Any pruned variant remains 100% reproducible on demand via `--eval-once` / `--recheck`!
     - **Pruned (heavy directories: `OpenFoamCase_*`, `GmshMesh_*`, `Su2_*`, `FemCase_*`, raw `.vtu` volumes):** Deleted for variants that are **not** protected by the retention set.
   - **Retention Policies (`StorageConfig.KeepHeavyArtifacts`):**
     - `"All"` *(default)*: Keep heavy solver folders for every variant (still honors `CompactionMode`).
     - `"ParetoAndTopK"`: Keep heavy artifacts for **all non-dominated Pareto-front variants** PLUS the **Top-K scalar-fitness champions** (configurable `KeepTopK = 5`, plus an optional safety buffer `MidRunBufferTopK = 10` during live optimization).
     - `"ChampionOnly"`: Keep only the overall champion (plus verified fine-reference runs).
     - `"None"`: Keep only lightweight metrics/STLs/journal; prune all heavy solver directories once evaluated.
   - **Execution Timing (`StorageConfig.JanitorSchedule`):**
     - `"PostWorkflow"` (runs once at the end of a workflow/run),
     - `"EachIteration"` (incremental mid-run janitor: after each iteration finishes and Pareto/Top-K rankings are updated, immediately prunes clearly dominated / failed variants so disk space stays **strictly bounded $O(K)$** even on 200-variant campaigns!).

### 5.2 Critical Safety Rule: Dependency-Aware Artifact Pinning
To guarantee the Janitor **never** deletes a mesh, STL, or field file that is still needed by a later stage or a downstream workflow step (e.g., FEM needing CFD surface pressure or Top-3 candidates entering a Solid/SIMP step):

1. **In-Variant Barrier:** Neither Compaction nor Janitor ever touches a variant's files *inside* an individual `ISimulationSolver.Solve(...)` call. Both run strictly through a **Post-Variant / Post-Iteration Hook** in [`WorkflowController.cs`](../src/FluidForge/Core/Pipeline/WorkflowController.cs) *after* all `SolverStage[]` of that variant have finished (so Stage 2 can freely reuse Stage 1's mesh or read Stage 1's pressure field!).
2. **Cross-Step Pin Registry (`IArtifactPinRegistry` / `ArtifactJanitor`):**
   - Every downstream `WorkflowStep` in [`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md) declares what artifact types it requires from upstream candidates (e.g., `["geometry.fluid", "field.CfdForward.surface_pressure"]`) and how many candidates its upstream `SelectStep` may pick (`MaxSelectCount`, e.g., `TopK = 3`).
   - While an upstream `OptimizeStep` is running, the Janitor automatically sets its minimum protected set to `Union(LiveParetoFront, TopK(max(KeepTopK, DownstreamRequiredK + SafetyMargin)))` and **pins** all required artifact keys for those candidates!
   - Once the downstream `SelectStep` locks in its chosen candidates (e.g., the 3 winners), all non-selected candidates are unpinned and eligible for pruning, while the 3 winners remain pinned until the final downstream step (`EvaluateStep` / Validation FEM) completes!
3. **Standalone CLI Command (`--compact` / `--prune`):**
   - Allow users to run the exact same Janitor manually on any existing `results/<Project>/` folder without re-running simulations, including a `--dry-run` preview listing exact directories and GB to be reclaimed.

### 5.3 Configuration Schema (`SimulationConfig.Storage`)
```json
"Storage": {
  "CompactionMode": "DeleteProcessors",     // "Off" | "DeleteProcessors" | "CompactVtkArchive"
  "KeepHeavyArtifacts": "ParetoAndTopK",    // "All" | "ParetoAndTopK" | "ChampionOnly" | "None"
  "KeepTopK": 5,
  "KeepAllStls": true,
  "JanitorSchedule": "EachIteration",       // "Off" | "EachIteration" | "PostWorkflow"
  "VerifyArchiveBeforeDelete": true
}
```
*(All defaults remain non-destructive `"Off"` / `"All"` when `Storage` is omitted so existing behavior is 100% unchanged!)*

### 5.4 Work Packages & Files
- [x] **4.1.A — Core Interfaces & Policy Model:** Added `StorageConfig` in `SimulationConfig.cs` and solver-agnostic `ArtifactJanitor.cs` (`ISolverArtifactCompactor`, `IArtifactPinRegistry`, `ArtifactPinRegistry`). *(Commit `db05a43`)*
- [x] **4.1.B — OpenFOAM Compactor:** Implemented `OpenFoamArtifactCompactor.cs` (`DeleteProcessors` with `latestReconstructedTime >= latestProcessorTime` guard, `CompactVtkArchive` with ZIP verification before delete) and wired into `OpenFoamSimpleSolver.cs`. *(Commit `db05a43`)*
- [x] **4.1.C — WorkflowController & CLI Integration:** Wired post-all-`SolverStage[]` compaction barrier and `EachIteration`/`PostWorkflow` janitor hooks in `WorkflowController.cs`, plus `--compact`, `--prune`, `--dry-run` in `CliArguments.cs`, `InfoCommands.cs`, `Program.cs`. *(Commit `db05a43`)*
- [x] **4.1.D — Tests & Docs:** Added `ArtifactJanitorTests.cs` (6 tests), regenerated `schemas/simulation.schema.json`, updated `docs/config-reference.md`. *(Commit `db05a43`)*

---

## 6. Verification Checklist
- [x] `dotnet build FluidForge.sln` and local unit tests (`1374/1374`) pass cleanly.
- [x] `ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests` pass.
- [ ] **Linux server benchmarks (UNTESTED — postponed until evening):** Verify Items 3.1 (layer coverage $\ge 85\%$ & tighter $y^+_{P95}$), 3.4 (quantified/eliminated parallel cell-count variance), and live 4.1 `DeleteProcessors` + `EachIteration` Janitor run on a free lab Linux host (`BIC_*`).
