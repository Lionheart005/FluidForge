# `CounterflowHeatExchanger` — Phase 7C Dual-Fluid CHT Showcase

Compact 2-fluid counterflow heat exchanger built with the `Kernels.PicoGk.HeatExchanger` dual-fluid core (`OrganicFinFieldBuilder.BuildDualFluidCore` + `HeatExchangerPartAssembler`, `DualFluidLayout.AlternatingLayers`) and configured for OpenFOAM v2506 **`chtMultiRegionSimpleFoam`** under preset **`Thermal:CHT:Medium`**.

## Architecture

- **Solid core**: `AlSi10Mg` (`2.67 g/cm³`, optional `SolidMaterialId = 1` for `CuCrZr` `8.90 g/cm³` in mass reporting), separating alternating pointed-arch channels (`LayerCount = 4`: 2 hot / 2 cold layers).
- **Compact envelope**: `48 × 24 × 18 mm` default (`FlowLengthMm ∈ [36, 56]`, `VoxelSizeMm = 0.5 mm`).
- **Counterflow routing**:
  - `fluid_hot`: `Water_20C` at `343.15 K`, `u = 0.05 m/s` along `+X` (`hot_inlet` → `hot_outlet`).
  - `fluid_cold`: `Water_20C` at `293.15 K`, `u = 0.05 m/s` along `-X` (`cold_inlet` → `cold_outlet`).
  - `solid`: `AlSi10Mg` separator walls (`≥ 1.6 mm`) and outer housing (`≥ 1.6 mm`), adiabatic outer faces (`outer_walls`).
- **Manufacturability & leak gates** (run before any export/CFD):
  - Analytic + voxel-morphological minimum wall (`1.2 mm`) and channel gap (`1.4 mm`).
  - Dual-fluid leak gate: `dilate(hot, MinWallThicknessMm - LeakToleranceMm) ∩ cold == ∅` (`HotColdLeakVoxels == 0`).
  - `FloatingStartDetector` (`0` floating starts) and watertightness verification for `geometry.solid.stl`, `geometry.fluid_hot.stl`, and `geometry.fluid_cold.stl`.

## Files

- `CounterflowHeatExchangerProject.cs`: `OpenFoamProjectDefinition`, declarative fitness via `DeclarativeObjectiveEvaluator`.
- `CounterflowHeatExchangerGeometryGenerator.cs`: invokes `HeatExchangerPartAssembler.Build(DualFluidSpec, ...)` (`OrganicFinFieldBuilder.BuildDualFluidCore`), exports `geometry.solid.stl`, `geometry.fluid_hot.stl`, `geometry.fluid_cold.stl`, prefixed patch STLs (`hot_inlet`, `hot_outlet`, `hot_heated_walls`, `cold_inlet`, `cold_outlet`, `cold_heated_walls`), sidecars (`.patches.json`, `.seed.json`), `BoundaryZoneSpec[]`, and `zones_manifest.json`.
- `project.json`: multi-objective (`Cht_fluid_hot_Q_W` maximize, `PressureDrop` minimize) + constraints (`Mass <= 55 g`, `HotColdLeakVoxels <= 0`, `Cht_OrphanInterfaceFaces <= 0`, `Cht_EnergyBalanceErrorPct <= 2.0 %`).
- `simulation.json`: preset `Thermal:CHT:Medium`, `BaseVoxelResolution = 0.5 mm`.
- `solvers/openfoam.json`: 3-region `chtMultiRegionSimpleFoam` setup (`fluid_hot`, `fluid_cold`, `solid`).
- `design_summary.md`: measured WSL geometry, smoke-test, `snappyHexMesh`, and live 3-region counterflow CHT verification results.

## CLI Usage

```bash
dotnet build FluidForge.sln --nologo
dotnet run --project src/FluidForge/FluidForge.csproj --no-build -- --project CounterflowHeatExchanger --check
dotnet run --project src/FluidForge/FluidForge.csproj --no-build -- --project CounterflowHeatExchanger --smoke-test
```

## Notes on Core Integration

See `design_summary.md` for honest WSL observations on `OpenFoamChtMesher` (`-cellZones` vs `-cellZonesOnly` for multi-component zones), `OpenFoamChtPostProcessor` (signed vs. absolute summing on adiabatic dual-fluid solid separators), and `OpenFoamCaseGenerator` CHT wiring.
