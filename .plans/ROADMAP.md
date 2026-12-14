# FluidForge Roadmap

> **Status:** Phases 1–4 and public release preparation are complete (core engine, physics presets & literature validation benchmarks, general 3D vascular routing engine, the `TwoTierRing` showcase, and repository cleanup).  
> **Strategic Ordering:** Structural **FEM (`CalculiX`) and overhang-free 3D topology optimization** (Phase 5) — built on top of our **Two-Level Modular Workflow Pipeline** (Phase 4.7) — now precede **LLM Code Evolution & Containerization** (Phase 6). This ensures the full multi-physics engineering foundation is stable and verified before the LLM agent attaches as an outer verification-backed frame.

---

## 1. Strategic Vision

**FluidForge** is a lean, physically verifiable, code-first open-source platform for computational engineering and automated shape optimization (inspired by LEAP 71 / Noyron, `PicoGK` + `LEAP71_ShapeKernel`, and LLM-driven code evolution):

- **Core Focus:** Complex, topologically variable, 3D-printable **internal fluidics** (manifolds, cooling channels, organic vascular trees) built with **`PicoGK` + `LEAP71_ShapeKernel` + `OpenFOAM`**, complemented by a NASA-TMR-validated 2D/3D **external aerodynamics/hydrodynamics** pipeline (**`SU2`** and **`OpenFOAM`**) and expanding to **structural FEM (`CalculiX`) + support-free AM topology optimization**.
- **Composable Two-Level Pipeline ("Steckkastensystem"):**
  - **Level 1 (In-Variant `StagePipeline`):** Chain arbitrary physics stages per variant (e.g., fine forward CFD + coarse reverse CFD, or FEM-first → CFD-second, or coupled CFD+FEM with fail-fast gates) with clean metric prefixing and typed artifact passing.
  - **Level 2 (Cross-Loop `WorkflowGraph`):** Chain arbitrary optimization loops, candidate selections (automatic or Human-in-the-Loop checkpoints), solid-part transformations, overhang-free topology optimization, and validation evaluations seamlessly in any physics order.
- **Verifiable Engineering Harness:** Deterministic automated gates (`--smoke-test`, `--check`, `checkMesh`, boundary-layer coverage, mass balance, $y^+$, steady/unsteady convergence judging, GCI mesh independence, champion Bouncer verification, analytical FEM verification, and SHA-256 configuration fingerprinting) ensure physically sound results — both for engineers today and as a rock-solid verification backend for **LLM-assisted topology/code evolution** in Phase 6.
- **Core vs. Project Separation:** `src/FluidForge/` stays strictly problem-independent and domain-neutral; every concrete part lives self-contained under `src/projects/<Name>/`.

---

## 2. Architecture Principles

| Principle | Current & Target Implementation |
| :--- | :--- |
| **Objectives, Constraints & Optimizers** | Separate pre-solve and post-solve constraints; single- and multi-objective (Pareto). Built-in C# `Bayes` (expanding to native multi-objective `ParEGO`) as zero-dependency default, plus hybrid JSON Ask/Tell bridge to Python (`BoTorch` `qLogEI` / `qLogNEHVI` with failure-aware GP, `pymoo` `NSGA-II`). |
| **Multi-Physics Solvers** | **OpenFOAM** (`snappyHexMesh` / `cfMesh` + `simpleFoam`) for `Internal3D` & `External3D`; **SU2** (`Gmsh` + `SU2_CFD`) for `External2D` & `External3D`; **CalculiX** (`Gmsh C3D10` + `ccx`) for structural FEM; pluggable **AM Topology Optimization** (`VoxelSimpLangelaar` + PicoGK reconstruction). |
| **Reusable Geometry Kernels** | `PicoGK` + `LEAP71_ShapeKernel` (3D voxels + upcoming `SolidPart` printable-part kernel presets), `Planar2D` (analytical 2D contours), and `Kernels.Vascular` (organic 3D branched routing). |
| **Presets with Full Transparency** | 3×3 CFD preset matrix (`External2D`/`External3D`/`Internal3D` × `FastConcept`/`StandardRans`/`VerificationFine`) plus upcoming FEM material presets; every low-level knob stays overridable and audited via `effective-config.json` & `--print-config`. |
| **Lifecycle-Aware Storage** | Built-in lossless compaction (`DeleteProcessors` / `CompactVtkArchive`) and dependency-aware **Workflow Janitor** keeping all parameters, CSV/journal reproducibility metadata, and Pareto/Top-K winners while pruning dominated heavy solver directories safely. |

---

## 3. Milestone Overview

```text
  [Done] Phases 1–4 & Public Release Preparation
         - Core engine, 3x3 presets, literature benchmarks (NACA 0012, DARPA SUBOFF,
           Straight Pipe, 5-Outlet Manifold), general 3D Vascular Engine v5,
           TwoTierRing showcase, technical report & repository cleanup
                                        |
                                        v
  [Open] Wave 1 — Post-Release Hardening & Reusable Solid-Part Kernel
         -> plan_backlog_vascular_and_solid_kernel.md  (1.1 Seam fix, 1.2 1D dP, SolidPart Kernel)
         -> plan_backlog_optimization.md               (2.1 BoTorch init, 2.2 Failure GP, 2.3 C# ParEGO)
         -> plan_backlog_openfoam_and_storage.md       (3.1–3.4 OpenFOAM, 4.1 Compaction & Janitor)
                                        |
                                        v
  [Open] Phase 4.7 — Modular Two-Level Workflow & Multi-Stage Pipeline
         -> plan_modular_workflow_pipeline.md
         - Level 1: Declarative Stages[], prefixed metrics, typed VariantArtifacts, Stage Gates
         - Level 2: workflow.json (Optimize / Select / Transform / TopologyOptimize / Evaluate)
         - Arbitrary physics ordering (CFD-first, FEM-first, coupled) + CLI --check / --explain-workflow
                                        |
                                        v
  [Open] Phase 5 — Structural FEM (CalculiX) & Overhang-Free Topology Optimization
         -> plan_fem_and_topology_optimization.md
         - CalculiX + Gmsh C3D10 + BoundaryZones + Analytical Verification (Cantilever, Lamé)
         - Voxel-SIMP + Langelaar 45-deg AM Overhang Filter + PicoGK Fluid-Protection Bracket
         - End-to-End Validation: Scenario A (Fluid -> Top-3 -> Solid -> SIMP -> FEM)
           & Scenario B (Coupled CFD+FEM with gate + FEM-first -> CFD-second)
                                        |
        +-------------------------------+-------------------------------+
        | (Parallel / Orthogonal)                                       |
        v                                                               v
  [Open] Phase 4.6 — Physarum Vascular Networks         [Open] Phase 6 — Containers & LLM Code Evolution
         -> phase4_6_vascular_physarum.md                      -> phase5_docker_container.md (Docker/Apptainer)
         - Path B cyclic/anastomosis synthesizer               -> phase5_llm_code_evolution.md (Outer LLM Harness)
                                                                        |
                                                                        v
                                                        [Parked — Post-Phase 6] Optional Read-Only Studio UI
                                                        - Local browser inspection window (live status, plots,
                                                          winner 3D renders, optional LLM prompt console)
                                                        - Strictly decoupled from the code/CLI backend
```

---

## 4. Planned Milestones & Detailed Plans

| Milestone | Plan Document | Status | Best Starting Point |
| :--- | :--- | :--- | :--- |
| **Backlog Overview** | [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) | Open | Curated index of all post-release improvements with links to detailed specs |
| **Wave 1 — Vascular & Solid-Part Kernel** | [`plan_backlog_vascular_and_solid_kernel.md`](plan_backlog_vascular_and_solid_kernel.md) | Detailed Plan Ready | `VascularVoxelBuilder.cs`, `VascularHydraulics1D.cs`, `Kernels/PicoGk/SolidPart/` |
| **Wave 1 — Optimization & Surrogates** | [`plan_backlog_optimization.md`](plan_backlog_optimization.md) | Detailed Plan Ready | `scripts/optimizers/botorch_worker.py`, `BayesOptimizationAlgorithm.cs` |
| **Wave 1 — OpenFOAM & Workflow Janitor** | [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md) | Detailed Plan Ready | `OpenFoamCaseGenerator.cs`, `OpenFoamConvergenceJudge.cs`, `WorkflowController.cs` |
| **Phase 4.6 — Physarum Vascular Networks** | [`phase4_6_vascular_physarum.md`](phase4_6_vascular_physarum.md) | Open (Parallel) | `src/FluidForge/Kernels/Vascular/IVascularTopologySynthesizer.cs` |
| **Phase 4.7 — Modular Workflow Pipeline** | [`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md) | Detailed Plan Ready | `Core/Models/SolverStage.cs`, `Core/Pipeline/WorkflowController.cs`, `Core/Workflow/` |
| **Phase 5 — FEM & AM Topology Opt** | [`plan_fem_and_topology_optimization.md`](plan_fem_and_topology_optimization.md) | Detailed Plan Ready | `Solvers/Fem/`, `scripts/topology/voxel_simp_langelaar.py` |
| **Phase 6 — Docker / Apptainer Toolchain** | [`phase5_docker_container.md`](phase5_docker_container.md) | Open (Post-Phase 5) | `src/FluidForge/setup_server.sh`, `scripts/optimizers/environment_opt.yml` |
| **Phase 6 — LLM Code Evolution Harness** | [`phase5_llm_code_evolution.md`](phase5_llm_code_evolution.md) | Concept (Post-Phase 5) | `src/FluidForge/Cli/`, `Core/Configuration/ConfigFingerprint.cs` |
| **Post-Phase 6 — Read-Only Visual Studio UI** | Parked (Future) | Deferred | Optional local browser monitoring/render dashboard & agent console (zero backend coupling) |

---

## 5. Multi-Physics & Core-Integrity Guardrails

Every milestone above is protected by automated architecture, schema, and handbook tests (`ArchitectureBoundaryTests`, `PresetAndSchemaTests`, `HandbookCoverageTests`):

1. `src/FluidForge/Core/` and `src/FluidForge/Core/Workflow/` stay strictly independent of geometry kernels (`PicoGK`, `Planar2D`, `Vascular`) and physics solvers (`OpenFOAM`, `SU2`, `CalculiX`, `SIMP`).
2. Every stage and workflow step communicates solely through problem-independent contracts (`ModelRecord`, `VariantArtifacts`, `BoundaryZoneSpec`, prefixed metrics, and `CandidateCollection`).
3. New configuration properties remain backward-compatible (omitted keys preserve single-stage/single-loop defaults) and update both JSON schemas (`schemas/`) and [`docs/config-reference.md`](../docs/config-reference.md).
