# Future Improvements & Active Engineering Backlog

This document indexes FluidForge's **open and upcoming work packages** (Small Improvements + Phases 7–10).

> **Completed & Retired Work:** All completed plans (Phases 1–6, Wave 1, SI-1..SI-9) and retired concepts (`phase5_llm_code_evolution.md`, standalone `phase5_docker_container.md`) are archived in [`.oldOrNotPursued/`](.oldOrNotPursued/).  
> **Next Step:** **Phase 7 — Heat-Exchanger Fin Kernel & Thermal CFD** ([`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md), incl. `SealNoseHeatExchanger`), followed by **Phase 7.5** ([`plan_phase7_5_consolidation_and_ux.md`](plan_phase7_5_consolidation_and_ux.md) + [`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md)), **Phase 7.6** (FEM & C# Grower showcase), **Phase 7.7** (clean `main` release with 3 showcases, READMEs & `.plans/` cleanup), and **Phases 8–10** ([`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md)).  
> **Binding Rule:** Real optimizations run at **`StandardFine`** (`ResultGrade: Final`); lower-fidelity and screening tiers are for exploration only.

---

## 1. Open Small Improvements (Any Time)

- **Detailed List:** [`plan_small_improvements.md`](plan_small_improvements.md)
- **Open Items:**
  - **SI-10:** Private GitHub home for local projects (separate private development from public presentation).
  - **SI-11:** CFD-Gmsh threshold mode curvature refinement (`Mesh.MeshSizeFromCurvature` vs. `CurvatureElements`).

---

## 2. Thermal & Finned Heat-Exchanger Engineering (Phase 7 — Next)

### 2.1 Organic & Technical Fin / Heat-Exchanger Geometry Kernel (`Kernels/PicoGk/HeatExchanger/`)
- **Area:** Thermal Geometry Kernel (PicoGK)
- **Effort / Difficulty:** Medium–High
- **Why It Matters:** Extends FluidForge's biomimetic/LEAP-71-inspired geometry toolbox to coolers, cold plates, and heat exchangers — supporting both technical fins (straight, wavy, pin-fin, radial/helical, offset-strip) and growing, branching, spatially graded organic lamellae & TPMS-hybrid structures with built-in AM manufacturability checks.

### 2.2 Staged OpenFOAM Thermal CFD (Convection → Multi-Region CHT) & Tested Thermal Presets
- **Area:** Thermal CFD Physics (OpenFOAM)
- **Effort / Difficulty:** High (split into two controlled stages)
- **Key Deliverables:**
  1. **Stage 7b (1-Region Convective Heat Transfer):** `simpleFoam`+`T` / `buoyantSimpleFoam`, energy-balance error gate (`<= 2%`), $Nu$/$R_{\text{th}}$/$\dot{Q}$/PEC metrics, analytical laminar/Gnielinski benchmarks, and tested `Thermal:Convection:*` presets.
  2. **Stage 7c (Multi-Region Conjugate Heat Transfer):** `chtMultiRegionSimpleFoam` with coupled solid-fin conduction, analytical fin-efficiency benchmark (`< 5%`), and `Thermal:CHT:*` presets.
- **Detailed Plan:** [`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md)

---

## 2.5 Core Consolidation, Agent Guardrails, Resource Boundaries, Control Room UX & FEM (Phase 7.5 — Next after Phase 7)

- **Detailed Plans:** [`plan_phase7_5_consolidation_and_ux.md`](plan_phase7_5_consolidation_and_ux.md) & [`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md)
- **Key Deliverables:**
  1. **Core Branch Integration:** Reconcile Phase 7 and `SealNoseHeatExchanger` core/kernel/export/workflow fixes into a unified verified base.
  2. **Agent Guardrails & Design Freedom (`1–5`):** Root `AGENTS.md` / `CLAUDE.md`, anti-self-design & anti-shadow-solver rules, `DesignFreedom` (`1–5`, default `4` open exploration; level `5` wild exploration allowing failure-prone variants filtered by gates) in Brief & handover prompts, `--preflight` compliance check, and Pre-Flight geometric variation metrics.
  3. **User-Defined Time, RAM & Disk Boundaries:** Brief controls for total optimization time (`MaxWallTimeHours` — agent allocates stage/solver budgets within it), `MaxRamGb`, and `MaxDiskUsageGb`; consistent per-solver timeouts and hard stop guards on RAM/disk/time breaches (without forcing an automatic janitor policy).
  4. **Control Room UX & Onboarding:** Individual high-resolution inspection views with zoom/pan lightbox, clearer Brief terminology with clickable `i` info popovers on every setting and preset, `_TemplateFem` project scaffolding template, consistent drag-resizing, collapsible `Panel`s, and guided workflow navigation.
  5. **FEM & Topology Optimization Track:** Compressed binary VTU & intermediate artifact cleanup, native multi-core C# (.NET 9) AM topology grower replacing `voxel_simp_langelaar.py`, decoupled optimization-vs-verification & local thickness-aware FEM presets, and an independent standalone FEM-AMR work step.

---

## 2.6 Structural FEM & C# Topology-Optimizer Showcase (Phase 7.6 — After Phase 7.5)

- **Goal:** Build and compute a dedicated **structural FEM + native C# AM topology-optimizer ("Grower") example project** exercising the Phase 7.5 native grower, compressed binary outputs, local-sizing FEM presets, and CalculiX `C3D10` verification end-to-end.
- **Role & Documentation Scope:** Together with `TwoTierRing` (internal fluidics/vascular) and `SealNoseHeatExchanger` (thermal/CHT heat exchanger), this completes the three-domain showcase covering everything FluidForge can do and aims to enable. Like `SealNoseHeatExchanger`, it stays **compact and inspirational** (not as exhaustively written up as `TwoTierRing`), designed to spark user creativity and show what is possible.

---

## 2.7 Clean `main` Release, Three Showcases, READMEs & `.plans/` Cleanup (Phase 7.7 — Final Consolidation Before Phase 8)

- **Goal:** Combine all completed Phase 7, 7.5, and 7.6 work cleanly onto `main` as a polished, externally usable release before Phase 8 begins.
- **Key Deliverables:**
  1. **Three Curated Public Showcases on `main`** (whitelisted cleanly in `.gitignore`; temporary Phase 7 test showcases retired):
     - **`TwoTierRing`** — deeply documented flagship showcase explaining FluidForge's philosophy, vision, architecture, and workflow.
     - **`SealNoseHeatExchanger`** — compact thermal/CHT heat-exchanger example to illustrate breadth and inspire users.
     - **FEM / C# Topology-Optimizer Showcase (from Phase 7.6)** — compact structural/AM topology growth example to illustrate structural capabilities and inspire users.
  2. **README Repositioning & Documentation Polish:** Update root `README.md` (and project/docs READMEs) to clearly present FluidForge as a **100% deterministic, zero-LLM engineering engine** optimally operated via the Control Room + external AI coding agent (never "AI slop"), add the PicoGK viewer-window note and dated model capability recommendation (*Artificial Analysis Intelligence Index ≥ 50, late 2026*), and showcase all three projects cleanly.
  3. **`.plans/` & Repository Cleanup:** Remove obsolete/historical plan files and loose scratch notes from Git tracking in `.plans/` and verify the full build, unit tests, schema/handbook checks, and Studio tests pass cleanly on `main`.

---

## 3. Modern-Solver Core Foundations & Cost-Aware Multi-Fidelity (Phase 8 — Short-to-Medium Term)

- **Detailed Outlook:** [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) (§4, Phase 8)
- **Key Deliverables:**
  1. **Cost-Aware `BoTorch` Multi-Fidelity Hardening:** Add `WallTimeSeconds` (and optional `ComputeProfile`) to `ModelRecord` & `ExternalObservation`; wire `ExternalCandidate.Fidelity` back into `ExternalProcessOptimizer` / `WorkflowController`; extend `SingleTaskMultiFidelityGP` to cost-weighted acquisition & multi-objective MF-BO (final champions remain `StandardFine` / `Final`).
  2. **First-Class Voxel/SDF & Field Artifact Contracts:** Standardize `geometry.sdf` / `geometry.voxels` (`.npz`/`.vdb`) and `field.volume.vtu` keys and add direct PicoGK voxel export (eliminating lossy `Voxel → STL → Re-voxelize` roundtrips).
  3. **"ML-Ready by Default" Verified Dataset Manifest:** Opt-in `dataset_manifest.jsonl` indexing gate-passed `StandardFine` (+ Bouncer-verified) runs with geometry/SDF, `effective-config.json`, BCs, metrics, `MetricUncertainty`, and fields — protected by `ArtifactJanitor`.
  4. **Unified Worker Manifest & Optional Docker / DevContainer Setup:** Minimal `worker.manifest.json` across process/container workers plus an optional reproducible Docker / DevContainer setup (including optional read-only core/`results/` agent mount and Apptainer compatibility; native rootless `setup_server.sh` remains first-class). **Pre-implementation gate:** Before building the Docker setup, audit all external programs/solvers (OpenFOAM, CalculiX, Gmsh, SU2, PicoGK, .NET, Python stack) for newer/better versions that FluidForge should upgrade to first.

---

## 4. Voxel-Native GPU Screening & Extended Structural Multiphysics (Phase 9 — Medium Term)

- **Detailed Outlook:** [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) (§4, Phase 9)
- **Key Deliverables:**
  1. **Optional GPU-LBM Screening Worker (`Autodesk XLB`, Apache-2.0):** Meshing-free Stage-1 screening directly on PicoGK voxels/SDFs (ideal for organic channels, Phase 7 TPMS/fin heat exchangers, and architectural wind studies). Strictly benchmark-verified and `Exploration`-graded ahead of `StandardFine` OpenFOAM/SU2 verification.
  2. **`CalculiX` Shell Elements (`S6`/`S8R`) & 1-Way Thermal→Structural Coupling:** Close the structural gap for thin wings, duct housings, and organic architectural shells, plus thermal-stress mapping from Phase 7 temperature fields.
  3. **Optional `preCICE` Adapter (2-Way FSI Only):** Partitioned coupling for genuinely flexible aeroelastic or architectural structures where 1-way `SurfacePressureField` is insufficient.

---

## 5. High-Dimensional Adjoints & Project-Specific Active-Learning Surrogates (Phase 10 — Long-Term)

- **Detailed Outlook:** [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) (§4, Phase 10)
- **Key Deliverables:**
  1. **Discrete Adjoint Gradients (`SU2_CFD_AD`):** Scale `External2D`/`External3D` surface shape optimization (FFD / analytical contours) to 50–200+ parameters; add optional `Gradients` to `ExternalOptimizerProtocol` only when this first real gradient provider lands. (`DAFoam` explicitly deferred.)
  2. **Project-Specific Active-Learning Surrogates:** Compact, part-family-specific surrogate worker (PyTorch/GNN or optional `NVIDIA PhysicsNeMo` container worker) trained strictly on Phase 8's verified dataset manifest, wrapped with mandatory uncertainty gates ($\sigma$) and automatic `StandardFine` + Bouncer verification.
  3. **Optional GPU / Multiphysics Topology Optimization (`JAX-FEM` / `FEniCSx`):** Perspective extension alongside `VoxelSimpLangelaar` for higher voxel resolutions or coupled thermo-elastic topology optimization.
