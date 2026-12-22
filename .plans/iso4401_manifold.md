# Iso4401Manifold — Autonomous Plan, Architecture & Core-Issue Log

## 1. Ziel & Kontext
- **Auftrag:** Komplett autonomer End-to-End-Lauf für das FluidForge-Projekt `Iso4401Manifold` (bionischer 2-Stationen ISO 4401-03 / CETOP 3 / NG6 Hochdruck-Hydraulik-Ventilblock, PN350 in `Ti6Al4V_LPBF`, Bauraum `130 × 82 × 68 mm`) inkl. 1:1-Vergleich gegen konventionellen 90°-Bohrblock (`UseDrilledBaseline`).
- **Startzeitpunkt:** 2026-12-21T23:45+01:00 (3-Tage-Wall-Clock-Limit: **2026-12-24T23:45+01:00**).
- **Umgebung:** WSL Ubuntu-24.04, 16 CPU-Kerne, 23 GB RAM (+8 GB Swap), 922 GB frei, `.NET 9.0.321`, `OpenFOAM 2506`, `CalculiX 2.21`, conda `opt-py` (`numpy 2.4.6`, `scipy 1.17.1`, `torch 2.15.0+cpu`, `botorch 0.18.1`, `gpytorch 1.15.2`, `vtk 9.7.2`, `pyvista 0.49.3`, `trimesh 5.2.5`).
- **Branch:** `feat/iso4401-manifold` (abgezweigt von `phase6-control-room`).
- **Hinweis zu `AGENT_BRIEF.md`:** Der User-Auftrag überschreibt explizit die Übergabe-Pause („noch keinen langen Lauf starten“) für einen vollständigen autonomen Lauf und wünscht fortlaufende Commits + Push auf einen neuen Branch (ohne `.gitignore` oder Core-Dateien zu ändern: `git add -f src/projects/Iso4401Manifold/` ohne `.control-room/attachments/`).
- **Strikte Core Integrity:** Keine Edits in `src/FluidForge/`, `schemas/`, `scripts/`, `studio/`, `tools/`, `tests/`, `src/projects/_Template*/` oder `TwoTierRing/`.

## 2. Architektur & Entscheidungen (inkl. Reviewer-Konsens)
- **Pre-Decision Review (`reviewer`, `Gemini Neon (High)`):** **`APPROVE`** (mit 5 verbindlichen Detail-Auflagen).
- **Eigener parametrischer PicoGK+Spline-Builder** statt `VascularEngine` — für exakte ISO-4401-03-Koordinaten, 6 mm vertikale Einlaufstutzen, harte Keep-Outs (`F1..F4`, `G`, `mount_bolt_0..3`) und deterministische 3D-Kreuzungen.
- **Level-2 DAG (`workflow.json`)** als Workaround für verifizierte Core-Blocker:
  1. `cfd_opt` (`Optimize`, `GeneratorName: "SupplyP"`, `MetricPrefix: "P_"`, `Internal3D:Turbulent:StandardFine`, BoTorch `qNEHVI`, 8 kontinuierliche Parameter) — `P_in → P1 & P2`.
  2. `select_pareto` (`Select`, `ParetoSpread`, `Count: 3`, `FeasibleOnly: true`).
  3. `cfd_return_t` (`Evaluate`, `GeneratorName: "ReturnT"`, `MetricPrefix: "T_"`, `PreserveArtifacts: true`, `Internal3D:Turbulent:StandardFine`) — kombiniertes `inlet`-Patch `T1 ∪ T2` (`-Z`) → `outlet` `T_out`.
  4. `prep_solid` (`Transform`, `Iso4401TopoOptPrep`) — komplettes 6-Kanal-`fluid_void`, `non_design` (`WallThicknessMm = 3.5 mm`, 2× 10 mm ISO-Platten, G-Bosses, 4× M8-Befestigungsaugen), `design_envelope`, `zones_manifest.json` (`mount_bolt_0..3`, `fluid_wetted_hp`, `fluid_wetted_lp`, `valve_pad_1`, `valve_pad_2`, `port_p_in`).
  5. `topopt_am` (`TopologyOptimize`, `VoxelSimpLangelaar`, `LoadCaseRef: "fem_topopt"`, `TargetVolumeFraction: 0.30`, `MaxOverhangDeg: 45.0`, `BuildDirection: [0,0,1]`, `VoxelSizeMm: 1.5`, `VoxelSizeGuard: "Error"`, `TimeoutSeconds: 3600`, strikt seriell wegen ~11–14 GB RAM).
  6. `reconstruct` (`Transform`, `PicoGkSimpReconstruct`, `SmoothMm: 0.4`, `PrintBedZ: 0.0`, `CutMinZMm: 0.0`, `DetectFloatingStarts: true`, `RepairFloatingStarts: true`).
  7. `fem_validate` (`Evaluate`, `CalculiX`, `Fem:StaticLinear:StandardFine`, `solvers/fem.json`: `LC_ProofHighPressure` 52.5/4.5 MPa + `LC_OperatingAndInstall` 35/2 MPa + `valve_pad` + `Moment: 25 N·m` auf `port_p_in` + `ComputeModalModes: 6` + `ExportVtu: true`, `PreserveArtifacts: true`).
- **5 verbindliche Reviewer-Auflagen:**
  1. Getrennte `MetricPrefix` (`P_`, `T_`) + `PreserveArtifacts: true` (keine Metrik-Kollision für `LoadFromMetrics`).
  2. Explizite sichere `FluidSeedPoint`s in `SupplyP` und `ReturnT` (Achse `P_in`/`T_out`).
  3. **`WallThicknessMm = 3.5 mm`** (erhöht von 3.2 mm), damit `WallThicknessEstimator` P5 sicher `≥ 3.0 mm` misst und `VoxelSizeGuard: "Error"` grün bleibt.
  4. **Moment-Ersatzlast in `solvers/fem_topopt.json`:** `25 N·m` auf `port_p_in` durch statisch äquivalente Querkraft (`TotalForce`) ersetzen, damit der `P_in`-Boss in SIMP gestützt wird.
  5. **Leicht verrundete Tropfenspitze** (`R_crest ≈ 0.18 · R`) beim 45°-Tropfenquerschnitt gegen `snappyHexMesh`-Layer-Kollaps (`LayerCoverageGate: "Fail"`).
- **Fluid & Volumenstrom:** `Density = 855.0 kg/m³`, `DynamicViscosity = 0.010 Pa·s`, `InletVolumetricFlowRate = 0.001 m³/s` (`60 L/min`: `Re ≈ 10,886` in Ø10 mm, `Re ≈ 7,258` in Ø7.5 mm — Warnung für Wandfunktionen in den Ø7.5-mm-Zweigen ehrlich dokumentieren).
- **Baseline:** `workflow_baseline.json` + `UseDrilledBaseline = 1`: 90°-Bohrblock im selben Bauraum, identische ISO-4401-Schnittstellen, `SupplyP` + `ReturnT` CFD + Vollblock-CalculiX-Validation (ohne `topopt_am`).
- **1-Varianten-Benchmark vor `10×6`:** Zuerst Baseline-Voll-Run und 1 bionische Variante messen (Laufzeit, Peak-RAM, Layer-Coverage, P5-Wandstärke), dann Budget für optimale Laufzeit innerhalb des 3-Tage-Fensters festlegen.

## 3. Arbeitsstand
- [x] Umgebung & Toolchain geprüft (WSL, `dotnet`, OpenFOAM 2506, `ccx 2.21`, conda `opt-py`, Claude CLI `pro`) — Supervisor + Research-Subagent (`flash`)
- [x] Core-Blocker verifiziert & Pre-Decision Review (`APPROVE` mit 5 Auflagen) — `reviewer` (`Gemini Neon (High)`)
- [x] Branch `feat/iso4401-manifold` angelegt & Plan-Dokument erstellt — Supervisor
- [x] `Iso4401Manifold` Implementierung (C# Geometrie, Constraints, PrepTransformer, Project, JSON-Configs, Workflows) — Worker: `Claude CLI (session_id=44928d5e-9b19-4564-bd4a-f30ca5d1ca1d, opus/high, rc=1 error_max_turns nach allen Code-/Test-Arbeiten)`; Cleanup (`UseDrilledBaseline` → `0.0`, `_scratch_layout.py` entfernt), `design_summary.md` & Logbook — Supervisor
- [x] Verifikation (`dotnet build`, `--check` bionic & baseline, `--explain-workflow`, `--smoke-test --render` + visuelle Prüfung Inspection Sheet)
- [x] 1-Varianten-Benchmark & Baseline-Run (`workflow_baseline.json`) — vollständig inkl. CFD + Static C3D10 + Modal SPOOLES!
- [x] Bionischer Optimierungs- & Multiphysik-Lauf (`workflow.json`, 9 Schritte: `10×6` BoTorch `qNEHVI` → `select_pareto(3)` → `cfd_return_t` → `prep_solid` → `topopt_am` → `reconstruct` → `remesh_fem` → `fem_validate` → `fem_modal`) — **3/3 `Feasible=True`, `ResultGrade=Final`, ~13 h Laufzeit (59 h vor 3-Tage-Limit!)**
- [x] Post-Implementation Review (`reviewer`, `Gemini Neon (High)` → **`APPROVE`** mit 4 Doku-Auflagen, alle umgesetzt)
- [x] Finale Doku (`design_summary.md`, `logbook/status.md`, `logbook/entries.jsonl`, `media/iso4401_*.png`), Commits & Push

## 3b. Finale Ergebnisse — Baseline (90°-Bohrblock) vs. 3/3 Bionische Pareto-Champions
| Metrik | Baseline (`Gen1_Var1`) | `Gen9_Var3` (Min ΔP) | `Gen5_Var4` (Mid) | `Gen7_Var3` (Min Imb) |
| :--- | ---: | ---: | ---: | ---: |
| `P_PressureDrop` [kPa] | 188.8–197.6 | **59.69 (−69%)** | **70.47 (−64%)** | 89.78 (−54%) |
| `P_FlowImbalance` [%] | 39.5–40.8 | 27.35 (−32%) | **10.70 (−73%)** | **1.47 (−96%)** |
| `T_PressureDrop` [kPa] | 194.8 | **121.66 (−38%)** | 155.24 (−20%) | 202.77 (+4%) |
| `P+T` Gesamt [kPa] | 383.6–392.4 | **181.35 (−53%)** | 225.71 (−42%) | 292.54 (−25%) |
| Masse `C3D10` [kg] | 2.851 | **1.293 (−54.7%)** | **1.294 (−54.6%)** | **1.289 (−54.8%)** |
| Proof `54.0/5.25 MPa` [MPa / SF] | 205.3 / 4.02 | **212.3 / 3.89** | 232.8 / 3.54 | 246.1 / 3.35 |
| Op `36.0/2.5 MPa + loads` [MPa / SF] | 138.1 / 5.97 | **152.9 / 5.40** | 210.2 / 3.93 | 190.0 / 4.34 |
| `VonMisesP99` [MPa] | 89.9 | 99.5 | 99.2 | 99.2 |
| `f1` Modal `SPOOLES` [Hz] | 4,306 | **4,443 (+3.2%)** | **4,454 (+3.4%)** | **4,398 (+2.2%)** |
| Voxel-Overhang `45°` [%] | n/a | 0.227 | 0.222 | 0.219 |
| STL-Overhang `>45°` [%] / [mm²] | n/a | 8.82 / 5,821 | 9.09 / 6,143 | 8.59 / 5,943 |
| Grayness [%] (`Converged=0`) | n/a | 18.1 | 18.8 (1 Floating-Start repariert) | 19.8 |
| `TopoOpt_VoxelSizeGuardViolated` | n/a | 0 | 0 | 0 |
| `P`/`T` Layer-Coverage [%] | 97.7 / 97.0 | 98.9 / 97.9 | 99.3 / 97.9 | 98.8 / 97.0 |
| `P_YPlus_Med` / `T_YPlus_Med` | 6.47 / 7.03 | 6.00 / 7.08 | 6.46 / 7.79 | 6.85 / 8.67 |

*Hinweis (`reviewer`):* `fem_modal` überschreibt mit `ComputeFinalRanking: true` `ParetoOptimal` und `case.fem`/`field.fem.vtu` auf den `C3D4`-Modal-Case; statische `C3D10`-Rankings/VTUs liegen in `results/Iso4401Manifold/workflow/fem_validate/`. PicoGK `0.4 mm` Voxelisierung schrumpft Port-Kappen um ~11 % (`39.34` vs `44.18 mm²`, symmetrisch für Baseline & Bionik). Alle 3 Champions kleben an `SplitXOffset = -6`, `SplitZ = 34`, `OutletTangentLength = 8` (2/3 auch `SplitYOffset = -1.5`).

## 3c. Worker-Nachweis
- Discovery/Spec-Check: Research-Subagent (`flash`)
- Pre-Decision & Post-Implementation Peer Review: `reviewer` (`Gemini Neon (High)`) — beide `APPROVE`
- Implementierung `Iso4401Manifold`: `Claude CLI (session_id=44928d5e-9b19-4564-bd4a-f30ca5d1ca1d, opus/high, Subscription, rc=1 error_max_turns nach allen Code-/Smoke-Test-Arbeiten)`
- Remesh-/Modal-Fixes, Dokumentation, Visualisierung, Git-Commits & Lauf-Orchestrierung: Supervisor

## 4. Gefundene Architektur-Fehler & Einschränkungen im FluidForge-Core (nicht im Core gepatched!)
1. **BUG — `OpenFoamCaseGenerator.cs:488-501` ignoriert `Stages[].InputGeometry`:**
   - Sobald `request.Geometry.HasSurfacePatches` wahr ist, werden ausschließlich `request.Geometry.SurfacePatches` geladen; `request.GeometryPath` (gesetzt aus `Stages[].InputGeometry`) wird komplett ignoriert. Ist `SurfacePatches` leer, bevorzugt Zeile 500 trotzdem `Geometry.StlPath` und steckt alles in ein einziges `wall`-Patch. Außerdem besitzt `GeometryResult` nur **einen** `FluidSeedPoint` (`Vector3?`).
   - *Auswirkung:* Mehrstufige Level-1-OpenFOAM-Pipelines (`Stages[]` mit unterschiedlichen Fluid-Netzen) funktionieren nicht. Workaround im Projekt: getrennte Level-2-Steps mit `GeneratorName`.
2. **BUG — `WorkflowController.RunPipelineCore` reicht Upstream-Metriken nicht an `LoadFromMetrics` in Level-2-`Evaluate`-Steps weiter:**
   - In `fem_validate` (`Evaluate`) stehen nur die Artifacts des Vorgängerschritts bereit, nicht dessen `PassiveParameters`; `LoadFromMetrics: ["P_PressureDrop"]` schlägt daher mit `FemLoadMetricMissing` fehl (während `topopt_am` / `VoxelSimpTopologyOptimizer` die Kandidatenmetriken liest).
   - *Workaround im Projekt:* `solvers/fem.json` addiert konservative feste Druckverlust-Zuschläge (`1.0 MPa` HP / `0.5 MPa` LP → `54.0 / 5.25 MPa` proof, `36.0 / 2.5 MPa` operating), die in `cfd_opt` bzw. `ReturnT` als harte Constraints durchgesetzt werden.
3. **EINSCHRÄNKUNG — `VoxelSimpTopologyOptimizer.cs:460,644` lehnt `Type: "Moment"` ab:**
   - `RejectUnsupportedLoads` wirft `[CONFIG]` bei `Moment`, `RemoteForce` oder `Centrifugal` in `LoadCaseRef`. Der in `AGENT_BRIEF.md` §4.4 vorgeschlagene Verweis `LoadCaseRef: "fem"` kollidiert mit `Moment` in `solvers/fem.json`.
   - *Workaround im Projekt:* separates `solvers/fem_topopt.json` mit statisch äquivalenter `TotalForce`-Ersatzlast (`[0, 0, 2083]` N bei 12 mm Hebelarm).
4. **EINSCHRÄNKUNG — `OpenFoamProjectDefinition` aktiviert `DeclarativeObjectiveEvaluator` nicht automatisch:**
   - Obwohl `project.schema.json` `Objectives[]`/`Constraints[]` definiert, muss `CreateFitness`/`CreateEvaluator` explizit `new DeclarativeObjectiveEvaluator(context.Project)` zurückgeben.
5. **EINSCHRÄNKUNG — `OpenFoamCaseGenerator.cs:166-175` erwartet einzelnes `inlet`-Patch:**
   - Für Sammler (`T1 & T2 → T_out`) müssen beide Einlasskappen in ein einzelnes `inlet`-STL-Patch zusammengeführt werden; dabei berechnet `ResolveSmallestPortArea` die Summenfläche ($D_{eq} = 10.61\text{ mm}$ statt Ø7.5 mm), was die lokale Vernetzung um ~25 % vergröbert.
6. **EINSCHRÄNKUNG — `Calibrate: true` wirkungslos bei `Internal3D:Turbulent:StandardFine`:**
   - Das Preset setzt `MeshCalibration.Mode = "Manual"`.
7. **UI/CORE-INTEGRITY — `.plans/` triggert Core-Integrity-Badge:**
   - Bestätigt die Anmerkung des Nutzers in `.plans/Kommentare.txt`: `studio/server/src/git.ts` prüft `git status` + `git diff <CoreBaselineCommit>..HEAD` auf alle Pfade außerhalb `src/projects/<Name>/` — auch `.plans/`. Vorschlag: `.plans/` in `git.ts` auf eine Allowlist/Ignore-Liste setzen.
8. **BEOBACHTUNG — `WorkflowController` seedet Upstream-`InputGeometry` in `Evaluate`-Steps:**
   - Wenn `cfd_return_t` keinen eigenen, upstream nicht existierenden `InputGeometry`-Key (hier `"geometry.fluid_return_t"`) angibt, besteht die Gefahr, dass die Stage mit der `SupplyP`-Geometrie geseedet wird. Das führt allerdings zu einer harmlosen `[WF_UNPRODUCED_ARTIFACT]`-Warnung bei `--check`.
9. **BEOBACHTUNG — Preview-Non-Design-STL mit vereinzelten non-manifold edges:**
   - `Model_Gen0_Var105_nondesign_preview.stl`: `0 open / 5 non-manifold edges`, `Var200`: `0 open / 1 non-manifold edges` (PicoGK voxel-to-mesh Artefakt; beobachten, ob Gmsh/CalculiX bei `fem_validate` daran stört).
10. **BUG — `StlSurfaceRemesher.DefaultWeldToleranceMm = 1e-5` lehnt gültige PicoGK-STLs fälschlich als nicht-mannigfaltig ab:**
    - Verifiziert an `solid_drilled_block.stl` (Baseline Run 0): Die STL ist exakt 2-mannigfaltig und wasserdicht (`open=0`, `nonman=0`, `area==0: 0`, `components=1`), hat aber eine kürzeste Kante von `5.72e-6 mm` (Marching Cubes an Ebene). Das Schweißen mit `DefaultWeldToleranceMm = 1e-5` kollabiert 4 gültige Dreiecke zu künstlichen non-manifold edges → `GmshFemMesher` überspringt Pre-Remesh, Direct-Meshing scheitert, `ray-parity resample fallback` (`pitch=1.83 mm`) verunstaltet `t_min` (`3.50 → 2.88 mm`) und bläht Gmsh auf `6.25M`/`20.9M` Elemente (17 min verschwendet). Bei `weldToleranceMm = 1e-6`: `degen=0, open=0, nonman=0`.
    - *Workaround im Projekt:* `Iso4401FemRemeshTransformer` (`weldToleranceMm = 1e-6`, `targetEdgeMm = 1.6`, `maxErrorMm = 0.35`) vor `fem_validate` in `workflow.json` und `workflow_baseline.json`.
11. **BUG — Stilles `rc=0` / `OverallStatus: "Completed"` trotz `[ERROR] Simulation aborted` in Level-2-`Evaluate`-Steps:**
    - Im Baseline-Run 0 loggte `fem_validate` `[ERROR] Simulation aborted`, `workflow-state.json` setzte aber `"Status": "Completed"`, `"ErrorMessage": null`, `"OverallStatus": "Completed"` und Exit-Code `0`.
12. **OPTIMIERUNGSPOTENZIAL — `MaxIterations: 1, VariantsPerIteration: 1` führt Run 0 + Gen1/Var1 aus (2 CFD-Läufe statt 1):**
    - Für fixe Referenz-Baselines (`BaselineSupplyP`) wird die identische Geometrie zweimal simuliert (~17 min extra).
13. **BUG — `SpecTracker` meldet falsches `RequirementRelaxed` (`ClampExclusionMultiplier: (null) → (null)`):**
    - Bei `v2` (Einfügen von `Iso4401FemRemesh`) loggte `SpecTracker` eine sinnlose Gate-Relaxation `(null) → (null)` auf `stages/FemValidate/solvers/fem.json`.
14. **UMGEBUNG/CORE — Ubuntu `gmsh 4.12.1` ohne Netgen → `OptimizeNetgen: true` verdoppelt Gmsh-Laufzeit:**
    - `Fem:StaticLinear:StandardFine` setzt `OptimizeNetgen: true` (`-optimize_netgen`). Gmsh 4.12.1 beendet das Meshing nach 17 min mit `Error: Netgen optimizer is not compiled in this version of Gmsh`, was einen identischen 17-min-Retry ohne Netgen auslöst. Workaround im Projekt: `"OptimizeNetgen": false` in `solvers/fem.json`.
15. **SKALIERUNG — `CurvatureElementsPerCircle: 48` sprengt `MaxElements = 2M` auf dem 640k-mm³-Bohrblock:**
    - Bei Ø5.5–7.5-mm-Bohrungen werden 20.2 % aller Oberflächen-Dreiecke auf `h_min = 0.573 mm` und 40.8 % auf `≤ 1.0 mm` gepinnt → `6.21M` `C3D10`-Elemente (`20.8M` im Konvergenzschritt). Workaround im Projekt (`SpecChange v3`): `CurvatureElementsPerCircle: 12`, `ElementsThroughThickness: 1.5`, `MeshConvergenceCheck: false` (`ElementOrder: 2` / `C3D10` bleibt erhalten, faire 1:1-Diskretisierung für Baseline & Bionik).
16. **BUG — `--resume` berücksichtigt Änderungen in `solvers/fem.json` nicht im `ConfigHash`:**
    - Nach Änderung von `solvers/fem.json` (`v3`) übersprang `--resume` den Schritt `fem_validate` als `already completed`.
17. **BUG — `CalculixDeckGenerator.cs:95,537` (`EigenSolverSuffix`) emittiert `*FREQUENCY` ohne `SOLVER=SPOOLES` bei `IterativeCholesky`:**
    - Bei `> 300k` Gleichungen wählt `EquationSolver: "Auto"` `ITERATIVE CHOLESKY` für `*STATIC`. Der angehängte `*FREQUENCY`-Step erbt diesen Solver und crasht CalculiX (`*ERROR reading *FREQUENCY: the default solver ITERATIVECHOLESKY cannot be used for frequency calculations`). Workaround im Projekt (`SpecChange v4`): `ComputeModalModes: 0` in `solvers/fem.json` + separater `fem_modal`-Step mit `solvers/fem_modal.json` (`AnalysisType: "Frequency"`, `EquationSolver: "Spooles"`, `ElementOrder: 1` / `C3D4`, `EigenModesCount: 6`).
18. **BUG — `PicoGkSimpReconstruct` hinterlässt mikroskopische offene Schnittkanten-Nähte (`~1e-4 mm`):**
    - Alle 3 rekonstruierten bionischen STLs (`Gen5_Var4`, `Gen7_Var3`, `Gen9_Var3`) hatten `23–28` offene Kanten bei `tol=1e-6` bzw. `12–16` bei `tol=1e-5` (z. B. `0.0001 mm` auf `X = 0`), aber `open = 0, nonman = 0` ab `weldToleranceMm = 5e-4 mm` (`0.5 µm`). Workaround im Projekt: Schweißtoleranz-Leiter (`1e-6 .. 1e-3 mm`) in `Iso4401FemRemeshTransformer.RemeshWeldSafe`.

## Zwischenergebnis Baseline Run 0 (90°-Bohrblock, vollständig abgeschlossen & archiviert unter `results/Iso4401Manifold/baseline_workflow/`)
- `SupplyP`: `361,430` Zellen, `97.7–97.8%` Layer-Coverage, `MassErr = 0.000%`, `P_PressureDrop = 197,648 Pa` (Run 0) / `188,849 Pa` (`Gen1_Var1`, `±1.1–1.5%`), **`P_FlowImbalance = 39.50–40.76%`** (`40.1/59.9%` Split!), `Re = 12,099`.
- `ReturnT`: `247,731` Zellen, `97.0%` Layer-Coverage, `MassErr = 0.000%`, `T_PressureDrop = 194,789 Pa` (`±2.0%`), `Re = 11,456`.
- `FemValidate` (`413,893` `C3D10`-Elemente, `1.84M` Gl., Gmsh `21 s`, ccx `12.5 min`, `EqErr = 1.78e-6`, `EnErr = 3.42e-7`, `SolverWarnings = 0`, **`m = 2.851 kg`**):
  - `LC_ProofHighPressure` (`54.0 / 5.25 MPa`): `max_disp = 0.00910 mm`, `max_vm = 205.31 MPa`, **`SF = 4.018`** (Soll `>= 1.50`).
  - `LC_OperatingAndInstall` (`36.0 / 2.5 MPa + 2×2.5 kN + 25 N·m`): `max_disp = 0.00710 mm`, `max_vm = 138.15 MPa`, **`SF = 5.972`**.
- `FemModal` (`282,372` `C3D4`-Elemente, `SPOOLES`, `176,451` Gl., `81 s`): **`f1 = 4,305.8 Hz`**, `f2 = 5,907.7 Hz`, `f3 = 6,113.3 Hz`, `f4 = 8,050.9 Hz`, `f5 = 8,890.9 Hz`, `f6 = 10,059.6 Hz` (Soll `>= 500 Hz`).

## 5. Nächste Schritte (Handover / Optional `v2`)
1. **Lauf abgeschlossen** — alle 3 bionischen Pareto-Champions (`Gen9_Var3`, `Gen5_Var4`, `Gen7_Var3`) und die 90°-Bohrblock-Baseline (`baseline_workflow/`) sind vollständig validiert.
2. **Optionale Verbesserungen für einen `v2`-Lauf:**
   - Aktive Box-Bounds erweitern: `SplitXOffset < -6`, `SplitZ > 34`, `OutletTangentLength < 8`, `SplitYOffset < -1.5`.
   - `fem_modal` **vor** `fem_validate` einreihen, damit `case.fem`/`field.fem.vtu` und das finale Ranking auf dem `C3D10`-Statik-Case liegen.
   - `topopt_am`: `MaxIterations: 60–80` mit β-Continuation, um `Grayness` (`18–20 %`) und STL-Overhang (`8.6–9.1 %`) weiter zu senken.
   - Optional Verbraucherkanäle `A1/B1/A2/B2` als eigene CFD-Evaluierung ergänzen.
3. **Core-Fixes (separater PR außerhalb dieses Projekt-Runs):** Siehe alle 18 Einträge in §4 (höchste Priorität: Bug #1 `OpenFoamCaseGenerator`, #2 `LoadFromMetrics`, #10 `StlSurfaceRemesher` Weld-Toleranz, #11 stilles `rc=0`, #17 `CalculixDeckGenerator` `*FREQUENCY, SOLVER=SPOOLES`, #18 `PicoGkSimpReconstruct` Schnittkanten).
