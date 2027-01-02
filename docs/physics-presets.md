# Physics Presets, Configuration Layers & Schemas

> **See also:**
> - [Complete Configuration Key Reference](config-reference.md)
> - [Creating a New Project](creating-a-project.md)

FluidForge uses **progressive disclosure**: new projects pick a curated preset in `simulation.json` and only override the settings they care about, while advanced users can inspect or override every underlying solver and mesher parameter.

---

## 0. Preset Policy — `StandardFine` Is the Production Default (Phase 5.1)

- **Every real optimization and every reported or exported result uses `*:StandardFine`.** It is the only level verified against literature (§2.1, [FEM guide §6](fem-guide.md#6-verification-benchmarks)). `FastAndDirty` and `Medium` are for smoke tests, pipeline development and screening only.
- **Shorthands** `External2D`, `External3D`, `Internal3D` and `Fem` resolve to `…:StandardFine`; all project templates use `StandardFine`.
- **Presets set accuracy, not budget.** `MaxIterations`, `VariantsPerIteration` and `AutoStop` are chosen by the project for its problem; no preset sets them.
- **`ResultGrade`.** Every run, `results.csv` row, candidate and exported STL (`<stl>.resultgrade.json`) carries `ResultGrade: "Final"` or `"Exploration"`. `Final` requires `StandardFine` for every stage that produced the reported metrics, no overridden preset-owned numerical key (unless the mesh-convergence check passed), and all gates passed. Runs with a lower level print `[PRESET] EXPLORATION ONLY …` at start-up, in `--check` and in `--print-config`; `WorkflowValidator` warns with `WF_NON_FINAL_PRESET` and `WF_PRESET_OVERRIDDEN`.
- **Preset-owned keys** (mesh sizing, element order, quality gates, solver tolerances) belong to the preset. This includes the OpenFOAM plausibility gates the presets leave at the code default (`MaxMassBalanceErrorPercent`, `MinLayerCoveragePercent`, `LayerCoverageGate`, `TreatUnconvergedAsFailed`, `MinUnsteadyIterations`, `MinUnsteadyPeriods`): a project that sets one of them is graded `Exploration` like any other preset override. A project file that overrides one is reported as `[PRESET-OVERRIDE]` in `--print-config`, `--check` and `effective-config.json` (`PresetOverrides`). Project files should define the load case/physics only (material, supports, loads, fluid properties).
- **Refinement per physics.** A calibrated mesh factor is inherited only by stages of the same solver family (`InheritCalibration: true` to opt in across families): a CFD factor never scales the FEM element size.

---

## 1. Configuration Layer Precedence

Values are merged at the `JsonNode` level from general to specific (nested objects merge additively, except the top-level `ResultMetrics` dictionary, which a layer replaces as a whole; scalars and arrays overwrite; unknown keys abort startup with typo suggestions):

| Layer | Source | Scope |
|---|---|---|
| **Layer 1** | Compiled code defaults (`SimulationConfig`, `Su2SolverOptions`, `GmshMesherOptions`, `Gmsh2DMesherOptions`, `OpenFoamOptions`) | Framework baseline |
| **Layer 1.5** | **`Preset`** in `simulation.json` (`SimulationPresets`) | Curated domain + accuracy overlay for `simulation.json` and `solvers/*.json` |
| **Layer 2** | `src/projects/<Name>/*.json` | Committed project overrides |
| **Layer 3** | `config/*.local.json` | Gitignored machine-wide escape hatch |
| **Layer 4** | `src/projects/<Name>/*.local.json` | Gitignored project+machine escape hatch |

Use `"Preset": ""` or `"Preset": "Custom"` to disable Layer 1.5 completely.

> **Auto Mesh Calibration & Presets:** In `"MeshCalibration": { "Mode": "Auto" }`, specifying `MeshRefinementFactor` in a project JSON aborts startup to avoid ambiguity. However, if you start from a `FastAndDirty` or `StandardFine` preset (which sets `Manual` + `MeshRefinementFactor`) and override `"MeshCalibration": { "Mode": "Auto" }` in your project `simulation.json`, FluidForge ignores the preset's `MeshRefinementFactor` cleanly.

---

## 2. The Preset Matrix

Preset names are `Domain:FlowRegime:Accuracy`. All presets are currently `Turbulent`; laminar presets do not exist. The former two-part names (`Domain:Accuracy`) still work and print a notice once; both names give the same configuration.

> **Tier names (renamed 2026-12-18).** The tiers are named after how fine they are: **`FastAndDirty`** (coarse, quick checks), **`Medium`** (screening) and **`StandardFine`** (production default, verified). Former names still load and print a notice once: `FastConcept` → `FastAndDirty`, `StandardRans` (CFD) and `Standard` (FEM) → `Medium`, `VerificationFine` → `StandardFine`. Results and `effective-config.json` files written before the rename show the former names; they denote the same presets.

> Only the highest level (`StandardFine`) was checked against literature, see the [validity table](#21-validity) and the [FEM verification suite](fem-guide.md#6-verification-benchmarks). `FastAndDirty` and `Medium` are exploration levels.

| Preset Name | Domain | Accuracy | Calibration & Mesh | SU2 Budget & $y^+$ | Verification |
|---|---|---|---|---|---|
| `External2D:Turbulent:FastAndDirty` | `External2D` | `FastAndDirty` | `Manual` (`1.5`), 200c farfield | 1500 iters, Cauchy `1e-4`, $y^+=1.5$ | `Off` |
| `External2D:Turbulent:Medium` | `External2D` | `Medium` | `Auto` (5% tol), 500c farfield | 3000 iters, Cauchy `5e-5`, $y^+=1.0$ | `FinalTopN` (3, 1 step) |
| `External2D:Turbulent:StandardFine` | `External2D` | `StandardFine` | `Manual` (`0.5`), 500c farfield, BL growth `1.15`, surface cells 0.0015 chord (0.003 × factor 0.5), wake 5 chords | 10000 iters, Cauchy `5e-6` (floor `2e-6`), $y^+=0.8$, `SlopeLimiterFlow: VAN_ALBADA_EDGE` *(parameter-free; `VenkatLimiterCoeff: 0.5` only matters if a Venkatakrishnan limiter is configured)*, `FreestreamNuFactor: 3.0` | `Off` |
| `External3D:Turbulent:FastAndDirty` | `External3D` | `FastAndDirty` | `Manual` (`1.5`), Prism, `DetailBox: false` *(OF: 60 cells/$L$, auto layers)* | 2000 iters, Cauchy `1e-4`, $y^+=2.0$ *(OF: $50$, `EndTime` 2000, `ConvergenceCheckInterval` 500, `TrailingWindowFraction` 0.30)* | `Off` |
| `External3D:Turbulent:Medium` | `External3D` | `Medium` | `Auto` (5% tol), Prism, `DetailBox: false` *(OF: 120 cells/$L$, auto layers)* | 3000 iters, Cauchy `5e-5`, $y^+=1.5$ *(OF: $50$, `EndTime` 4000, `ConvergenceCheckInterval` 1000, `TrailingWindowFraction` 0.30)* | `FinalTopN` (3, 1 step) |
| `External3D:Turbulent:StandardFine` | `External3D` | `StandardFine` | `Manual` (`0.8`), Prism, `DetailBox: true`, `VolumeGrowthRate: 0.15`, BL growth `1.2`, coverage `1.5` *(OF: 200 cells/$L$, auto layers)* | 8000 iters, Cauchy `1e-5` (floor `1e-6`), $y^+=1.0$, `VAN_ALBADA_EDGE` *(OF: $30$, 2nd-order turb., `EndTime` 10000, `ConvergenceCheckInterval` 1000, `TrailingWindowFraction` 0.30)* | `Off` |
| `Internal3D:Turbulent:FastAndDirty` | `Internal3D` | `FastAndDirty` | `Manual` (`1.5`), `BaseCellSizeMm: 0` (10 cells/$D_h$), auto layers | `EndTime` 2000 (`ConvergenceCheckInterval` 500, `TrailingWindowFraction` 0.30), `ResidualTarget` `5e-4`, $y^+ \approx 50$, `PressureDrop` | `Off` |
| `Internal3D:Turbulent:Medium` | `Internal3D` | `Medium` | `Auto` (5% tol), `BaseCellSizeMm: 0` (20 cells/$D_h$), auto layers | `EndTime` 4000 (`ConvergenceCheckInterval` 1000, `TrailingWindowFraction` 0.30), `ResidualTarget` `1e-4`, $y^+ \approx 50$, `PressureDrop` | `FinalTopN` (3, 1 step) |
| `Internal3D:Turbulent:StandardFine` | `Internal3D` | `StandardFine` | `Manual` (`1.0`), `BaseCellSizeMm: 0` (32 cells/$D_h$, at least 12 across the smallest port), auto layers | `EndTime` 10000 (`WriteInterval` 500, `ConvergenceCheckInterval` 1000, `TrailingWindowFraction` 0.30), `ResidualTarget` `5e-5`, surface fully at 32 cells/$D_h$, $y^+ \approx 30$, 2nd-order turb., `PressureDrop` | `Off` |
| `Fem:Structural:FastAndDirty` | `Fem` | `FastAndDirty` | `Manual` (`1.0`), `C3D10`, relative sizing $h=\min(L/12,\,t_{min}/1)$, curvature 12 per circle | CalculiX `StaticLinear` / `Buckling` / `Frequency`, equilibrium/energy gates | `Off` |
| `Fem:Structural:Medium` | `Fem` | `Medium` | `Manual` (`1.0`), `C3D10`, $h=\min(L/25,\,t_{min}/2)$, curvature 24 per circle | CalculiX `StaticLinear` / `Buckling` / `Frequency`, equilibrium/energy gates | `FinalTopN` (re-check with `StandardFine`) |
| `Fem:Structural:StandardFine` | `Fem` | `StandardFine` | `Manual` (`1.0`), `C3D10`, $h=\min(L/50,\,t_{min}/3)$, curvature 48 per circle, mesh-convergence check $h \to h/1.5$ (standalone & Top-K Champions; single mesh inside optimization loops) | CalculiX `StaticLinear` / `Buckling` / `Frequency`, equilibrium/energy gates, stress-singularity detection | `FinalTopN` (Top 3, runs full $h \to h/1.5$ check) |
| `TopoOpt:Native:FastAndDirty` (short `TopoOpt:FastAndDirty`) | `TopoOpt` | `FastAndDirty` | grower step only: `VoxelsPerMinMember` 2 ($h=d_{min}/2$) | `SolverTolerance` `1e-4`, `FinalSolverTolerance` `1e-5`, `MaxIterations` 80 | – |
| `TopoOpt:Native:Medium` (short `TopoOpt:Medium`) | `TopoOpt` | `Medium` | grower step only: `VoxelsPerMinMember` 3 ($h=d_{min}/3$) | `SolverTolerance` `1e-4`, `FinalSolverTolerance` `1e-6`, `MaxIterations` 120 | – |
| `TopoOpt:Native:StandardFine` (short `TopoOpt:StandardFine`, `TopoOpt`) | `TopoOpt` | `StandardFine` | grower step only: `VoxelsPerMinMember` 3 ($h=d_{min}/3$, RAM-safe) | `SolverTolerance` `1e-5`, `FinalSolverTolerance` `1e-6`, `MaxIterations` 200 | – |
| `Thermal:Convection:FastAndDirty` | `Thermal` | `FastAndDirty` | `Manual` (`1.5`), `BaseCellSizeMm: 0` (10 cells/$D_h$), auto layers | `buoyantSimpleFoam`, `EndTime` 2000, $y^+ \approx 50$, `Prt = 0.85`, energy balance `Warn` (10%) | `Off` |
| `Thermal:Convection:Medium` | `Thermal` | `Medium` | `Auto` (5% tol), `BaseCellSizeMm: 0` (20 cells/$D_h$), auto layers | `buoyantSimpleFoam`, `EndTime` 4000, $y^+ \approx 50$, `Prt = 0.85`, energy balance `Fail` (2%) | `FinalTopN` (3, 1 step) |
| `Thermal:Convection:StandardFine` | `Thermal` | `StandardFine` | `Manual` (`1.0`), `BaseCellSizeMm: 0` (32 cells/$D_h$, ≥ 12 smallest port), auto layers | `buoyantSimpleFoam`, `EndTime` 10000, $y^+ \approx 30$, 2nd-order turb., `Prt = 0.85`, energy balance `Fail` (2%) | `Off` |
| `Thermal:CHT:FastAndDirty` | `Thermal` | `FastAndDirty` | `Manual` (`1.5`), `BaseCellSizeMm: 0` (10 cells/$D_h$), conformal `splitMeshRegions -cellZonesOnly`, `AddLayers: false` | `chtMultiRegionSimpleFoam`, `OuterIterations` 500, `ResidualTarget` `1e-3`, `MaxInterfaceOrphanFaces: 0`, coupled energy balance `Warn` (10%), `TotalHeatTransfer` + `PressureDrop` | `Off` |
| `Thermal:CHT:Medium` | `Thermal` | `Medium` | `Auto` (5%), `BaseCellSizeMm: 0` (20 cells/$D_h$), conformal `splitMeshRegions -cellZonesOnly`, `AddLayers: false` | `chtMultiRegionSimpleFoam`, `OuterIterations` 2000, `PCG/DIC` + `PBiCGStab/DILU`, `MaxInterfaceOrphanFaces: 0`, coupled energy balance `Fail` (2%), `TotalHeatTransfer` + `PressureDrop` | `FinalTopN` (3, 1 step) |
| `Thermal:CHT:StandardFine` | `Thermal` | `StandardFine` | `Manual` (`1.0`), `BaseCellSizeMm: 0` (32 cells/$D_h$, ≥ 12 smallest port), conformal `splitMeshRegions -cellZonesOnly`, `AddLayers: false` | `chtMultiRegionSimpleFoam`, `OuterIterations` 4000, `PCG/DIC` + `PBiCGStab/DILU`, `MaxInterfaceOrphanFaces: 0`, coupled energy balance `Fail` (2%), `TotalHeatTransfer` + `PressureDrop` | `Off` |
| `Thermal:CHTLaminar:FastAndDirty` | `Thermal` | `FastAndDirty` | `MeshRefinementFactor` `1.5`, surface level 1/1, `AddLayers: false` | `chtMultiRegionSimpleFoam`, `TurbulenceModel: laminar`, `OuterIterations` 1200, `ResidualTarget` `2e-4`, coupled energy balance `Fail` (2%), `TotalHeatTransfer` + `PressureDrop` + `HeatRecovery` | – |
| `Thermal:CHTLaminar:Medium` | `Thermal` | `Medium` | `MeshRefinementFactor` `1.25`, surface level 1/2, `AddLayers: false` | `chtMultiRegionSimpleFoam`, `TurbulenceModel: laminar`, `OuterIterations` 2500, `ResidualTarget` `1e-4`, coupled energy balance `Fail` (2%), `TotalHeatTransfer` + `PressureDrop` + `HeatRecovery` | – |
| `Thermal:CHTLaminar:StandardFine` | `Thermal` | `StandardFine` | `MeshRefinementFactor` `1.0`, surface level 2/2, `AddLayers: false` | `chtMultiRegionSimpleFoam`, `TurbulenceModel: laminar`, `OuterIterations` 4000, `ResidualTarget` `5e-5`, coupled energy balance `Fail` (2%), `TotalHeatTransfer` + `PressureDrop` + `HeatRecovery`; `Cht_MaxRe_Est > 2000` (`Cht_LaminarRegimeExceeded`) or unknown Re (`Cht_ReynoldsUnknown`) → `Exploration` | – |

**Mixed precision (`SPDP`).** The `FastAndDirty` and `Medium` tiers of `External3D:Turbulent`, `Internal3D:Turbulent` and `Thermal:Convection` set `MixedPrecision: true`: OpenFOAM runs in `SPDP` (single-precision fields, double-precision linear-solver sums) when an `SPDP` build is installed (explicit `OpenFoamSpdpBashrcPath`, a `platforms/*SPDP*` build under the DP root, or `~/software/openfoam-spdp`, same `WM_PROJECT_VERSION`), otherwise cleanly in `DP` with a log note. Only the flow solvers (`simpleFoam`/`buoyantSimpleFoam`/`potentialFoam`/`chtMultiRegionSimpleFoam`) use `SPDP`; meshing and `checkMesh` always stay `DP`. The metric `OpenFoam_UsedSpdp` documents the precision actually used (`1` = `SPDP`, `0` = `DP`). `StandardFine` fingerprints are unchanged. `StandardFine` and all `Thermal:CHT*` presets stay `DP` (coupled CHT energy-balance gates); opt in manually with `"MixedPrecision": true`.

CHT presets set `AddLayers: false` on purpose: prism layers on multi-region baffle interfaces are fragile in OpenFOAM v2506, so the wall resolution comes from the region surface refinement (`RefinementLevelMax`). `PressureDrop` is the bottleneck `max(Δp_region)` over all fluid regions.

$L$ = bounding-box diagonal, $t_{min}$ = minimum wall thickness (inward ray casting); see the [FEM guide](fem-guide.md). No physics preset sets a hardware element limit: the element budget is derived from `Simulation.MaxRamGb` (default 2M when unset; legacy `MaxElements` in `fem.json` stays valid with a deprecation warning). Above the budget every FEM preset uses `ElementBudgetPolicy: ScaleToFit`: $h$ is coarsened to fit the budget, but never beyond $t_{min}$ (`FemTooManyElements`). The result carries `Fem_BudgetCapped = 1` and is `Exploration` unless the mesh-convergence check passes. `ElementBudgetPolicy: Fail` rejects such variants instead.

**Shorthands:** `"External2D"` → `"External2D:Turbulent:StandardFine"`, `"External3D"` → `"External3D:Turbulent:StandardFine"`, `"Internal3D"` → `"Internal3D:Turbulent:StandardFine"`, `"Fem"` → `"Fem:Structural:StandardFine"`, `"Thermal"` → `"Thermal:Convection:StandardFine"` (production default since Phase 5.1), `"TopoOpt"` → `"TopoOpt:Native:StandardFine"`.

**Structural FEM names (WP 7.5-FEM.3C).** The FEM presets cover `StaticLinear`, `Buckling` and `Frequency` (the analysis type comes from `solvers/fem.json`), so they are called `Fem:Structural:*`. The former names `Fem:StaticLinear:FastAndDirty|Medium|StandardFine` (and the old tiers `Fem:StaticLinear:FastConcept|Standard|VerificationFine`) remain full aliases: they resolve to the same preset, print a one-time `[CONFIG] Notice`, and hash identically (`ConfigFingerprint`, spec fingerprint and `MeshCalibration` fingerprint use the former name), so existing projects, journals and calibrations continue unchanged.

**Grower presets (`TopoOpt:*`).** Accuracy-only presets for the native C# grower, set on a `TopologyOptimize` step (`"Preset"` or `Options.Preset`), never in `simulation.json` or a stage (`[CONFIG]` error). They set only `VoxelsPerMinMember`, `SolverTolerance`, `FinalSolverTolerance` and `MaxIterations`; explicit step `Options` win. $d_{min}$, $R$, $L_{br}$ and the memory forecast are still derived from printer / design space (WP 7.5-FEM.2 §E); no hardware limit is part of a preset.

> **External3D OpenFOAM Overlay:** All `External3D:*` presets also carry a `solvers/openfoam.json` overlay (`DomainMode: "External3D"`, `Drag`/`Lift` metrics, scale-invariant auto-meshing with `CellsPerCharacteristicLength` = 60 / 120 / 200 and automatic `NearfieldBox`/`WakeBox` `refinementRegions`, `TargetYPlus` = 50 / 50 / 30, `SecondOrderTurbulence: true` in `StandardFine`) so projects using `OpenFoamProjectDefinition` in external mode inherit calibrated defaults automatically.
>
> **Single-Fidelity Calibration Remains the Default:** None of the curated presets enables `MultiFidelity`. All `Medium` presets remain the automatic calibration default for optimizations (`MeshCalibration.Mode = "Auto"`, `ChampionVerification.Mode = "FinalTopN"`), evaluating every variant at full calibrated fidelity. By contrast, `StandardFine` represents the manual high-detail reference tier without automatic mesh calibration or post-run verification (`MeshCalibration.Mode = "Manual"`, `ChampionVerification.Mode = "Off"`). See **Section 6** below before enabling `TwoStageFilter`.

### 2.1 Validity

All nine presets are **steady, incompressible (constant density) and isothermal** (no energy equation) and treat the flow as **fully turbulent**. They make no statement about heat transfer, compressibility, laminar-turbulent transition or unsteady flow.

| Presets | Solver / turbulence model | Validated range | Validated with (`StandardFine`, November 2026) | Not validated |
|---|---|---|---|---|
| `External2D:Turbulent:StandardFine` | SU2, SA | Re = 6 · 10⁶ | NACA 0012: $C_D$ +1.0 % (0°) / +2.1 % (10°) vs. NASA TMR; $C_L$ −1.0 % at 10° vs. TMR corrected to incompressible (Prandtl-Glauert) | other Re, stall, second independent 2D case |
| `External3D:Turbulent:StandardFine` | SU2, model set by the project (benchmark: SST) | Re = 1.2 · 10⁷ | DARPA SUBOFF bare hull: $C_T$ −1.5 % (one mesh) | other Re, SA, massively separated flow |
| `External3D:Turbulent:StandardFine` | OpenFOAM, k-omega SST | Re = 1.2 · 10⁷ | DARPA SUBOFF bare hull: $C_T$ +1.3 % (+1.2 / +1.6 % with mesh factor ± 5 %) | other Re, massively separated flow |
| `Internal3D:Turbulent:StandardFine` | OpenFOAM, k-omega SST | Re = 10⁵ (pipe; manifold 1.3 · 10⁴ – 3.9 · 10⁴; step Re_H = 3.6 · 10⁴) | smooth pipe: friction +1.5 % (+1.9 / +3.3 % with mesh factor ± 5 %); five-outlet manifold (Tomor & Kristóf 2016, Re 13,200–39,200): all 15 flow shares within the measurement error with a short inlet (14 of 15 with a 35 D inlet); held-out backward-facing step (Re_H = 36,000): reattachment 5.78 H, −7.7 % vs. 6.26 H; mesh study of two branched parts: pressure drop ≤ 1.0 %, outlet shares ≤ 0.4 percentage points between the two finest meshes (a variant with wider outlets missed the share limit: 2.9 points at one slowly exchanging outlet pair) | pipe bends, heat transfer, Re outside 10⁴–10⁵, mesh independence of the step; below Re ≈ 10,000 the wall functions are doubtful, below Re ≈ 4,000 the flow may not be turbulent |
| all `*:Turbulent:Medium` and `*:Turbulent:FastAndDirty` | as above | none | not compared with literature | everything; meant for ranking and screening |

Notes:

- The 2D limiter was chosen among eleven schemes on the same NACA 0012 case; the straight pipe partly benefits from errors that cancel.
- The model error of the wall functions grows with Re (−3.6 % at Re = 10⁶ in a 1D pipe calculation).
- A part can contain several regimes. For vascular projects the **Reynolds number of every channel** is calculated from the 1D network: smallest and largest value appear in the log and in `results.csv` (`ChannelReynoldsMin`, `ChannelReynoldsMax`). Both are length averages per channel, converted to the fluid and flow rate of `solvers/openfoam.json`. A warning appears for a turbulence model below Re 4,000, for wall functions (`TargetYPlus` ≥ 15) below Re 10,000, and when the 1D calculation uses another fluid or flow rate than the CFD case. Warnings never stop a run. Projects without a 1D network are not checked.

### 2.2 Scale-Invariant OpenFOAM Auto-Meshing & 3D Cell Limits

- **Scale-invariant cell sizing (`BaseCellSizeMm = 0`):** All `Internal3D:*` and `External3D:*` OpenFOAM presets set `BaseCellSizeMm = 0` (Auto mode). Instead of a fixed millimeter background grid, cell sizes scale automatically from the characteristic geometry length:
  - **`Internal3D`:** Scales from hydraulic diameter $D_h$ using `CellsPerCharacteristicLength` (`FastAndDirty = 10`, `Medium = 20`, `StandardFine = 32`).
  - **`External3D`:** Scales from body length $L$ using `CellsPerCharacteristicLength` (`FastAndDirty = 60`, `Medium = 120`, `StandardFine = 200`) and automatically generates `NearfieldBox` (surface level − 1) and `WakeBox` (surface level − 2) `refinementRegions`. Streamwise the near box runs from 0.25 $L$ upstream to 0.75 $L$ downstream and the wake box from 0.5 $L$ to 3 $L$. Across the flow each axis is sized on its own: the body extent plus 0.1 $\ell$ (near) or 1.0 $\ell$ (wake). Here $\ell = \max(\text{smaller cross-flow extent}, 0.5 L)$ is the section scale. A body on a symmetry or ground plane is measured as its mirrored whole, and its boxes start at the plane. For a compact body this is the classic centre ± 0.6 / 1.5 × size. Until Phase 5.1 both cross-flow axes used the largest extent and were centred on the symmetry plane. For a slender mast (60 × 22 × 160 mm on Z0) this made the near box ±96 mm wide in the 22 mm direction, while it ended at 96 mm height on the 160 mm mast. The result was more than 24 M cells at `StandardFine`, and the run was SIGKILLed by the out-of-memory killer on a 23 GB machine.
  - **Backward compatibility:** Setting an explicit `BaseCellSizeMm > 0` in `solvers/openfoam.json` bypasses auto-sizing and keeps 100% backward-compatible fixed-mm behavior.
- **Physics-based boundary layers (`BoundaryLayerLayers = 0` & `TargetYPlus`):** When `BoundaryLayerLayers = 0` (Auto mode in all 6 presets), FluidForge computes the layer count automatically from `TargetYPlus` (`FastAndDirty = 50.0`, `Medium = 50.0`, `StandardFine = 30.0`) and the local surface cell size, setting `firstLayerThickness = 2 * y_p` with `relativeSizes false`. OpenFOAM uses `nutUSpaldingWallFunction` with `omegaWallFunction` (`blending binomial`) and `kqRWallFunction` (`kLowReWallFunction` for `TargetYPlus <= 5`). Avoid $y^+$ 0.5–15 with k-omega SST: the friction error there is 4–9 %. If the layer coverage fails the gate, the mesher retries with thicker first layers (1:10, then 1:4 of the surface cell). Setting `BoundaryLayerLayers > 0` keeps explicit manual layer counts.
- **Second-order turbulence (`SecondOrderTurbulence`):** Enabled (`true`) in `*:StandardFine` (`bounded Gauss linearUpwind`) and `false` in `FastAndDirty` / `Medium`.
- **3D cell-count safeguards (`MaxCells3D` / `MaxGlobalCells` / `MaxLocalCells`):**
  - **Defaults:** `MeshCalibration.MaxCells3D = 15_000_000`, `OpenFoam.MaxGlobalCells = 15_000_000`, and `OpenFoam.MaxLocalCells = 4_000_000` (in serial runs with `MpiCores == 1`, `maxLocalCells` automatically scales up to `MaxGlobalCells`).
  - **Protection:** Prevents out-of-memory (RAM overflow) crashes and multi-hour miscalculations from accidentally over-refined 3D meshes.
  - **What happens at the cap:** `MaxCells3D` rejects the finished mesh (`CellLimitExceeded`). `MaxGlobalCells` / `MaxLocalCells` do not: `snappyHexMesh` stops refining and returns a valid mesh in which some regions stay coarser than requested. FluidForge detects this in the `snappyHexMesh` log, prints `[MESH][WARN] snappyHexMesh hit maxGlobalCells/maxLocalCells cap …` and reports `Mesh_BudgetCapped = 1` (else `0`). The flag does not change `ResultGrade`; check it before trusting a result, and raise the limit or use a coarser mesh setting for all variants.
  - **How to adjust:** Override per project in `src/projects/<Name>/simulation.json` (`MeshCalibration.MaxCells3D`) or `solvers/openfoam.json` (`MaxGlobalCells` / `MaxLocalCells`), or set machine-specific limits (e.g., workstation vs. HPC server) in `config/simulation.local.json` (survives every `sim.ps1 deploy`).
  - **How to disable:** Set `"MaxCells3D": 0` to disable the upper cell-count limit completely (in both optimization and calibration) when very large, high-detail meshes are required.

---

### 2.3 Wall-Resolved OpenFOAM Layers (expert option, not a preset)

The presets use wall functions ($y^+ \approx 30$ / $50$) because they mesh reliably on branched geometry and agree with the literature benchmarks within about 1.5 %. Findings from November 2026 for k-omega SST:

- **$y^+ \approx 0.5$ to $2$ is the least accurate choice**: the official `turbulentFlatPlate` case is 4 to 8 % low in skin friction there; $y^+ \approx 5$ to $10$ is 1 to 6 % high (plate and pipe). Only $y^+ \lesssim 0.1$ reaches about 1 %; wall functions at $y^+$ 30 to 100 are within 1 to 3 % on the plate.
- **Wall-resolved runs** ($y^+ \approx 0.04$ to $0.1$, about 40 layers, growth 1.2) gave +0.3 % for the straight pipe and +0.1 % for SUBOFF (test cases outside the pipeline). This works on smooth bodies only: on branched channels snappyHexMesh builds less than 60 % of the layers.
- **What it would take:** `TargetYPlus: 0.1` and `MinFirstLayerToSurfaceCellRatio: 0` in `solvers/openfoam.json`, plus two changes that are **not implemented**: more than 28 layers and relaxed layer quality limits in snappyHexMesh. The aspect-ratio rejection of such meshes (3000 to 7000 at the wall, above `checkMesh`'s 1000) was removed in Phase 5.1 (§2.4).

### 2.4 Gate Audit (Phase 5.1)

A gate must reject physically invalid or unconverged results and must never block a valid computation. Every gate below has a stated reason and is tested on both sides (one case rejected, one accepted). FEM gates are listed in the [FEM guide §4–5](fem-guide.md#4-meshing-node-reordering--quality-gates).

| Gate | Threshold | Why | Two-sided test | Audit result |
|---|---|---|---|---|
| `checkMesh` topology/geometry (closed cells, negative volume, …) | any failed check | the finite-volume discretization is invalid | `OpenFoamSolverTests.MeshQualityParser_*` (`Mesh OK` accepted, `Failed 2 mesh checks` rejected) | kept |
| `checkMesh` aspect ratio | OpenFOAM: 1000 | — | same test: AR 6850 as the only failure accepted with a warning; AR + negative volume rejected | **changed**: was a hard failure; wall-normal prism layers of wall-resolved meshes reach AR 3000–7000 (§2.3) and gave the best literature agreement. Accuracy is governed by non-orthogonality and skewness, which stay hard gates |
| `MaxNonOrthogonality` | 65° | snappyHexMesh `meshQualityDict` default; beyond ≈ 65–70° the non-orthogonal correction becomes inaccurate/unstable | 48.2° accepted, 74.5° rejected | kept |
| `MaxSkewness` | 4 | snappyHexMesh `maxInternalSkewness` default; interpolation error grows with skewness | 2.15 accepted, 5.2 rejected | kept |
| Layer coverage | < `MinLayerCoveragePercent` (50 %) fail; < 85 % fail unless `LayerCoverageGate: Warn` (the `FastAndDirty` presets set `Warn`, see below); < 95 % warning | missing layers put $y^+$ outside the wall-function range on that part of the wall (inconsistent wall treatment) | 92.5 % accepted, 18 % rejected (`OpenFoamSolverTests`, `OpenFoamLayerRobustnessTests`); `FastAndDirty` 53 % accepted with a warning, `Medium`/`StandardFine` 53 % rejected (`LayerCoverageGateTierTests`) | kept; the mesher **retries** with thicker first layers (1:10, then 1:4 of the surface cell) before failing |
| Mass balance | `MaxMassBalanceErrorPercent` 1 % | conservation of the converged solution | 0.2 % accepted, 2.5 % rejected (`OpenFoamConvergenceAndPostProcessorTests`) | kept |
| Convergence | `ResidualTarget`, Cauchy window (SU2), drift check | an unconverged field is not a result | convergence-judge tests | kept |
| `MaxCells3D`, `MaxGlobalCells`, `MaxLocalCells`, FEM `MaxElements` | resource limits | protect memory and run time — not physics gates | config tests | kept; documented as resource guards (set `0` to disable `MaxCells3D`). Capped meshes are marked: `Fem_BudgetCapped`, `Mesh_BudgetCapped` |

**Layer coverage at `FastAndDirty` (decision E6, 2026-12-18).** The `FastAndDirty` OpenFOAM presets (`Internal3D`, `External3D` overlay) set `LayerCoverageGate: Warn`. At 10 cells per hydraulic diameter the surface cells are so coarse that snappyHexMesh cannot extrude complete layers on small parts (`_TemplateInternal3D` reaches about 53 %), so the 85 % gate would reject every variant and the tier would be useless for its purpose: checking a pipeline quickly. Its results are `Exploration` anyway, and the tier says so at startup. The hard minimum (`MinLayerCoveragePercent`, 50 %) still fails a mesh whose layers largely collapsed, and `Medium` / `StandardFine` keep `Fail`. Other resolution-dependent gates were checked one by one and keep their thresholds at every tier: non-orthogonality, skewness, mass balance and convergence judge the solution itself, not how fine the mesh is, so a coarse mesh that fails them gives no usable number at all.

### 2.5 Mesh Calibration for Optimizations

`MeshCalibration.Mode = "Auto"` (default of all `Medium` presets) looks for the **cheapest mesh that still ranks designs like the finest preset**. Optimization needs comparable variants, not absolute accuracy.

1. **Reference:** base design and two designs inside `ParameterBounds`, run with `<Domain>:<Flow>:StandardFine` (project overrides still apply). One extra run per design on a 5 % different mesh measures how much the reference itself scatters (`MeshNoiseRuns`). Results are cached in `calibration/reference_cache.json` until settings, geometry or code change.
2. **Candidates:** the optimization preset with mesh factor 1.0, then coarser while accepted, finer if rejected.
3. **Accepted** when every design converges in the same wall regime, differences between designs are reproduced within `MaxRankingDeviation` (default 25 %) and no metric deviates more than `MaxAbsoluteDeviation` (default 10 %) from the reference. A constant offset is fine.
4. **Selected:** the cheapest accepted mesh. The log states the speed-up and which design differences the mesh cannot resolve.
5. **Final check:** the best three designs are re-evaluated with `StandardFine` (`ChampionVerification.Reference`).

Both limits, the probe designs (`Probes: "ThreeVariants"` or `"BaseOnly"`) and the scatter runs are ordinary settings in `simulation.json`. `"BaseOnly"` and `MeshNoiseRuns: 0` cut the reference cost for expensive SU2 3D cases to one run. `Criterion: "Absolute"` keeps the classic grid convergence study.

## 3. CLI Transparency (`--print-config` & `--dump-preset`)

- **Inspect the full preset catalog:**
  ```powershell
  dotnet run --project src\FluidForge -- --dump-preset
  ```
- **Materialize a preset's complete effective JSONs (to stdout or a folder):**
  ```powershell
  dotnet run --project src\FluidForge -- --dump-preset External3D:Turbulent:Medium
  dotnet run --project src\FluidForge -- --dump-preset External2D:Turbulent:Medium --out .\inspected-preset
  ```
- **Inspect effective configuration + provenance for any project:**
  ```powershell
  dotnet run --project src\FluidForge -- Naca2D --print-config
  ```
  Outputs flat `KEY=VALUE` lines for `SimulationConfig` (consumed by `scripts/sim-runner.sh`) followed by commented `# --- Provenance & Solver Options ---` sections showing every overridden key's origin (`preset:...`, `src/projects/...`, or `*.local.json`) and effective `solvers/*.json` values.

---

## 4. VS Code JSON Schemas (`schemas/`)

All configuration JSON files support a top-level `"$schema"` reference (ignored by `ConfigSchema` and `JsonConfigLoader` at runtime):

| Config File | Schema Path (from `src/projects/<Name>/`) |
|---|---|
| `simulation.json` | `"../../../schemas/simulation.schema.json"` |
| `project.json` | `"../../../schemas/project.schema.json"` |
| `solvers/su2.json` | `"../../../../schemas/su2.schema.json"` |
| `solvers/gmsh.json` (3D) | `"../../../../schemas/gmsh.schema.json"` |
| `solvers/gmsh.json` (2D) | `"../../../../schemas/gmsh2d.schema.json"` |
| `solvers/openfoam.json` | `"../../../../schemas/openfoam.schema.json"` |

Regenerate schemas after modifying configuration classes:
```powershell
dotnet run --project src\FluidForge -- --export-schemas schemas
```

---

## 5. Symmetry, Multi-Point & Turbulence Model Guidance

- **3D Half-Model Symmetry (`SymmetryPlane`):** Set `"SymmetryPlane": "Y0"` (keeps $Y \ge 0$) or `"Z0"` (keeps $Z \ge 0$) in `solvers/gmsh.json` and/or `solvers/su2.json`. FluidForge automatically synchronizes the plane between mesher and solver, clips full-body STLs cleanly at the symmetry plane, aligns boundary-layer extrusion vectors onto the plane, emits `MARKER_SYM= ( Symmetry )`, and halves `REF_AREA` so reported `CD`/`CL` remain exact full-body coefficients (alongside `SymmetryFactor = 2` and `DragForceN`).
- **Multi-Point Evaluation (`OperatingPoints`):** Configure a list of `{ "Name", "Velocity", "AngleOfAttackDeg", "Weight" }` entries in `solvers/su2.json` to evaluate multiple flight/operating points sequentially on the same mesh without re-meshing. Per-point results are recorded as `<Metric>_OP1`, `<Metric>_OP2`, ... alongside weighted top-level averages.
- **Turbulence Models & Low-$Re$ Transparency:** `TurbulenceModel` supports `"SA"` (Spalart-Allmaras) and `"SST"` (Menter $k$-$\omega$ SST). Whenever $0 < Re_L < 5 \times 10^5$, SU2 logs an explicit `[WARNING]` explaining that fully turbulent RANS ignores laminar separation bubbles.

---

## 6. Geometry Best Practices & Multi-Fidelity Caveats

### Recommended 3D Geometry Setup (Fixed Size, Relative Parameters, Smoothing Off)
- **Keep `UseStlSmoothing` disabled (`false`, default) unless explicitly needed:** `StlSmoother` applies Laplacian premelting, Taubin smoothing, and axis-wise bounding-box rescaling. This can subtly deform thin trailing edges, sharp features, or planar `Internal3D` inlet/outlet flanges (and is skipped by `MultiPatchFluidExporter`). Enable it intentionally (`true`) only for coarse organic voxel/`Lattice` hulls where voxel staircases interfere with Gmsh prism extrusion.
- **Prefer a fixed physical reference size + relative (dimensionless) shape parameters + `"UseRubberBandScaler": false` (default):**
  - Fixing a reference dimension (e.g., hull length $L$, chord $c$, or port diameter $D_{\text{in}}$) and varying dimensionless ratios (`WidthRatio`, `ThicknessRatio`, `BendRadiusRatio`, `TaperRatio`) keeps Reynolds number $Re_L$ comparable, prevents scale-based reward hacking, and avoids `DimensionalParameters`/`MetricScaling` mistakes.
  - With `UseRubberBandScaler = false`, PicoGK operates directly in real millimeters with a predictable `BaseVoxelResolution` (important for `Internal3D` parts such as `PipeBend90` so ports and wall thicknesses are never silently shrunk to `TargetPicoGkSize`). Keep `UseRubberBandScaler = true` only as opt-in when spanning large multi-meter scales without adjusting voxel size.

### Multi-Fidelity (`TwoStageFilter`) — When to Keep It `"Off"` & Operational Behavior
- **Default is `"Off"`:** Standard automatic mesh calibration (`MeshCalibration.Mode = "Auto"`) + single-fidelity evaluation remains the recommended default for physical reliability.
- **Conservative defaults & safeguards:** `TwoStageFilter` defaults to `CoarseMeshFactor = 1.5` and `CoarseMaxIterations = 0` (uncapped, so Stage-1 SU2 runs reach their Cauchy window without premature `TreatUnconvergedAsFailed` failures). Stage-2 promoted candidates use the `"Stage2"` tag and therefore run with the normal `SimulationConfig` iteration budget (rather than `ControlRuns` 20,000 iterations).
- **Risk of rank reversal on coarse meshes:** Even at `CoarseMeshFactor = 1.5` (and especially at `>= 2.0`), coarse screening can miss or invert subtle boundary-layer improvements (2–5% drag gains, thin trailing edges, local separation bubbles). FluidForge compares promoted Stage-1 vs. Stage-2 fitness after every iteration (`[MULTI-FIDELITY] Stage-1 vs Stage-2 delta:`) and logs a `[WARNING]` on rank reversals, `> 25%` relative delta, or Stage-2 failures.
- **Iteration cap (`CoarseMaxIterations`) differs sharply between solvers:**
  - In **OpenFOAM `simpleFoam` (`Internal3D`)** with wall functions, setting `CoarseMaxIterations` (e.g. `400`–`500`) can accelerate Stage-1 screening.
  - In **SU2 turbulent 3D external flows** (`y+ ≈ 1`, `CauchyElements = 300`), keep `CoarseMaxIterations = 0` (uncapped) or `>= 1500`; `MultiFidelitySelector.GetStartupWarnings` warns at startup if a tight SU2 cap is configured.
- **Surrogate modeling scope:**
  - Built-in C# `Bayes` trains its objective GP strictly on full-fidelity Stage-2 records (`SurrogateTrainingSet`, while still learning from Stage-1 `PreConstraint` boundaries and failed locations) and emits a startup warning when paired with `TwoStageFilter`.
  - For joint multi-fidelity objective and constraint surrogate modeling, set `"OptimizationAlgorithm": "BoTorch"`.
  - Keep `"MultiFidelity": { "Mode": "Off" }` for 2D runs, fast internal 3D runs, and fine-tuning; use `TwoStageFilter` only for expensive 3D exploratory runs after verifying coarse-vs-fine rank correlation.
