# Phase 3 — Deepening, crossover hybrids and O8 field feedback

Slice Ø110×40 mm, Air_5C / PA12, 15 m³/h per fluid, cell 1.40 mm, `TwoFluidScreeningSolver` (exploration grade, ranking only). Validity gate: connected, rec ∈ [0,1], bal ≤ 5 %, dP ≤ 60 Pa. Total runtime 9.3 min. Raw data: `results/SealNoseHeatExchanger/phase3/phase3_results.json`.

Note: deepening limits that exceed the generator search limits (e.g. `LobeCount` > 40, `FoldDepth` > 24) are clamped by `ResolveParameters`; the JSON stores the resolved values.

## Deepening (16 variants per family)

| Group | Valid | Best id | Recovery | dP [Pa] | Bal [%] |
|---|---:|---|---:|---:|---:|
| tpms_hybrid_deep | 14/16 | tpms_hybrid_deep_00 | 0.3491 | 9.24 | 0.00 |
| pattern_sponge_deep | 15/16 | pattern_sponge_deep_06 | 0.3085 | 6.09 | 0.00 |
| folded_wave_deep | 15/16 | folded_wave_deep_05 | 0.1960 | 4.55 | 0.34 |
| vascular_coral_deep | 16/16 | vascular_coral_deep_11 | 0.0215 | 0.08 | 0.00 |

## Crossover hybrids (`CreateCrossoverField`, single-level BlendNormalized, weight 0 = A, 1 = B)

| Id | A | B | Weight | Seeds | Valid | Recovery | dP [Pa] | Bal [%] |
|---|---|---|---:|---|---|---:|---:|---:|
| xo_tpms_hybrid_x_plates_baseline_w0.25_s11-23 | tpms_hybrid | plates_baseline | 0.25 | 11/23 | Y | 0.0948 | 13.25 | 0.06 |
| xo_tpms_hybrid_x_plates_baseline_w0.40_s23-37 | tpms_hybrid | plates_baseline | 0.40 | 23/37 | Y | 0.1224 | 8.85 | 0.02 |
| xo_tpms_hybrid_x_plates_baseline_w0.55_s37-11 | tpms_hybrid | plates_baseline | 0.55 | 37/11 | Y | 0.1495 | 5.86 | 0.19 |
| xo_tpms_hybrid_x_plates_baseline_w0.70_s11-37 | tpms_hybrid | plates_baseline | 0.70 | 11/37 | Y | 0.1377 | 5.06 | 0.01 |
| xo_tpms_hybrid_x_vascular_coral_w0.25_s11-23 | tpms_hybrid | vascular_coral | 0.25 | 11/23 | Y | 0.0062 | 7.49 | 0.32 |
| xo_tpms_hybrid_x_vascular_coral_w0.40_s23-37 | tpms_hybrid | vascular_coral | 0.40 | 23/37 | Y | 0.0077 | 3.34 | 0.18 |
| xo_tpms_hybrid_x_vascular_coral_w0.55_s37-11 | tpms_hybrid | vascular_coral | 0.55 | 37/11 | Y | 0.0065 | 2.26 | 0.00 |
| xo_tpms_hybrid_x_vascular_coral_w0.70_s11-37 | tpms_hybrid | vascular_coral | 0.70 | 11/37 | Y | 0.0066 | 0.96 | 0.00 |
| xo_tpms_hybrid_x_pattern_sponge_w0.25_s11-23 | tpms_hybrid | pattern_sponge | 0.25 | 11/23 | Y | 0.0889 | 28.34 | 0.28 |
| xo_tpms_hybrid_x_pattern_sponge_w0.40_s23-37 | tpms_hybrid | pattern_sponge | 0.40 | 23/37 | Y | 0.0574 | 38.50 | 0.32 |
| xo_tpms_hybrid_x_pattern_sponge_w0.55_s37-11 | tpms_hybrid | pattern_sponge | 0.55 | 37/11 | N | -0.7212 | 105.13 | 8.62 |
| xo_tpms_hybrid_x_pattern_sponge_w0.70_s11-37 | tpms_hybrid | pattern_sponge | 0.70 | 11/37 | N | 0.0398 | 64.54 | 6.18 |
| xo_tpms_hybrid_x_folded_wave_w0.25_s11-23 | tpms_hybrid | folded_wave | 0.25 | 11/23 | Y | 0.0426 | 30.87 | 2.02 |
| xo_tpms_hybrid_x_folded_wave_w0.40_s23-37 | tpms_hybrid | folded_wave | 0.40 | 23/37 | Y | 0.0640 | 17.50 | 2.14 |
| xo_tpms_hybrid_x_folded_wave_w0.55_s37-11 | tpms_hybrid | folded_wave | 0.55 | 37/11 | Y | 0.0638 | 13.28 | 0.57 |
| xo_tpms_hybrid_x_folded_wave_w0.70_s11-37 | tpms_hybrid | folded_wave | 0.70 | 11/37 | Y | 0.0662 | 10.70 | 0.62 |
| xo_pattern_sponge_x_cppn_organic_w0.25_s11-23 | pattern_sponge | cppn_organic | 0.25 | 11/23 | N | -0.0238 | 72.91 | 8.15 |
| xo_pattern_sponge_x_cppn_organic_w0.40_s23-37 | pattern_sponge | cppn_organic | 0.40 | 23/37 | Y | 0.0448 | 42.20 | 0.08 |
| xo_pattern_sponge_x_cppn_organic_w0.55_s37-11 | pattern_sponge | cppn_organic | 0.55 | 37/11 | Y | 0.0097 | 7.72 | 0.06 |
| xo_pattern_sponge_x_cppn_organic_w0.70_s11-37 | pattern_sponge | cppn_organic | 0.70 | 11/37 | N | 0.0019 | 200.09 | 0.00 |
| plates_baseline_ref_p2.4 (reference) | plates_baseline | – | – | – | Y | 0.3468 | 2.37 | 0.00 |

## O8 field feedback (ShortCircuitNarrowing → ChokeRelief, max 3 steps each)

| Source | Evals | Recovery before → after | dP before → after [Pa] | Bal before → after [%] | Valid after | Accepted | Stop |
|---|---:|---|---|---|---|---|---|
| tpms_hybrid_deep_00 | 4 | 0.3491 → 0.0000 | 9.24 → Infinity | 0.00 → 100.00 | N | N | Converged, NoImprovement |
| tpms_hybrid_deep_08 | 6 | 0.3405 → 0.0665 | 5.95 → 212.81 | 0.00 → 16.68 | N | N | NoImprovement, MaxSteps |

## Top-4 unique candidates (incl. best crossover)

| # | Id | Stage | Recovery | dP [Pa] | Bal [%] | Images |
|---:|---|---|---:|---:|---:|---|
| 1 | tpms_hybrid_deep_00 | deep | 0.3491 | 9.24 | 0.00 | media/phase3_top_tpms_hybrid_deep_00_cut.png, media/phase3_top_tpms_hybrid_deep_00_cross.png |
| 2 | tpms_hybrid_deep_08 | deep | 0.3405 | 5.95 | 0.00 | media/phase3_top_tpms_hybrid_deep_08_cut.png, media/phase3_top_tpms_hybrid_deep_08_cross.png |
| 3 | tpms_hybrid_deep_13 | deep | 0.3400 | 6.78 | 0.00 | media/phase3_top_tpms_hybrid_deep_13_cut.png, media/phase3_top_tpms_hybrid_deep_13_cross.png |
| 4 | xo_tpms_hybrid_x_plates_baseline_w0.55_s37-11 | crossover | 0.1495 | 5.86 | 0.19 | media/phase3_top_xo_tpms_hybrid_x_plates_baseline_w0p55_s37-11_cut.png, media/phase3_top_xo_tpms_hybrid_x_plates_baseline_w0p55_s37-11_cross.png |

Export of a winner: `SealNosePhase3.ExportWinnerSliceOrFull(repoRoot, SealNosePhase3.LoadVariant(json, id)!, outDir, voxelSizeMm, openAxialEnds)`.
