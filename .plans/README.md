# FluidForge Plans & Contributor Roadmap (`.plans/`)

This folder holds FluidForge's **active and upcoming technical plans**. Every document here is written so external contributors and AI assistants can immediately understand what is planned, why it matters, and exactly which files, interfaces, and verification tests to start from.

> **Historical plans** from completed Phases 1–4 are archived locally and excluded from the public repository so this directory stays concise and actionable.

---

## Active & Upcoming Plans

| Document | Topic | Milestone | Status |
| :--- | :--- | :--- | :--- |
| [`ROADMAP.md`](ROADMAP.md) | Strategic vision, architecture principles, and updated milestone sequence (FEM before LLM) | Master | Active |
| [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) | Curated backlog index of post-release improvements with direct links to each detailed spec | Wave 1–2 | Active |
| [`wave1_execution_status.md`](wave1_execution_status.md) | Wave 1 atomic commit log (`9d3cf2a..db05a43`), Reviewer consensus, and pending Linux server test handover | Wave 1 | Implemented (Server Tests Pending) |
| [`plan_backlog_vascular_and_solid_kernel.md`](plan_backlog_vascular_and_solid_kernel.md) | Thick-branch junction seam fix (1.1), 1D hydraulic ΔP calibration (1.2), and reusable **PicoGK Printable-Solid Kernel** (`Kernels/PicoGk/SolidPart/`) | Wave 1 | Implemented (Server Untested) |
| [`plan_backlog_optimization.md`](plan_backlog_optimization.md) | Configurable BoTorch init & budget warnings (2.1), failure-aware BoTorch GP (2.2), and native C# multi-objective `ParEGO` Bayes (2.3) | Wave 1 | Implemented (Server Untested) |
| [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md) | `snappyHexMesh` layer/$y^+_{P95}$ robustness (3.1), `UnsteadyStationary` multi-period guard (3.2), `FlowDistributionCv` (3.3), parallel determinism (3.4), lossless compaction & **Lifecycle-Aware Workflow Janitor** (4.1) | Wave 1–2 | Implemented (Server Untested) |
| [`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md) | **Two-Level Modular Pipeline ("Steckkastensystem"):** Level 1 in-variant `StagePipeline` (5.1) + Level 2 cross-loop `WorkflowGraph` (`workflow.json`) supporting arbitrary physics orderings | Phase 4.7 | Detailed Plan |
| [`plan_fem_and_topology_optimization.md`](plan_fem_and_topology_optimization.md) | **Structural FEM (`CalculiX` + `Gmsh C3D10`)** + **Overhang-Free 3D Topology Optimization (`VoxelSimpLangelaar` + PicoGK fluid-protection bracket)** + Dual-Scenario Validation (A & B) | Phase 5 (Before LLM) | Detailed Plan |
| [`phase5_docker_container.md`](phase5_docker_container.md) | Optional Docker / Apptainer container images (`base` / `full`) for zero-friction setup | Phase 6 | Open |
| [`phase5_llm_code_evolution.md`](phase5_llm_code_evolution.md) | Outer LLM-driven C# geometry & topology evolution loop backed by FluidForge's full multi-physics verification harness | Phase 6 | Concept / Open |

---

## How to Pick Up a Task & Contribute

1. **Choose a scoped work package** from [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) or any of the detailed `plan_*.md` documents above. Each plan lists exact C#/Python files, interfaces, configuration schemas, and verification tests.
2. **Verify your local setup** (no Linux CFD/FEM solvers are required for unit tests):
   ```powershell
   dotnet build FluidForge.sln
   dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5"
   ```
3. **Respect the Core vs. Project Architecture Boundary:**
   - Keep `src/FluidForge/Core/` strictly **problem-independent** — never reference geometry kernels or physics solvers from `Core/`.
   - Put every concrete component or study in its own folder under `src/projects/<Name>/` (see [`docs/creating-a-project.md`](../docs/creating-a-project.md)).
   - Develop features and bugfixes on a dedicated branch with unit tests (`ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests` guard architecture and documentation consistency automatically).
4. **Update documentation & schemas when adding settings:**
   - Adding a JSON configuration property requires updating [`docs/config-reference.md`](../docs/config-reference.md) and regenerating the corresponding file in `schemas/` (enforced automatically by `HandbookCoverageTests` and `PresetAndSchemaTests`).
5. **Open a Pull Request** referencing the plan work package you implemented, including unit tests and verification output.
