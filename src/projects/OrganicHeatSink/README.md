# `OrganicHeatSink` — Phase 7B Thermal Heat-Sink Showcase

3D convective heat-sink showcase pairing the reusable [`Kernels.PicoGk.HeatExchanger`](../../FluidForge/Kernels/PicoGk/HeatExchanger) geometry kernel with OpenFOAM v2506 `buoyantSimpleFoam` (`Thermal:Convection:Medium` preset, hard `<= 2%` energy-balance gate) and declarative multi-objective optimization via [`DeclarativeObjectiveEvaluator`](../../FluidForge/Core/Specification/DeclarativeObjectiveEvaluator.cs).

## Geometry Comparison

Both variants share the same rectangular envelope (`50 × 32 × 16 mm`), `2.0 mm` heated baseplate, `12.0 mm` fin height (`2.0 mm` tip clearance), primary fin count, and root thickness, isolating the effect of branching and tapering:

| Parameter | Description | Default | Bounds |
| --- | --- | --- | --- |
| `FinFamily` | `0` = `StraightPlate` baseline (`< 0.5`), `1` = `GrowingLamellae` organic (`>= 0.5`) | `1.0` | `[0.0, 1.0]` |
| `FinCount` | Continuous pitch relaxation targeting `n` primary fins (`3.0` → 3, `4.0` → 4) | `3.0` | `[3.0, 4.0]` |
| `RootThicknessMm` | Fin root thickness [mm] | `4.2` | `[4.0, 5.0]` |
| `TipTaper` | Tip-to-root thickness ratio τ for `GrowingLamellae` | `0.85` | `[0.70, 0.95]` |
| `SplitHeightFraction` | Branching height as fraction of `FinHeightMm` (`GrowingLamellae` only) | `0.42` | `[0.30, 0.55]` |

Fixed envelope & printability settings live in `OptimizationTargets` inside [`project.json`](project.json) (`EnvelopeXMm: 50`, `EnvelopeYMm: 32`, `EnvelopeZMm: 16`, `BaseplateThicknessMm: 2`, `FinHeightMm: 12`, `BranchCount: 2`, `BranchGapMm: 1.4`, `MinWallThicknessMm: 0.8`, `MinChannelGapMm: 1.2`, `MaxOverhangDeg: 45`).

Exports per variant (via `HeatExchangerPartAssembler` at `VoxelSizeMm = 0.4 mm`):
- Watertight `geometry.solid.stl` and `geometry.fluid.stl`
- Named patch STLs: `inlet.stl`, `outlet.stl`, `heated_walls.stl`, `adiabatic_walls.stl`
- OpenFOAM sidecars: `geometry.fluid.patches.json`, `geometry.fluid.seed.json`
- Inspection manifest: `zones_manifest.json` and `BoundaryZoneSpec[]`

## Physics, Objectives & Budget

- **Preset (`simulation.json`):** `Thermal:Convection:Medium` (`buoyantSimpleFoam`, `kOmegaSST`, `y+ ~ 50`, `Prt = 0.85`, hard `2%` energy-balance gate, `BaseVoxelResolution: 0.4`, `MpiCores: 4`, showcase budget `MaxIterations: 2, VariantsPerIteration: 3`).
- **Fluid & BCs (`solvers/openfoam.json`):** `Water_20C`, `rhoConst`, `EnableBuoyancy: false`, `InletCondition: "VolumetricFlowRate"`, `InletVolumetricFlowRate: 0.0002` m³/s (`12 L/min`), `WallThermalMode: "Isothermal"`, `InletTemperatureK: 293.15 K`, `WallTemperatureK: 343.15 K`, `HeatedWallPatches: ["heated_walls"]`, `AdiabaticWallPatches: ["adiabatic_walls"]`.
- **Objectives (`project.json`):** Multi-objective minimization of `Thermal_ResistanceKW` (`K/W`) and `PressureDrop` (`Pa`), plus `Mass <= 45 g` constraint (AlSi10Mg reference density `2.67e-3 g/mm³`).

## Commands

```bash
dotnet build FluidForge.sln --nologo
dotnet run --project src/FluidForge/FluidForge.csproj --no-build -- --project OrganicHeatSink --check
dotnet run --project src/FluidForge/FluidForge.csproj --no-build -- --project OrganicHeatSink --smoke-test
dotnet run --project src/FluidForge/FluidForge.csproj --no-build -- --project OrganicHeatSink
```

See [`design_summary.md`](design_summary.md) for verified WSL OpenFOAM v2506 comparison metrics between `StraightPlate` and `GrowingLamellae`.
