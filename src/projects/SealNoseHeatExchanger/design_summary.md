# SealNoseHeatExchanger v2 — Design Summary

Status: **Exploration** (digital prototype, no physical validation). See [`README.md`](README.md).

## 1. Operating point & envelope

| Item | Value |
|---|---|
| Type | Counterflow air-to-air heat exchanger, `Air_5C` |
| Flow | `15 m³/h` each stream |
| Exhaust (hot) / Supply (cold) inlet | `20 °C` (293.15 K) / `-5 °C` (268.15 K) |
| Material | `PA12`, `k = 0.23 W/(m·K)` |
| Core | `Ø110 × 200 mm` |
| Envelope | `200 × 150 × 310 mm` |
| Hot ports | coaxial Ø40 mm bells, `z = ±155 mm` |
| Cold ports | annular plenums `z ∈ [±52, ±94] mm`, `r = 55–69 mm`; Ø40 side nozzles `x = ±100 mm` |
| Separation | `hot r ≤ 53`, `cold |z| ≤ 95`, `minDist ≥ 1.0 mm`, 0 leak voxels |

## 2. Winner

`macro_tpms_hybrid_s015` — Seed 15, `KindWeightGyroid = 0.235`, `KindWeightSchwarzD = 0.981`,
`KindWeightSplitP = 0.135`, `CellSizeMm = 8.98`, `StretchZ = 3.37`, `OrganicWarpMm = 0.53`,
`TwistDegPerMm = +0.34`, `WallMm = 1.11 mm`; outer ribs `organic_vein`; cutaway `v3_stepped_organ`.

## 3. Exploration funnel (Phase 3.1–3.2)

- 6 V2 families: `plates_baseline`, `bio_lamella_ribbon`, `macro_tpms_hybrid`, `branching_gills`,
  `flow_sponge`, `hybrid_morph`.
- 24/24 visual survey gates PASS.
- 192 variants O6-screened (`dx = 1.1 mm`, strict `ThermalConverged` B8 filter) → 9 diverse candidates.

## 4. Phase 3.3 — 40 mm slice CFD

OpenFOAM 2506, 1.84 M cells, `0.60 mm` wall cells, 0 orphans, 8/9 converged.
Rank correlation vs. screening: `Spearman ρ_dP = +0.905`, `ρ_HR = +0.476`.

| Candidate | HR_cold | Δp [Pa] | EB |
|---|---:|---:|---:|
| **`macro_tpms_hybrid_s015`** | **37.32 %** | 7.70 | 0.115 % |
| `macro_tpms_hybrid_s011` | 36.79 % | 16.50 | 0.191 % |
| `bio_lamella_ribbon_s025` | 34.07 % | 3.79 | 0.128 % |
| `branching_gills_s014` | 30.67 % | 6.73 | 0.179 % |
| `plates_baseline_s006` (best baseline) | 30.15 % | 2.69 | 0.094 % |
| `hybrid_morph_s008` | 29.80 % | 18.92 | 0.153 % |
| `plates_baseline_s012` | 28.09 % | 2.03 | 0.119 % |
| `plates_baseline_s021` | 26.13 % | 1.77 | 0.127 % |
| `flow_sponge_s009` | diverged (0 orphans) | – | – |

## 5. Phase 3.4 — Full-part 3D CHT

OpenFOAM 2506, incl. axial bells, ring plenums and all 4 Ø40 nozzles; ~9.36 M cells, `0.70 mm`
surface, 0 orphans, 0 SIGFPE, 4/4 converged. Primary metric: **EN 308 supply-air temperature ratio
`HR_cold`**; `HR_hot = ε(C_min)` reported alongside (no averaging).

| Candidate | HR_cold | HR_hot | Q [W] | Δp_cold / Δp_hot [Pa] | EB |
|---|---:|---:|---:|---:|---:|
| **`macro_tpms_hybrid_s015`** | **64.8 %** | 70.8 % | 89.35 | 55.5 / 35.1 | 0.179 % |
| `bio_lamella_ribbon_s025` | 61.4 % | 65.1 % | 83.40 | 45.1 / 21.0 | 2.998 % ✗ |
| `plates_baseline_s006` (ref.) | 59.4 % | 64.4 % | 81.58 | 33.0 / 16.7 | 0.764 % |
| `branching_gills_s014` | 53.2 % | 57.4 % | 72.92 | 34.9 / 24.8 | 1.372 % |

Notes:
- Winner: `HR_hot/HR_cold = 1.092` matches `ρ(-5°C)/ρ(20°C) = 1.093` (mass-flow imbalance at equal
  volume flow). `Re_core ≈ 611` (laminar), `Re_stub ≈ 9,600` (turbulent). Trapped H 0.17 % / C 0.04 %.
- `bio_lamella_ribbon_s025` excluded from the winner slot strictly by the `EB > 2.0 %` gate
  (coupled-interface EB alone: 0.028 %).
- `branching_gills_s014` ("Arctic Seal Nose") falls behind plates in the full part: manifold
  distribution and 2.50 % trapped hot pockets (C 0.12 %).
- **Δp trade-off:** +9.5 % heat vs. +68 % cold-side Δp against plates; only 4.5 Pa margin to 60 Pa
  at ~±15–20 % mesh uncertainty. Dominant loss: cold ring plenum → V3 lever. The 60 Pa limit is an
  internal plausibility limit (`project.json`: `MaxPressureDropPa = 60`), not a standard requirement.
- `HR_cold` uncertainty: rough estimate ~±2–3 pp (`0.70 mm`, no prism layers, no mesh-independence study).

## 6. Phase 4 — Structural FEM (shell rib modes)

`C3D8I` hex, CalculiX, `dx = 1.80 mm`, 134–142k nodes, `PA12_SLS`. **ASSUMED** loads: 100 N
transverse + 200 N axial + gravity; flange fixed at `z ∈ [-107, -99]`.

| Rib mode | Mass [g] | σ_vM [MPa] | \|u\| [mm] | SF |
|---|---:|---:|---:|---:|
| `smooth` | 408.3 | 10.98 | 2.038 | 4.37 |
| `load_path_tapered` | 416.9 | 10.56 | 1.904 | 4.55 |
| **`organic_vein`** (selected) | 420.3 | 10.32 | 1.935 | **4.65** |
| `helical_diagrid` | 436.6 | 425.6 ⚠ | 1.822 | n/a |

- Mass = **hollow outer shell + ribs only** (TPMS core not meshed in Phase 4). Full printed part:
  `full.stl` 1,046.0 cm³ × PA12 `ρ = 0.93 g/cm³` → **~973 g (~0.97 kg)**.
- All evaluable modes reach `SF > 4`; ribs are visually bionic and **structurally optional**.
  `4.65` vs `4.37` lies within hex-mesh resolution noise at `dx = 1.8 mm`.
- ⚠ `helical_diagrid`: single-element mesh-corner singularity at `dx = 1.8 mm` — not evaluable,
  not a physical failure.

## 7. Phase 5 — Hi-res STL bundle

`0.22 mm` voxel, `results/SealNoseHeatExchanger/final/`.

| File | Triangles | Size / Volume | Watertight |
|---|---:|---|---|
| `full.stl` | 55.80 M | 2.79 GB, 1,046.0 cm³ | open 0, nm 0 |
| `cut.stl` (`v3_stepped_organ`) | 35.65 M | 1.78 GB, 660.3 cm³ | open 0, nm 0 |
| `parts/core.stl` | 35.14 M | 1.76 GB, 604.8 cm³ | ✓ |
| `parts/shell.stl` | 0.61 M | 30.7 MB, 55.5 cm³ | ✓ |
| `parts/cut_caps.stl` | 1.50 M | 75.0 MB, 8.2 cm³ | ✓ |
| `parts/fluid_hot.stl` | 16.85 M | 842.5 MB, 662.8 cm³ | ✓ |
| `parts/fluid_cold.stl` | 17.28 M | 864.2 MB, 674.6 cm³ | ✓ |
| **Total** | **162.84 M** | **8.14 GB** | **7/7** (0 open, 0 non-manifold) |

All `parts/*.stl` (`core`, `shell`, `fluid_hot`, `fluid_cold`) are **cut parts**
(`v3_stepped_organ`) matching `cut.stl` (`core + shell = 660.3 cm³`), not the full part
(`full.stl` = `1,046.0 cm³`); only `full.stl` is uncut (`cut_caps.stl` is the cut-face helper band).

`CoreZoneSolidFraction` (uncut core, `r ≤ 53, |z| ≤ 95`, from SDF): **36.9 %** (target `[25 %, 48 %]`).
`OverallSolidFraction = 31.1 %` (manifest) is the consistent cutaway volume ratio
`V(core_cut) / (V(core_cut) + V(fluid_hot_cut) + V(fluid_cold_cut))`. Verified
visually: `logbook/media/final_stl_cut.png`, `final_stl_full.png`, macro close-ups
`final_stl_macro_lamellae.png`, `final_stl_macro_cut_edge.png`.

## 8. Patent delineation

`US10830141B2` describes spiral-plate heat exchangers. This design uses **no spiral plates**: the
core is a 3D TPMS hybrid (Gyroid / SchwarzD / SplitP blend) with **coaxial hot bells and lateral
cold nozzles via annular plenums**. Not a legal opinion.

## 9. Limitations & V3 levers

- Dry air only (no humidity / icing below −5 °C); assumed FEM loads; digital prototype only.
- 1 seed per family in full-part CFD; custom `0.70 mm` mesh without prism layers; laminar core vs.
  turbulent Ø40 stubs → classification `Exploration`; `HR_cold` ~±2–3 pp.
- O6 screening predicts Δp well (`ρ_dP = +0.905`) but heat transfer only moderately
  (`ρ_HR = +0.476` vs. 40 mm slice CFD).
- V3: redesign cold ring plenum (Δp), mesh-independence study, prism layers / transitional model,
  humidity & frost, physical print + test rig.
