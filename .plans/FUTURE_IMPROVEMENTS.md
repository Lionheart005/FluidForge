# Future Improvements & Active Engineering Backlog

This document indexes FluidForge's **open and upcoming work packages** (Small Improvements + Phases 7–10).

> **Completed & Retired Work:** All completed plans (Phases 1–6, Wave 1, SI-1..SI-9) and retired concepts (`phase5_llm_code_evolution.md`, standalone `phase5_docker_container.md`) are archived in [`.oldOrNotPursued/`](.oldOrNotPursued/).  
> **Next Step:** **Phase 7 — Heat-Exchanger Fin Kernel & Thermal CFD** ([`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md)), followed by **Phases 8–10** ([`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md)).  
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

## 3. Modern-Solver Core Foundations & Cost-Aware Multi-Fidelity (Phase 8 — Short-to-Medium Term)

- **Detailed Outlook:** [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) (§4, Phase 8)
- **Key Deliverables:**
  1. **Cost-Aware `BoTorch` Multi-Fidelity Hardening:** Add `WallTimeSeconds` (and optional `ComputeProfile`) to `ModelRecord` & `ExternalObservation`; wire `ExternalCandidate.Fidelity` back into `ExternalProcessOptimizer` / `WorkflowController`; extend `SingleTaskMultiFidelityGP` to cost-weighted acquisition & multi-objective MF-BO (final champions remain `StandardFine` / `Final`).
  2. **First-Class Voxel/SDF & Field Artifact Contracts:** Standardize `geometry.sdf` / `geometry.voxels` (`.npz`/`.vdb`) and `field.volume.vtu` keys and add direct PicoGK voxel export (eliminating lossy `Voxel → STL → Re-voxelize` roundtrips).
  3. **"ML-Ready by Default" Verified Dataset Manifest:** Opt-in `dataset_manifest.jsonl` indexing gate-passed `StandardFine` (+ Bouncer-verified) runs with geometry/SDF, `effective-config.json`, BCs, metrics, `MetricUncertainty`, and fields — protected by `ArtifactJanitor`.
  4. **Unified Worker Manifest & Optional Container Isolation:** Minimal `worker.manifest.json` across process/container workers (Docker / Apptainer strictly optional; native rootless `setup_server.sh` remains first-class).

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
