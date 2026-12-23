# FluidForge Plans & Contributor Roadmap (`.plans/`)

This folder holds FluidForge's **active and upcoming technical plans**. Every document here is written so external contributors and AI coding agents can immediately understand what is planned, why it matters, and exactly which files, interfaces, and verification tests to start from.

> **Completed & Retired Plans:** All completed plans (Phases 1–6, Wave 1, SI-1..SI-9) and retired/unpursued concepts (`phase5_docker_container.md`, `phase5_llm_code_evolution.md`) live exclusively in [`.oldOrNotPursued/`](.oldOrNotPursued/). This folder holds only active and upcoming plans.

---

## Active & Upcoming Plans

| Document | Topic | Milestone | Status |
| :--- | :--- | :--- | :--- |
| [`ROADMAP.md`](ROADMAP.md) | Master strategic vision ("Agent-Authored, Deterministically Verified", 100% LLM-free Core) & milestone sequence | Master | Active |
| [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) | **Long-Term Strategic Outlook & Technical Direction (Phases 8–10):** critical evaluation of modern CFD/FEM solvers, cost-aware multi-fidelity, voxel/SDF & verified ML-ready datasets, optional GPU-LBM (`XLB`), shells/thermo-mechanics/2-way FSI, adjoints (`SU2_CFD_AD`), active-learning surrogates & explicit non-goals | Phases 8–10 | Active |
| [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) | Curated backlog index of open work packages (SI-10/11 & Phases 7–10) | Phases 7–10 | Active |
| [`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md) | **Organic & Technical Fin / Heat-Exchanger Kernel (`Kernels/PicoGk/HeatExchanger/`)** + staged **OpenFOAM Thermal CFD** (Convection + Multi-Region CHT) & Thermal Presets | Phase 7 | **Next — Detailed Plan Ready** |
| [`plan_open_two_fluid_kernel.md`](plan_open_two_fluid_kernel.md) | **Open two-fluid kernel** (German): any scalar field becomes a part with two separated fluids; field operators, interchangeable form sources, flow feedback, competing form families, laminar CHT, high-resolution STL export. No target shape in the kernel | After Phase 7 | **Ready to implement** |
| [`brief_seal_nose_heat_exchanger.md`](brief_seal_nose_heat_exchanger.md) | **Project brief** (German) for the agent that builds `SealNoseHeatExchanger`: open form search, fixed function and envelope; attach it in the Control Room | After Phase 7 | Ready; needs the kernel plan first |
| [`konzept_seal_nose_heat_exchanger.md`](konzept_seal_nose_heat_exchanger.md) | **Showcase concept "seal nose"** (German): round air-to-air heat exchanger | After Phase 7 | Decided (E1–E11) |
| [`plan_small_improvements.md`](plan_small_improvements.md) | **Open small improvements:** SI-10 private GitHub home for local projects, SI-11 Gmsh curvature setting in threshold mode | Any time | **2 open items** |
| [`fluidforge_modern_cfd_fem_solver_strategy.md`](fluidforge_modern_cfd_fem_solver_strategy.md) | Source strategy analysis of modern CFD/FEM methods (evaluated and integrated into [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md)) | Reference | Evaluated (2026-12-19) |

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
