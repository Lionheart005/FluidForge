# Detailed Implementation Plan: Modular Two-Level Workflow & Multi-Stage Pipeline ("Steckkastensystem")

> **Scope:** Expands [`FUTURE_IMPROVEMENTS.md`](../FUTURE_IMPROVEMENTS.md) Item **5.1** into FluidForge's general-purpose, physics-agnostic **Two-Level Modular Architecture**:
> 1. **Level 1 — In-Variant `StagePipeline`:** Arbitrary sequences (and fail-fast gated chains) of simulations per variant (e.g., fine forward CFD + coarse reverse CFD, or FEM-first → CFD-second, or CFD → 1-Way FSI → FEM), with clean metric prefixing, per-stage mesh factors, mesh reuse, and typed artifact passing.
> 2. **Level 2 — Cross-Loop `WorkflowGraph` (`workflow.json`):** Seamless chaining of arbitrary optimization loops, candidate selection/filtering, geometry/part transformations, topology optimization steps, and batch evaluations — supporting **any** physics order (CFD → Solid → SIMP → Validation FEM, **or** FEM-first stability optimization → Wind-CFD + Load-FEM, **or** coupled multi-physics in a single loop).
>
> **Milestone Position:** Phase 4.7 — Core Foundation. Completed **before** Phase 5 (FEM & Topology Optimization) and Phase 6 (Engineering Control Room UI & Agent-Ready Verification Harness), so every new physics solver, external AI coding agent, and the read-only pipeline visualizer plug cleanly into one uniform, deterministic contract.  
> **Control Room Readiness Note:** The browser UI itself lives in Phase 6 ([`plan_control_room_and_agent_harness.md`](plan_control_room_and_agent_harness.md)); Phase 4.7 stays pure CLI/Core but already emits deterministic, machine-readable pipeline graphs (`workflow-graph.json` + ASCII/Mermaid via `--explain-workflow`) and preset-override metadata so the Control Room can visually render any workflow immediately without parsing C#.

---

## 1. Architectural Vision: Two Orthogonal Levels of Composability

Today, [`WorkflowController.cs`](../../src/FluidForge/Core/Pipeline/WorkflowController.cs) and [`OptimizeCommand.cs`](../../src/FluidForge/Cli/OptimizeCommand.cs) assume a single optimization loop with a homogeneous `SolverStage[]` sharing one `SimulationConfig`, one global `EffectiveMeshRefinementFactor`, and one unprefixed `PassiveParameters` namespace.

To achieve a true problem-independent building-block system ("Steckkastensystem") **without** overcomplicating simple projects, FluidForge separates composition into two clean layers:

```text
  ===========================================================================
  LEVEL 2: WorkflowGraph (optional workflow.json — chains loops & transforms)
  ===========================================================================
    [Step 1: Optimize]        [Step 2: Select]       [Step 3: Transform]
    e.g. Vascular Loop   ---> Top-3 / Pareto    ---> PrintableSolidBuilder
    (or FEM Tower Loop)       (or HITL Pause)        (or Wind-Domain Prep)
                                                            |
                                                            v
                              [Step 5: Evaluate]     [Step 4: TopologyOptimize]
                              e.g. Validation FEM <--- e.g. Voxel-SIMP (AM)
                              (or Wind CFD+FEM)        (or 2nd Optimize Loop)

  ===========================================================================
  LEVEL 1: StagePipeline (inside every Optimize or Evaluate step, per variant)
  ===========================================================================
    GeometryResult (+ Typed Artifacts + BoundaryZones)
          |
          v
    [Stage A: e.g. CfdForward (fine)]   -- Gate? --> [Stage B: CfdReverse (coarse)]
      -> Metrics: CfdForward_*                        -> Metrics: CfdReverse_*
      -> Artifacts: mesh.CfdForward,                  -> Optional ReuseMeshFrom: "CfdForward"
                    field.CfdForward.pressure         -> Artifacts: ...
          |
          v
    IObjectiveEvaluator (reads prefixed metrics from ANY combination of stages)
```

### Core Design Invariants
1. **100% Backward Compatibility:** Projects without `workflow.json` and without an explicit `Stages` array in `simulation.json` execute identically to today (unprefixed metric names, single `Optimize` loop).
2. **Strict Core Purity (`ArchitectureBoundaryTests`):** `src/FluidForge/Core/` remains 100% unaware of OpenFOAM, SU2, CalculiX, PicoGK, or SIMP. Solvers, meshers, transformers, and topology optimizers are registered in `Composition/` via declarative factory registries (`ISolverStageFactory`, `IVariantTransformerRegistry`, `ITopologyOptimizerRegistry`).
3. **Physics-Order Agnosticism:** No core class assumes "CFD runs before FEM" or "FEM is only a post-check":
   - *CFD-first → Solid → SIMP → Validation FEM* (Scenario A: distributor ring),
   - *FEM-first → CFD-second → Wind-Load FEM* (e.g., static tower stability first, then aerodynamic wind loading on top candidates),
   - *Simultaneous CFD + FEM inside one loop* with optional fail-fast gate (Scenario B: submarine/AUV hull or wind-loaded structure),
   are all expressed with the **exact same** 5 step primitives and Stage contracts.

---

## 2. Level 1: In-Variant `StagePipeline`

### 2.1 Upgrading `SolverStage` & Typed Variant Artifacts
Currently [`SolverStage.cs`](../../src/FluidForge/Core/Models/SolverStage.cs) is a 2-field record `(IMeshGenerator Mesher, ISimulationSolver Solver)`.

1. **Rich `SolverStage` Descriptor (`src/FluidForge/Core/Models/SolverStage.cs`):**
   - Preserve backward-compatible constructor `SolverStage(IMeshGenerator Mesher, ISimulationSolver Solver)` (sets `Id = ""`, `MetricPrefix = ""`, `RefinementFactorOverride = null`).
   - Add declarative metadata fields:
     - `string Id` (unique stage identifier within the pipeline, e.g., `"CfdForward"`, `"CfdReverse"`, `"FemStatic"`),
     - `string MetricPrefix` (defaults to `string.IsNullOrEmpty(Id) ? "" : $"{Id}_"`; explicit `""` disables prefixing for single-stage backward compatibility),
     - `string? ReuseMeshFromStageId` (optional: reuses the exact mesh path & cache entry from an earlier stage ID instead of relying solely on `ReferenceEquals(stage.Mesher)`),
     - `float? RefinementFactorMultiplier` (e.g., `1.0f` for fine forward CFD, `2.0f` for coarse reverse CFD — multiplied with the run's calibrated `EffectiveMeshRefinementFactor`, OR absolute `RefinementFactorOverride`),
     - `int? MaxSolverIterationsOverride` (per-stage solver iteration cap),
     - `string InputGeometryArtifactKey` (default `"geometry.primary"`, e.g., `"geometry.fluid"` for CFD stages vs. `"geometry.solid"` for FEM stages — so a single `GeometryGenerator` can emit BOTH fluid and solid STLs cleanly!),
     - `StageGateConfig? Gate` (fail-fast gate evaluated immediately after this stage completes!).

2. **Typed Artifacts & Boundary Zones on `GeometryResult` & `ModelRecord`:**
   - Extend [`GeometryResult.cs`](../../src/FluidForge/Core/Models/GeometryResult.cs) with:
     - `Dictionary<string, string> NamedGeometries` (e.g., `"geometry.fluid"`, `"geometry.solid"`, `"geometry.non_design"`, `"geometry.design_envelope"` — with `StlPath` automatically aliased as `"geometry.primary"`),
     - `List<BoundaryZoneSpec> BoundaryZones` (solver-agnostic geometric zone definitions — `Box`, `Cylinder`, `Sphere`, `PlaneHalfSpace`, `SurfacePatch` — carrying `Name`, `Role` such as `Mount`, `Load`, `FluidWall`, `NonDesign`, `ExcludeFromStressEval`, plus arbitrary `Parameters` dictionary).
   - Extend `ModelRecord.Artifacts` conventions (documented in `OutputConventions.cs`):
     - `geometry.<role>` (STLs/contours),
     - `zones.manifest` (JSON dump of `BoundaryZones` for external solvers/scripts & reproducibility),
     - `mesh.<stageId>` (mesh path per stage),
     - `case.<stageId>` (solver working directory per stage — used by `ArtifactJanitor` & compaction!),
     - `field.<stageId>.<fieldName>` (e.g., `field.CfdForward.surface_pressure` for 1-Way FSI handoff to FEM!).

3. **Clean Metric Prefixing & Stage Isolation (`WorkflowController.RunPipelineCore`):**
   - Today, `stage.Solver.Solve(meshPath, record, ...)` writes directly into `record.PassiveParameters`, causing Stage 2 to overwrite Stage 1's `PressureDrop`, `MeshCells`, `OpenFoam_Converged`, `YPlus_P95`, etc.
   - **Solution — Per-Stage Scoped Buffer (`StageExecutionContext`):**
     - Pass a temporary stage-scoped `ModelRecord` (or `StageResultBuffer`) into `stage.Mesher` and `stage.Solver`, **preserving full read access** to `record.Artifacts` and prior stage metrics (`PriorStageArtifacts` / `PriorMetrics`).
     - When `stage.Solver.Solve` returns:
       - Merge all newly written mesh metrics (`IMeshMetricsSource.LastMeshMetrics`, including `MeshCells`) and solver metrics into `record.PassiveParameters` prefixed with `stage.MetricPrefix` (e.g., `CfdForward_PressureDrop`, `CfdForward_MeshCells`, `CfdReverse_PressureDrop`, `CfdReverse_MeshCells`).
       - Copy stage-produced artifacts into `record.Artifacts` (auto-namespaced `case.<stageId>`, `mesh.<stageId>`, plus any explicit keys).
       - Keep **zero** changes required in existing solvers (`Su2Solver`, `OpenFoamSimpleSolver`)! They keep writing `"PressureDrop"` or `"Drag"` as usual, and `WorkflowController` transparently namespaces their outputs per `StageId`!
     - Eliminate the legacy SU2-only cell-count fallback (`MeshMetrics.PopulateSu2CellMetrics` in `WorkflowController.cs:619`): every mesher implements `IMeshMetricsSource` (including `GmshFemMesher` in Phase 5), and cell-limit checks evaluate against the stage's own `MeshCells`!

4. **Fail-Fast Stage Gates (`StageGateConfig`):**
   - Declared per stage in `simulation.json`:
     ```json
     "Gate": {
       "AbortOnStageFailure": true,
       "RequireConstraints": [
         { "Metric": "MaxVonMisesMPa", "Op": "<=", "Limit": 150.0 },
         { "Metric": "MassBalanceError", "Op": "<=", "Limit": 1.0 }
       ]
     }
     ```
   - Evaluated right after each stage completes:
     - If a gate constraint is violated, record a structured `ConstraintEvaluation` (marked with `StageId` and `IsGate = true`), set `record.Feasible = false`, `record.FailedStage = EvaluationFailureStage.StageGate`, **skip all subsequent expensive stages** (e.g., skipping 3D CFD after a 3-second FEM failure!), and return cleanly so the optimizer (including failure-/constraint-aware BoTorch!) still learns the exact continuous violation margin!

5. **Declarative Multi-Stage Configuration in `simulation.json`:**
   ```json
   "Stages": [
     {
       "Id": "CfdForward",
       "Solver": "OpenFoam",
       "SolverConfigFile": "solvers/openfoam_forward.json",
       "InputGeometry": "geometry.fluid",
       "RefinementFactorMultiplier": 1.0,
       "Gate": { "AbortOnStageFailure": true }
     },
     {
       "Id": "CfdReverse",
       "Solver": "OpenFoam",
       "SolverConfigFile": "solvers/openfoam_forward.json",
       "SolverOverrides": {
         "InletPatchName": "outlet_manifold",
         "OutletPatchPrefix": "inlet",
         "EndTime": 600
       },
       "InputGeometry": "geometry.fluid",
       "RefinementFactorMultiplier": 1.8
     }
   ]
   ```
   - Supports **both** separate solver JSON files (`solvers/openfoam_reverse.json`) **and** lightweight inline `SolverOverrides` on top of a base solver file (avoiding duplicate config maintenance!).
   - **`RequiredMetrics` Awareness:** Extend `IFitnessCalculator` with an optional default method `GetRequiredMetrics(IReadOnlyList<string> activeStageIds) => RequiredMetrics;` so multi-physics projects don't crash when a user temporarily toggles off an optional stage (closing Gap #5 from the earlier FEM outlook).
   - **Mesh Calibration & Journal Compatibility:**
     - `ConfigFingerprint` hashes the full resolved `Stages[]` list + each stage's solver overrides.
     - `MeshCalibration` calibrates the primary stage (or explicitly marked `"Calibrate": true` stage) while downstream stages scale via `RefinementFactorMultiplier` (or fixed `RefinementFactorOverride`).
     - `RunJournal` stores the merged multi-stage `ModelRecord` keyed by iteration, variant, stage-set hash, and factor — full deterministic `--resume`!

---

## 3. Level 2: Cross-Loop `WorkflowGraph` (`workflow.json`)

### 3.1 The Universal Handoff Contract: `CandidateCollection`
Every Level-2 `WorkflowStep` consumes a `CandidateCollection` (empty for an initial `Optimize` step) and emits a new `CandidateCollection`, persisted after every step as `results/<Project>/workflow/<stepId>/candidates.json`:

```json
{
  "stepId": "loop1_fluid_opt",
  "stepType": "Optimize",
  "status": "Completed",
  "candidates": [
    {
      "candidateId": "G7_V7",
      "sourceStepId": "loop1_fluid_opt",
      "parentCandidateId": null,
      "parameters": { "BranchingAlpha": 0.873, "..." : 0.0 },
      "metrics": {
        "CfdForward_PressureDrop": 412.3,
        "CfdForward_FlowDistributionCv": 3.8,
        "CfdReverse_PressureDrop": 680.1
      },
      "objectives": [ ... ],
      "constraints": [ ... ],
      "feasible": true,
      "paretoOptimal": true,
      "fitness": 0.94,
      "artifacts": {
        "geometry.fluid": "results/.../Gen7_Var7_fluid.stl",
        "graph.vascular": "results/.../Gen7_Var7_graph.json",
        "case.CfdForward": "results/.../OpenFoamCase_Gen7_Var7_CfdForward"
      }
    }
  ]
}
```
Notice how completely **problem-independent** this contract is: any step can trace lineage (`parentCandidateId`), read metrics from any prior step (namespaced as `<stepId>.<metric>` if merged across steps), and locate any geometry/mesh/field/zone file in `artifacts`.

### 3.2 The 5 Composable `WorkflowStep` Primitives

| Step Type | Interface / Engine | Input → Output | Key Options |
| :--- | :--- | :--- | :--- |
| **`Optimize`** | Runs `WorkflowController` with its own `Stages[]`, `Optimizer`, `Budget`, `Objectives/Evaluator`, and `Storage/Janitor` policy | Optional seed candidates (warm-start / narrowed bounds / parent geometry) → Full evaluated `CandidateCollection` | `SimulationOverrides`, `EvaluatorName`, `GeneratorName`, `SeedFromStep`, `WarmStartTopK` |
| **`Select`** | Built-in `CandidateSelector` (no project code needed!) | `CandidateCollection` → Filtered/ranked subset `CandidateCollection` | `Filter` (`FeasibleOnly`, custom metric expressions), `Strategy` (`TopK`, `ParetoFront`, `ParetoKnee`, `ParetoSpread`, `ExplicitIds`), `Count`, **`PauseForApproval`** (Human-in-the-Loop checkpoint!) |
| **`Transform`** | Project- or Kernel-provided `IVariantTransformer` (e.g., `VascularToSolidPreset`, `SimpReconstructSolid`, `CfdPressureToFemLoadMapper`) | Maps each candidate $c_i \mapsto c'_i$ by generating derived geometries/zones/masks and adding artifacts & geometry metrics | `Transformer` (registered name), `Options` (JSON bag), `Parallel` |
| **`TopologyOptimize`** | Pluggable `ITopologyOptimizer` (Phase 5: `VoxelSimpLangelaar`, optional `Voxwerk`, or `CalculixBeso`) | Maps each candidate's `DesignEnvelope` + `NonDesignMask` + `BoundaryZones` → density field + raw/reconstructed solid STL + compliance/volume metrics | `Backend`, `TargetVolumeFraction`, `MaxOverhangDeg`, `BuildDirection`, `LoadCaseRef`, `PreserveArtifacts` |
| **`Evaluate`** | Runs `WorkflowController.RunPipeline` in batch mode (no parameter optimizer) across every incoming candidate | Maps each candidate through a `StagePipeline` (e.g., CalculiX Validation FEM, Wind-CFD + Load-FEM, or `StandardFine` CFD) → enriched `CandidateCollection` | `Stages[]`, `EvaluatorName`, `ComputeFinalRanking` |

### 3.3 Concrete Workflow Examples (Demonstrating Full Openness)

#### Example 1 — Scenario A: Fluid Optimization → Top-3 → Printable Solid → AM Topology Opt → Validation FEM
```json
{
  "$schema": "../../../schemas/workflow.schema.json",
  "WorkflowName": "TwoTierRing_FluidToStruct",
  "Steps": [
    {
      "Id": "fluid_opt",
      "Type": "Optimize",
      "SimulationConfig": "simulation.json",
      "Stages": [
        { "Id": "CfdForward", "Solver": "OpenFoam", "SolverConfigFile": "solvers/openfoam_fwd.json" },
        { "Id": "CfdReverse", "Solver": "OpenFoam", "SolverConfigFile": "solvers/openfoam_rev.json", "RefinementFactorMultiplier": 1.8 }
      ]
    },
    {
      "Id": "pick_top3",
      "Type": "Select",
      "InputStep": "fluid_opt",
      "Strategy": "ParetoSpread",
      "Count": 3,
      "FeasibleOnly": true,
      "PauseForApproval": false
    },
    {
      "Id": "build_part_envelope",
      "Type": "Transform",
      "InputStep": "pick_top3",
      "Transformer": "VascularToSolidEnvelope",
      "Options": { "Mode": "TopoOptPrep", "WallThicknessMm": 1.8 }
    },
    {
      "Id": "fem_baseline",
      "Type": "Evaluate",
      "InputStep": "build_part_envelope",
      "Stages": [
        { "Id": "FemPre", "Solver": "CalculiX", "SolverConfigFile": "solvers/fem_static.json", "InputGeometry": "geometry.design_envelope" }
      ]
    },
    {
      "Id": "simp_am",
      "Type": "TopologyOptimize",
      "InputStep": "fem_baseline",
      "Backend": "VoxelSimpLangelaar",
      "TargetVolumeFraction": 0.35,
      "MaxOverhangDeg": 45.0,
      "BuildDirection": [0, 0, 1],
      "NonDesignArtifact": "geometry.non_design",
      "FluidVoidArtifact": "geometry.fluid"
    },
    {
      "Id": "reconstruct_solid",
      "Type": "Transform",
      "InputStep": "simp_am",
      "Transformer": "PicoGkSimpReconstruct",
      "Options": { "SubtractFluidVoid": true, "CutFunctionalFaces": true }
    },
    {
      "Id": "fem_validate",
      "Type": "Evaluate",
      "InputStep": "reconstruct_solid",
      "Stages": [
        { "Id": "FemValidate", "Solver": "CalculiX", "SolverConfigFile": "solvers/fem_static.json", "InputGeometry": "geometry.solid" }
      ]
    }
  ]
}
```

#### Example 2 — FEM-First → Wind-CFD Second (Tower Stability + Wind Validation)
```json
{
  "WorkflowName": "Tower_FemFirst_ThenWindCfd",
  "Steps": [
    {
      "Id": "static_stability_opt",
      "Type": "Optimize",
      "Stages": [
        { "Id": "FemGravity", "Solver": "CalculiX", "SolverConfigFile": "solvers/fem_gravity.json" }
      ]
    },
    {
      "Id": "pick_light_stiff",
      "Type": "Select",
      "InputStep": "static_stability_opt",
      "Strategy": "ParetoKnee",
      "Count": 5,
      "FeasibleOnly": true
    },
    {
      "Id": "wind_check",
      "Type": "Evaluate",
      "InputStep": "pick_light_stiff",
      "Stages": [
        { "Id": "CfdWind", "Solver": "OpenFoam", "SolverConfigFile": "solvers/openfoam_wind.json" },
        { "Id": "FemWindLoad", "Solver": "CalculiX", "SolverConfigFile": "solvers/fem_wind_fsi.json", "InputField": "field.CfdWind.surface_pressure" }
      ]
    }
  ]
}
```

#### Example 3 — Single-Loop Coupled Multiphysics (AUV / Submarine Hull)
Needs **no `workflow.json` at all** — just `Stages: [FemExternalPressure (with Gate), CfdHydro]` directly inside `simulation.json`!

### 3.4 Project Extensibility (`IWorkflowProjectDefinition`)
- Keep `IProjectDefinition` 100% unchanged for all existing projects!
- Add an optional extended interface `IWorkflowProjectDefinition : IProjectDefinition` (or default interface methods on `IProjectDefinition`):
  - `IVariantTransformer? ResolveTransformer(string name, ProjectContext context)` (falls back to built-in kernel transformers registered in `Composition/`),
  - `IFitnessCalculator? ResolveEvaluator(string name, ProjectContext context)` (allows Step 1 and Step 2 to use different evaluators if desired, defaulting to `CreateFitness`),
  - `IGeometryGenerator? ResolveGeometry(string name, ProjectContext context)` (allows chaining two different parametric loops if desired).

### 3.5 Persistence, Resume, Human-in-the-Loop & CLI Inspection
1. **Workflow State Machine (`workflow-state.json`):**
   - Tracks status per step (`Pending`, `Running`, `PausedForApproval`, `Completed`, `Failed`), step config SHA-256 fingerprint, output `candidates.json` path, and artifact pin leases for `ArtifactJanitor`.
   - Running `--resume` skips already `Completed` steps immediately, resumes inside an interrupted `Optimize` step via its `RunJournal`, or resumes right after a `PausedForApproval` checkpoint once the user edits/approves `selected_candidates.json`!
2. **Pre-Flight CLI Validation & Visual Graph Export (`--explain-workflow` & `--check`):**
   - `--explain-workflow <Project> [--format ascii|mermaid|json]`: Prints a clean execution graph of all Level-2 steps, nested Level-1 stages, metric prefixes, stage gates, artifact handoffs (`producer -> consumer`), active presets + explicit overrides, and Janitor pin boundaries — **without running any solver**:
     - `ascii` (default): crisp terminal flow diagram for fast CLI inspection,
     - `mermaid`: paste-ready `flowchart LR/TD` for docs, PRs, and agent summaries,
     - `json` (also auto-written as `workflow-graph.json` on `--check` and run startup): structured node/edge/metadata manifest consumed directly by the Phase 6 Engineering Control Room (`@xyflow/react`) to render the workflow visually alongside live step status from `workflow-state.json`.
   - `--check <Project>`: Validates statically before launching a server job:
     - All `InputStep` and `ReuseMeshFromStageId` references exist and are acyclic (DAG check),
     - Every stage's `InputGeometry` / `InputField` artifact is produced upstream,
     - Every solver/transformer/topology-optimizer name resolves cleanly,
     - Active preset vs. explicit override diff summary (flags any overridden quality gates clearly),
     - Budget vs. `InitialSamples` warnings (Item 2.1),
     - Required tool binaries exist (`doctor` integration).

---

## 4. Work Packages & Files

### Phase 4.7a — Level 1: Multi-Stage Pipeline Core
- [x] **MP.1 — Upgraded Core Contracts (`Core/Models/` & `Core/Interfaces/`):**
  - Extended [`SolverStage.cs`](../../src/FluidForge/Core/Models/SolverStage.cs) (`Id`, `ExplicitMetricPrefix`/`MetricPrefix`, `ReuseMeshFromStageId`, `RefinementFactorMultiplier`, `RefinementFactorOverride`, `MaxSolverIterationsOverride`, `InputGeometryArtifactKey`, `InputFieldArtifactKey`, `Gate`, `Calibrate`),
  - Added `BoundaryZones` (reusing `BoundaryZoneSpec`) and `NamedGeometries` + `ResolveGeometryPath` to [`GeometryResult.cs`](../../src/FluidForge/Core/Models/GeometryResult.cs),
  - Added `Stages`, `StageConfigDto`, `StageGateConfig`, `StageGateConstraintDto` to [`SimulationConfig.cs`](../../src/FluidForge/Core/Models/SimulationConfig.cs),
  - Added `GetRequiredMetrics(IReadOnlyList<string> activeStageIds)` default method on `IFitnessCalculator`, `EvaluationFailureStage.StageGate`, `ConstraintEvaluation` (`StageId`, `IsGate`), plus `IMeshReuseAdapter` and `ISolverStageFactory`.
- [x] **MP.2 — Scoped Multi-Stage Execution in `WorkflowController`:**
  - Refactored `RunPipelineCore` in [`WorkflowController.cs`](../../src/FluidForge/Core/Pipeline/WorkflowController.cs) to execute each stage into a scoped metric/artifact buffer, apply `MetricPrefix`, resolve `ReuseMeshFromStageId` (via `IMeshReuseAdapter` for OpenFOAM `polyMesh` cloning), evaluate `StageGate` for fail-fast early exit, remove the hardcoded SU2 cell-count fallback, preserve `Patch_*`/`geometry.*` in seeded `EvaluateVariant`, and hook per-stage compaction + multi-stage `ArtifactJanitor`.
- [x] **MP.3 — Declarative Stage Factory (`Composition/SolverStageFactory.cs`):**
  - Built extensible registry mapping `"OpenFoam"`, `"Su2"`, `"Su2_2D"` (plus `Register(...)` for Phase 5 `"CalculiX"`) + `SolverConfigFile` + schema-validated inline `SolverOverrides` (`JsonConfigLoader.LoadForProjectWithOverlay`, registered under `stages/<StageId>/<file>` in `ProjectContext.Loaded` for collision-free `effective-config.json` & `ConfigFingerprint`).
  - Updated `OpenFoamProjectDefinition`, `CfdProjectDefinitionBase`, `CalibrationCommand` (`SelectCalibrationStages`), and `OptimizeCommand` (`GetRequiredMetrics`).

### Phase 4.7b — Level 2: Workflow Orchestrator (`workflow.json`)
- [x] **MP.4 — Workflow Models & `CandidateCollection` (`Core/Workflow/`):**
  - Created `WorkflowConfig.cs`, `CandidateCollection.cs`, `WorkflowState.cs`, `WorkflowInterfaces.cs` (`IVariantTransformer`, `ITopologyOptimizer`, `IWorkflowProjectDefinition`, registries) in `src/FluidForge/Core/Workflow/`.
- [x] **MP.5 — `WorkflowOrchestrator` & Built-in `CandidateSelector` (`Core/Workflow/`):**
  - Implemented `WorkflowValidator` (DAG cycle check, `ReuseMeshFromStageId` ordering, artifact checks, solver/transformer resolution, budget vs `InitialSamples` warning, preset-override diff), `CandidateSelector` (`TopK`, `ParetoFront`, `ParetoKnee`, `ParetoSpread`, `ExplicitIds`, `FeasibleOnly`, `Filter`), `WorkflowGraphExporter` (`ascii`/`mermaid`/`json` + `workflow-graph.json`), and `WorkflowOrchestrator` (all 5 steps, `workflow-state.json`, `--resume` + intra-step `RunJournal`, `PauseForApproval` HITL, and pre-run `DownstreamRequiredTopK` + post-`Select` `IArtifactPinRegistry` pinning).
- [x] **MP.6 — CLI Integration (`Cli/WorkflowCommand.cs`, `Program.cs`):**
  - Auto-detected `workflow.json` (or `--workflow <file>`), added `--explain-workflow [--format ascii|mermaid|json]` and `--check`, added `ConfigSchema.Validate` on `workflow.json`, and exported `schemas/workflow.schema.json` + updated `schemas/simulation.schema.json`.

### Phase 4.7c — Reference Multi-Case CFD Project & Verification
- [x] **MP.7 — Two-Case CFD Reference Project & Integration Test:**
  - Created `src/projects/BiDirPipe/` (asymmetric PicoGK diffuser/S-duct with Level-1 `CfdForward` fine + `CfdReverse` coarse via `SolverOverrides`, plus Level-2 `workflow.json`: `bidir_opt -> pick_best`), updated `ProjectRegistryTests.cs`, and added 18 unit/regression tests in `tests/FluidForge.Tests/ModularWorkflowPipelineTests.cs` covering both CFD-first and FEM-first orderings, fail-fast gates, HITL pause/resume, Janitor pinning, and schema validation.
- [x] **MP.8 — Documentation & Schema Enforcement:**
  - Wrote [`docs/modular-workflows.md`](../../docs/modular-workflows.md), updated [`docs/config-reference.md`](../../docs/config-reference.md), regenerated `schemas/*.schema.json`, and verified `ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests` all pass.

---

## 5. Verification Checklist
- [x] All existing single-stage projects (`_Template2D`, `_Template3D`, `_TemplateInternal3D`, `_TemplateVascular3D`, `TwoTierRing`) run identically with zero breaking changes.
- [x] `ArchitectureBoundaryTests` confirms `Core/` and `Core/Workflow/` have zero concrete solver or kernel imports.
- [x] Unit tests cover: metric prefixing, `ReuseMeshFromStageId` (direct + OpenFOAM `IMeshReuseAdapter`), per-stage `RefinementFactorMultiplier`, fail-fast `StageGate` skip + margin recording, `CandidateSelector` (`TopK`, `ParetoFront`, `ParetoKnee`, `ParetoSpread`, `ExplicitIds`), `PauseForApproval` + `--resume` + intra-step `RunJournal`, cross-step `ArtifactJanitor` pinning & multi-stage compaction, `--explain-workflow` (`ascii`/`mermaid`/`json` `workflow-graph.json` emission), `--check`, and both CFD-first and FEM-first step orderings (`18/18` in `ModularWorkflowPipelineTests`, `88/88` targeted suite, `1398/1399` full Windows Debug suite; `0` warnings / `0` errors in WSL Linux Release build).
- [x] Linux integration test (local WSL Ubuntu-24.04, OpenFOAM v2506 + PicoGK 26.2) ran a real 2-stage OpenFOAM workflow (`BiDirPipe`: `CfdForward` fine 16,512 cells, ΔP = 58.40 Pa, 0.0000% mass balance error + `CfdReverse` coarse 5,363 cells, ΔP = 88.10 Pa, DiodeRatio = 1.5087 + Fine-Mesh Champion Verification `FineVerified = 1`, ranking stable + Level-2 `Select` `pick_best` + `--resume` deterministic skip in 0.1 s) end-to-end in 1m46s.

---

## 6. Execution & Handover Notes (Completed 2026-12-16)
- **Peer Reviewer Consensus (`APPROVE`):**
  - Pre-Decision Review refinements adopted: `JsonConfigLoader.LoadForProjectWithOverlay<T>` with explicit `ConfigSchema.Validate` and `stages/<StageId>/<file>` section keys; Core-pure `IMeshReuseAdapter` implemented by `OpenFoamSnappyMesher` for safe `constant/polyMesh` cloning; deduplicated multi-stage `ArtifactJanitor.CompactVariant`; `AbortOnStageFailure` default `true`; pre-run `DownstreamRequiredTopK` propagation before `Optimize`; single-stage calibration filtering (`Calibrate: true`).
  - Post-Implementation Review findings fixed & regression-tested: `ConfigSchema.Validate` on `workflow.json`, non-mutating `SimulationConfig` clone + `stepContext.Loaded["simulation.json"]` update in `BuildStepProjectContext`, intra-step `RunJournal` wiring in `CliWorkflowControllerFactory.PrepareStepJournal`, and `Patch_*` -> `SurfacePatches` / `geometry.*` -> `NamedGeometries` restoration in seeded `WorkflowController.RunPipelineCore`.
- **Environment & Gotchas Learned:**
  - `MeshCalibration.Mode` only accepts `"Manual"` or `"Auto"` (not `"Off"`).
  - Running `FluidForge` in WSL Release mode requires `libpicogk.26.2.so` and `libpicogk.so` in `src/FluidForge/bin/Release/net9.0/` (copied from `bin/Debug/net9.0/`) plus sourcing `/usr/lib/openfoam/openfoam2506/etc/bashrc`.
- **Next Milestone (Handover):** Proceed to **Phase 5 — Structural FEM (`CalculiX` + `Gmsh C3D10`), Tested FEM Presets & Overhang-Free 3D Topology Optimization** ([`plan_fem_and_topology_optimization.md`](plan_fem_and_topology_optimization.md)). Note that `/usr/bin/gmsh` and `/usr/bin/ccx` are already installed in local WSL Ubuntu-24.04 for fast local verification.
