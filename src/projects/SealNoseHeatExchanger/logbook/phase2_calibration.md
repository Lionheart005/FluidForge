# Phase 2 — O6 vs. OpenFOAM CHT Calibration

Native FluidForge CHT pipeline (`OpenFoamCaseGenerator.Generate` → `OpenFoamChtMesher.Run` → `OpenFoamSimpleSolver.Solve` / `chtMultiRegionSimpleFoam` → `OpenFoamChtPostProcessor`), `Air_5C` / `PA12`, laminar, 15 m³/h per fluid, hot 293.15 K (zmin→zmax), cold 268.15 K (zmax→zmin).

- Settings: BaseCell 1.50 mm, SurfaceLevel [1,1], MaxIterations 400, MPI 8, AddLayers False, Cleanup True
- Deviations (honest): AddLayers=false in Phase 2 (not StandardFine → all results `Exploration`); the native CHT snappy writer emits `addLayers false` regardless; Reynolds reference area = 0.5·π·0.055²·porosity (porosity from descriptor.json, clamped [0.1, 0.9]) for BOTH fluids; D_h from descriptor (fallback 3.2 mm); energy-balance gate = Warn.
- **Spearman ρ HeatRecovery (O6 cold vs. CFD Cht_HeatRecovery): 1.000** (n = 4)
- **Spearman ρ PressureDrop (O6 max vs. CFD max(hot, cold)): 0.000** (n = 4)
- Cases: 6 total, 4 with CFD metrics.

| Id | Family | O6 HR | CFD HR | CFD HR hot | O6 Δp [Pa] | CFD Δp [Pa] | Q [W] | EB err [%] | Orphans | Re_max | Lam.exceeded | Cells | t [s] | Grade | Error |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| cppn_organic_s010 | cppn_organic | 0.0049 | 0.0106 | 0.0126 | 0.0 | 2.7 | 1.53 | 9.44 | 0 | 5753 | True | 443280 | 160 | Exploration |  |
| cppn_organic_s015 | cppn_organic | 0.0044 | -0.0398 | 0.0090 | 0.2 | 1615.4 | 3.36 | 79.56 | 0 | 5753 | True | 431429 | 147 | Exploration |  |
| plates_baseline_s000 | plates_baseline | 0.2834 | 0.3164 | 0.3458 | 2.1 | 2.3 | 43.62 | 0.05 | 0 | 477 | False | 1019898 | 847 | Exploration |  |
| plates_baseline_s012 | plates_baseline | 0.3952 | 0.3694 | 0.4039 | 2.3 | 3.5 | 50.94 | 0.08 | 0 | 527 | False | 1019898 | 711 | Exploration |  |
| vascular_coral_s029 | vascular_coral | 0.0220 | n/a | n/a | 0.1 | n/a | n/a | n/a | 0 | n/a | False | 716840 | 303 | Exploration | Solver failed: Diverged |
| voronoi_ribbon_s011 | voronoi_ribbon | 0.0711 | n/a | n/a | 0.1 | n/a | n/a | n/a | 0 | n/a | False | 615123 | 207 | Exploration | Solver failed: SolverExit |
