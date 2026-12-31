# `CounterflowHeatExchanger` — Verified WSL Summary

All numbers below were measured on Ubuntu 24.04 WSL with .NET 9.0.23, PicoGK `26.2.0` (`VoxelSizeMm = 0.5 mm`), and OpenFOAM v2506 (`260127`) without modifying `src/FluidForge/**`.

## 1. Build, `--check`, and `--smoke-test`

- `dotnet build FluidForge.sln --nologo`: **0 errors** (2 pre-existing test warnings).
- `--project CounterflowHeatExchanger --check`: **VALID** (`Thermal:CHT:Medium`, `ResultGrade: Exploration`, 0 errors).
- `--project CounterflowHeatExchanger --smoke-test`: **PASS (6/6 probes valid, 4/4 parameter checks EFFECTIVE)** in `11 s`.

| Probe | Size (`X×Y×Z mm`) | Solid Vol (`mm³`) | Mass `AlSi10Mg` (`g`) | Fluid Vol (`mm³`) | Wetted Area (`mm²`) | `D_h` (`mm`) | Porosity | Min Wall (`mm`) | Channel Gap (`mm`) | Leak Voxels | Floating Starts | Watertight |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| `Base` | `48.0×24.0×18.0` | `11835.1` | `31.60` | `8665.8` | `6175.4` | `5.61` | `0.418` | `2.00` | `3.50` | `0` | `0` | Yes (`Open=0, NonMan=0`) |
| `Min` | `36.0×24.0×18.0` | `7568.1` | `20.21` | `7865.9` | `4995.9` | `6.30` | `0.506` | `1.60` | `4.00` | `0` | `0` | Yes (`Open=0, NonMan=0`) |
| `Mid` | `46.0×24.0×18.0` | `13489.5` | `36.02` | `6266.5` | `5349.9` | `4.69` | `0.315` | `2.40` | `2.85` | `0` | `0` | Yes (`Open=0, NonMan=0`) |
| `Max` | `56.0×24.0×18.0` | `20215.6` | `53.98` | `3847.3` | `5213.0` | `2.95` | `0.159` | `3.20` | `1.70` | `0` | `0` | Yes (`Open=0, NonMan=0`) |
| `Rand1` | `55.3×24.0×18.0` | `18230.0` | `48.67` | `5548.4` | `5549.2` | `4.00` | `0.232` | `2.87` | `2.41` | `0` | `0` | Yes (`Open=0, NonMan=0`) |
| `Rand2` | `36.3×24.0×18.0` | `8257.1` | `22.05` | `7309.3` | `4820.0` | `6.07` | `0.466` | `1.64` | `3.80` | `0` | `0` | Yes (`Open=0, NonMan=0`) |

Base-probe per-domain symmetry: `fluid_hot` and `fluid_cold` each `4332.92 mm³` volume, `3087.72 mm²` wetted area, `D_h = 5.613 mm`, `Porosity = 0.2090`. Seed points: `hot (23, 15, 9) mm`, `cold (23, 9, 9) mm`.

Parameter sensitivity (`+5%` of range from `Mid`):

| Parameter | `Mid` | Perturbed | `MaxRelDelta` | SHA-256 | Status |
|---|---:|---:|---:|---|---|
| `FlowLengthMm` | `46.0` | `47.0` | `2.184e-2` | changed | `EFFECTIVE` |
| `SeparatorThicknessMm` | `2.6` | `2.7` | `3.846e-2` | changed | `EFFECTIVE` |
| `OuterWallThicknessMm` | `2.4` | `2.48` | `3.333e-2` | changed | `EFFECTIVE` |
| `BaseplateThicknessMm` | `2.8` | `2.92` | `9.562e-3` | changed | `EFFECTIVE` |

## 2. Live 3-Region Counterflow CHT Verification (`chtMultiRegionSimpleFoam` v2506)

Executed via `OpenFoamChtMesher` (`VerifyInterfaces`), `OpenFoamChtCaseWriter`, `OpenFoamChtPostProcessor`, and OpenFOAM v2506 `blockMesh` + `topoSet` + `splitMeshRegions -cellZonesOnly -overwrite` + `checkMesh -allRegions` + `chtMultiRegionSimpleFoam` (`1500` iterations, `7.4 s`).

### Geometry & Operating Point (matching `Base` 4-layer stack)
- Streamwise length `L = 48 mm` (`+X` hot, `-X` cold), active channel height `H = 12 mm`, stack width `Y = 24 mm` (`2.0` outer | `3.5` hot | `2.0` sep | `3.5` cold | `2.0` sep | `3.5` hot | `2.0` sep | `3.5` cold | `2.0` outer `mm`).
- Mesh: `24 × 30 × 6 = 4,320` conformal hexahedral cells (`checkMesh -allRegions` exit `0`).
- Materials: `fluid_hot` & `fluid_cold` = `Water_20C`, `solid` = `AlSi10Mg`.
- BCs: `T_in,hot = 343.15 K`, `T_in,cold = 293.15 K`, `u_in = 0.05 m/s` (`laminar`, `Re = 269.9`, `D_h = 5.419 mm`), `p_out = 101325 Pa`, outer walls adiabatic.

### Conformal Interface Integrity
- `fluid_hot/fluid_hot_to_solid` (`576` faces) ↔ `solid/solid_to_fluid_hot` (`576` faces)
- `fluid_cold/fluid_cold_to_solid` (`576` faces) ↔ `solid/solid_to_fluid_cold` (`576` faces)
- **`Cht_OrphanInterfaceFaces = 0`**

### Measured Thermal & Hydraulic Results (iteration `1500`)

| Metric | `fluid_hot` | `fluid_cold` | `solid` |
|---|---:|---:|---:|
| `T_in,bulk` (`K`) | `343.149994` | `293.149994` | — |
| `T_out,bulk` (`K`) | `340.159941` | `296.140047` | — |
| `ΔT` (`K`) | `-2.990053` | `+2.990053` | `T_min=293.1502`, `T_max=343.1497` |
| Mass flow `ṁ` (`kg/s`) | `0.00419244` | `0.00419244` | — |
| Enthalpy `Q = ṁ c_p (T_out − T_in)` (`W`) | **`-52.42395`** | **`+52.42395`** | — |
| Interface `wallHeatFlux` (`W`, raw per patch) | **`-52.4317138`** | **`+52.4317139`** | `+52.4317138` (to hot), `-52.4317139` (to cold) |
| Pressure drop `Δp` (`Pa`) | `3.180` | `3.180` | — |
| Final residuals | `Ux=1.61e-10, h=6.31e-10, p_rgh=8.77e-08` | `Ux=1.75e-10, h=2.38e-10, p_rgh=9.56e-08` | `h=8.21e-10` |

- Maximum theoretical heat transfer `Q_max = 876.64 W`, effectiveness `ε = 0.0598`.
- **True energy balance errors**:
  - `|Q_hot|` vs `|Q_cold|` enthalpy: **`0.0000 %`**
  - Fluid vs. solid interface flux (per interface pair): **`0.000000 %`**
  - Solid net balance (`+52.4317138 − 52.4317139 = −1×10⁻⁷ W`): **`0.0000002 %`**
  - Fluid enthalpy vs. fluid interface `wallHeatFlux` (`52.42395` vs `52.43171`): **`0.0148 %`** (<< `2.0 %` gate).

## 3. Direct `snappyHexMesh` Probe on Exported Dual-Fluid STLs

Running `snappyHexMesh -overwrite` + `splitMeshRegions -cellZones -overwrite` directly on the scaled (`0.001`) `geometry.fluid_hot.stl` and `geometry.fluid_cold.stl` from `probe_1_Base` completed in **`8.8 s`** and produced **strictly conformal 0-orphan-face interfaces** across all 4 channel–solid boundaries:

- `domain0_to_domain1` (`3360`) ↔ `domain1_to_domain0` (`3360`)
- `domain0_to_domain2` (`3362`) ↔ `domain2_to_domain0` (`3362`)
- `domain0_to_domain3` (`3360`) ↔ `domain3_to_domain0` (`3360`)
- `domain0_to_domain4` (`3358`) ↔ `domain4_to_domain0` (`3358`)
- Total: **`13,440 ↔ 13,440` faces (`0` orphans)**.

## 4. Core / Kernel Observations (Not Modified — Out of Scope)

1. **`OpenFoamChtMesher.SplitMeshRegionsCommand` (`-cellZones` vs `-cellZonesOnly`)**: OpenFOAM v2506's `splitMeshRegions -cellZones -overwrite` splits disconnected cellZone components into `domain0..domainN` (5 domains for `snappyHexMesh` STLs, 9 domains for the 4-layer `blockMesh` stack) rather than merging same-zone cells into `fluid_hot`, `fluid_cold`, and `solid`. Using `-cellZonesOnly` merges the `BlockMeshTopoSet` stack cleanly into the exact 3 named regions (`0` orphans). For `snappyHexMesh` with `-cellZonesOnly`, the outer background `solid` additionally needs an explicit `cellZone` (or rename of the unassigned region).
2. **`OpenFoamChtPostProcessor.Evaluate` (2-fluid adiabatic solid bug)**: Line ~175–183 sums signed `wallHeatFlux` across all coupled patches of a solid region before taking `Math.Abs(...)`. For an adiabatic dual-fluid separator (`+52.4317138 − 52.4317139 = −1×10⁻⁷ W`), this reports `Cht_solid_InterfaceQ_W = 1e-7 W` and a spurious `Cht_EnergyBalanceErrorPct = 100 %`, even though all physical balances are `<= 0.015 %`. Fix candidate: sum `Math.Abs(q)` per coupled patch (or compare per-pair `fluid_X_to_solid` vs `solid_to_fluid_X`).
3. **`OpenFoamCaseGenerator` CHT wiring**: `OpenFoamSimpleSolver.SolveCht` and `OpenFoamPostProcessor` invoke `OpenFoamCht*`, whereas `OpenFoamCaseGenerator` does not yet automatically dispatch to `OpenFoamChtMesher` / `OpenFoamChtCaseWriter` during full end-to-end optimizer runs.
