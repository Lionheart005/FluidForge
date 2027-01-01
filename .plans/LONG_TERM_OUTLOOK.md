# FluidForge — Long-Term Strategic Outlook & Technical Direction

> **Date:** 2026-12-19 (baseline: `main` @ `5c428f1`, Phases 1–6 complete & merged)  
> **Source Analysis Evaluated:** [`fluidforge_modern_cfd_fem_solver_strategy.md`](fluidforge_modern_cfd_fem_solver_strategy.md)  
> **Status:** Active long-term architectural & roadmap direction (Phases 8–10, following [Phase 7](plan_heat_exchanger_fin_kernel.md), [Phase 7.5](plan_phase7_5_consolidation_and_ux.md) / [FEM Track](plan_phase7_5_fem_improvements.md), Phase 7.6 FEM/Grower showcase, and Phase 7.7 clean `main` release).

---

## 1. Strategic Positioning & Core Identity

FluidForge is a **lean, problem-agnostic, strictly deterministic computational engineering platform** built on the **"Agent-Authored, Deterministically Verified"** paradigm:

1. **Zero-LLM Deterministic Engine (`src/FluidForge/`):**
   - Every geometry build, mesh quality check, CFD/FEM/thermal solve, optimizer update, inspection render, and pass/fail gate is 100% deterministic and free of embedded LLMs.
   - **`StandardFine` is the binding production default** (`ResultGrade: Final`). Fast screening methods (coarse meshes, GPU-LBM, or future surrogates) always carry `ResultGrade: Exploration` and must pass deterministic `StandardFine` + Bouncer verification before a design counts as an engineering result.
2. **Native Agent-Driven Design Iteration (No Separate "LLM Code Evolution" Phase):**
   - With Phase 6 ([`plan_control_room_and_agent_harness.md`](.oldOrNotPursued/plan_control_room_and_agent_harness.md)) merged to `main`, FluidForge is already designed around working directly with external workspace coding agents (Claude Code, Codex, Cursor, Antigravity, …).
   - External agents already author, diagnose (`diagnose.json`, Engineering Inspection Sheets), and iteratively evolve project geometry, topology, and configs inside `src/projects/<Name>/`, while the independent TypeScript Control Room (`studio/`) audits Core Integrity, Preset Overrides, and Specification Versions (`SpecVersion`).
   - Consequently, the former **Phase 8 ("Autonomous Outer-Loop LLM Code Evolution")** has been **retired and archived** ([`.oldOrNotPursued/phase5_llm_code_evolution.md`](.oldOrNotPursued/phase5_llm_code_evolution.md)). Future effort goes into **physics, solver fidelity, multi-fidelity efficiency, and reusable geometry kernels** — not building a redundant autonomous LLM wrapper.
3. **Problem-Open Across Engineering Domains:**
   - `src/FluidForge/Core/` remains strictly domain-neutral (guarded by `ArchitectureBoundaryTests`).
   - Concrete domains live in reusable kernels and isolated projects under `src/projects/<Name>/`:
     - **Internal fluidics & organic manifolds** (`PicoGK`, `LEAP71_ShapeKernel`, `Kernels.Vascular`, `OpenFOAM`),
     - **External 2D/3D aerodynamics & hydrodynamics** (`Planar2D`, `PicoGK`, `Gmsh`, `SU2` / `OpenFOAM`),
     - **Structural mechanics & AM topology optimization** (`CalculiX`, `Gmsh C3D10`, `VoxelSimpLangelaar`, 1-way CFD→FEM),
     - **Thermal / heat exchangers** (Phase 7: `Kernels.PicoGk.HeatExchanger`, OpenFOAM convection & CHT),
     - **Organic structures & architectural shells** (wind loads, static/buckling/modal checks, topology optimization — enabled natively as projects once shell elements and optional GPU screening mature).
4. **Lean, Open Source, Realistic Hardware:**
   - Runs natively without root/Docker on restricted university CPU servers (`setup_server.sh`) as a permanent first-class target.
   - GPU-accelerated solvers, container workers, and ML surrogates are strictly **optional external workers** behind clean CLI/JSON contracts — never mandatory dependencies of Core.

---

## 2. Critical Assessment of `fluidforge_modern_cfd_fem_solver_strategy.md`

The source strategy document was drafted against an earlier commit (`b3925d8`, prior to Phases 5.1–5.3 and Phase 6). Evaluating every proposal against the **actual `main` codebase (`5c428f1`)** and FluidForge's binding rules yields four clear buckets:

### 2.1 Already Implemented (No Rebuild Needed)

| Proposal in Strategy Analysis | Actual Status in FluidForge (`5c428f1`) | Remaining Real Gap |
| :--- | :--- | :--- |
| **`CalculiX` structural FEM** (static, buckling, modal, pressure loads) | **Done (Phases 5–5.3):** `CalculiX` + `Gmsh C3D10`, problem-independent FEM presets, 39-run literature suite, multi-load cases, centrifugal, orthotropic FDM, `*BUCKLE`, `*FREQUENCY`, PaStiX/PARDISO probing, 1-way CFD→FEM wall-pressure mapping (`SurfacePressureField`). | Thin-wall **shell elements (`S6`/`S8R`)** and **1-way thermal→structural coupling** (after Phase 7). |
| **3D AM Topology Optimization** | **Done (Phases 5 & 5.1–5.2):** `VoxelSimpLangelaar` (Langelaar 45° overhang filter, multi-load cases, exact adjoint) + `SimpReconstructionTransformer` + QEM surface remeshing + live `CalculiX` validation. | Optional GPU/higher-resolution or thermo-elastic topo-opt only if concretely needed later. |
| **Uncertainty & Fidelity fields on evaluations** | **Done:** `MetricUncertainty` (`Uncertainty_<Metric>` relative 1σ used as per-point GP noise) and `ModelRecord.FidelityLevel` + `FidelityLevels` already exist in `Core/Models/`. | Add **`WallTimeSeconds`** (and optional `ComputeProfile`) as first-class cost metadata; extend `FidelityLevels` labels when new workers arrive. |
| **Multi-Fidelity `BoTorch` foundation** | **Partially Done:** `TwoStageFilter`, `MultiFidelitySelector` (with rank-reversal warnings), `ExternalOptimizerRequest.MultiFidelity`, and single-objective `SingleTaskMultiFidelityGP` in `botorch_worker.py` already exist. | **Cost-aware fidelity selection** (`WallTimeSeconds` in protocol, honoring `ExternalCandidate.Fidelity` in `ExternalProcessOptimizer`, multi-objective MF-BO, and Linux `opt-py` verification). |
| **Typed artifact passing in `ModelRecord.Artifacts` / `GeometryResult`** | **Done (Phase 4.7 & 5.3):** `NamedGeometries` (`geometry.fluid`, `geometry.solid`), `BoundaryZones`, and `ModelRecord.Artifacts` (`field.cfd.wall_pressure`) exist. | Canonical keys and direct PicoGK export for **voxel/SDF fields** (`.npz`/`.vdb`) and **volume/surface fields** (`VTK`/`VTU`). |

### 2.2 Adopted & Prioritized (High Leverage, Fits FluidForge's Philosophy)

1. **Cost-Aware Multi-Fidelity Orchestration (Hardening Existing `BoTorch` Bridge) — *Phase 8*:**
   - Instead of fixed `TwoStageFilter` promotion fractions, pass observed `WallTimeSeconds` per fidelity tier and let BoTorch propose `(parameters, fidelity)` based on information gain per compute minute — while keeping `StandardFine` (`ResultGrade: Final`) mandatory for final champions and Pareto fronts.
2. **First-Class Voxel/SDF Export & Field Artifacts — *Phase 8*:**
   - `PicoGK` lives natively on voxels/SDFs. Exporting compact voxel/SDF grids directly (skipping `Voxel → STL → Re-voxelize`) immediately benefits `VoxelSimpLangelaar`, Phase 7 TPMS/organic fin workflows, future LBM workers, and ML datasets.
3. **Lightweight "ML-Ready by Default" Verified Dataset Manifest — *Phase 8*:**
   - FluidForge already writes `effective-config.json`, `results.csv`, `spec-history.json`, `run-info.json`, and `diagnose.json`. Adding an opt-in, lightweight `dataset_manifest.jsonl` for gate-passed `StandardFine` (+ Bouncer-verified) runs accumulates clean, physically verified training data automatically with near-zero overhead.
4. **Unified Worker Manifest & Optional Container Isolation (Docker / Apptainer) — *Phase 8*:**
   - Standardize the existing `--check` / `--request` / `--response` worker pattern (`botorch_worker.py`, `pymoo_worker.py`, `voxel_simp_langelaar.py`) with a lightweight `worker.manifest.json` (capabilities, artifacts, hardware profile, license).
   - Revive optional Docker/Apptainer worker packaging specifically for isolating GPU/CUDA/JAX/Warp stacks and GPL-licensed external solvers, while keeping native rootless `setup_server.sh` first-class.
5. **GPU-Accelerated Voxel-Native LBM Screening (`Autodesk XLB`, Apache-2.0) — *Phase 9*:**
   - High impact for organic internal channels, TPMS/gyroid heat exchangers (Phase 7), and architectural wind studies where `snappyHexMesh` is the bottleneck.
   - **Strict FluidForge Guardrails:** Strictly optional (GPU required), must pass the same analytical/literature validation suite (Poiseuille, Pipe, Bend, Backstep, Drag, mass balance), and acts strictly as `FidelityLevel: CoarseLbm` (`ResultGrade: Exploration`) feeding into `StandardFine` OpenFOAM/SU2 verification — **never** a replacement for wall-resolved RANS validation at high Reynolds numbers.
6. **`CalculiX` Shell Elements (`S6`/`S8R`) & 1-Way Thermal→Structural Coupling — *Phase 9*:**
   - Closes the biggest real structural gap for thin wings, duct housings, heat-exchanger headers, and organic architectural shells without introducing heavy new solver dependencies.

### 2.3 Scoped / Deferred to Long-Term Horizon (Valuable, But Conditional)

1. **`preCICE` (LGPL) Partitioned Coupling — *Phase 9 (Optional, 2-Way FSI Only)*:**
   - For stiff structures, existing 1-way CFD→FEM (`SurfacePressureField`) is leaner and already verified (< 0.6% force conservation). For CHT, OpenFOAM's native `chtMultiRegionSimpleFoam` (Phase 7c) avoids cross-solver coupling overhead.
   - Adopt `preCICE` **only when genuine strong 2-way FSI** (flexible wings, membranes, aeroelasticity with large deformation) is needed.
2. **Discrete Adjoint Gradients (`SU2_CFD_AD`) — *Phase 10*:**
   - Crucial when moving from 5–25 BO parameters to 50–200+ shape degrees of freedom (airfoil/wing/hull surface optimization).
   - **Important geometric caveat:** `SU2_CFD_AD` outputs surface sensitivities ($\partial J / \partial X_{\text{surface}}$). Mapping these to parameter gradients requires either **FFD boxes** inside SU2 or analytically differentiable geometry (`Planar2D` splines). `PicoGK` voxel/marching-cubes geometry is not analytically differentiable.
   - Add optional `Gradients` to `ExternalOptimizerProtocol` **only when** `SU2_CFD_AD` (or differentiable `XLB`) is actually implemented (YAGNI — no dead protocol fields).
3. **Project-Specific Active-Learning Surrogates (Optional PyTorch/GNN or `NVIDIA PhysicsNeMo` Worker) — *Phase 10*:**
   - Agree strongly with the strategy analysis: **never attempt a "universal CFD foundation model"**; only train compact, part-family-specific surrogates on verified runs with strict uncertainty ($\sigma$) gating and mandatory `StandardFine` verification.
   - **Realism check:** 50–150 3D CFD runs are often sparse for deep 3D field networks (`PhysicsNeMo` FNO/GNN/DoMINO) across changing topologies, whereas GP/feature-based models shine at that sample count. Therefore keep `PhysicsNeMo` (heavy CUDA/≥16 GB GPU stack) strictly as a long-term optional container worker built on Phase 8's dataset manifest.
4. **Differentiable / GPU Topology Optimization (`JAX-FEM` / `FEniCSx`) — *Phase 10 (Perspective)*:**
   - `VoxelSimpLangelaar` (CPU/PyAMG) already delivers overhang-free 3D AM topology optimization. Only introduce `JAX-FEM`/`FEniCSx` when GPU-scale resolution or coupled thermo-elastic / multiphysics topology optimization is concretely needed.

### 2.4 Explicitly Rejected / Kept Out of Core

| Technology / Concept | Decision | Rationale |
| :--- | :--- | :--- |
| **Separate Phase 8 "Autonomous LLM Code Evolution"** | **Retired & Archived** | Superseded by Phase 6 Control Room + Agent Harness; external agents already drive iterative topology/code refinement natively under human-audited deterministic gates. |
| **`DAFoam` (OpenFOAM Discrete Adjoint)** | **Not Pursued (for now)** | Heavy, fragile OpenFOAM-fork + PETSc + pyGeo/IDWarp build dependency conflicts with FluidForge's lean, rootless-friendly philosophy. Revisit only if clean, stable container distribution is justified by demand. |
| **Pure Forward-CFD PINNs** | **Excluded from Core** | Training-fragile and slower than classical solvers for 3D turbulent engineering flows. Only reconsider for future inverse problems assimilating physical test-bench sensor data. |
| **Quantum CFD (QLBM / Carleman) & Tensor-Network CFD** | **Watchlist Only** | Foundational research; impractical on workstation/server hardware for 3D-printable or architectural geometries. `SolverStage` / worker abstraction keeps the door open without bending Core. |
| **Mandatory Docker / Embedded LLMs / Proprietary Solvers** | **Permanently Excluded** | Breaks rootless university servers, deterministic verification, and open-source MIT Core independence. |

---

## 3. Long-Term Milestone Sequence (Post-Phase 6)

```text
  [Done, merged on main] Phases 1–6 (Core, CFD, Vascular v5, Modular Workflow,
                         CalculiX FEM + AM-SIMP + Multiphysics, Control Room & Agent Harness)
                                         |
                                         v
  [Next — Detailed Plan Ready] Phase 7 — Heat-Exchanger Fin Kernel & OpenFOAM Thermal CFD
         -> plan_heat_exchanger_fin_kernel.md
         - 7a: Kernels/PicoGk/HeatExchanger (technical + organic/growing fins & TPMS)
         - 7b: 1-Region OpenFOAM convective thermal CFD + Nu benchmarks + Thermal presets
         - 7c: Multi-region CHT (chtMultiRegionSimpleFoam) + fin-efficiency benchmark
                                         |
                                         v
  [Planned] Phase 7.5 — Core Consolidation, Agent Guardrails, Resource Boundaries, Control Room UX & FEM
         -> plan_phase7_5_consolidation_and_ux.md + plan_phase7_5_fem_improvements.md
         - Unified core integration (Phase 7 + SealNose core fixes)
         - Root AGENTS.md/CLAUDE.md, anti-self-design/shadow-solver guardrails & DesignFreedom (1–5)
         - User-defined total time, RAM & disk limits with hard stop guards + consistent solver timeouts
         - Control Room UX (individual zoomable inspection views, Brief i popovers, _TemplateFem,
           drag-resize, collapsible panels, guided workflow)
         - FEM track: binary VTU/cleanup, native C# AM grower (replacing Python worker), local-sizing presets,
           and independent standalone FEM-AMR work step
                                         |
                                         v
  [Planned] Phase 7.6 — Structural FEM & C# Topology-Optimizer Showcase Project
         -> FUTURE_IMPROVEMENTS.md (§2.6)
         - Build & run a compact structural FEM + native C# AM grower example project (inspiration showcase)
                                         |
                                         v
  [Planned] Phase 7.7 — Clean main Release, Three Showcases, READMEs & .plans/ Cleanup
         -> FUTURE_IMPROVEMENTS.md (§2.7)
         - Cleanly combine all three public showcases on main: TwoTierRing (flagship) + SealNoseHeatExchanger
           + FEM/Grower showcase; reposition README.md, polish docs & clean obsolete .plans/
                                         |
                                         v
  [Short-to-Medium Term] Phase 8 — Modern-Solver Core Foundations & Cost-Aware Multi-Fidelity
         - 8.1: Cost-aware BoTorch Multi-Fidelity (WallTimeSeconds, candidate fidelity routing, MO-MF)
         - 8.2: First-class Voxel/SDF & VTU field artifact contracts (direct PicoGK voxel export)
         - 8.3: "ML-Ready by Default" verified dataset manifest (StandardFine/Bouncer only) + ArtifactJanitor policy
         - 8.4: Unified worker.manifest.json, optional Docker/DevContainer setup & Apptainer worker isolation
                                         |
                                         v
  [Medium Term] Phase 9 — Voxel-Native GPU Screening & Extended Structural Multiphysics
         - 9.1: Optional GPU-LBM Stage-1 worker (Autodesk XLB, Apache-2.0) + benchmark verification suite
         - 9.2: CalculiX shell elements (S6/S8R) + 1-way Thermal->FEM stress coupling (from Phase 7)
         - 9.3: Optional preCICE (LGPL) adapter for strong 2-way FSI (flexible aero/architectural structures)
                                         |
                                         v
  [Long-Term / Perspective] Phase 10 — High-Dim Adjoints & Project-Specific Active-Learning Surrogates
         - 10.1: SU2_CFD_AD discrete adjoint gradients (External2D/External3D FFD) + optional Gradients protocol field
         - 10.2: Project-specific active-learning surrogate worker (uncertainty-gated, StandardFine-verified)
         - 10.3: Optional GPU/multiphysics topology optimization (JAX-FEM / FEniCSx)
```

---

## 4. Detailed Breakdown of Future Phases (Phases 8–10)

### Phase 8 — Modern-Solver Core Foundations & Cost-Aware Multi-Fidelity

**Goal:** Lay the smallest possible, zero-bloat Core abstractions so FluidForge can orchestrate heterogeneous solvers (analytical, coarse CFD, GPU-LBM, RANS, FEM, surrogates) by **cost, fidelity, and uncertainty** — without adding heavy dependencies to `src/FluidForge/Core/`.

- **WP 8.1 — Cost-Aware Multi-Fidelity Orchestration (`Core/` + `scripts/optimizers/botorch_worker.py`):**
  - Add `WallTimeSeconds` (and optional `ComputeProfile`, e.g., `cpu:16` / `gpu:1`) to `ModelRecord` and `ExternalObservation`.
  - Extend `ExternalProcessOptimizer` + `WorkflowController` to honor `ExternalCandidate.Fidelity` returned by `botorch_worker.py` instead of ignoring it in `_batchQueue`.
  - Upgrade `botorch_worker.py` with cost-aware fidelity acquisition (e.g., `qMultiFidelityKnowledgeGradient` or cost-weighted `qLogNEI`) and multi-objective multi-fidelity support, plus live Linux `opt-py` verification.
  - **Binding Rule Preserved:** `ResultGrading` continues to mark any non-`StandardFine` evaluation as `Exploration`; final champions and Pareto fronts require `StandardFine` (`Final`).
- **WP 8.2 — First-Class Voxel/SDF & Field Artifact Contracts (`Core/Models/` + `Kernels/PicoGk/`):**
  - Standardize canonical keys in `OutputConventions` / `ModelRecord.Artifacts` / `GeometryResult.NamedGeometries`:
    - `geometry.sdf` / `geometry.voxels` (`.npz` or OpenVDB `.vdb` with grid origin, voxel pitch, and bounding box),
    - `field.volume.vtu` / `field.surface.vtp` (standard VTK/VTU field exports alongside existing `field.cfd.wall_pressure`).
  - Add direct voxel/SDF export from `PicoGK` (`Voxels`) so `VoxelSimpLangelaar`, future LBM workers, and ML datasets avoid lossy STL roundtrips.
- **WP 8.3 — "ML-Ready by Default" Verified Dataset Manifest (`Core/Logging/` + `ArtifactJanitor`):**
  - Opt-in `dataset_manifest.jsonl` per run (enabled via config) recording only **gate-passed `StandardFine` (and Bouncer-verified)** variants: parameter vector, geometry/SDF artifact paths, `effective-config.json` hash, boundary conditions, physical metrics, `MetricUncertainty`, `WallTimeSeconds`, and field artifact paths.
  - Teach `ArtifactJanitor` to respect dataset-pinned lightweight artifacts (SDF/contour/surface fields) while still pruning heavy OpenFOAM `processor*` directories.
- **WP 8.4 — Unified Worker Manifest & Optional Docker / DevContainer / Apptainer Setup:**
  - Define a minimal `worker.manifest.json` schema (`name`, `kind`, `protocolVersion`, `capabilities`, `inputs`, `outputs`, `hardware`, `license`, `execution`: `native` | `docker` | `apptainer`) covering existing Python workers (`BoTorch`, `pymoo`) and future solver workers.
  - **Mandatory Pre-Implementation Version Check (Before Building Docker Images):** Before implementing the Phase 8 Docker / DevContainer setup, review all external tools and solvers used by FluidForge (`OpenFOAM`, `CalculiX` incl. PaStiX/PARDISO builds, `Gmsh`, `SU2`, `PicoGK` + `LEAP71_ShapeKernel`, `.NET`, `BoTorch` / `pymoo` / Python stack, `MPICH` / `OpenMPI`) to check whether newer or better versions exist that FluidForge should upgrade to first, so the container images pin the updated, benchmark-verified toolchain rather than stale versions.
  - Provide an optional reproducible **Docker / DevContainer workstation setup** (`docker/` + `.devcontainer/devcontainer.json`, deferred from Phase 7.5) packaging the deterministic toolchain (.NET 9, PicoGK + Mesa/Xvfb, OpenFOAM, Gmsh, CalculiX, `opt-py`, optional SU2 profile, optional `studio` service), including an optional hardened profile mounting `src/FluidForge/` and `results/` read-only for agent isolation.
  - Build on the archived container blueprint ([`.oldOrNotPursued/phase5_docker_container.md`](.oldOrNotPursued/phase5_docker_container.md)) for optional worker-specific Docker / **Apptainer** images (especially CUDA/GPU and GPL-isolated solvers), while keeping native rootless `setup_server.sh` permanently supported.

### Phase 9 — Voxel-Native GPU Screening & Extended Structural Multiphysics

**Goal:** Break the 3D meshing bottleneck for complex organic/TPMS geometries via optional GPU-LBM screening, and close the remaining practical structural gaps for thin-walled and thermo-mechanical components.

- **WP 9.1 — Optional GPU-LBM Screening Worker (`Autodesk XLB`, Apache-2.0):**
  - Implement a strictly isolated Python/Container solver worker consuming `geometry.sdf` / `geometry.voxels` + boundary-zone metadata (`BoundaryZoneSpec`) directly from `PicoGK`.
  - Expose as a standard `SolverStage` (`FidelityLevel: CoarseLbm`, `ResultGrade: Exploration`) usable both standalone (exploration) and as Stage 1 in Phase 8's cost-aware multi-fidelity loop before `OpenFOAM`/`SU2` `StandardFine` verification.
  - **Mandatory Verification Gate:** Must pass an analytical/literature benchmark suite (Poiseuille channel, straight pipe, 90° bend, backward-facing step / cylinder drag, mass-conservation gate) before being labelled tested.
  - Optional secondary worker: `OpenLB` (GPLv2) strictly container-isolated if academic/high-Re turbulence models are required.
- **WP 9.2 — `CalculiX` Shell Elements (`S6`/`S8R`) & 1-Way Thermal→Structural Coupling:**
  - Extend `Solvers/Fem/` with shell meshing/elements (`S6`/`S8R`) for slender wings, thin housings, and organic architectural shells where solid `C3D10` element counts explode.
  - Add `LoadSource: ThermalTemperatureField` (mapping Phase 7's OpenFOAM/CHT solid temperature fields onto `CalculiX` `*TEMPERATURE` cards for thermal expansion & thermal stress verification).
- **WP 9.3 — Optional `preCICE` Adapter (2-Way FSI Only):**
  - Integrate `preCICE` (LGPL) as an optional coupled-stage runner for `OpenFOAM`/`SU2` ↔ `CalculiX` specifically when fluid-induced structural deformation significantly alters the flow domain (aeroelastic wings, compliant structures, lightweight architectural membranes).

### Phase 10 — High-Dimensional Adjoints & Project-Specific Active-Learning Surrogates

**Goal:** Scale beyond ~25–30 parameters for free-form aerodynamic/structural surfaces and enable rapid part-family screening on verified project data — without compromising deterministic verification.

- **WP 10.1 — Discrete Adjoint Optimization (`SU2_CFD_AD`):**
  - Enable `SU2_CFD_AD` (LGPL, already in the SU2 ecosystem) for `External2D` (`Planar2D`) and `External3D` (FFD-box parameterized surfaces) to obtain $\partial J / \partial p$ in one adjoint solve regardless of parameter count (50–200+ DOF).
  - Only at this point: extend `ExternalOptimizerProtocol` (`ExternalObservation.Gradients`) to feed gradient-enhanced GPs in `BoTorch` or direct L-BFGS-B / SLSQP shape optimization.
- **WP 10.2 — Project-Specific Active-Learning Surrogate Worker:**
  - Train a compact, part-family-specific surrogate (lightweight PyTorch/GNN or optional `NVIDIA PhysicsNeMo` container worker on ≥16 GB GPU) strictly on Phase 8's verified `dataset_manifest.jsonl`.
  - Integrate as `FidelityLevel: Surrogate` (`ResultGrade: Exploration`) with mandatory predictive uncertainty ($\sigma$) reporting: candidates with high uncertainty or a new predicted optimum are **automatically routed to `StandardFine` + Bouncer verification** and fed back into the dataset.
- **WP 10.3 — Perspective: GPU / Multiphysics Topology Optimization (`JAX-FEM` / `FEniCSx`):**
  - Optional upgrade path alongside `VoxelSimpLangelaar` for high-resolution GPU structural topology optimization or coupled thermo-elastic / fluid-thermal topology optimization (e.g., co-optimizing heat-exchanger fin conductivity and structural load paths).

---

## 5. Minimal Core Guardrails (Keeping `src/FluidForge/Core/` Lean)

Every future phase above obeys five strict constraints (enforced by `ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests`):

1. **No Premature Interfaces (YAGNI):** Never add dead protocol fields (e.g., `Gradients`) or abstract solver adapters before a concrete, tested consumer exists.
2. **Core Never Knows Solver or ML Internals:** `Core/` only sees typed artifact keys (`geometry.sdf`, `field.cfd.wall_pressure`, `field.volume.vtu`), `FidelityLevel`, `MetricUncertainty`, `WallTimeSeconds`, and `ResultGrade`.
3. **Zero-LLM Core & Independent Trust Boundary:** `src/FluidForge/` stays 100% deterministic; external agents operate strictly inside `src/projects/<Name>/` under Control Room (`studio/`) auditing.
4. **License & Dependency Hygiene:** GPL solvers (`OpenFOAM`, `Gmsh`, `CalculiX`, `OpenLB`, `JAX-FEM`) and heavy CUDA/ML stacks (`XLB`, `PhysicsNeMo`) stay strictly isolated behind process/container worker boundaries so FluidForge Core remains clean MIT.
5. **No Unverified Shortcuts:** Every new solver, preset, or surrogate requires reproducible literature benchmarks and two-sided gate tests before it can be promoted beyond `Exploration`.

