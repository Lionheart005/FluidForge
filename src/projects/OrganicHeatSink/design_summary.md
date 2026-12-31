# `OrganicHeatSink` — Verified WSL Comparison Summary

Live head-to-head comparison executed in WSL (Ubuntu 24.04, OpenFOAM v2506, 4 MPI cores, `Thermal:Convection:Medium`, `buoyantSimpleFoam`, `kOmegaSST`, `Water_20C`, `rhoConst`, forced convection `Q = 2.0e-4 m³/s`, `T_in = 293.15 K`, `T_wall = 343.15 K`, `VoxelSizeMm = 0.4 mm`).

> **ResultGrade:** `Exploration` (`Thermal:Convection:Medium` preset with `MeshCalibration.Mode = Manual`, `ChampionVerification.Mode = Off`, `MaxIterations = 1, VariantsPerIteration = 1` for single-point baseline vs. organic comparison).

## Common Geometry Parameters

- Envelope: `50 × 32 × 16 mm`, baseplate `2.0 mm`, fin height `12.0 mm` (tip clearance `2.0 mm`)
- `FinCount = 3.0` (`RootPitchMm = 9.00 mm`), `RootThicknessMm = 4.2 mm`
- `GrowingLamellae` only: `BranchCount = 2`, `BranchGapMm = 1.4 mm`, `TipTaper = 0.85`, `SplitHeightFraction = 0.42` (`SplitHeightMm = 5.04 mm`)

## Measured Geometry & CFD Results

| Metric | `StraightPlate` (`FinFamily=0`) | `GrowingLamellae` (`FinFamily=1`) | Delta |
| --- | ---: | ---: | ---: |
| Solid Volume [mm³] | `10,695.77` | `8,663.63` | **−19.0%** |
| Fluid Volume [mm³] | `14,796.25` | `16,816.92` | +13.7% |
| Mass (AlSi10Mg) [g] | `28.56` | `23.13` | **−19.0%** |
| Porosity | `0.6606` | `0.7508` | +13.7% |
| Wetted Surface (geo) [mm²] | `8,067.87` | `10,004.86` | **+24.0%** |
| Hydraulic Diameter (geo) [mm] | `7.34` | `6.72` | −8.4% |
| Heated Wall Area (CFD) [m²] | `0.00530` | `0.00724` | **+36.6%** |
| Nominal Min Wall / Gap [mm] | `4.20 / 2.00` | `1.14 / 1.40` | pass (`>= 0.8 / 1.2`) |
| Floating Starts / Overhang Frac. | `0 / 0.0001` | `0 / 0.0001` | pass |
| Mesh Cells | `43,757` | `52,351` | +19.6% |
| Prism Cells (`BoundaryLayerLayers=3`) | `318` | `1,199` | — |
| Max Non-Orthogonality [deg] | `64.47` | `61.24` | −3.23° |
| Max Skewness | `2.46` | `3.06` | +0.60 |
| Solver Iterations / Converged | `1000 / yes` | `1000 / yes` | — |
| Mass Balance Error [%] | `0.0000` | `0.0000` | pass |
| `Thermal_HeatTransferW` [W] | `1,045.76` | `1,233.43` | **+17.9%** |
| `Thermal_WallHeatTransferW` [W] | `1,047.94` | `1,230.78` | **+17.4%** |
| `Thermal_OutletBulkTempK` [K] | `294.4026` | `294.6273` | +0.225 K |
| `Thermal_EnergyBalanceErrorPct` [%] | `0.2082` | `0.2150` | **pass (≤ 2.0%)** |
| `Thermal_ResistanceKW` [K/W] | `0.04781` | `0.04054` | **−15.2%** |
| `Thermal_HTC_Wm2K` [W/(m²·K)] | `3,997.88` | `3,460.77` | −13.4% |
| `Thermal_NusseltNumber` | `112.94` | `103.05` | −8.8% |
| `Thermal_ReynoldsNumber` | `15,017` | `14,247` | −5.1% |
| `Thermal_FrictionFactor` | `0.0451` | `0.0466` | +3.4% |
| `PressureDrop` (total) [Pa] | `105.83` | `109.04` | **+3.0%** |
| `PressureDropStatic` [Pa] | `106.05` | `105.66` | −0.4% |
| `YPlus` Med / P95 / Max | `4.95 / 14.77 / 20.06` | `5.51 / 14.84 / 19.86` | wall-fn |
| `Con_MassG_Margin` (limit `45 g`) [g] | `+16.44` | `+21.87` | pass |
| Wall-clock Runtime (4 MPI cores) | `68 s` | `83 s` | — |

## Key Findings

- Branching `GrowingLamellae` delivers **+17.9% heat transfer** (`1,233 W` vs `1,046 W`) and **−15.2% thermal resistance** (`0.0405` vs `0.0478 K/W`) while using **19.0% less metal** (`23.1 g` vs `28.6 g`) — lifting specific heat transfer from `36.6 W/g` to `53.3 W/g` (**+45.6%**).
- Total pressure drop increases by only **+3.0%** (`109.0` vs `105.8 Pa`); static pressure drop is essentially unchanged (`−0.4%`).
- Both cases converged cleanly in `1,000` iterations with `0.000%` mass-balance error and `~0.21%` energy-balance error (nearly `10×` tighter than the preset's `2.0%` hard gate).

## Verification Notes & Framework Observations

- `--check`: `VALID (1 step(s), 2 warning(s), 0 error(s))` (expected warnings for Exploration preset and small showcase budget `2 × 3 = 6 <= InitialSamples 12`).
- `--smoke-test`: `6/6` watertight probes (`Open=0, NonMan=0`), `4/5` parameter sensitivity checks passed (`FinFamily` is a discrete family switch at `0.5`, so `+5%` from `Mid = 0.5` does not flip families).
- `LayerCoverage`: `OpenFoamMeshQualityParser.ParseLayerCoverage` only queries `WallPatchName` (default `"wall"`), not `heated_walls` / `adiabatic_walls`, and `LayerCoveragePercent` is not emitted to `results.csv` (prism cell counts `318` / `1,199` at `BoundaryLayerLayers = 3` are reported above).
- Marching-cubes edge rounding at `VoxelSizeMm = 0.4 mm` causes a narrow chamfered rim strip on `inlet.stl` (`224.1 mm²` baseline / `249.0 mm²` organic vs. ideal flat cross-section) to be classified as `heated_walls` in `HeatExchangerPartAssembler.Classify`; mass flow rate (`0.19964 kg/s`), energy balance (`~0.21%`), and pressure drop remain unaffected.
- In scalarized `Fitness` (`DeclarativeObjectiveEvaluator`), `Weight: 1.0` on `PressureDrop` (~106 Pa) outweighs `Weight: 1.0` on `Thermal_ResistanceKW` (~0.04 K/W); multi-objective Pareto / BoTorch `qNEHVI` handles units directly, or `ThermalResistance` weight can be scaled if optimizing with scalarized fitness.
- `render_inspection_sheet.py`: skipped (`pyvista` is not installed in default `python3` or `~/software/opt-py`).
