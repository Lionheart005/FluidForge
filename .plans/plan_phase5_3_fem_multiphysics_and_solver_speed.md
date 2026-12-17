# Phase 5.3 Implementation Plan: Advanced Structural Multiphysics & Solver Speed

> **Status:** **Complete (2026-12-17)** — all 3 work packages implemented, Peer-Reviewer approved, live-verified against `gmsh` + `ccx` in WSL, and committed atomically (`a677262`, `a2979f0`, `06e201f`). Next milestone: **Phase 6 — Engineering Control Room UI & Agent-Ready Verification Harness** ([`plan_control_room_and_agent_harness.md`](plan_control_room_and_agent_harness.md)).
> **Binding Principles:**
> 1. `src/FluidForge/Core/` stays 100% solver-free and LLM-free; solver backends (`OpenFoam`, `Su2`, `Fem`) stay mutually decoupled (`ArchitectureBoundaryTests`).
> 2. Every new config property is backward-compatible and updates `schemas/*.schema.json` and `docs/config-reference.md`.
> 3. Every gate protects physical plausibility with reproducible analytical/integration tests.
> 4. One atomic local commit per work package on `main` (no `Co-Authored-By`, no push).

---

## 1. Goal & Scope

Completes the structural multiphysics and large-model performance triad from `FUTURE_IMPROVEMENTS.md` §2.5:
1. **WP5.3.1 — Fast Parallel Direct Solver Support (`PaStiX` / `PARDISO` / `SPOOLES`)**: Automatic solver capability probing, binary discovery (`ccx_pastix` / `ccx_pardiso`), thread-safe solver thread configuration, and `sim.ps1 doctor` / `sim-runner.sh doctor` diagnostics.
2. **WP5.3.2 — Linear Buckling (`*BUCKLE`) & Modal Frequency (`*FREQUENCY`)**: Standalone and optional post-static companion eigenvalue analyses with ARPACK, positive buckling factor extraction, natural frequencies, optional mode-shape VTU export, and live CalculiX analytical benchmarks (Euler column & cantilever beam).
3. **WP5.3.3 — 1-Way CFD → FEM Spatial Surface Pressure Mapping (`LoadSource: CfdSurfacePressureField`)**: Solver-decoupled `Core` surface pressure field contract (`field.cfd.wall_pressure`), OpenFOAM (dimension-aware kinematic/static pressure) & SU2 (gauge pressure `p - p_ref`) producers, normal-filtered FEM face mapper emitting per-face `*DSLOAD`, and a hard `< 1%` force & moment conservation gate.

---

## 2. Work Packages & Architecture (Reviewer Consensus)

### WP5.3.1 — Fast Parallel Direct Solver Support (`PaStiX` / `PARDISO`)
- Extend `FemEquationSolver` (`Auto`, `Spooles`, `IterativeCholesky`, `Pastix`, `Pardiso`).
- Add `CalculixSolverCapabilities` (`src/FluidForge/Solvers/Fem/CalculixSolverCapabilities.cs`):
  - Probes linked libraries/strings of the configured `ccx` binary (cached by path) to determine `HasSpooles`, `HasPastix`, `HasPardiso`, `HasArpack`, `Version`.
  - When `CalculixPath == "ccx"` and `EquationSolver` is `Auto` or `Pastix` (or `Pardiso`), optionally checks PATH for explicit `ccx_pastix` / `ccx_pardiso` without silently substituting broken binaries.
  - Explicit `Pastix` / `Pardiso` selection when unsupported fails fast with a clear actionable error (`FemSolverUnavailable`).
- In `CalculixDeckGenerator`: emit `SOLVER=PASTIX`, `SOLVER=PARDISO`, `SOLVER=SPOOLES`, or `SOLVER=ITERATIVE CHOLESKY` on `*STATIC` / `*FREQUENCY` / `*BUCKLE`.
- In `CalculixSolver`:
  - `Auto` priority: `Pastix` (if supported) → `Pardiso` (if supported) → `IterativeCholesky` (for `equations > IterativeSolverMinEquations`, with SPOOLES fallback) → `Spooles`.
  - Thread policy: `CCX_NPROC_EQUATION_SOLVER = Threads` for `Pastix` / `Pardiso` (thread-safe & deterministic); `CCX_NPROC_EQUATION_SOLVER = 1` for `Spooles` (avoids Ubuntu `ccx 2.21` multithreaded SPOOLES non-determinism).
  - Publish `Fem_EquationSolverUsed` in `fem_summary.json` and log solver selection.
- Update `scripts/sim-runner.sh` (`cmd_doctor`) to inspect `ccx` version + linked solvers (`SPOOLES`, `ARPACK`, `PaStiX`, `PARDISO`) and print an actionable note when `PaStiX` is not linked.
- Update `schemas/fem.schema.json`, `docs/config-reference.md`, `docs/fem-guide.md`.

### WP5.3.2 — Linear Buckling (`*BUCKLE`) & Modal Frequency (`*FREQUENCY`)
- Support `FemAnalysisType.Buckling` and `FemAnalysisType.Frequency` directly in `CalculixDeckGenerator`, `CalculixResultParser`, and `CalculixSolver`.
- Add optional `EigenModesCount` (default `6`), `ComputeBucklingModes` (default `0`), `ComputeModalModes` (default `0`) on `FemOptions`:
  - Standalone `AnalysisType = Frequency`: emits `*STEP` → `*FREQUENCY` (`EigenModesCount`) → `*NODE FILE` `U`. Parses `.dat` `E I G E N V A L U E   O U T P U T` (Hz) → `Fem_FirstNaturalFreqHz`, `Fem_ModeFreqHz_1..K`. Skips static equilibrium/energy gates (no applied static loads) while checking solver log + non-finite + positive frequencies.
  - Standalone `AnalysisType = Buckling`: emits preload `*STEP` (`*STATIC` with active loads + full static equilibrium/energy gates!) followed by `*STEP` → `*BUCKLE` (`EigenModesCount`) → `*NODE FILE` `U`. Parses `.dat` `B U C K L I N G   F A C T O R   O U T P U T` → `Fem_BucklingLoadFactor` = **smallest positive** $\lambda > 0$ (negative eigenvalues represent load reversal and are reported separately as `Fem_BucklingMinAbsLoadFactor` / per-mode list without masking positive buckling).
  - Companion modes on `StaticLinear`: when `ComputeBucklingModes > 0` (appends `*BUCKLE` on governing/active load case) and/or `ComputeModalModes > 0` (appends `*FREQUENCY` with supports only, `OP=NEW` on loads), runs on the **same mesh** in one CalculiX solve!
  - Optional mode-shape vector fields in `job.vtu` (`Mode1_Disp_mm` / `BuckleMode1_Disp_mm`) when parsed from `.frd`.
- Live CalculiX analytical verification tests (`FemIntegration`):
  - Fixed-free slender Euler column buckling: $P_{\text{cr}} = \pi^2 E I / (4 L^2)$ within $\le 2\%$ at `VerificationFine`.
  - Fixed-free cantilever beam first bending natural frequency: $f_1 = \frac{1.875104^2}{2\pi L^2}\sqrt{\frac{E I}{\rho A}}$ within $\le 2\%$ at `VerificationFine`.

### WP5.3.3 — 1-Way CFD → FEM Spatial Surface Pressure Mapping (`LoadSource: CfdSurfacePressureField`)
- **Pure Core Contract** (`src/FluidForge/Core/Models/SurfacePressureField.cs`, zero solver dependencies):
  - `SurfacePressureFace(double XMm, double YMm, double ZMm, double Nx, double Ny, double Nz, double AreaMm2, double PressurePa)`
  - `SurfacePressureField` (metadata `SourceSolver`, `ReferencePressurePa`, `IsGaugePressure`, `Faces` + deterministic CSV reader/writer `ReadCsv` / `WriteCsv` + `ComputeResultantForceN()` / `ComputeResultantMomentNmm(origin)`).
  - Artifact key constant `VariantArtifactKeys.CfdWallPressureField = "field.cfd.wall_pressure"` in `Core/Models/`.
- **Producers**:
  - **OpenFOAM**: Add `ExportWallPressureField` helper/functionObject (`surfaces` sampling `p` on wall patches in raw/VTK format or reading reconstructed boundary face centers + `p` field), **checking the `dimensions` header of `p`** (`[0 2 -2 ...]` kinematic → multiply by `FluidDensity`; `[1 -1 -2 ...]` static → subtract `pRef` / use directly in Pa), writing `surface_pressure.csv` and registering `field.cfd.wall_pressure` in `ModelRecord.Artifacts`.
  - **SU2**: Export wall gauge pressure (`p - p_ref`, or `q_inf * Cp` when `Pressure_Coefficient` is available) from `surface.csv`/`surface.vtu` to `surface_pressure.csv` and register `field.cfd.wall_pressure` in `ModelRecord.Artifacts`.
- **Consumer (FEM, zero OpenFOAM/SU2 references)**:
  - Enable `FemLoadSource.CfdSurfacePressureField` in `FemOptions.Validate()`.
  - Add optional `PressureFieldPath?`, `PressureFieldArtifactKey = "field.cfd.wall_pressure"`, `PressureFieldScale = 1.0`, `PressureFieldMaxForceError = 0.01` on `FemBoundaryConditionSpec` / `FemOptions`.
  - Add `CfdSurfacePressureMapper.cs` in `Solvers/Fem/`:
    - Spatial acceleration (uniform 3D hash grid / KD-tree) over CFD wall face centroids.
    - Maps gauge pressure (Pa → MPa via `1e-6 * PressureFieldScale`) onto each FEM target-zone boundary face centroid using **normal-alignment-filtered** inverse-distance weighted k-NN (rejecting opposite-facing faces `dot(n_cfd, n_fem) < 0.2` unless no aligned neighbor exists, preventing cross-wall pressure bleed on thin shells!).
    - Computes exact resultant force & moment of the mapped FEM face pressures vs. the CFD wall faces overlapping the target zone and enforces the hard `< 1%` (`PressureFieldMaxForceError`) force & moment conservation gate (`FemPressureMappingMismatch`), publishing `Fem_PressureMapForceErr` and `Fem_PressureMapMomentErr`.
  - In `CalculixDeckGenerator` & `FemPhysicsGates`: emit per-face `*DSLOAD` (`elemId, P<localFace>, p_MPa`) and include exact per-face nodal pressure loads in `AssembleNodalLoads` so equilibrium & energy gates verify the mapped spatial pressure end-to-end!
- Unit & live CalculiX integration tests: spatially varying hydrostatic/linear pressure field mapped onto a plate/cylinder/tower face passes `< 1%` force/moment gate, CalculiX equilibrium & energy gates, and matches analytical bending/stress response.

---

## 3. Checklist

- [x] WP5.3.1: `CalculixSolverCapabilities`, `Pastix`/`Pardiso` support, thread policy (`CCX_NPROC_EQUATION_SOLVER`, `PASTIX_MIXED_PRECISION=0`), `doctor` diagnostics, schema/docs & tests (`195/195` + live `/usr/bin/ccx` probe). *(Done & Reviewer `APPROVE`)*
- [x] WP5.3.2: `*BUCKLE` & `*FREQUENCY` (standalone + companion modes), positive $\lambda_{\min}$ extraction, mode-shape VTU, live Euler buckling (`+0.05%`) & cantilever frequency (`+0.05%`) tests (`178/178`). *(Done & Reviewer `APPROVE`)*
- [x] WP5.3.3: `Core` `SurfacePressureField` contract, OpenFOAM (dimension-aware) & SU2 (gauge) exporters, `CfdSurfacePressureMapper` with normal-filter & `< 1%` force/moment gate (`0.0001%` / `0.0019%`), per-face `*DSLOAD`, unit + live CalculiX linear-pressure cantilever test (`0.602%` err, `eq = 9.47e-9`, `en = 3.09e-7`). *(Done & Reviewer `APPROVE`)*
- [x] Handover: `ROADMAP.md` & `FUTURE_IMPROVEMENTS.md` updated; `1625/1625` C# unit tests + `25/25` Python tests green in WSL, Windows .NET 9 Release build 0 errors.
