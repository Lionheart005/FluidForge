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
- [ ] **Phase 2 — `DiverseTopK` + 2 Outliers + Real 3D OpenFOAM 2506 Calibration** — *slice STL export running (`vox = 0.4 mm`)*
- [ ] **Phase 3 — Deepen Top Families + Crossover Hybrids + `FieldFeedback` (O8)**
- [ ] **Phase 4 — Winner Selection + Full-Core OpenFOAM 2506 CFD vs `plates_baseline` + Analytical Stub Loss**
- [ ] **FEM Outer Shell Study (Gmsh + CalculiX, `PA12_SLS`, 100 N lateral + 200 N axial + gravity)**
- [ ] **Flagship Cutaway Exploration (≥4 cut variants) + Blender STLs (`full.stl`, `cut.stl`, `parts/`, `export-manifest.json`)**
- [ ] **Final Docs (`README.md`, `design_summary.md`, patent note vs `US10830141B2`) & Verification**

## Notes / Assumptions
- Stub hydraulics (Ø40 mm, 15 m³/h, `Air_5C`): `v = 3.316 m/s`, `Re ≈ 9,600` (turbulent!), `q ≈ 6.98 Pa` — reported separately alongside laminar core CHT.
- `OpenFoamChtMesher.WriteSnappyHexMeshDict` currently hardcodes `addLayers false`; documented in `.plans/bugs_found_seal_nose.md`.
