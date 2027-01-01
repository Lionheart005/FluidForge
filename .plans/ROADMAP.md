# FluidForge Roadmap

> **Status:** Phases 1–6 (Core CFD, Vascular v5, Modular Workflow Pipeline, Structural FEM `CalculiX` + AM Topology Optimization + Multiphysics, and the Engineering Control Room & Agent Harness) are **complete and merged on `main`** (`5c428f1`; detailed historical plans are archived in [`.oldOrNotPursued/`](.oldOrNotPursued/)).  
> **Next Step:** **Phase 7 — Heat-Exchanger Fin Kernel & Thermal CFD** ([`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md), incl. `SealNoseHeatExchanger`), followed by **Phase 7.5** ([`plan_phase7_5_consolidation_and_ux.md`](plan_phase7_5_consolidation_and_ux.md) + [`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md)), **Phase 7.6** (FEM & C# Topology-Optimizer showcase project), **Phase 7.7** (clean `main` release with all three showcases, READMEs & `.plans/` cleanup), and **Phases 8–10** ([`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md)).  
> **Strategic Direction:** FluidForge stays **100% LLM-free and strictly deterministic** inside its physics, meshing, optimization, and verification engine. External workspace agents already drive iterative design/topology refinement natively via the Control Room harness. Real optimizations run at **`StandardFine`**; `FastAndDirty`/`Medium`/LBM/surrogate tiers are for exploration and screening only (`ResultGrade: Exploration`).

---

## 1. Strategic Vision

**FluidForge** is a lean, physically verifiable, code-first open-source platform for computational engineering and automated shape optimization (inspired by LEAP 71 / Noyron and `PicoGK` + `LEAP71_ShapeKernel`):

- **Core Focus:** Complex, topologically variable, 3D-printable **internal fluidics** (manifolds, cooling channels, organic vascular trees) built with **`PicoGK` + `LEAP71_ShapeKernel` + `OpenFOAM`**, complemented by a NASA-TMR-validated 2D/3D **external aerodynamics/hydrodynamics** pipeline (**`SU2`** and **`OpenFOAM`**), **structural FEM (`CalculiX`) + overhang-free AM topology optimization**, and expanding next to **organic/technical fin heat-exchanger geometry + thermal CFD** (Phase 7) and **modern multi-fidelity / GPU-LBM / adjoint / surrogate solvers** (Phases 8–10).
- **Composable Two-Level Pipeline ("Steckkastensystem"):**
  - **Level 1 (In-Variant `StagePipeline`):** Chain arbitrary physics stages per variant (e.g., fine forward CFD + coarse reverse CFD, or FEM-first → CFD-second, or coupled CFD+FEM with fail-fast gates) with clean metric prefixing and typed artifact passing.
  - **Level 2 (Cross-Loop `WorkflowGraph`):** Chain arbitrary optimization loops, candidate selections (automatic or Human-in-the-Loop checkpoints), solid-part transformations, overhang-free topology optimization, and validation evaluations in any physics order — emitting `workflow-graph.json` for direct visual inspection.
- **"Agent-Authored, Deterministically Verified" (Control Room & Agent Harness):**
  - Rather than competing with legacy commercial GUIs for manual CAD/CFD clicking — or embedding fragile LLMs inside the solver engine — FluidForge embraces the **"Design Author + Independent Test Rig"** model:
    1. External AI agents in the user's workspace (subscription or API) author parametric C# projects and configs strictly inside `src/projects/<Name>/` via a **1-click context handover prompt** (`AGENT_BRIEF.md` + `constraints_lock.json`).
    2. **FluidForge Core (`src/FluidForge/`) contains zero LLMs** and executes 100% deterministic meshing, physics, optimization, and hard quality gates (`--smoke-test`, `--check`, `checkMesh`, boundary-layer coverage, mass balance, $y^+$, steady/unsteady convergence judging, GCI, Bouncer, analytical FEM verification, SHA-256 config fingerprinting).
    3. An **independent TypeScript Browser Control Room (`studio/`)** provides the separate trust boundary and visual cockpit: independent `git`/hash Core-Integrity verification, Preset-Override Diff highlighting, read-only visual pipeline diagrams (`@xyflow/react`), deterministic Pre-Flight **Engineering Inspection Sheets** (3-view + cross-section + color-coded `BoundaryZones` + parameter extremes), and live/synced monitoring (Fitness/Pareto plots, full variant & abort-rate tables, Stop/Restart/Approve controls).
- **Core vs. Project Separation:** `src/FluidForge/` stays strictly problem-independent and domain-neutral; every concrete part lives self-contained under `src/projects/<Name>/`.

---

## 2. Architecture Principles

| Principle | Current & Target Implementation |
| :--- | :--- |
| **Zero-LLM Deterministic Engine** | `src/FluidForge/` stays 100% free of LLM dependencies. All physics, optimization, rendering, and gates are deterministic; external workspace agents attach via files, CLI gates, and the independent Control Room (`studio/`). |
| **Objectives, Constraints & Optimizers** | Separate pre-solve and post-solve constraints; single- and multi-objective (Pareto). Built-in zero-dependency C# `Bayes` with native multi-objective `ParEGO`, plus hybrid JSON Ask/Tell bridge to Python (`BoTorch` `qLogEI` / `qLogNEHVI` with failure-aware GP, `pymoo` `NSGA-II`), evolving toward cost-aware multi-fidelity in Phase 8. |
| **Multi-Physics Solvers** | **OpenFOAM** (`snappyHexMesh` / `cfMesh` + `simpleFoam`, expanding to convective & CHT thermal in Phase 7) for `Internal3D` & `External3D`; **SU2** (`Gmsh` + `SU2_CFD`) for `External2D` & `External3D`; **CalculiX** (`Gmsh C3D10` + `ccx`, with buckling/modal/1-way CFD→FEM) for structural FEM; pluggable **AM Topology Optimization** (`VoxelSimpLangelaar` + PicoGK reconstruction); expanding to optional GPU-LBM (`XLB`), shells & 2-way FSI (`preCICE`) in Phase 9. |
| **Reusable Geometry Kernels** | `PicoGK` + `LEAP71_ShapeKernel` + `SolidPart` (printable housings, supports, `TopologyOptPrep`), `Planar2D` (analytical 2D contours), `Kernels.Vascular` (organic 3D branched routing), and upcoming `Kernels.PicoGk.HeatExchanger` (organic & technical fins/lamellae, Phase 7). |
| **Tested Presets with Full Auditability** | 3×3 CFD preset matrix (`External2D`/`External3D`/`Internal3D` × `FastAndDirty`/`Medium`/`StandardFine`), **FEM Solver Presets** (`FastAndDirty`/`Medium`/`StandardFine`) + Material Library, and upcoming Thermal Presets (Phase 7) — every override audited via `effective-config.json` & `preset-diff.json`. **`StandardFine` is the production default**; lower-fidelity/screening tiers are for testing/exploration only (`ResultGrade: "Exploration"`). |
| **Gates Protect Plausibility, Never Prevent It** | Every gate (mesh quality, equilibrium, mass/energy balance, convergence, stage gates) rejects only physically implausible or numerically invalid results, has a documented justification and a two-sided test, and is never lowered per project to get a run through. |
| **Lifecycle-Aware Storage** | Built-in lossless compaction (`DeleteProcessors` / `CompactVtkArchive`) and dependency-aware `ArtifactJanitor` keeping all parameters, CSV/journal metadata, and Pareto/Top-K winners while pruning dominated heavy solver directories safely. |

---

## 3. Milestone Overview

```text
  [Done, merged on main] Phases 1–6 — Completed Foundation (archived in .oldOrNotPursued/)
         - Phases 1–4 & Wave 1: Core engine, 3x3 CFD presets (OpenFOAM/SU2), Vascular v5, SolidPart, BoTorch/ParEGO
         - Phase 4.7: Two-level modular workflow pipeline (StagePipeline + WorkflowGraph)
         - Phases 5–5.3: CalculiX C3D10 FEM + presets + 39-run benchmarks, VoxelSimpLangelaar AM TopoOpt,
           multi-load/orthotropic/buckling/modal, PaStiX/PARDISO, 1-way CFD->FEM surface pressure mapping
         - Phase 6 (+ SI-1..SI-9): Independent Control Room UI (studio/) & Agent Verification Harness
                                        |
                                        v
  [Next — Detailed Plan Ready] Phase 7 — Organic & Technical Fin / Heat-Exchanger Kernel & Thermal CFD
         -> plan_heat_exchanger_fin_kernel.md
         - Reusable PicoGK HeatExchanger Kernel (technical & growing organic lamellae/fins/TPMS)
         - Stage 7b: 1-Region Convective Thermal CFD + Tested Thermal Presets + Nu Benchmarks
         - Stage 7c: Multi-Region Conjugate Heat Transfer (chtMultiRegionSimpleFoam) + Fin Benchmark
                                        |
                                        v
  [Planned] Phase 7.5 — Core Consolidation, Agent Guardrails, Resource Boundaries, Control Room UX & FEM
         -> plan_phase7_5_consolidation_and_ux.md  +  plan_phase7_5_fem_improvements.md
         - Reconcile Phase 7 & SealNose core fixes into a unified verified base
         - Root AGENTS.md/CLAUDE.md, anti-self-design & anti-shadow-solver rules, DesignFreedom (1-5)
         - User-defined total time, RAM & disk budgets with hard stop guards + consistent solver timeouts
         - Individual zoomable inspection sheets, Brief i info popovers, _TemplateFem, resizable/collapsible UI
         - FEM track: binary VTU/cleanup, native C# AM grower (retiring Python worker), local-sizing presets,
           and independent standalone FEM-AMR work step
                                        |
                                        v
  [Planned] Phase 7.6 — Structural FEM & C# Topology-Optimizer Showcase Project
         -> FUTURE_IMPROVEMENTS.md (§2.6)
         - Build & run a dedicated FEM + native C# AM Grower example project demonstrating structural
           optimization end-to-end (lean inspiration showcase alongside SealNoseHeatExchanger)
                                        |
                                        v
  [Planned] Phase 7.7 — Clean main Release, Three Showcases, READMEs & .plans/ Cleanup
         -> FUTURE_IMPROVEMENTS.md (§2.7)
         - Cleanly combine Phase 7, 7.5 & 7.6 on main with all three public showcases:
           (1) TwoTierRing — deeply documented flagship explaining philosophy, architecture & workflow
           (2) SealNoseHeatExchanger — compact thermal/CHT showcase for breadth & inspiration
           (3) FEM / C# Grower Showcase — compact structural/AM topology showcase for breadth & inspiration
         - Reposition README.md (deterministic zero-LLM engine, Control Room + agent workflow, PicoGK note,
           dated model recommendation), polish project/docs READMEs, and clean obsolete files out of .plans/
                                        |
                                        v
  [Short-to-Medium Term] Phase 8 — Modern-Solver Core Foundations & Cost-Aware Multi-Fidelity
         -> LONG_TERM_OUTLOOK.md (§4, Phase 8)
         - Cost-aware BoTorch Multi-Fidelity (WallTimeSeconds, candidate fidelity routing, MO-MF)
         - First-class PicoGK Voxel/SDF & VTU field artifact contracts (skipping lossy STL roundtrips)
         - Opt-in "ML-Ready by Default" verified dataset manifest (StandardFine/Bouncer runs only)
         - Unified worker.manifest.json + optional Docker/DevContainer setup & Apptainer worker isolation
           (pre-check before Docker: audit all external solvers/tools for newer/better versions to upgrade first)
                                        |
                                        v
  [Medium Term] Phase 9 — Voxel-Native GPU Screening & Extended Structural Multiphysics
         -> LONG_TERM_OUTLOOK.md (§4, Phase 9)
         - Optional GPU-LBM Stage-1 screening worker (Autodesk XLB, Apache-2.0) on PicoGK voxels
           (strictly benchmark-verified & Exploration-graded before StandardFine RANS validation)
         - CalculiX shell elements (S6/S8R) + 1-way Thermal->FEM stress coupling (from Phase 7)
         - Optional preCICE (LGPL) adapter strictly for strong 2-way FSI (flexible structures)
                                        |
                                        v
  [Long-Term / Perspective] Phase 10 — High-Dim Adjoints & Project-Specific Active-Learning Surrogates
         -> LONG_TERM_OUTLOOK.md (§4, Phase 10)
         - Discrete adjoint gradients via SU2_CFD_AD (External2D/External3D FFD, 50–200+ DOF)
         - Project-specific active-learning surrogates (uncertainty-gated, StandardFine-verified)
         - Optional GPU/multiphysics topology optimization (JAX-FEM / FEniCSx)
```

---

## 4. Active & Upcoming Plans

| Milestone | Plan Document | Status | Best Starting Point |
| :--- | :--- | :--- | :--- |
| **Backlog Index** | [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) | Active | Curated overview of open work packages (SI-10/11 & Phases 7–10) |
| **Long-Term Direction (Phases 8–10)** | [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) | Active | Strategy evaluation of modern CFD/FEM solvers, core contracts & long-term milestones |
| **Open Small Improvements** | [`plan_small_improvements.md`](plan_small_improvements.md) | **2 open items** | SI-10 (private project repository), SI-11 (Gmsh curvature in threshold mode) |
| **Phase 7 — Heat-Exchanger Fin Kernel & Thermal CFD** | [`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md) | **In Progress / Branch** | `Kernels/PicoGk/HeatExchanger/`, `Solvers/OpenFoam/Thermal/` |
| **Phase 7.5 — Consolidation, Guardrails, Budgets & UX** | [`plan_phase7_5_consolidation_and_ux.md`](plan_phase7_5_consolidation_and_ux.md) | **Planned (Next after Phase 7)** | `AGENTS.md`, `studio/`, `Core/`, `_TemplateFem` |
| **Phase 7.5 — FEM & Topology Improvements** | [`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md) | **Planned (Ready)** | `Solvers/Fem/` (binary VTU/cleanup, native C# grower, local-sizing presets, standalone FEM-AMR) |
| **Phase 7.6 — FEM / C# Grower Showcase Project** | [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md#26-structural-fem--c-topology-optimizer-showcase-phase-76) | **Planned (After 7.5)** | `src/projects/` — build & run structural FEM + C# AM grower inspiration showcase |
| **Phase 7.7 — Clean `main` Release & 3 Showcases** | [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md#27-clean-main-release-three-showcases-readmes--plans-cleanup-phase-77) | **Planned (Before Phase 8)** | `main` integration (`TwoTierRing` + `SealNose` + FEM Grower), `README.md` polish & `.plans/` cleanup |
| **Phase 8 — Modern-Solver Core Foundations & Multi-Fidelity** | [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) | Strategic Plan | `Core/Optimization/`, `Core/Models/`, `scripts/optimizers/botorch_worker.py`, `Kernels/PicoGk/`, optional Docker/DevContainer |
| **Phase 9 — GPU-LBM Screening & Structural Multiphysics** | [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) | Strategic Plan | Optional `XLB` worker, `Solvers/Fem/` (`S6`/`S8R` + thermal stress), optional `preCICE` 2-way FSI |
| **Phase 10 — Adjoints, Active-Learning Surrogates & GPU TopoOpt** | [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) | Long-Term Perspective | `SU2_CFD_AD`, verified-dataset surrogates, optional `JAX-FEM`/`FEniCSx` |
| **Completed & Retired Plans (Phases 1–6)** | [`.oldOrNotPursued/`](.oldOrNotPursued/) | Archived | All completed plans (Wave 1, Phases 4.7–6, SI-1..SI-9) & retired concepts (`phase5_llm_code_evolution.md`, `phase5_docker_container.md`) |

---

## 5. Multi-Physics & Core-Integrity Guardrails

Every milestone above is protected by automated architecture, schema, handbook, and trust-boundary tests (`ArchitectureBoundaryTests`, `PresetAndSchemaTests`, `HandbookCoverageTests`, plus Phase 6's independent `studio/` verifier):

1. `src/FluidForge/Core/` and `src/FluidForge/Core/Workflow/` stay strictly independent of geometry kernels (`PicoGK`, `Planar2D`, `Vascular`, `HeatExchanger`), physics solvers (`OpenFOAM`, `SU2`, `CalculiX`, `SIMP`), and UI/LLM tooling.
2. `src/FluidForge/` stays **100% LLM-free** — every computation, mesh check, optimization update, inspection render, and pass/fail gate is deterministic.
3. Every stage and workflow step communicates solely through problem-independent contracts (`ModelRecord`, `VariantArtifacts`, `BoundaryZoneSpec`, prefixed metrics, and `CandidateCollection`).
4. New configuration properties remain backward-compatible (omitted keys preserve single-stage/single-loop defaults) and update both JSON schemas (`schemas/`) and [`docs/config-reference.md`](../docs/config-reference.md).
