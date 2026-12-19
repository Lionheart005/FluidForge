# FluidForge Roadmap

> **Status:** Phases 1–4, Wave 1, **Phase 4.7** (Modular Workflow Pipeline), and **Phase 5 + 5.1 + 5.2 + 5.3** (Structural FEM `CalculiX` + `Gmsh C3D10`, Problem-Independent FEM Presets, Physics Gates, 39-Run Literature Benchmark Suite incl. 3D `ν = 0.3` `PlateWithHole3D`, Overhang-Free Multi-Load 3D Voxel-SIMP Langelaar + PicoGK QEM Surface Remeshing & Live `TwoTierRing` CalculiX Validation, `ElementBudgetPolicy: ScaleToFit`, Multi-Load Cases + Distributing Coupling + Centrifugal, `OrthotropicFdm` + Principal/Interlayer Stress, `PaStiX`/`PARDISO` Capabilities, `*BUCKLE` & `*FREQUENCY`, and 1-Way CFD→FEM Spatial Surface Pressure Mapping) are **complete** (2026-12-17).  
> **Phase 6** (Engineering Control Room UI & Agent-Ready Verification Harness, [`plan_control_room_and_agent_harness.md`](.oldOrNotPursued/plan_control_room_and_agent_harness.md)) and the follow-up **small improvements** SI-1..SI-9 ([`plan_small_improvements.md`](plan_small_improvements.md): preset tiers renamed to `FastAndDirty` / `Medium` / `StandardFine`, real gate-key names, native keyword of every solver setting + written values, champion only under the current specification, brief attachments, local projects) are **implemented on branch `phase6-control-room`** (2026-12-18, not yet merged; real-server sync and visual sign-off by the engineer pending).  
> **Next Step:** merge `phase6-control-room` after the engineer's review, then **Phase 7 — Heat-Exchanger Fin Kernel & Thermal CFD** ([`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md)).  
> **Strategic Direction:** FluidForge stays **100% LLM-free and strictly deterministic** inside its physics, meshing, optimization, and verification engine. Real optimizations run at **`StandardFine`**; `FastAndDirty`/`Medium` presets are for testing and exploration only.

---

## 1. Strategic Vision

**FluidForge** is a lean, physically verifiable, code-first open-source platform for computational engineering and automated shape optimization (inspired by LEAP 71 / Noyron and `PicoGK` + `LEAP71_ShapeKernel`):

- **Core Focus:** Complex, topologically variable, 3D-printable **internal fluidics** (manifolds, cooling channels, organic vascular trees) built with **`PicoGK` + `LEAP71_ShapeKernel` + `OpenFOAM`**, complemented by a NASA-TMR-validated 2D/3D **external aerodynamics/hydrodynamics** pipeline (**`SU2`** and **`OpenFOAM`**), expanding to **structural FEM (`CalculiX`) + support-free AM topology optimization** (Phase 5) and **organic/technical fin heat-exchanger geometry + thermal CFD** (Phase 7).
- **Composable Two-Level Pipeline ("Steckkastensystem" — Phase 4.7):**
  - **Level 1 (In-Variant `StagePipeline`):** Chain arbitrary physics stages per variant (e.g., fine forward CFD + coarse reverse CFD, or FEM-first → CFD-second, or coupled CFD+FEM with fail-fast gates) with clean metric prefixing and typed artifact passing.
  - **Level 2 (Cross-Loop `WorkflowGraph`):** Chain arbitrary optimization loops, candidate selections (automatic or Human-in-the-Loop checkpoints), solid-part transformations, overhang-free topology optimization, and validation evaluations in any physics order — emitting `workflow-graph.json` for direct visual inspection.
- **"Agent-Authored, Deterministically Verified" (Phase 6 Control Room):**
  - Rather than competing with legacy commercial GUIs for manual CAD/CFD clicking — or embedding fragile LLMs inside the solver engine — FluidForge embraces the **"Design Author + Independent Test Rig"** model:
    1. External AI agents in the user's workspace (subscription or API) author parametric C# projects and configs strictly inside `src/projects/<Name>/` via a **1-click context handover prompt** (`AGENT_BRIEF.md` + `constraints_lock.json`).
    2. **FluidForge Core (`src/FluidForge/`) contains zero LLMs** and executes 100% deterministic meshing, physics, optimization, and hard quality gates (`--smoke-test`, `--check`, `checkMesh`, boundary-layer coverage, mass balance, $y^+$, steady/unsteady convergence judging, GCI, Bouncer, analytical FEM verification, SHA-256 config fingerprinting).
    3. An **independent TypeScript Browser Control Room (`studio/`)** provides the separate trust boundary and visual cockpit: independent `git`/hash Core-Integrity verification, Preset-Override Diff highlighting, read-only visual pipeline diagrams (`@xyflow/react`), deterministic Pre-Flight **Engineering Inspection Sheets** (3-view + cross-section + color-coded `BoundaryZones` + parameter extremes), and live/synced monitoring (Fitness/Pareto plots, full variant & abort-rate tables, Stop/Restart/Approve controls).
- **Core vs. Project Separation:** `src/FluidForge/` stays strictly problem-independent and domain-neutral; every concrete part lives self-contained under `src/projects/<Name>/`.

---

## 2. Architecture Principles

| Principle | Current & Target Implementation |
| :--- | :--- |
| **Zero-LLM Deterministic Engine** | `src/FluidForge/` stays 100% free of LLM dependencies. All physics, optimization, rendering, and gates are deterministic; external workspace agents attach via files, CLI gates, and the independent Phase 6 Control Room. |
| **Objectives, Constraints & Optimizers** | Separate pre-solve and post-solve constraints; single- and multi-objective (Pareto). Built-in zero-dependency C# `Bayes` with native multi-objective `ParEGO`, plus hybrid JSON Ask/Tell bridge to Python (`BoTorch` `qLogEI` / `qLogNEHVI` with failure-aware GP, `pymoo` `NSGA-II`). |
| **Multi-Physics Solvers** | **OpenFOAM** (`snappyHexMesh` / `cfMesh` + `simpleFoam`, expanding to convective & CHT thermal in Phase 7) for `Internal3D` & `External3D`; **SU2** (`Gmsh` + `SU2_CFD`) for `External2D` & `External3D`; **CalculiX** (`Gmsh C3D10` + `ccx`, Phase 5) for structural FEM; pluggable **AM Topology Optimization** (`VoxelSimpLangelaar` + PicoGK reconstruction, Phase 5). |
| **Reusable Geometry Kernels** | `PicoGK` + `LEAP71_ShapeKernel` + `SolidPart` (printable housings, supports, `TopologyOptPrep`), `Planar2D` (analytical 2D contours), `Kernels.Vascular` (organic 3D branched routing), and upcoming `Kernels.PicoGk.HeatExchanger` (organic & technical fins/lamellae, Phase 7). |
| **Tested Presets with Full Auditability** | 3×3 CFD preset matrix (`External2D`/`External3D`/`Internal3D` × `FastAndDirty`/`Medium`/`StandardFine`), **FEM Solver Presets** (`FastAndDirty`/`Medium`/`StandardFine`, hardened to problem-independent sizing in Phase 5.1) + Material Library, and Thermal Presets (Phase 7) — every override audited via `effective-config.json` & `preset-diff.json`. **`StandardFine` is the production default**; the lower levels are for testing/exploration only and are labelled `ResultGrade: "Exploration"`. |
| **Gates Protect Plausibility, Never Prevent It** | Every gate (mesh quality, equilibrium, mass/energy balance, convergence, stage gates) rejects only physically implausible or numerically invalid results, has a documented justification and a two-sided test, and is never lowered per project to get a run through. |
| **Lifecycle-Aware Storage** | Built-in lossless compaction (`DeleteProcessors` / `CompactVtkArchive`) and dependency-aware `ArtifactJanitor` keeping all parameters, CSV/journal metadata, and Pareto/Top-K winners while pruning dominated heavy solver directories safely. |

---

## 3. Milestone Overview

```text
  [Done] Phases 1–4 & Wave 1 (Core, CFD Benchmarks, Vascular v5, Hardening & SolidPart)
         - Core engine, 3x3 CFD presets, literature benchmarks (NACA 0012, DARPA SUBOFF,
           Straight Pipe, 5-Outlet Manifold), Vascular Engine v5, TwoTierRing showcase
         - Wave 1 (8 atomic commits 9d3cf2a..db05a43; 1374/1374 local + BIC_4 live verified;
           archived in .oldOrNotPursued/): Seam fix, 1D dP calibration, SolidPart Kernel,
           Failure-Aware BoTorch, C# ParEGO, OpenFOAM robustness, ArtifactJanitor
                                        |
                                        v
  [Done] Phase 4.7 — Modular Two-Level Workflow & Multi-Stage Pipeline
         -> plan_modular_workflow_pipeline.md
         - Level 1: Declarative Stages[], prefixed metrics, typed VariantArtifacts, Stage Gates
         - Level 2: workflow.json (Optimize / Select / Transform / TopologyOptimize / Evaluate)
         - Arbitrary physics ordering + CLI --check / --explain-workflow (ASCII/Mermaid/JSON)
         - Verified live with BiDirPipe 2-stage OpenFOAM v2506 + --resume in WSL Ubuntu
                                        |
                                        v
  [Functional] Phase 5 — Structural FEM (CalculiX), FEM Presets & Overhang-Free TopoOpt
         -> plan_fem_and_topology_optimization.md
         - CalculiX + Gmsh C3D10 + BoundaryZones + FEM Presets (FastAndDirty/Medium/StandardFine)
         - Analytical Verification only on stocky geometry (Cantilever & Lamé < 0.8% in WSL)
         - Voxel-SIMP + Langelaar 45-deg AM Overhang Filter (FD adjoint 5.06e-10) + PicoGK Reconstruct
         - Scenarios A (TwoTierRing) & B (WindTower) run end-to-end, but as pipeline demos
           without physically consistent load cases
         - Review 2026-12-16: FastAndDirty -33..-69 % error, thin geometry fails to mesh,
           stress metric non-conservative at supports, SIMP pressure wrong -> Phase 5.1
                                        |
                                        v
  [Done] Phase 5.1 — Physics & Verification Hardening (2026-12-17)
         -> plan_phase5_1_physics_hardening.md
         - Problem-independent FEM presets: C3D10 everywhere, relative + wall-thickness sizing
         - Conservative, mesh-independent stress metrics; equilibrium/energy gates; singularity detector
         - Gate philosophy: gates protect plausibility, never prevent valid physics
         - SIMP load/BC consistency with CalculiX; independent printability check
         - Literature suite: 34/36 pass (11/12 StandardFine), verification-report.json
         - StandardFine = production default (ResultGrade Final vs. Exploration)
         - WindTower StandardFine Final verified end-to-end; TwoTierRing CFD+SIMP verified
                                        |
                                        v
  [Done] Phase 5.2 & 5.3 — Practical FEM Completion & Structural Multiphysics (2026-12-17)
         -> plan_phase5_2_fem_mesh_and_budget.md & plan_phase5_3_fem_multiphysics_and_solver_speed.md
         - WP5.2.1: ElementBudgetPolicy (ScaleToFit + t_min floor + ResultGrading) & OpenFOAM cap audit
         - WP5.2.2: Pure-C# QEM StlSurfaceRemesher; live TwoTierRing CalculiX (303.9k tets, eq 4e-6)
         - WP5.2.3: Gauss IP stress (Fem_MaxVonMisesIpMPa) & 3D nu=0.3 PlateWithHole3D (+0.79% StandardFine)
         - WP5.2.4: Multi-load LoadCases[] (CalculiX & SIMP), Moment/RemoteForce, Centrifugal (< 0.6%)
         - WP5.2.5: OrthotropicFdm engineering constants + 3x3 principal & interlayer Z-stress + VTU
         - WP5.3.1: PaStiX/PARDISO capability probing, thread policy & sim-runner doctor diagnostics
         - WP5.3.2: Linear Buckling (*BUCKLE) & Modal Frequency (*FREQUENCY), Euler & beam +0.05%
         - WP5.3.3: 1-Way CFD->FEM SurfacePressureField mapping (OpenFOAM/SU2 -> CalculiX, 0.60%)
                                        |
                                        v
  [Implemented, review pending] Phase 6 — Engineering Control Room UI & Agent-Ready Verification Harness
         -> plan_control_room_and_agent_harness.md + plan_small_improvements.md (2026-12-18, branch phase6-control-room)
         - 100% LLM-free Core; 1-Click Agent Context Brief & Prompt Copy (Claude/Antigravity/Codex)
         - Separate TypeScript Control Room (studio/) = Independent Trust Boundary
           (independent git/SHA-256 Core Integrity Badge + Preset-Override Diff table)
         - Read-Only Visual Pipeline Graph (@xyflow/react from workflow-graph.json)
         - Deterministic Pre-Flight Engineering Inspection Sheet (3-view/iso/section + zones)
         - Run Monitoring & Server Sync Button (Plotly Fitness/Pareto, Variant & Abort Table, Controls)
         - Spec versioning + change cards + honest outcome vs. baseline; agent logbook contract
         - Follow-ups: tiers FastAndDirty/Medium/StandardFine, native keyword + written value for every
           OpenFOAM/CalculiX/Gmsh/SU2 setting, brief attachments, champion only under current spec
                                        |
                                        v
  [Open] Phase 7 — Organic & Technical Fin / Heat-Exchanger Kernel & OpenFOAM Thermal CFD
         -> plan_heat_exchanger_fin_kernel.md
         - Reusable PicoGK HeatExchanger Kernel (technical & growing organic lamellae/fins/TPMS)
         - Stage 7b: 1-Region Convective Thermal CFD + Tested Thermal Presets + Nu Benchmarks
         - Stage 7c: Multi-Region Conjugate Heat Transfer (chtMultiRegionSimpleFoam) + Fin Benchmark
                                        |
                                        v
  [Concept / Optional] Phase 8 — Autonomous Outer-Loop LLM Code Evolution
         -> phase5_llm_code_evolution.md
         - Optional external multi-generation topology evolution (_E01, _E02, ... / OpenEvolve)
           built on Phase 6's Control Room, diagnose.json, Inspection Sheets & Integrity Verifier
```

---

## 4. Planned Milestones & Detailed Plans

| Milestone | Plan Document | Status | Best Starting Point |
| :--- | :--- | :--- | :--- |
| **Backlog Index** | [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) | Active | Curated overview of open work packages across Phases 4.7–8 |
| **Phase 4.7 — Modular Workflow Pipeline** | [`plan_modular_workflow_pipeline.md`](.oldOrNotPursued/plan_modular_workflow_pipeline.md) | **Complete** | Implemented & verified (`BiDirPipe`, `ModularWorkflowPipelineTests`, live WSL OpenFOAM) |
| **Phase 5 — FEM, Presets & AM TopoOpt** | [`plan_fem_and_topology_optimization.md`](.oldOrNotPursued/plan_fem_and_topology_optimization.md) | **Complete (hardened in 5.1)** | Core FEM, SIMP & scenarios hardened & verified in Phase 5.1 |
| **Phase 5.1 — Physics & Verification Hardening** | [`plan_phase5_1_physics_hardening.md`](.oldOrNotPursued/plan_phase5_1_physics_hardening.md) | **Complete (2026-12-17)** | WP1–WP12 done; 11/12 StandardFine benchmarks + WindTower StandardFine `Final` |
| **Phase 5.2 — Practical FEM Completion** | [`plan_phase5_2_fem_mesh_and_budget.md`](.oldOrNotPursued/plan_phase5_2_fem_mesh_and_budget.md) | **Complete (2026-12-17)** | All 5 WPs committed (`e4c95aa`..`17374f3`) & live-verified (`TwoTierRing` CalculiX, multi-load, orthotropic, 3D hole-plate) |
| **Phase 5.3 — Structural Multiphysics & Solver Speed** | [`plan_phase5_3_fem_multiphysics_and_solver_speed.md`](.oldOrNotPursued/plan_phase5_3_fem_multiphysics_and_solver_speed.md) | **Complete (2026-12-17)** | All 3 WPs committed (`a677262`, `a2979f0`, `06e201f`): PaStiX/PARDISO probe, `*BUCKLE`/`*FREQUENCY` (`+0.05%`), 1-way CFD→FEM (`0.60%`) |
| **Phase 6 — Engineering Control Room & Agent Harness** | [`plan_control_room_and_agent_harness.md`](.oldOrNotPursued/plan_control_room_and_agent_harness.md) | **Implemented on `phase6-control-room` (2026-12-18), review pending** | `studio/` (React+TS+Vite+Hono), `scripts/visualization/render_inspection_sheet.py`, `docs/agent-playbook.md` |
| **Small Improvements (post Phase 6)** | [`plan_small_improvements.md`](plan_small_improvements.md) | **SI-1..SI-9 done** (archived); open: SI-10 (private project repository), SI-11 (Gmsh curvature setting) | Tier rename, gate keys, native keywords, written values, champion rule, attachments, local projects |
| **Phase 7 — Heat-Exchanger Fin Kernel & Thermal CFD** | [`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md) | Detailed Plan Ready | `Kernels/PicoGk/HeatExchanger/`, `Solvers/OpenFoam/Thermal/` |
| **Phase 8 — Autonomous Outer-Loop Code Evolution** | [`phase5_llm_code_evolution.md`](phase5_llm_code_evolution.md) | Concept (Optional) | External wrapper over Phase 6 CLI/MCP + `diagnose.json` + Control Room |
| **Archived / Not Pursued** | [`.oldOrNotPursued/`](.oldOrNotPursued) | Done / Archived | Completed Wave 1 specs (`wave1_execution_status.md`, `plan_backlog_*.md`) & unpursued Docker plan |

---

## 5. Multi-Physics & Core-Integrity Guardrails

Every milestone above is protected by automated architecture, schema, handbook, and trust-boundary tests (`ArchitectureBoundaryTests`, `PresetAndSchemaTests`, `HandbookCoverageTests`, plus Phase 6's independent `studio/` verifier):

1. `src/FluidForge/Core/` and `src/FluidForge/Core/Workflow/` stay strictly independent of geometry kernels (`PicoGK`, `Planar2D`, `Vascular`, `HeatExchanger`), physics solvers (`OpenFOAM`, `SU2`, `CalculiX`, `SIMP`), and UI/LLM tooling.
2. `src/FluidForge/` stays **100% LLM-free** — every computation, mesh check, optimization update, inspection render, and pass/fail gate is deterministic.
3. Every stage and workflow step communicates solely through problem-independent contracts (`ModelRecord`, `VariantArtifacts`, `BoundaryZoneSpec`, prefixed metrics, and `CandidateCollection`).
4. New configuration properties remain backward-compatible (omitted keys preserve single-stage/single-loop defaults) and update both JSON schemas (`schemas/`) and [`docs/config-reference.md`](../docs/config-reference.md).
