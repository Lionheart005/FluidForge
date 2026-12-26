# SealNoseHeatExchanger v2

Counterflow air-to-air heat exchanger (`Air_5C`, `15 m³/h` per stream, exhaust `20 °C`, supply `-5 °C`)
in `PA12` (`k = 0.23 W/(m·K)`). Core `Ø110 × 200 mm`, envelope `200 × 150 × 310 mm`, coaxial Ø40 mm hot
bells (`z = ±155 mm`), integrated annular cold plenums (`z ∈ [±52, ±94] mm`, `r = 55–69 mm`) and opposing
horizontal Ø40 mm cold side nozzles (`x = ±100 mm`). Hard geometric separation
(`hot r ≤ 53`, `cold |z| ≤ 95`, `minDist ≥ 1.0 mm`, 0 leak voxels).

> **TODO (Leonardo):** place the Blender hero render at `logbook/media/final_render_blender.png`, then uncomment:
<!-- ![Final Blender render](logbook/media/final_render_blender.png) -->

| Cutaway (`v3_stepped_organ`) | Macro: TPMS lamellae (30 × 30 mm) |
|---|---|
| ![cut](logbook/media/final_stl_cut.png) | ![macro](logbook/media/final_stl_macro_lamellae.png) |

## Winner

**`macro_tpms_hybrid_s015`** + **`organic_vein`** outer ribs + **`v3_stepped_organ`** cutaway
(Gyroid `0.235` / SchwarzD `0.981` / SplitP `0.135`, cell `8.98 mm`, `StretchZ 3.37`, wall `1.11 mm`).

| Metric (Phase 3.4, full-part CHT, ~9.36 M cells) | Value |
|---|---|
| **Supply-air temperature ratio, EN 308 (`HR_cold`)** | **64.8 %** (~±2–3 pp, no mesh study) |
| `HR_hot = ε(C_min)` | 70.8 % (ratio 1.092 ≈ `ρ(-5°C)/ρ(20°C)` = 1.093) |
| Heat flow `Q` | 89.35 W |
| `Δp_cold` / `Δp_hot` | 55.5 Pa / 35.1 Pa |
| Energy balance error | 0.179 % |
| Printed part mass (`full.stl`, 1,046.0 cm³ × PA12 0.93 g/cm³) | **~973 g (~0.97 kg)** |
| FEM, outer shell + ribs only (no TPMS core; assumed loads) | 420.3 g, `σ_vM` 10.32 MPa, `SF` 4.65 |
| Hi-res STL bundle | 7/7 watertight, `0.22 mm` voxel, core-zone solid fraction 36.9 % (uncut; manifest `OverallSolidFraction` 31.1 % = cutaway volume ratio of cut parts) |

Details: [`design_summary.md`](design_summary.md).

## Honest trade-off: pressure drop

vs. `plates_baseline_s006` (`HR_cold 59.4 %`, `Δp 33.0 Pa`): **+9.5 % heat costs +68 % cold-side Δp**
(`55.5` vs `33.0 Pa`). Per pascal, plates remain more efficient. Margin to the 60 Pa limit (internal plausibility
limit, `project.json` `MaxPressureDropPa`, not a standard) is only
**4.5 Pa**, while mesh uncertainty at `0.70 mm` is ~±15–20 %. The dominant loss sits in the
**cold ring plenum** — the main lever for V3.

## Limitations

- **Dry air only** — no humidity, condensation or icing below −5 °C.
- **FEM loads are ASSUMED** (100 N transverse + 200 N axial + gravity); all rib modes reach `SF > 4`,
  ribs are visually bionic and structurally optional.
- **Digital prototype only** — nothing printed or measured.
- **1 seed per family** in full-part CFD (4 runs).
- **Classification: `Exploration`** — custom `0.70 mm` mesh without prism layers; laminar core
  (`Re ≈ 611`) vs. turbulent Ø40 stubs (`Re ≈ 9,600`) in one laminar setup; `HR_cold` ~±2–3 pp.
- **O6 screening ranks heat transfer only moderately** (`ρ_HR = +0.476` vs. slice CFD; `ρ_dP = +0.905`).

## Reproduce the final export

```bash
SEALNOSE_PHASE=5_export_final \
  dotnet test tests/FluidForge.Tests -c Release \
  --filter "FullyQualifiedName~SealNoseExplorationRunnerTests"
# → results/SealNoseHeatExchanger/final/{full.stl, cut.stl, parts/*.stl}  (~8.14 GB)
```
Runtime ~88 min (5,282 s); STLs are 31 MB–2.79 GB, so plan for ample RAM on export and import.
All `parts/*.stl` (`core`, `shell`, `fluid_hot`, `fluid_cold`) are **cut parts** (`v3_stepped_organ`)
matching `cut.stl`; only `full.stl` is uncut (`cut_caps.stl` is the cut-face helper band).

## Blender import

`File → Import → STL`: **Scale `0.001`**, Forward **`-Y`**, Up **`Z`**.
Then Edit Mode → **Merge by Distance `0.0001 m`**, Object → **Shade Auto Smooth `30°`**.
Files are 31 MB–2.79 GB each; import `parts/` individually if RAM is tight.
