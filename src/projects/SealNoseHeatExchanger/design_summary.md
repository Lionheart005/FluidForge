# Design Summary — `SealNoseHeatExchanger`

- **Date:** 2026-12-24
- **Branch:** `feat/seal-nose-heat-exchanger`
- **Status:** Digital showcase complete (all runs graded `Exploration`; `tpms_hybrid_deep_08` OpenFOAM slice meshed cleanly but diverged at coarse `1.8 mm` mesh — documented honestly below).
- **Brief:** `.plans/brief_seal_nose_heat_exchanger.md` (no target shape encoded; open 7-family search).

## 1. Architecture & Search Self-Test
All seven families (`plates_baseline`, `tpms_hybrid`, `pattern_sponge`, `cppn_organic`, `folded_wave`, `vascular_coral`, `voronoi_ribbon` — the last two custom project form sources in `Fields/`) share the exact same envelope (Ø110 × 200 mm core + 2 × 45 mm manifold loft to 4 × Ø40 mm hose stubs) and normalized O3 port bias (`PortManifold.cs`: `RangeMm = 25 mm, Strength = 25 mm, EdgeBlendMm = 6 mm`). No target count or shape is hardcoded.

## 2. Phase Results Summary (40 mm Slice Unless Noted)
| Phase | Scope | Key Outcome |
|---|---|---|
| **Phase 0** | 7 families visual survey + smoke | All 7 families visually distinct (`logbook/media/survey_*`); switched slice ports from `HalfFacePorts` to unbiased `FullFacePorts` (`bal = 0.00%`). |
| **Phase 1** | 252 variants (36 × 7, 1.4 mm slice) | `plates_baseline_s033`: `0.466` / `2.42 Pa`; `tpms_hybrid_s000`: `0.306` / `5.61 Pa` (`A/V = 1.004/mm`); `pattern_sponge_s007`: `0.193` / `3.71 Pa`. 12 choked/diverged records filtered. |
| **Phase 2** | OpenFOAM 2506 CHT slice checks | **Only 2 valid converged points** passed `EB ≤ 2%` and `Re ≤ 2000`: `plates_baseline_s000` (`0.316` / `2.3 Pa` / `43.62 W` / `EB = 0.05%` / `Re = 477`) and `s012` (`0.369` / `3.5 Pa` / `50.94 W` / `EB = 0.08%` / `Re = 527`), `0` orphans. The 2 `cppn_organic` runs exceeded `Re = 2000` (`5,753`) and `EB ≤ 2%` (`9.44%`, `79.56%`). `vascular_coral_s029` diverged; `voronoi_ribbon_s011` failed at `decomposePar`. **O6 is NOT validated** (target was ≥8 diverse shapes, `ρ ≥ 0.7`; raw `ρ_HR = 1.000` on n=4 is dominated by failed outliers, `ρ_dP = 0.000`). |
| **Phase 3** | 64 deepened + 20 crossovers + O8 | `tpms_hybrid_deep_00`: `0.3491` / `9.24 Pa` vs. `plates_baseline_ref_p2.4`: `0.3468` / `2.37 Pa` (0.7% gap — within the 7–12% O6-vs-CFD discrepancy on plates); **`tpms_hybrid_deep_08`**: `0.3405` / `5.95 Pa`; `pattern_sponge_deep_06`: `0.3085` / `6.09 Pa` (+60% vs P1); `folded_wave_deep_05`: `0.1960` / `4.55 Pa` (3× vs P1). O8 `FieldFeedback` honestly rejected (`accepted = false`). |
| **Phase 4** | Winner CFD (`tpms_hybrid_deep_08`) | 609,730 cells, **`0` orphan interfaces**, `1768 s`, **`Solver failed: Diverged (SIGFPE)`** at coarse `BaseCell = 1.8 mm, SurfaceLevel = [1,1]`. No 3D CFD number claimed for TPMS; finer mesh (`SurfaceLevel ≥ 2`) + stronger non-orthogonal stabilization required for follow-up. |
| **FEM** | CalculiX `C3D8I` (dx = 2.4 mm) | `smooth`: `9.19 MPa`, `0.576 mm`, `SF = 5.22`, `281.8 g`. **`helical_diagrid`**: `8.91 MPa`, `0.524 mm` (−9.0%), `SF = 5.39`, `342.8 g`. Smooth already meets `SF ≥ 2.0`; ribs primarily provide stiffness and visual identity. |
| **Cutaway & Export** | 5 cut studies + Blender STLs | Chosen: **`v2_helical_window`** (~58% shell kept along diagrid helix). Deviation: exported at **`0.65 mm`** (vs. `0.20 / 0.25 mm` brief target): **`full.stl` 33.05 M tris / 1.65 GB (`1,765.3 cm³`)**, **`cut.stl` 20.91 M tris / 1.05 GB (`1,115.2 cm³`)**, `parts/{core,shell,cut_caps,fluid_hot,fluid_cold}.stl` — **96.43 M tris / 4.82 GB total** (`export-manifest.json`). Volume check: `1,044.2 + 70.8 = 1,115.0 ≈ 1,115.2 cm³` (0.02%). |

## 3. Full 200 mm Part Extrapolation (*ESTIMATES ONLY — NOT Simulated*)
The brief's plausibility rails (`≥ 0.50` recovery, `≤ 60 Pa`) apply to the full 200 mm core + stubs. Scaling the 40 mm counterflow slices linearly (`NTU_200 ≈ 5 × NTU_40`, `Δp_200 ≈ 5 × Δp_40 + 10–14 Pa` stub minor loss estimate; **neglects manifold maldistribution and axial wall conduction**):
- `plates_baseline_s000` (from CFD `0.316`, `2.3 Pa`): `NTU ≈ 2.3 → ε ≈ 0.70`, `Δp ≈ 22–26 Pa`.
- `tpms_hybrid_deep_08` (from O6 `0.341`, `5.95 Pa`): `NTU ≈ 2.6 → ε ≈ 0.72`, `Δp ≈ 40–44 Pa`.

## 4. Why `tpms_hybrid_deep_08` + `helical_diagrid` Was Selected for Showcase
Among the top O6 candidates (`plates_baseline_ref_p2.4`: `0.3468`, `tpms_hybrid_deep_00`: `0.3491` / `9.24 Pa`, `tpms_hybrid_deep_08`: `0.3405` / `5.95 Pa`), differences in recovery lie within screener uncertainty. `tpms_hybrid_deep_08` was selected as the showcase flagship because it reaches comparable O6 recovery at 36% lower pressure drop than `deep_00` while providing a far more distinctive organic interior that pairs cleanly with the FEM-stiffest `helical_diagrid` outer shell. *(All family runners-up and images remain in `logbook/media/` so Leonardo can choose any alternative — including the simpler `plates_baseline`.)*

## 5. Informal Prior-Art Comparison (`US10830141B2`)
*(Engineering comparison only — NOT a legal freedom-to-operate opinion.)*
- **`US10830141B2`** describes a monolithic additively manufactured **spiral-wound** heat exchanger where two fluid channels spiral around a central axis between concentric/helical sheet walls.
- **Differences:** `tpms_hybrid_deep_08` uses a stretched, twisted **Gyroid/Schwarz-D hybrid TPMS** lattice lofting into twin parallel Ø40 mm hose stubs per end and an external `helical_diagrid` stiffening shell — geometrically distinct from coiled spiral sheets, though monolithic additive TPMS heat exchangers are well-known prior art and require formal IP review before any commercial use.

## 6. Known FluidForge Issues Logged
See `.plans/bugs_found_seal_nose.md` (16 items, incl. fixed O1–O13/O3b/O7b issues, `OpenFoamChtMesher` hardcoded `addLayers false`, `WriteCase` refresh after `splitMeshRegions`, `gmsh` crash on degenerate STL triangles, and WSL orphan process cleanup).
