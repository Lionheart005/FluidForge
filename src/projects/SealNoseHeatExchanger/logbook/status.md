# `SealNoseHeatExchanger` — Live Status Log

Updated: 2026-12-24 10:12 CET

## Phase Overview
- [x] **Scaffold & Pre-Decision Review** — 7 equal-rank families (`plates_baseline`, `tpms_hybrid`, `pattern_sponge`, `cppn_organic`, `folded_wave`, `vascular_coral`, `voronoi_ribbon`), common fair manifold Ø110×200 mm core + 2×45 mm loft to 4×Ø40 mm stubs. Reviewer `APPROVE` (`2e0031d2-1e67-4652-bad3-5d26ec5f3772`).
- [x] **Kernel fixes O3b & O7b (`06ce945`)** — Lossless 1-Lipschitz port-bias prefilter + `ReynoldsReferenceAreaM2` `Q/A_ref` fallback for laminar Re. Reviewer `APPROVE`, 109/109 tests green.
- [x] **Phase 0 — Visual Survey & O6 Smoke** — 21 PNGs rendered in `logbook/media/`. Fixed `HalfFacePorts` → unbiased `FullFacePorts` on the 40 mm calibration slice (`bal = 0.00 %` across all 7 families!). See `phase0_summary.md`.
- [x] **Phase 1 — Broad Screening (252 variants)** — 36 variants × 7 families at `1.40 mm` grid (`Release`, `9 m 38 s`). Raw data: `results/SealNoseHeatExchanger/screening/phase1_results.json`. See `phase1_summary.md`.
  - Valid highlights (40 mm slice, pure counterflow, filtered `rec ∈ [0,1], bal ≤ 5%, dP ≤ 60 Pa`):
    - `plates_baseline_s033`: `rec = 0.466`, `dP = 2.42 Pa`, `A/V = 0.987/mm`
    - `tpms_hybrid_s000`: `rec = 0.306`, `dP = 5.61 Pa`, `A/V = 1.004/mm`
    - `pattern_sponge_s007`: `rec = 0.193`, `dP = 3.71 Pa`, `A/V = 0.641/mm`
    - `cppn_organic_s022`: `rec = 0.113`, `dP = 40.73 Pa`, `A/V = 0.762/mm`
    - `voronoi_ribbon_s011`: `rec = 0.071`, `dP = 0.12 Pa`, `A/V = 0.143/mm`
    - `folded_wave_s018`: `rec = 0.066`, `dP = 4.25 Pa`, `A/V = 0.592/mm`
    - `vascular_coral_s029`: `rec = 0.022`, `dP = 0.08 Pa`, `A/V = 0.225/mm`
  - Filtered 12 non-converged/high-dP geometries (e.g. `cppn_organic_s017` `rec = 18.601`, logged in `.plans/bugs_found_seal_nose.md`).
- [x] **Phase 2 — OpenFOAM 2506 Slice Checks** — 6 compact slices run (`0` orphans on all 6): `plates_baseline_s000` (`0.3164`, `2.3 Pa`, `43.62 W`, `EB = 0.05%`, `Re = 477`), `s012` (`0.3694`, `3.5 Pa`, `50.94 W`, `EB = 0.08%`, `Re = 527`); `cppn_organic_s010`/`s015` exceeded `Re > 2000` & `EB > 2%`; `vascular_coral_s029` diverged (`SIGFPE`); `voronoi_ribbon_s011` exited at `decomposePar`. **O6 explicitly NOT validated** (only 2 valid points). See `phase2_calibration.md`.
- [x] **Phase 3 — Deepen Top Families + Crossover Hybrids + `FieldFeedback` (O8)** — 64 deepened + 20 crossovers (`9 m 16 s`): `tpms_hybrid_deep_00` `0.3491/9.24 Pa`, `tpms_hybrid_deep_08` `0.3405/5.95 Pa`, `pattern_sponge_deep_06` `0.3085/6.09 Pa`, `folded_wave_deep_05` `0.1960/4.55 Pa`. O8 honestly rejected (`accepted = false`). See `phase3_summary.md`.
- [x] **Phase 4 — Winner CFD Check (`tpms_hybrid_deep_08`)** — 609,730 cells, `0` orphans, `1768 s`, diverged (`SIGFPE`, exit 136) at coarse `1.8 mm` / `SurfaceLevel = [1,1]`; logged honestly without fabricating CFD metrics.
- [x] **FEM Outer Shell Study (CalculiX `C3D8I`, `dx = 2.4 mm`, 22 s)** — `smooth`: `9.19 MPa`, `0.576 mm`, `SF = 5.22`, `281.8 g`; **`helical_diagrid`**: `8.91 MPa`, `0.524 mm` (−9.0%), `SF = 5.39`, `342.8 g`. Smooth already meets `SF ≥ 2.0`. See `fem_summary.md`.
- [x] **Flagship Cutaway Exploration (5 variants) + Blender STLs** — Selected **`v2_helical_window`**. Exported at `0.65 mm`: `full.stl` (`33.05 M tris / 1.65 GB`), `cut.stl` (`20.91 M tris / 1.05 GB`), `parts/` (`96.43 M tris / 4.82 GB` total), `export-manifest.json`, `final_hero_full.png` & `final_hero_cut.png` (`1600×1000`).
- [x] **Final Docs, Hygiene & Tests** — `README.md`, `design_summary.md` (incl. `US10830141B2` comparison), 89/89 verification tests green (`SealNoseExplorationTests|ArchitectureBoundaryTests|PresetAndSchemaTests|HandbookCoverageTests`).

## Notes / Assumptions
- Stub hydraulics (Ø40 mm, 15 m³/h, `Air_5C`): `v = 3.316 m/s`, `Re ≈ 9,600` (turbulent!), `q ≈ 6.98 Pa` — reported separately alongside laminar core CHT.
- `OpenFoamChtMesher.WriteSnappyHexMeshDict` currently hardcodes `addLayers false`; documented in `.plans/bugs_found_seal_nose.md`.
