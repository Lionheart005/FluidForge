# Future Improvements & Active Engineering Backlog

This document indexes FluidForge's **open post-Wave-1 work packages** across modular multi-physics orchestration, structural FEM & topology optimization, the independent Engineering Control Room & Agent Harness, thermal fin/heat-exchanger engineering, and optional outer-loop code evolution.

> **Completed Wave 1 Backlog (Archived):** Earlier backlog items **1.1–4.1** (Vascular junction seam fix, 1D hydraulic ΔP calibration, reusable PicoGK `SolidPart` Kernel, BoTorch init/budget warnings & failure-aware GP, native C# multi-objective `ParEGO`, `snappyHexMesh` layer controls & deterministic decomposition, `UnsteadyStationary` multi-period guard, `FlowDistributionCv`, and lossless compaction / `ArtifactJanitor`) have been **implemented (`9d3cf2a..db05a43`), locally tested (`1374/1374`), live-verified on `BIC_4`**, and archived in [`.oldOrNotPursued/`](.oldOrNotPursued). Optional full-core `TwoTierRing` fine-tuning (`addLayersControls` & 1D ΔP cross-check) will ride along naturally during Phase 5c Scenario A.

---

> **Status 2026-12-18:** Phase 6 (item **3.1**, [`plan_control_room_and_agent_harness.md`](.oldOrNotPursued/plan_control_room_and_agent_harness.md)) and the small improvements SI-1..SI-9 ([`plan_small_improvements.md`](plan_small_improvements.md)) are **implemented on branch `phase6-control-room`** (review and real-server test by the engineer pending). Phases 5.1 (**2.3**), 5.2 (**2.4**), and 5.3 (**2.5**) are **complete** (2026-12-17). **Next step to implement:** Phase 7 (item **4**) after the merge. Binding rule for all items: real optimizations run at **`StandardFine`**; `FastAndDirty`/`Medium` presets are for testing and exploration only.

---

## 1. Multi-Simulation & Modular Multi-Physics Orchestration (Phase 4.7 — Complete)

### 1.1 Two-Level Modular Workflow Pipeline ("Steckkastensystem")
- **Area:** Core Pipeline & Workflow Orchestration
- **Effort / Difficulty:** Medium–High
- **Why It Matters:** Real engineering components require evaluating a geometry across multiple operating points (e.g., forward + reverse flow) or chaining multiple physics loops in arbitrary order (CFD → Solid → AM-SIMP → FEM, or FEM-first → Wind-CFD, or coupled CFD+FEM with fail-fast gates).
- **Where to Start:** [`src/FluidForge/Core/Models/SolverStage.cs`](../src/FluidForge/Core/Models/SolverStage.cs), [`src/FluidForge/Core/Pipeline/WorkflowController.cs`](../src/FluidForge/Core/Pipeline/WorkflowController.cs), and new `src/FluidForge/Core/Workflow/`.
- **Key Deliverables:**
  1. **Level 1 (`StagePipeline`):** Declarative `Stages[]` in `simulation.json`, automatic metric prefixing, typed `NamedGeometries` + `BoundaryZones`, `ReuseMeshFromStageId`, per-stage refinement multipliers, and fail-fast `StageGateConfig`.
  2. **Level 2 (`WorkflowGraph` via `workflow.json`):** 5 composable step primitives (`Optimize`, `Select` incl. HITL `PauseForApproval`, `Transform`, `TopologyOptimize`, `Evaluate`) communicating via `CandidateCollection`.
  3. **Visual & Static Inspection:** `--check` and `--explain-workflow [--format ascii|mermaid|json]` auto-emitting `workflow-graph.json` for direct visual rendering in the Phase 6 Control Room.
- **Detailed Plan:** [`plan_modular_workflow_pipeline.md`](.oldOrNotPursued/plan_modular_workflow_pipeline.md)

---

## 2. Structural FEM, Presets & Overhang-Free 3D Topology Opt (Phase 5, 5.1, 5.2 & 5.3 — Complete)

> **Review 2026-12-16:** Phase 5 works end-to-end, but its verification covers only stocky geometry. `FastAndDirty` (`C3D4`) is off by −33 % to −69 %, a plain 100 × 4 × 2 mm strut fails to mesh with `Medium`/`StandardFine`, the stress metric is non-conservative at supports, SIMP pressure loads are physically wrong, and both scenarios lack consistent load cases. Item **2.3** below is the next step to implement.

### 2.1 Structural FEM (`CalculiX` + `Gmsh C3D10`) & Tested FEM Presets
- **Area:** Structural Physics Solver & Presets
- **Effort / Difficulty:** High
- **Why It Matters:** Adds verified structural mechanics alongside FluidForge's CFD capabilities, with curated, benchmark-tested solver presets (`Fem:StaticLinear:FastAndDirty`, `Medium`, `StandardFine`) and material presets (`PLA`, `AlSi10Mg`, `Ti6Al4V`, etc.) so engineers and external agents have trustworthy defaults.
- **Where to Start:** New `src/FluidForge/Solvers/Fem/` (`FemOptions.cs`, `FemPresetLibrary.cs`, `GmshFemMesher.cs`, `CalculixSolver.cs`).
- **Key Gates:** Singularity-safe Von-Mises evaluation (`ExcludeFromStressEval` / $P_{99}$), rigid-body detection, and `< 2%` analytical verification against Cantilever Beam & Lamé Pressurized Cylinder theory.

### 2.2 Overhang-Free 3D Topology Optimization (`VoxelSimpLangelaar`) & Dual-Scenario Validation
- **Area:** Additive-Manufacturing Topology Optimization
- **Effort / Difficulty:** High
- **Why It Matters:** Generates self-supporting $45^\circ$ organic structural skeletons directly around fluid channels using Langelaar's layer-wise AM filter, bracketed by a PicoGK boolean reconstruction guaranteeing zero alteration of internal fluid ducts and verified by `CalculiX` `C3D10` FEM.
- **Where to Start:** New `scripts/topology/voxel_simp_langelaar.py` and `SimpReconstructionTransformer.cs` in `Kernels/PicoGk/SolidPart/`.
- **Detailed Plan:** [`plan_fem_and_topology_optimization.md`](.oldOrNotPursued/plan_fem_and_topology_optimization.md)

### 2.3 Physics & Verification Hardening (Phase 5.1 — Complete 2026-12-17)
- **Area:** FEM presets & mesher, stress evaluation, gates, SIMP loads, verification suite, preset policy, test hygiene
- **Effort / Difficulty:** Medium–High (12 work packages, one commit each)
- **Why It Matters:** FluidForge promises deterministic, physically accurate results. That promise only holds if presets are problem-independent (from small hydraulic valves to large structures), stress metrics are conservative, gates reject only implausible physics instead of blocking valid runs, and every "verified" claim is backed by literature benchmarks across geometry classes and scales.
- **Key Deliverables:**
  1. FEM presets with `C3D10` everywhere and relative, wall-thickness-aware sizing; robust mesher with retry ladder instead of over-strict quality aborts.
  2. Conservative, mesh-independent stress metrics; equilibrium and energy-consistency gates; CalculiX log scanning.
  3. SIMP loads/BCs consistent with CalculiX (pressure along surface normals); independent printability check; physical filter radius.
  4. Literature benchmark suite (NAFEMS LE1/LE10, plate with hole, thin strut, thin tube, scale test, singularity detection) with `verification-report.json`.
  5. **`StandardFine` as production default** with `ResultGrade` (`Final` / `Exploration`), startup banner, validator warning, and budgets separated from presets.
  6. Physically meaningful `TwoTierRing` (internal pressure) and `WindTower` (flow-consistent load) scenarios.
  7. Removal of environment-dependent nonsense tests and fix of the `ExecutableResolver` silent binary substitution they exposed.
- **Detailed Plan:** [`plan_phase5_1_physics_hardening.md`](.oldOrNotPursued/plan_phase5_1_physics_hardening.md)

### 2.4 Phase 5.2 — Practical FEM Completion (Complete — 2026-12-17)
- **Area:** FEM Meshing Pipeline, Budget Policy, Load Cases, AM Material Realism & Verification Suite
- **Effort / Difficulty:** Medium–High (5 atomic work packages)
- **Detailed Plan:** [`plan_phase5_2_fem_mesh_and_budget.md`](.oldOrNotPursued/plan_phase5_2_fem_mesh_and_budget.md)
- **Key Deliverables:**
  1. **WP5.2.1 — Controlled Element-Budget Scaling (`ElementBudgetPolicy: Fail | ScaleToFit`):** Compute $h_{\text{fit}} = h \cdot (N / (0.9 \cdot N_{\max}))^{1/3}$ down to a hard `t_min` floor (`≥ 1` element through wall thickness), publish `Fem_BudgetCapped = 1`, grade honestly via `ResultGrading` (`Exploration` unless `Fem_MeshConverged = 1`); plus OpenFOAM `maxGlobalCells` audit.
  2. **WP5.2.2 — Surface remeshing of PicoGK/SIMP parts before Gmsh:** Isotropic surface remeshing/decimation of marching-cubes STLs (`TwoTierRing`: 1.9 M facets, 650 cm³) to target `h` with watertightness and volume/deviation checks, unblocking CalculiX validation of reconstructed AM parts.
  3. **WP5.2.3 — C3D10 notch extrapolation / Gauss-point evaluation & 3D `ν > 0` hole-plate reference:** Settle the remaining 2/36 benchmark checks honestly without tuning, and add a `ν > 0` 3D elasticity reference (Sternberg & Sadowsky 1949; Folias & Wang 1990).
  4. **WP5.2.4 — Multi-Load Cases, Distributing Coupling & Centrifugal Loads:** Single-mesh multi-`*STEP` envelope in CalculiX + multi-load-case SIMP (prevents single-load mechanisms), `Moment` / `RemoteForce` via `*COUPLING, TYPE=DISTRIBUTING` (torque & singularity-free bolt seats), and `Centrifugal` (`*DLOAD, CENTRIF` for rotors/impellers).
  5. **WP5.2.5 — AM Material Realism:** `OrthotropicFdm` (`*ELASTIC, TYPE=ENGINEERING CONSTANTS` + `*ORIENTATION` along build direction) + `Fem_MaxPrincipalStressMPa` (Rankine) and `Fem_MaxBuildDirStressMPa` (interlayer Z-tension) in parser & `.vtu`.

### 2.5 Phase 5.3 — Advanced Structural Multiphysics & Solver Speed (Complete — 2026-12-17)
- **Area:** 1-Way FSI, Stability/Dynamics & Parallel FEM Solvers
- **Detailed Plan:** [`plan_phase5_3_fem_multiphysics_and_solver_speed.md`](.oldOrNotPursued/plan_phase5_3_fem_multiphysics_and_solver_speed.md)
- **Key Deliverables:**
  1. **1-Way CFD → FEM Spatial Surface Pressure Mapping (`LoadSource: CfdSurfacePressureField`):** Map OpenFOAM/SU2 wall pressure fields directly onto FEM surface faces (`*DSLOAD` / consistent nodal tractions) with a hard `< 1 %` force & moment conservation gate.
  2. **Linear Buckling (`*BUCKLE`) & Modal Frequency (`*FREQUENCY`):** Essential for slender/aero structures (`WindTower`, struts, fins) where buckling load factor (`Fem_BucklingLoadFactor`) or vortex-shedding resonance (`Fem_FirstNaturalFreqHz` vs. Strouhal frequency) governs before static yield.
  3. **Fast Parallel Direct Solver Support (`PaStiX` / `PARDISO`):** Detect/use `ccx` with PaStiX (`SOLVER=PASTIX`) in `CalculixSolver` & `sim.ps1 doctor` to cut 4M-DOF `StandardFine` solves from ~40 min (single-threaded PCG) down to ~2 min.
  4. *(Later / Separate Scope: Shell elements `S6`/`S8R` for wings/large thin panels, ASME VIII-2 stress linearization, nonlinear contact/plasticity; thermal/thermo-mechanical coupling sits in Phase 7.)*

---

## 3. Engineering Control Room UI & Agent-Ready Verification Harness (Phase 6 — Implemented 2026-12-18, review pending)

### 3.1 Independent TypeScript Browser Control Room (`studio/`) — Zero Built-In LLM
- **Area:** Visual Verification, Usability & Trust Boundary
- **Effort / Difficulty:** Medium–High
- **Why It Matters:** Makes AI-authored FluidForge projects completely transparent and auditable for engineers — **without embedding any LLM inside FluidForge** (preserving 100% deterministic physics and supporting any external workspace agent such as Claude Code, Antigravity, Codex, or Cursor).
- **Key Deliverables:**
  1. **1-Click Agent Handover:** Structured Problem Brief + Preset Picker + Allowed-Deviation Notes → generates `AGENT_BRIEF.md` & `constraints_lock.json` + 1-click "Copy Agent Prompt" (initial & refinement).
  2. **Independent Trust Boundary:** Separate TypeScript/Node bridge (`studio/server/`) independently runs `git status`/`git diff` on `src/FluidForge/**` + SHA-256 verification of `constraints_lock.json` vs. `effective-config.json` (impossible for C# edits to hide) and highlights every Preset Override in a dedicated Diff Table.
  3. **Pre-Flight Visual Verification:** Deterministic Python headless renderer (`scripts/visualization/render_inspection_sheet.py`) creating 3-view + isometric + cross-section + color-coded `BoundaryZones` + Min/Max parameter-extreme PNG sheets, paired with a read-only visual pipeline diagram (`@xyflow/react` from `workflow-graph.json`) and `design_summary.md`.
  4. **Run Monitoring & Server Sync:** Manual "Sync from Server" button (`sim.ps1 pull-meta`), Plotly.js Fitness/Pareto/Constraint plots, TanStack Table of all evaluated variants & abort rates, full preset dump, and Stop/Restart/HITL-Approval controls.
  5. **Structured `diagnose.json` & Optional MCP Facade:** Machine-readable run diagnostics and optional zero-LLM local MCP tool wrapper.
- **Detailed Plan:** [`plan_control_room_and_agent_harness.md`](.oldOrNotPursued/plan_control_room_and_agent_harness.md)

---

## 4. Thermal & Finned Heat-Exchanger Engineering (Phase 7)

### 4.1 Organic & Technical Fin / Heat-Exchanger Geometry Kernel (`Kernels/PicoGk/HeatExchanger/`)
- **Area:** Thermal Geometry Kernel (PicoGK)
- **Effort / Difficulty:** Medium–High
- **Why It Matters:** Extends FluidForge's biomimetic/LEAP-71-inspired geometry toolbox to coolers, cold plates, and heat exchangers — supporting both technical fins (straight, wavy, pin-fin, radial/helical, offset-strip) and growing, branching, spatially graded organic lamellae & TPMS-hybrid structures with built-in AM manufacturability checks.

### 4.2 Staged OpenFOAM Thermal CFD (Convection → Multi-Region CHT) & Tested Thermal Presets
- **Area:** Thermal CFD Physics (OpenFOAM)
- **Effort / Difficulty:** High (split into two controlled stages)
- **Key Deliverables:**
  1. **Stage 7b (1-Region Convective Heat Transfer):** `simpleFoam`+`T` / `buoyantSimpleFoam`, energy-balance error gate (`<= 2%`), $Nu$/$R_{\text{th}}$/$\dot{Q}$/PEC metrics, analytical laminar/Gnielinski benchmarks, and tested `Thermal:Convection:*` presets.
  2. **Stage 7c (Multi-Region Conjugate Heat Transfer):** `chtMultiRegionSimpleFoam` with coupled solid-fin conduction, analytical fin-efficiency benchmark (`< 5%`), and `Thermal:CHT:*` presets.
- **Detailed Plan:** [`plan_heat_exchanger_fin_kernel.md`](plan_heat_exchanger_fin_kernel.md)

---

## 5. Optional Autonomous Outer-Loop Code Evolution (Phase 8)

### 5.1 Multi-Generation Topology Evolution Wrapper
- **Area:** Optional Outer Automation Layer
- **Effort / Difficulty:** Research / Experimental
- **Why It Matters:** Builds directly on Phase 6's `diagnose.json`, Inspection Sheets, and independent integrity verification to optionally automate multi-generation topology evolution (`<Project>_E01`, `_E02`, ... / OpenEvolve / MAP-Elites) while keeping `src/FluidForge/` 100% LLM-free.
- **Detailed Plan:** [`phase5_llm_code_evolution.md`](phase5_llm_code_evolution.md)
