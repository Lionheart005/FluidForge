# SealNoseHeatExchanger

Air-to-air two-fluid counterflow heat exchanger concept for a polar station cabin (warm exhaust air preheats cold supply air without mixing). The search started from the idea of [seal nasal turbinates](https://pmc.ncbi.nlm.nih.gov/articles/PMC10754691/) — FluidForge explored seven equal-rank form families openly instead of fixing a target shape.

![SealNoseHeatExchanger hero cutaway](logbook/media/final_hero_cut.png)

*(Final Blender render slot — import `results/SealNoseHeatExchanger/final/full.stl` and `cut.stl` with `scale = 0.001`, Merge by Distance, Shade Smooth.)*

## What Emerged
- **Selected concept:** `tpms_hybrid_deep_08` (stretched, helically twisted Gyroid/Schwarz-D hybrid lattice, ~0.91 mm separator wall, Ø110 × 200 mm core + 2 × 45 mm manifold loft to 4 × Ø40 mm hose stubs).
- **Outer shell:** `helical_diagrid` (2.6 mm wall, 8 counter-rotating 5 × 4 mm helical ribs, Ø134 mm mounting flange with 8 × Ø5.5 mm bolt holes).
- **Cutaway:** `v2_helical_window` (150° spiral window following the diagrid ribs, ~58% shell retained, both end manifolds intact).

## Key Numbers (Digital Exploration — All Runs Graded `Exploration`)
- **Operating point:** 15 m³/h per direction, dry air (`Air_5C`), exhaust 20 °C (293.15 K), supply −5 °C (268.15 K), `PA12` (`k = 0.23 W/(m·K)`).
- **O6 screening (40 mm slice, ranking only — NOT validated against 3D CFD):** `tpms_hybrid_deep_08` `0.341` / `5.95 Pa` vs. `plates_baseline_ref_p2.4` `0.347` / `2.37 Pa`; `tpms_hybrid_deep_00` `0.349` / `9.24 Pa` (within 0.7% of plates — smaller than the 7–12% O6-vs-CFD discrepancy observed on `plates_baseline`).
- **3D OpenFOAM 2506 CHT (40 mm slice, 1.02 M cells, `plates_baseline` only converged):** `s000` **`0.316`** (`43.6 W`, `2.3 Pa`, `EB = 0.05%`, `Re = 477`); `s012` **`0.369`** (`50.9 W`, `3.5 Pa`, `EB = 0.08%`, `Re = 527`); `0` orphan interfaces. Only 2 valid CFD points passed the 2% energy-balance gate (plan required ≥8 diverse shapes, `ρ ≥ 0.7`), so O6 is **not validated**.
- **3D OpenFOAM 2506 CHT (`tpms_hybrid_deep_08`, 40 mm slice, 609,730 cells, `0` orphans):** meshed cleanly at `BaseCell = 1.8 mm`, `SurfaceLevel = [1,1]`, then diverged (`SIGFPE`, exit 136) in `chtMultiRegionSimpleFoam` (`1768 s`). Curved `0.91 mm` TPMS walls need finer meshing (`SurfaceLevel ≥ 2`, `>4 M` cells) and/or stronger non-orthogonal stabilization; no 3D CFD result is claimed for `tpms_hybrid_deep_08`.
- **Full 200 mm core + stubs (ESTIMATE ONLY, extrapolated from 40 mm slice — NOT simulated):**
  - `plates_baseline_s000`: `ε ≈ 0.70` (`NTU ≈ 2.3`), `Δp ≈ 22–26 Pa` (incl. ~10–14 Pa stub loss estimate).
  - `tpms_hybrid_deep_08` (from O6): `ε ≈ 0.72` (`NTU ≈ 2.6`), `Δp ≈ 40–44 Pa` (incl. ~10–14 Pa stub loss estimate).
- **FEM shell study (CalculiX `C3D8I`, assumed loads):** `helical_diagrid` `σ_vM = 8.91 MPa`, `|u| = 0.524 mm` (−9.0% vs. smooth), `SF = 5.39` (`342.8 g`); smooth shell already gives `SF = 5.22` (`281.8 g`), so ribs are primarily for stiffness and visual identity.
- **Flagship export (`0.65 mm` voxel spacing):** `results/SealNoseHeatExchanger/final/` — `full.stl` (`33.05 M tris / 1.65 GB`), `cut.stl` (`20.91 M tris / 1.05 GB`), plus `parts/{core,shell,cut_caps,fluid_hot,fluid_cold}.stl` and `export-manifest.json` (`96.43 M tris / 4.82 GB` across all 7 files).

## How It Was Found
1. **O1–O13 open two-fluid kernel** (`TwoFluidField`, `TwoFluidOperators`, `TwoFluidPortBias`, `TwoFluidFormSources`, `TwoFluidShapeDescriptor`, `TwoFluidScreeningSolver`, `Thermal:CHTLaminar:*`, `FieldFeedback`, `DiverseTopK`, `SurfaceReinforcement`, `TwoFluidHiresExporter`).
2. **Phase 0 & 1:** 7 equal-rank families (`plates_baseline`, `tpms_hybrid`, `pattern_sponge`, `cppn_organic`, `folded_wave`, `vascular_coral`, `voronoi_ribbon`), 252 variants screened on an unbiased Ø110 × 40 mm counterflow slice (`1.4 mm` grid).
3. **Phase 2 & 3:** 3D OpenFOAM 2506 slice checks (`logbook/phase2_calibration.md`), deepened search (64 variants) + 20 crossover hybrids + O8 `FieldFeedback` (`logbook/phase3_summary.md`).
4. **FEM & cutaway:** CalculiX `C3D8I` comparison of 4 shell modes (`logbook/fem_summary.md`) and 5 visual cutaway studies (`logbook/cut_variants.md`).

## Honest Limits & Deviations
- **Dry air only:** moisture, condensation, frost, and icing are not modeled.
- **Assumed FEM loads:** `100 N` transverse + `200 N` axial at the free stub + self-weight, fixed at the Ø134 flange, isotropic linear elastic `PA12_SLS` (`E = 1700 MPa`, `σ_y = 48 MPa`). No buckling, creep, fatigue, or thermal stress modeled.
- **Stub turbulence:** in the Ø40 mm hose stubs at 15 m³/h, `v = 3.32 m/s`, `Re ≈ 9,600` (turbulent), whereas dense core channels run laminar (`Re ≈ 200–550`). Stub minor losses (`K ≈ 0.9–1.5 × q ≈ 7 Pa`) are estimated analytically, not simulated.
- **Documented deviations from brief:** OpenFOAM runs used `Exploration` settings (`BaseCell = 1.5–1.8 mm`, `SurfaceLevel = [1,1]`, 400 iters; `OpenFoamChtMesher` hardcodes `addLayers false`). STL export used `0.65 mm` voxel spacing (vs. `0.20 / 0.25 mm` target) so `full.stl` (`33.05 M tris`) and `cut.stl` (`20.91 M tris`) stay manageable on disk/RAM. Digital exploration only — not manufactured, physically tested, certified, or patent-cleared.

## Reproduce
```bash
dotnet run --project src/FluidForge -- --project src/projects/SealNoseHeatExchanger --check
```
See `design_summary.md` and `logbook/status.md` for full phase logs and parameters.
