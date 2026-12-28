# Analysis Handover Guide for Next AI Agent — `SealNoseHeatExchanger` v3

> **Purpose:** This document tells a future AI agent (or Leonardo) **exactly** how to inspect the status, verify results, finalize Phase 7 documentation, and present the winning V3 X-Crossflow heat exchanger after the autonomous multi-day optimization + OpenFOAM CFD + Hi-Res STL chain finishes.

---

## 1. Check Chain Status First

```bash
cat results/SealNoseHeatExchanger/v3_chain_status.json
tail -n 60 results/SealNoseHeatExchanger/v3_chain.log
ps aux | grep -E "run_v3_long_chain|dotnet|testhost|snappy|chtMulti" | grep -v grep
```

- If `"State": "COMPLETED"` → all stages (Phases 4a, 4b, 5a, 5b, 5c, 6) are finished!
- If `"State": "RUNNING"` → check `CurrentStage` and `tail -n 40 results/SealNoseHeatExchanger/v3_chain.log` to see which OpenFOAM run is active.
- If `"State": "FAILED"` or interrupted (e.g., reboot) → every stage is **100 % resumable**! Simply re-run:
  ```bash
  nohup bash src/projects/SealNoseHeatExchanger/Exploration/run_v3_long_chain.sh \
      >> results/SealNoseHeatExchanger/v3_chain.log 2>&1 < /dev/null &
  ```
  All completed OpenFOAM cases and optimization batches are automatically skipped.

---

## 2. Map of All Output Artifacts to Analyze

| Phase | Key Files under `results/SealNoseHeatExchanger/` | What to Check & Report |
|---|---|---|
| **Phase 1 (Manifold & Hulls)** | `phase1/v3_phase1_report.json`, `phase1/v3_phase1_section_y0.png`, `phase1/v3_phase1_intertwined_iso.png`, `phase1/v3_phase1_smooth_iso.png`, `hull_preview/` | 3-part bed fit (`250×210×210`), `SF ≥ 3`, O-ring fill `73.2%`, 0 leaks, bit-identical hull swap (`intertwined` ↔ `smooth`) |
| **Phase 2 (19-Slice Calibration)** | `phase2/v3_calibration_slices.json`, `phase2/calibration_report.json`, `plots/calibration_parity.png` | 8 V2 + 11 V3 OpenFOAM slices (all 5 families + 25 m³/h + 35° oblique); Trust Gate **PASSED** (`Spearman Δp = 0.949`, `HR = 0.800`, `LOO Δp = 0.846`, `LOO HR = 0.651`) |
| **Phase 3 (Runde A — Bayes vs Random)** | `phase3/round_a_summary.json`, `phase3/optimizer_vs_random.json`, `phase3/sketch_check/*.png`, `plots/pareto_round_a.png`, `plots/convergence_vs_random.png` | **Optimizer beat Random in 5/5 families** (`HV 40.1 vs 25.5`, `+57%`); visual Sketch-Check passed; Top-3 families: `macro_tpms_hybrid`, `hybrid_morph`, `chevron_lamella` |
| **Phase 4a (Runde B — Pymoo Spatial)** | `phase4/round_b_summary.json`, `phase4/top6/top6.json`, `plots/pareto_round_b.png` | **DONE & VERIFIED:** 45–50-param `Pymoo 0.6.2` (NSGA-II via `opt-py`, 0 fallbacks) with `3×2×4` `MonotoneAxisWarp` + `LocalBiasField` + bound expansion; **`HV 40.10 (A) → 40.76 (B) → 40.92 (Pooled)`**; `macro_tpms_hybrid` `111/200` feasible (up to `61.2 W` / `65.5 %` HR), `hybrid_morph` `77/200` feasible (up to `65.1 W` / `59.8 %` HR); Top-6 (`6/6` `0` leaks, `≥ 1.20 mm` wall) = 2 `hybrid_morph` + 2 `macro_tpms_hybrid` + 1 `chevron_lamella` + 1 `plates_y` ref |
| **Phase 4b (Recalibration & O8 Polish)** | `phase4/recal_polish_summary.json`, `phase4/finalists.json`, updated `phase2/calibration_report.json` | Top-6 OpenFOAM core slices, recalibrated `macro_calibration.json`, short Runde B re-run, gentle O8 `FieldFeedback` (`StepSize = 0.06`, Δp non-increasing) |
| **Phase 5a (RAM Mesh Pilot)** | `phase5/mesh_pilot.json` | Peak child RAM vs 23 GiB limit, chosen `BaseCellSizeMm`, whether full 3b or §6.2 split fallback was selected |
| **Phase 5b (Stage 3a Core CHT)** | `phase5/cfd_3a_results.json`, `phase5/winner_3a.json` | 3 finalists + `plates_y` reference × 2 flow rates each → real CFD `Δp(Q)` curve intersected with Arctic P12 PWM PST fan curve → true CFD operating point `(Q_op, Δp_op, HR_op, Q_W)` |
| **Phase 5c (Stage 3b Full-Part CHT)** | `phase5/cfd_3b_results.json` | Winner full A+B+C CHT at fan operating point AND at **15 m³/h V2 comparison point** (vs V2 `64.8% / 55.5 Pa` and `plates_y`); check `0` orphans, `EB ≤ 2%`, converged! |
| **Phase 6 (Hi-Res STLs & Direct Checks)** | `final/export-manifest.json`, `final/winner_summary.json`, `final/parts_list_generated.md`, `final/render/*.stl`, `final/print/{A_head,B_core,C_foot}.stl`, `final/coupons/*.stl`, `final/renders/*.png` | Watertight `open=0, nm=0` on EVERY STL; STL-measured `105×105 mm` fan pattern (`±0.1 mm`) & `Ø99.0 mm` DN100 OD (`±0.1 mm`); core solid fraction vs CFD (`±2%`); zero A+B+C interference; visually inspect direct STL renders + 30 mm macros! |

---

## 3. Remaining Phase 7 Finalization Steps (After Chain Finishes)

1. **Visually inspect ALL final renders** in `results/SealNoseHeatExchanger/final/renders/`:
   - `final_stl_full.png`, `final_stl_cut_y0.png`, `final_stl_parts_abc.png`, `final_stl_macro_lamellae.png`, `final_stl_macro_joint.png`, plus `plots/pareto_round_b.png` and updated `plots/calibration_parity.png`.
2. **Verify `export-manifest.json` & `winner_summary.json`** against every Plan §10 acceptance checkbox (honestly reporting any remaining gap, e.g., 0.5 mm TPMS saddle floating starts or §6.2 split-CFD fallback if triggered).
3. **Update final project docs** with the real Phase 5/6 winner numbers:
   - `src/projects/SealNoseHeatExchanger/README.md` (1 page, English, hero image + key numbers + comparison vs V2 & `plates_y`)
   - `src/projects/SealNoseHeatExchanger/design_summary.md` (exact template sections from `docs/agent-playbook.md` §6 + bolt/flange hand-calc `SF ≥ 3` + CFD tables)
   - `src/projects/SealNoseHeatExchanger/parts_list.md` (already auto-copied from `final/parts_list_generated.md` by the chain!)
4. **Remove legacy V2 files** listed in Plan §8 Code-Landkarte (`PortManifold.cs`, `SealNoseShellRibs.cs`, `Exploration/SealNoseFemRunner.cs`, `Exploration/SealNosePhase3.cs`, `Fields/BranchingGillsField.cs`, `Fields/BioLamellaRibbonField.cs`, and obsolete V2-only tests — only AFTER detaching V2 calibration replay from `SealNoseV3CalibrationRunner.cs` or keeping the tiny slice helper in `XCross/`!).
5. **Run final verification suite & verify ZERO core changes:**
   ```bash
   git diff --stat src/FluidForge/ schemas/ docs/ scripts/
   dotnet build -c Release
   dotnet test tests/FluidForge.Tests -c Release --no-build --filter "FullyQualifiedName~SealNose|FullyQualifiedName~ArchitectureBoundaryTests|FullyQualifiedName~PresetAndSchemaTests|FullyQualifiedName~HandbookCoverageTests"
   dotnet run --project src/FluidForge -c Release --no-build -- SealNoseHeatExchanger --check
   ```
6. **Commit & push** final Phase 7 docs + cleaned repo to `feat/seal-nose-heat-exchanger` (NO merge to `main` without Leonardo's explicit approval!).
