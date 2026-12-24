# Phase 1 — Broad O6 screening

252 variants (35 samples + defaults per family), slice Ø110×40 mm, cell 1.40 mm, Air_5C / PA12, 15 m³/h. Exploration grade (ranking only). Raw data: `results/SealNoseHeatExchanger/screening/phase1_results.json`.

| Family | Connected | Errors | Runtime Σ [s] | Recovery min / max | dP min / max [Pa] | Top-3 (recovery, dP) |
|---|---:|---:|---:|---|---|---|
| plates_baseline | 36/36 | 0 | 81.7 | 0.070 / 0.466 | 0.162 / 3.080 | s33 (0.466, 2.4); s12 (0.395, 2.3); s6 (0.370, 3.1) |
| tpms_hybrid | 33/36 | 0 | 60.3 | 0.029 / 0.306 | 0.155 / 687.013 | s0 (0.306, 5.6); s21 (0.224, 16.2); s18 (0.216, 7.2) |
| pattern_sponge | 36/36 | 0 | 83.5 | 0.007 / 0.193 | 0.035 / 34.565 | s7 (0.193, 3.7); s22 (0.191, 8.9); s21 (0.171, 3.5) |
| cppn_organic | 25/36 | 0 | 103.8 | -0.067 / 18.601 | 0.009 / 351.070 | s17 (18.601, 351.1); s22 (0.113, 40.7); s30 (0.066, 3.9) |
| folded_wave | 34/36 | 0 | 60.9 | -0.040 / 0.367 | 0.011 / 4760.220 | s24 (0.367, 4760.2); s18 (0.066, 4.3); s5 (0.050, 0.6) |
| vascular_coral | 36/36 | 0 | 91.5 | 0.004 / 0.022 | 0.015 / 3.460 | s29 (0.022, 0.1); s26 (0.022, 0.1); s15 (0.020, 0.1) |
| voronoi_ribbon | 36/36 | 0 | 87.2 | 0.004 / 0.071 | 0.014 / 0.281 | s11 (0.071, 0.1); s28 (0.033, 0.2); s35 (0.025, 0.1) |
