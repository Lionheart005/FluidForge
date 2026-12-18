# FluidForge Plans & Contributor Roadmap (`.plans/`)

This folder holds FluidForge's **active and upcoming technical plans**. Every document here is written so external contributors and AI coding agents can immediately understand what is planned, why it matters, and exactly which files, interfaces, and verification tests to start from.

> **Completed & Unpursued Plans:** Completed plans — Wave 1 (`wave1_execution_status.md`, `plan_backlog_*.md`), Phases 4.7, 5, 5.1–5.3 and Phase 6 (Control Room; implementation log in its §9) — and unpursued items (`phase5_docker_container.md`) are archived in [`.oldOrNotPursued/`](.oldOrNotPursued/) so this directory stays concise and actionable. The table below links them there.

---

## Active & Upcoming Plans

| Document | Topic | Milestone | Status |
| :--- | :--- | :--- | :--- |
| [`ROADMAP.md`](ROADMAP.md) | Master strategic vision ("Agent-Authored, Deterministically Verified", 100% LLM-free Core) & milestone sequence | Master | Active |
| [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) | Curated backlog index of active post-Wave-1 work packages with links to detailed specs | Phases 4.7–8 | Active |
| [`plan_modular_workflow_pipeline.md`](.oldOrNotPursued/plan_modular_workflow_pipeline.md) | **Two-Level Modular Pipeline ("Steckkastensystem"):** Level 1 in-variant `StagePipeline` + Level 2 cross-loop `WorkflowGraph` (`workflow.json`) + `workflow-graph.json` export | Phase 4.7 | **Complete (Verified Local + WSL OpenFOAM)** |
| [`plan_fem_and_topology_optimization.md`](.oldOrNotPursued/plan_fem_and_topology_optimization.md) | **Structural FEM (`CalculiX` + `Gmsh C3D10`) + FEM Solver Presets** + **Overhang-Free 3D Topology Opt (`VoxelSimpLangelaar` + PicoGK fluid protection)** + Scenarios A (`TwoTierRing`) & B (`WindTower`) | Phase 5 | **Complete** (hardened and verified in Phases 5.1–5.3) |
| [`plan_phase5_1_physics_hardening.md`](.oldOrNotPursued/plan_phase5_1_physics_hardening.md) | **Physics & Verification Hardening:** problem-independent FEM presets (`C3D10`, relative + wall-thickness sizing), conservative stress metrics, physics-based gates ("gates protect plausibility, never prevent it"), SIMP load fixes, literature benchmark suite (NAFEMS LE1/LE10, Kt, thin walls, scale test), **`StandardFine` as production default** (`ResultGrade`), physically meaningful scenarios, removal of environment-dependent nonsense tests | Phase 5.1 | **Complete (2026-12-17)** |
| [`plan_phase5_2_fem_mesh_and_budget.md`](.oldOrNotPursued/plan_phase5_2_fem_mesh_and_budget.md) | **Practical FEM Completion:** `ElementBudgetPolicy: ScaleToFit`, QEM surface remeshing, integration-point stress, multi-load cases, orthotropic FDM material | Phase 5.2 | **Complete (2026-12-17)** |
| [`plan_phase5_3_fem_multiphysics_and_solver_speed.md`](.oldOrNotPursued/plan_phase5_3_fem_multiphysics_and_solver_speed.md) | **Structural Multiphysics & Solver Speed:** PaStiX/PARDISO, linear buckling & modal analysis, 1-way CFD → FEM surface-pressure mapping | Phase 5.3 | **Complete (2026-12-17)** |
| [`plan_control_room_and_agent_harness.md`](.oldOrNotPursued/plan_control_room_and_agent_harness.md) | **Engineering Control Room UI (`studio/`, TypeScript) & Agent-Ready Harness:** Zero built-in LLM, 1-click prompt handover, independent Core-Integrity & Preset-Diff verifier, read-only visual pipeline (`@xyflow/react`), Pre-Flight Inspection Sheets, Run Monitoring & Server Sync | Phase 6 | **Implemented on branch `phase6-control-room`** (2026-12-18) — review, real-server sync test and merge pending (plan §9) |
| [`plan_small_improvements.md`](plan_small_improvements.md) | **Collected small improvements:** preset tier renaming (`FastAndDirty` / `Medium` / `StandardFine`), core gate-key name mismatch (`MaxMassBalanceErrorPercent`, `MinLayerCoveragePercent`), naming audit FluidForge ↔ native OpenFOAM/Gmsh/CalculiX keywords, native keyword display in the Control Room, champion status only under the current spec version, brief attachments (documents, images, drawings), projects local by default, SU2/Gmsh mapping and written values | Any time | **SI-1..SI-9 implemented** on `phase6-control-room`; SI-10 (private project repository) proposed |
| [`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md) | **Organic & Technical Fin / Heat-Exchanger Kernel (`Kernels/PicoGk/HeatExchanger/`)** + staged **OpenFOAM Thermal CFD** (Convection + Multi-Region CHT) & Thermal Presets | Phase 7 | Detailed Plan Ready |
| [`phase5_llm_code_evolution.md`](phase5_llm_code_evolution.md) | Optional external outer-loop autonomous C# topology evolution (`_E01`, `_E02`, ... / OpenEvolve) backed by Phase 6's Control Room & verification harness | Phase 8 (Optional) | Concept |

---

## Binding Rules for Every Plan (from Phase 5.1)

1. **`StandardFine` is the production default.** `FastAndDirty` and `Medium` are for trying things out and testing only; a component is only a valid engineering result when it was computed at `StandardFine` (see [`plan_phase5_1_physics_hardening.md`](.oldOrNotPursued/plan_phase5_1_physics_hardening.md) §0.1).
2. **Gates protect physical plausibility — they must never prevent valid physics.** Every gate needs a documented justification and a two-sided test; projects may not lower gate thresholds to get through (§0.2).
3. **Tests are deterministic and environment-independent.** No test may depend on whether OpenFOAM, SU2, Gmsh, CalculiX, or MPI is installed (§0.3).
4. **"Verified" needs reproducible evidence** across the claimed range (thin and stocky geometry, small and large scale, every preset called "tested"), one work package per commit (§0.4).

---

## How to Pick Up a Task & Contribute

1. **Choose a scoped work package** from [`ROADMAP.md`](ROADMAP.md), [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md), or any of the detailed `plan_*.md` documents above. Each plan lists exact C#/Python/TypeScript files, interfaces, schemas, and verification tests.
2. **Verify your local setup** (no Linux CFD/FEM solvers are required for unit tests):
   ```powershell
   dotnet build FluidForge.sln
   dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5"
   ```
3. **Respect the Core vs. Project Architecture Boundary:**
   - Keep `src/FluidForge/Core/` strictly **problem-independent** and **100% LLM-free** — never reference geometry kernels, physics solvers, UI code, or LLM SDKs from `Core/`.
   - Put every concrete component or study in its own folder under `src/projects/<Name>/` (see [`docs/creating-a-project.md`](../docs/creating-a-project.md)).
   - Develop features and bugfixes on a dedicated branch with unit tests (`ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests` guard architecture and documentation consistency automatically).
4. **Update documentation & schemas when adding settings:**
   - Adding a JSON configuration property requires updating [`docs/config-reference.md`](../docs/config-reference.md) and regenerating the corresponding file in `schemas/` (enforced automatically by `HandbookCoverageTests` and `PresetAndSchemaTests`).
5. **Open a Pull Request** referencing the plan work package you implemented, including unit tests and verification output.
