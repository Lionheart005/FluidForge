# Future Improvements & Contributor Backlog

This document tracks known post-release improvement opportunities across FluidForge's geometry, optimization, CFD, operations, and multi-physics subsystems. Every item is scoped so external contributors can locate the relevant code quickly and propose focused pull requests.

> **Wave 1 Status:** Items **1.1–4.1** have been implemented locally in 8 atomic commits (`9d3cf2a..db05a43`, `1374/1374` local unit tests + PicoGK suites passing). **Linux server validation** (OpenFOAM v2506 benchmarks and `opt-py`/BoTorch `Category=PythonOpt` tests) is currently **untested / pending** because `BIC_12` was shut down during university lab use; server verification is scheduled for evening (see [`wave1_execution_status.md`](wave1_execution_status.md)).

---

## 1. Vascular Geometry & Routing

### 1.1 Thick-Branch Junction Seam Defect *(Implemented locally — `9d3cf2a`; OpenFOAM layer-coverage benefit untested on server)*
- **Area:** Vascular Geometry / Voxelization
- **Effort / Difficulty:** Medium
- **Current Behavior & Why It Matters:** At sharp branching angles on thick branches, the rotation-minimizing frame (RMF) end-cap planes swept along incident edges can leave a small geometric step/seam at the junction, exposing part of the inscribed anti-pinhole core sphere underneath. The resulting mesh remains watertight (no open hole), but the visible step edges degrade surface smoothness and can trigger local mesh-layer drops in `snappyHexMesh`.
- **Where to Start:** [`src/FluidForge/Kernels/PicoGk/InternalFlow/VascularVoxelBuilder.cs`](../src/FluidForge/Kernels/PicoGk/InternalFlow/VascularVoxelBuilder.cs) — edge sweep and inscribed anti-pinhole core sphere logic (around lines 106–159).
- **Proposed Approach:** Extend or taper edge sweeps past the junction center into the core sphere (or apply a smooth union / fillet kernel over the local junction neighborhood) and add a regression geometry test covering thick branches meeting at acute angles.
- **Detailed Plan:** [`plan_backlog_vascular_and_solid_kernel.md`](plan_backlog_vascular_and_solid_kernel.md#1-item-11--thick-branch-junction-seam-defect) (also includes the new reusable **PicoGK Printable-Solid Kernel**).

### 1.2 1D Hydraulic Network $\Delta P$ Calibration *(Implemented locally — `836d9e0`; live OpenFOAM reference cross-check untested on server)*
- **Area:** Vascular Physics / Reduced-Order Modeling
- **Effort / Difficulty:** Medium
- **Current Behavior & Why It Matters:** The 1D hydraulic network model currently overestimates absolute pressure drop on branched 3D trees by roughly a factor of 2x compared to 3D RANS CFD. While it is already effective as a fast ranking surrogate, accurate absolute $\Delta P$ predictions would strengthen multi-fidelity screening and pre-CFD sanity checks.
- **Where to Start:** [`src/FluidForge/Kernels/Vascular/VascularHydraulics1D.cs`](../src/FluidForge/Kernels/Vascular/VascularHydraulics1D.cs) and [`tests/FluidForge.Tests/VascularKernelTests.cs`](../tests/FluidForge.Tests/VascularKernelTests.cs).
- **Proposed Approach:** Audit friction-factor correlations, bend/junction minor-loss coefficients ($K$-factors), and effective hydraulic diameter transitions at bifurcations against existing 3D OpenFOAM reference runs, and calibrate the loss model without overfitting to a single geometry.
- **Detailed Plan:** [`plan_backlog_vascular_and_solid_kernel.md`](plan_backlog_vascular_and_solid_kernel.md#2-item-12--1d-hydraulic-network-delta-p-calibration).

---

## 2. Optimization & Surrogate Modeling

### 2.1 Configurable BoTorch Initialization Phase & Budget Warning *(Implemented locally — `5886750`; `PythonOpt` server test untested)*
- **Area:** Optimization / Python Worker
- **Effort / Difficulty:** Low
- **Current Behavior & Why It Matters:** In `botorch_worker.py`, the Sobol initialization requirement (`min_init = max(2 * d, 4)`) counts only feasible evaluations with valid objectives, while the overall evaluation budget (`MaxIterations * VariantsPerIteration`) keeps advancing on failed variants. If a user configures a small budget on a high-dimensional problem, the run may spend nearly its entire budget in initialization without warning.
- **Where to Start:** [`scripts/optimizers/botorch_worker.py`](../scripts/optimizers/botorch_worker.py) and [`src/FluidForge/Core/Pipeline/WorkflowController.cs`](../src/FluidForge/Core/Pipeline/WorkflowController.cs).
- **Proposed Approach:** Make `min_init` configurable via optimizer settings, emit a clear startup warning when `MaxIterations * VariantsPerIteration` is close to or smaller than the required initialization count, and log explicitly when the optimizer transitions from initialization to surrogate-guided search.
- **Detailed Plan:** [`plan_backlog_optimization.md`](plan_backlog_optimization.md#1-item-21--configurable-botorch-initialization-phase--budget-warning).

### 2.2 Failure-Aware BoTorch Surrogate Modeling *(Implemented locally — `5886750`; `PythonOpt` server test untested)*
- **Area:** Optimization / Surrogate Modeling
- **Effort / Difficulty:** Medium–High
- **Current Behavior & Why It Matters:** `botorch_worker.py` currently skips `Failed` and `Disqualified` evaluations (such as mesh boundary-layer coverage failures or solver drift failures) when fitting its Gaussian Process surrogates, learning only explicit geometry pre-constraints. As a result, the optimizer can repeatedly propose candidates in regions prone to meshing or convergence failures.
- **Where to Start:** [`scripts/optimizers/botorch_worker.py`](../scripts/optimizers/botorch_worker.py).
- **Proposed Approach:** Model non-geometry failures as an explicit binary (0/1) GP feasibility constraint (e.g., probability of feasibility weighting in acquisition), separating deterministic/structural mesh failures from noisy solver-drift failures so transient noise does not permanently blacklist promising regions.
- **Detailed Plan:** [`plan_backlog_optimization.md`](plan_backlog_optimization.md#2-item-22--failure-aware-botorch-surrogate-modeling).

### 2.3 Multi-Objective Acquisition in Built-In C# Bayesian Optimizer *(Implemented & locally verified — `28f85fa`)*
- **Area:** Optimization / Core C# Algorithm
- **Effort / Difficulty:** High
- **Current Behavior & Why It Matters:** The zero-dependency built-in C# Bayesian optimizer (`BayesOptimizationAlgorithm`) currently optimizes only scalar `Fitness`. On multi-objective problems — both when running without Python and when acting as a fallback if `BoTorch` times out — scalarization biases the search heavily toward whichever term dominates the composite score instead of exploring the full Pareto front.
- **Where to Start:** [`src/FluidForge/Core/Algorithms/BayesOptimizationAlgorithm.cs`](../src/FluidForge/Core/Algorithms/BayesOptimizationAlgorithm.cs).
- **Proposed Approach:** Implement native multi-objective acquisition (batch-stratified **ParEGO** with randomized augmented Chebyshev scalarization across per-objective GPs, with an extensible hook for exact 2D-EHVI) so both the standalone C# optimizer and the fallback path preserve true Pareto exploration.
- **Detailed Plan:** [`plan_backlog_optimization.md`](plan_backlog_optimization.md#3-item-23--multi-objective-acquisition-in-built-in-c-bayesian-optimizer-parego).

---

## 3. CFD Meshing, Convergence & Physics

### 3.1 `snappyHexMesh` Boundary-Layer Coverage & $y^+_{P95}$ on Narrow Internal Channels *(Controls & retry ladder implemented locally — `6283b26`; server A/B sweep untested)*
- **Area:** CFD Meshing (OpenFOAM)
- **Effort / Difficulty:** Medium–High
- **Current Behavior & Why It Matters:** On narrow internal channels and tight bifurcation fillets, `snappyHexMesh` can drop slightly below the 85% boundary-layer coverage gate (typically 78–84.5%) and exhibit localized $y^+_{P95} > 90$ spikes even when the median $y^+ \approx 30$ is right on target. Weakening quality gates is not acceptable; the underlying layer inflation needs to be more robust.
- **Where to Start:** [`src/FluidForge/Solvers/OpenFoam/OpenFoamSnappyMesher.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamSnappyMesher.cs) and [`src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs).
- **Proposed Approach:** Investigate feature-angle handling, `minThickness` / `minMedialAxisAngle`, local surface refinement near tight junctions, and `addLayersControls` parameters to raise coverage above 85% and tighten $y^+_{P95}$ without inflating total cell counts excessively.
- **Detailed Plan:** [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md#1-item-31--snappyhexmesh-boundary-layer-coverage--y_p95-on-narrow-internal-channels).

### 3.2 Minimum Iteration / Multi-Period Safeguard for `UnsteadyStationary` *(Implemented locally — `76f8880`; live OpenFOAM test untested on server)*
- **Area:** CFD Convergence Detection (OpenFOAM)
- **Effort / Difficulty:** Low–Medium
- **Current Behavior & Why It Matters:** `OpenFoamConvergenceJudge` and `OpenFoamSimpleSolver` can currently accept `UnsteadyStationary` after a single 1,000-iteration block (averaging over a 20% trailing window = 200 iterations). When a flow exhibits low-frequency oscillations (~250–300 iteration period), a 200-iteration window can capture mostly a trough or crest and introduce significant bias into the reported pressure drop, misleading the optimizer.
- **Where to Start:** [`src/FluidForge/Solvers/OpenFoam/OpenFoamConvergenceJudge.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamConvergenceJudge.cs) and [`src/FluidForge/Solvers/OpenFoam/OpenFoamSimpleSolver.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamSimpleSolver.cs).
- **Proposed Approach:** Require at least 2,000 iterations — or at least 2–3 detected full oscillation periods (or an averaging window of 400–600 iterations) — before accepting `UnsteadyStationary` convergence.
- **Detailed Plan:** [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md#2-item-32--minimum-iteration--multi-period-safeguard-for-unsteadystationary).

### 3.3 Alternative Flow-Distribution Objective (`Cv` vs. Range-Based `FlowImbalance`) *(Implemented locally — `76f8880`; live OpenFOAM test untested on server)*
- **Area:** CFD Post-Processing & Objectives
- **Effort / Difficulty:** Low
- **Current Behavior & Why It Matters:** The current range-based `FlowImbalance` metric (`(max - min) / mean` across outlets) depends solely on the two most extreme outlets, making it relatively sensitive to mesh noise compared to the coefficient of variation (`Cv = std / mean`).
- **Where to Start:** [`src/FluidForge/Solvers/OpenFoam/OpenFoamPostProcessor.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamPostProcessor.cs) and project objective definitions.
- **Proposed Approach:** Expose `FlowDistributionCv` alongside `FlowImbalance` as a first-class post-processed metric and evaluate its noise floor and Pareto-front behavior across multi-outlet benchmarks (never switching mid-run).
- **Detailed Plan:** [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md#3-item-33--flowdistributioncv-first-class-objective-metric).

### 3.4 Parallel `snappyHexMesh` Cell-Count Non-Determinism *(Controls implemented locally — `6283b26`; 5× server repeatability benchmark untested)*
- **Area:** CFD Meshing / Reproducibility
- **Effort / Difficulty:** Medium
- **Current Behavior & Why It Matters:** Byte-identical input STLs and identical OpenFOAM configurations can produce slight cell-count variations (~0.005%) across repeated parallel `snappyHexMesh` runs. While small, this adds a baseline noise floor to tight A/B comparisons.
- **Where to Start:** [`src/FluidForge/Solvers/OpenFoam/OpenFoamSnappyMesher.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamSnappyMesher.cs) and [`src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamCaseGenerator.cs).
- **Proposed Approach:** Investigate deterministic decomposition methods (`scotch` vs. `hierarchical`/`simple`), MPI reduction ordering, and `snappyHexMesh` parallel processor-boundary snapping options to quantify or eliminate the variance.
- **Detailed Plan:** [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md#4-item-34--parallel-snappyhexmesh-cell-count-non-determinism).

---

## 4. Operations & Storage

### 4.1 Built-In Lossless Result Compaction *(Implemented locally — `db05a43`; live OpenFOAM server E2E run untested)*
- **Area:** Storage / Post-Evaluation Housekeeping
- **Effort / Difficulty:** Medium
- **Current Behavior & Why It Matters:** Full 3D OpenFOAM evaluations consume roughly 1.3 GB per variant, with about half duplicated in `processor*` directories after reconstruction. A 100-variant campaign therefore requires ~115–130 GB of disk space unless compacted externally.
- **Where to Start:** [`src/FluidForge/Solvers/OpenFoam/OpenFoamSimpleSolver.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamSimpleSolver.cs), [`src/FluidForge/Core/Pipeline/WorkflowController.cs`](../src/FluidForge/Core/Pipeline/WorkflowController.cs), and [`src/FluidForge/Core/Logging/OutputConventions.cs`](../src/FluidForge/Core/Logging/OutputConventions.cs).
- **Proposed Approach:** Add an opt-in post-evaluation compaction mode (`DeleteProcessors` / `CompactVtkArchive`) plus a **Lifecycle-Aware Workflow Janitor** that prunes heavy solver folders of dominated/rejected variants (retaining all CSV/journal/config reproducibility data and Pareto/Top-K winners, while strictly pinning artifacts still required by downstream stages or FEM/SIMP steps).
- **Detailed Plan:** [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md#5-item-41--lifecycle-aware-workflow-janitor-compaction--safe-pruning).

---

## 5. Multi-Simulation & Multi-Physics per Variant

### 5.1 Multi-Case CFD & CFD+FEM Orchestration per Variant
- **Area:** Core Pipeline / Multi-Physics Configuration
- **Effort / Difficulty:** Medium–High
- **Current Behavior & Why It Matters:** FluidForge's core pipeline **already supports sequential `SolverStage[]` execution** per variant and reuses identical meshers across stages. However, project-level configuration currently focuses on single-case CFD runs. Real engineering designs often require evaluating the same geometry under multiple operating points (e.g., forward and reverse flow directions, low/high Reynolds regimes) or coupled multi-physics stages (e.g., `["Cfd", "Fem"]`).
- **Where to Start:** [`src/FluidForge/Core/Models/SolverStage.cs`](../src/FluidForge/Core/Models/SolverStage.cs) and [`src/FluidForge/Core/Pipeline/WorkflowController.cs`](../src/FluidForge/Core/Pipeline/WorkflowController.cs).
- **Proposed Approach:**
  1. Expose declarative multi-case / multi-stage configuration in `simulation.json` (allowing per-stage boundary conditions, operating points, or solver types).
  2. Prefix and merge per-stage metrics cleanly into `ModelRecord` (e.g., `Forward_PressureDropPa`, `Reverse_PressureDropPa`, `Fem_MaxVonMisesMPa`) so objectives, constraints, CSV logs, and optimizers can reference them seamlessly.
  3. Add a reference multi-stage project and integration test demonstrating two-case CFD (or CFD + FEM) on a shared geometry.
- **Detailed Plans:**
  - Two-Level Modular Pipeline (Level 1 in-variant `StagePipeline` + Level 2 cross-loop `WorkflowGraph` via `workflow.json`): [`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md)
  - Phase 5 Structural FEM (`CalculiX`) & Overhang-Free Topology Optimization (`VoxelSimpLangelaar` + Scenarios A & B): [`plan_fem_and_topology_optimization.md`](plan_fem_and_topology_optimization.md)
