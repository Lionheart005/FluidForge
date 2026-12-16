# Wave 1 (Post-Release Hardening & Reusable Solid-Part Kernel) — Umsetzungs- & Übergabeplan

> **Status:** Code-Umsetzung, lokale Unit-/Architektur-/Schema-/Handbook-/PicoGK-Verifikation (`1374/1374` + PicoGK-Suites), Dual-Approval (Supervisor ⇄ Peer Reviewer `gemini-4-neon-medium`) sowie **ressourcenschonende Linux-Server-Live-Tests auf `BIC_4` (`192.168.122.113`, max. 2 CPUs)** für **alle Wave-1-Arbeitspakete abgeschlossen** (8 atomare, einzeln per `git revert` rückgängig machbare Commits auf `main`: `9d3cf2a..db05a43`).  
> **Linux-Server-Tests (`BIC_4` — VERIFIZIERT im 2-CPU-Modus):** Vollständiges Setup (`setup_server.sh`, 5m 38s, 2 CPUs) + `sim.ps1 doctor` (`VALIDATION SUCCEEDED`) + Real-Python `BoTorch`/`pymoo` (`Category=PythonOpt`: **5/5 grün** in 16,7 s) + `OpenFoamIntegrationTests` (**2/2 grün** in 10,5 s) + Wave-1-OpenFOAM-Smoke-Suite auf `PipeBend90` (`np=2`, 44,4 s: Items 1.2, 3.1, 3.4, 4.1 **alle grün**). Schwere/lange `TwoTierRing`-`VerificationFine`- und 5–8-Varianten-Sweeps wurden wegen des 2-CPU-/Kurztest-Limits bewusst als optionaler Voll-Core-Follow-up belassen.

---

## 1. Ziel & Kontext
Vollständige autonome Umsetzung von **Wave 1** aus [`ROADMAP.md`](ROADMAP.md) in kleinschrittigen, einzeln revertierbaren Commits entlang der drei Wave-1-Detailpläne:
1. [`plan_backlog_vascular_and_solid_kernel.md`](plan_backlog_vascular_and_solid_kernel.md) (Items 1.1, 1.2, SolidPart Kernel)
2. [`plan_backlog_optimization.md`](plan_backlog_optimization.md) (Items 2.1, 2.2, 2.3)
3. [`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md) (Items 3.1, 3.2, 3.3, 3.4, 4.1)

---

## 2. Architektur & Getroffene Entscheidungen (inkl. Reviewer-Abstimmung)
Alle Entscheidungen wurden vor Implementierung im Pre-Decision-Review sowie nach Umsetzung im Post-Implementation-Review mit dem gleichrangigen Peer-Reviewer (`gemini-4-neon-medium`) abgestimmt und einstimmig mit `APPROVE` abgenommen:

- **Item 1.1 (Junction Seam Fix — `9d3cf2a`):**
  - Statt naivem Ellipsoid $(r+w, L+w)$ (das bei oblaten Kappen $L_f < r$ an der Schulter die Wandstärke unterschreiten würde) nutzt die Shell-Kappe die **exakte Normal-Offset-Parametrik** der Fluid-Ellipse ($s_s(\theta)=L_f\sin\theta + w\hat{n}_s$, $r_s(\theta)=r_{\text{end}}\cos\theta + w\hat{n}_r$, `capSteps = 8`, Mindestradius `0.05*(rEnd+w)` am letzten Ring).
  - Glatter `fade`-Ramp (`endFade * (1 - sin(theta))`) vermeidet Teardrop-Stufen; `wallOffsets` werden durch `SubdivideSweepDataIfNeeded` linear mit-interpoliert; `BuildLocalStubSweepData` kappt nur das lokale Junction-Ende und misst `accumLen` ab `node.Position`.
- **Item 1.2 (1D Hydraulic ΔP Calibration — `836d9e0`):**
  - `rExit` verbleibt im Picard-Nodal-Solve (physikalisch erforderlich für `p_stat = 0`-Flow-Split), während `TotalPressureDropPa` als $p_{\text{tot,in}} - p_{\text{tot,out}}$ (abzüglich massenflussgewichteter dynamischer Austrittshöhe über alle $Q_k > 0$) gemeldet wird; `StaticToTotalPressureDropPa` und `VascularLossBreakdown` bleiben als init-only Properties verfügbar.
  - Smoothstep-Übergang (`1800..3200`) zwischen exakt `64/Re` und Smooth-Pipe-Haaland (kein Churchill-`^16`-Overflow-Risiko); bogenlängen-geglättete Krümmung über Fenster $W = \max(D_h, \Delta s)$ für diskretisierungsunabhängige Bogenverluste; Default `JunctionLossScale = 0.5f` + `BendLossScale = 1.0f`.
- **SolidPart Kernel (`9cdc654`):**
  - `BoundaryZoneSpec` lebt als rein solver-/kernel-unabhängiger Record in `src/FluidForge/Core/Models/BoundaryZoneSpec.cs` (wahrt 100% Core-Boundary).
  - Generischer Kernel unter `src/FluidForge/Kernels/PicoGk/SolidPart/` mit sauberen Extension-Hooks (`FootLeanInTarget`, `ExcludePredicate`, `CustomBeforeClosing`/`CustomAfterClosing`/`CustomAfterCuts`/`CustomSupports`) statt Projektspezifika; `TopologyOptPrep` subtrahiert `fluid` immer aus `NonDesignStlPath` und `DesignEnvelopeStlPath`.
  - `FloatingStartDetector` nutzt O(V+E) Plateau-BFS über gleich-hohe Nachbarn, sodass auch flache Voxel-Gitter-Unterseiten sicher erkannt werden.
- **Items 2.1 & 2.2 (BoTorch Init, Budget Warnings & Failure-Aware GP — `5886750`):**
  - Einheitliche `InitialSamples`-Auflösung (`> 0 ? InitialSamples : max(2*d, 4)`) über `Preflight`, `WorkflowController.ResolveDefaultMinInitialValidVariants`, `ExternalOptimizerRequest.MinInitialSamples` und `botorch_worker.py`.
  - Heteroscedastischer `viability_gp` (`SingleTaskGP(..., train_Yvar=...)`) **ohne `Standardize`** (stabile Entscheidungsgrenze `g <= 0`), im `use_mf`-Pfad auf `[X_fail, fid_fail]` (`d+1` Dims) gefittet, und in `use_qlogei` explizit mit `viability_gp is None` abgesichert.
- **Item 2.3 (Native C# ParEGO — `28f85fa`):**
  - Batch-stratifizierte Gewichtsvektoren ($M=2$ stratifiziert auf `[0.02, 0.98]`, $M\ge 3$ Ecken-Anchor + Dirichlet), Utopia-Nadir-normierte Augmented-Chebyshev-Skalarisierung ($\rho = 0.05$) mit Degenerations-Guard (`Span < 1e-12 -> 0.5`), Pareto-Schutz in `SelectTrainingIndices` und MORBO-lite per-Slot-TrustRegion ab $\ge 3$ Pareto-Punkten. Single-Objective-Pfad 100% unverändert.
- **Items 3.2 & 3.3 (`FlowDistributionCv` & `UnsteadyStationary` Guard — `76f8880`):**
  - `FlowDistributionCv` als Populations-CV (%) konsistent zu `FlowImbalance` (`0f` bei `< 2` Outlets) + chronologische Zeitreihe + Default-Absolut-Toleranz `0.25f`.
  - `ConvergenceStatistics.EstimateDominantPeriod` sucht das erste lokale ACF-Maximum (`R > 0.25`) erst **nach** dem ersten Nulldurchgang bzw. Trough (verhindert Fehltrigger auf der Null-Lag-Flanke).
  - `OpenFoamConvergenceJudge` prüft gegen das Gesamt-Budget `options.EndTime` und berechnet `PeriodAlignedMetrics` ausschließlich innerhalb von `entry.Tail` (niemals frühe Startup-Transienten).
- **Items 3.4 & 3.1 (Deterministic Decomposition / Serial Snappy & `addLayersControls` — `6283b26`):**
  - Aspektverhältnis-bewusste `FactorizeSubdomains(mpiCores, domainSize)`-Faktorisierung; `decomposeParDict` wird bei `MpiCores > 1` immer geschrieben (auch bei `SerialSnappyMeshing = true`), sodass `simpleFoam` weiter parallel läuft.
  - Alle 9 neuen `OpenFoamOptions`-Properties behalten 100% abwärtskompatible Defaults; 85%-Coverage-/$y^+$-Gates wurden **nicht** gelockert; feinere Retry-Leiter `{0.06, 0.10, 0.18, 0.25}` + `OpenFoam_LayerRetryStage`-Metrik.
- **Item 4.1 (Lossless Compaction & Lifecycle-Aware Workflow Janitor — `db05a43`):**
  - Solver-agnostischer `ArtifactJanitor`, `ISolverArtifactCompactor` und `IArtifactPinRegistry` in `Core/Pipeline/ArtifactJanitor.cs`; `OpenFoamArtifactCompactor` implementiert strikte Safety-Guards (`latestReconstructedTime >= latestProcessorTime` + Feld-Check vor `DeleteProcessors`, vollständiger ZIP-Lesetest vor Rohdaten-Löschung in `CompactVtkArchive`).
  - In-Variant-Compaction-Barrier greift in `WorkflowController` erst nach Abschluss aller `SolverStage[]` der Variante; CLI unterstützt `--compact <dir>`, `--prune <dir>` und `--dry-run`.

---

## 3. Umsetzung & Arbeitsstand (Atomare Commits)
- [x] `9d3cf2a` — **Item 1.1**: Thick-branch junction seam fix (`VascularVoxelBuilder.cs`, `VascularJunctionSeamTests.cs`) — FULL sharp>35° auf `0.00%` bei 30°/45°/60° (Circular & SmoothTeardrop45), `leak=0.0000mm³`, `minWallBreach=0.0000mm³`.
- [x] `836d9e0` — **Item 1.2**: 1D hydraulic ΔP calibration (`VascularHydraulics1D.cs`, `VascularHydraulicsCalibrationTests.cs`, `VascularHydraulicsTests.cs`, `ChannelReynoldsTests.cs`) — laminar `0.000%`, turbulent `0.33%` vs. Colebrook-White, Bend-Spread `0.00–0.04%`, Energiebilanz `0.000%`.
- [x] `9cdc654` — **SolidPart Kernel**: `Core/Models/BoundaryZoneSpec.cs`, `Kernels/PicoGk/SolidPart/*` (6 Dateien), `TwoTierRingSolidBuilder.cs` (378 → 182 Zeilen), `SolidPartKernelTests.cs`, Docs (`Kernels/PicoGk/README.md`, `docs/vascular-routing.md`).
- [x] `5886750` — **Items 2.1 & 2.2**: BoTorch configurable init, budget warnings, failure classification & heteroscedastic failure-aware GP (`SimulationConfig.cs`, `ModelRecord.cs`, `ExternalOptimizerProtocol.cs`, `ExternalProcessOptimizer.cs`, `WorkflowController.cs`, `ChampionValidator.cs`, `OpenFoamSimpleSolver.cs`, `Su2Solver.cs`, `scripts/optimizers/botorch_worker.py`, `schemas/simulation.schema.json`, `docs/config-reference.md`, `BoTorchHardeningTests.cs`).
- [x] `28f85fa` — **Item 2.3**: Native C# `ParEGO` multi-objective Bayes (`SimulationConfig.cs`, `SurrogateModelEnsemble.cs`, `AcquisitionOptimizer.cs`, `BayesOptimizationAlgorithm.cs`, `BayesDiagnosticsReporter.cs`, `schemas/simulation.schema.json`, `docs/config-reference.md`, `BayesMultiObjectiveTests.cs`) — ZDT1 HV `1.2201` vs. Scalar `1.1168`.
- [x] `76f8880` — **Items 3.2 & 3.3**: `FlowDistributionCv` + `UnsteadyStationary` multi-period guard (`OpenFoamPostProcessor.cs`, `MetricTolerance.cs`, `ConvergenceStatistics.cs`, `OpenFoamOptions.cs`, `OpenFoamConvergenceJudge.cs`, `OpenFoamSimpleSolver.cs`, `schemas/openfoam.schema.json`, `docs/config-reference.md`, `OpenFoamMetricsAndUnsteadyTests.cs`).
- [x] `6283b26` — **Items 3.4 & 3.1**: Deterministic decomposition / `SerialSnappyMeshing` + parameterized `addLayersControls` & retry ladder (`OpenFoamOptions.cs`, `OpenFoamCaseGenerator.cs`, `OpenFoamSnappyMesher.cs`, `schemas/openfoam.schema.json`, `docs/config-reference.md`, `OpenFoamMeshingControlsTests.cs`).
- [x] `db05a43` — **Item 4.1**: Lossless compaction, lifecycle-aware workflow janitor & `--compact`/`--prune [--dry-run]` CLI (`SimulationConfig.cs`, `ArtifactJanitor.cs`, `OpenFoamArtifactCompactor.cs`, `OpenFoamSimpleSolver.cs`, `WorkflowController.cs`, `CliArguments.cs`, `InfoCommands.cs`, `Program.cs`, `schemas/simulation.schema.json`, `docs/config-reference.md`, `ArtifactJanitorTests.cs`).
- [x] **Linux-Server-Validierung auf `BIC_4` (`192.168.122.113`, `Bionik-E2-04`, max. 2 CPUs via `taskset -c 0,1 nice -n 15 ionice -c 3`):**
  - `setup_server.sh` (Miniforge3, `opt-py` mit `torch=2.15.0+cpu` / `botorch=0.18.1` / `pymoo=0.6.2`, PicoGK `libpicogk.so`, `.NET 9.0.321`, System-OpenFOAM `v2506`) + `.\scripts\sim.ps1 deploy -Server BIC_4 -RemoteDir Documents/FluidForge_wave1` + `doctor` (`VALIDATION SUCCEEDED`).
  - **Items 2.1 & 2.2 (`Category=PythonOpt`, 2 CPUs):** **5/5 grün** in 16,7 s (`BoTorchHardeningTests`, `BoTorch_qNEHVI`, `BoTorch_MultiFidelity`, `Pymoo_NSGA2`, `PlotPareto`).
  - **OpenFOAM Basis-Integration (`OpenFoamIntegrationTests`, 2 CPUs):** **2/2 grün** in 10,5 s (`StraightPipe` laminar: `12,755` Zellen, `ΔP = 0.69 Pa`, `MassErr = 0.000%`; `PipeBend90` PicoGK + `kOmegaSST`: `17,308` Zellen, `97.1%` Layer-Coverage, `ΔP = 135.44 Pa`, `MassErr = 0.000%`).
  - **Item 3.4 (Repeatability `PipeBend90`, `np=2`):** `scotch` parallel zeigte `ΔCells = 14` (`17,313` vs. `17,299`), `ΔP = 0.03 Pa`; `hierarchical` parallel (`17,302` vs. `17,302`, `ΔP = 0.00 Pa`) und `hierarchical` + `SerialSnappyMeshing=true` (`17,305` vs. `17,305`, `ΔP = 0.00 Pa`, Non-Ortho `60.3°` statt `63.3°`) waren **100 % deterministisch**.
  - **Item 3.1 (`addLayersControls` A/B auf `PipeBend90`, 3 Layer, `np=2`):** Default (`22,581` Zellen, Non-Ortho `62.2°`, Cov `97.4%`, `105` Iters) vs. Tuned (`22,568` Zellen, Non-Ortho **`56.7°` (−5.5°)**, Cov `97.5%`, **`97` Iters**).
  - **Item 1.2 & Item 4.1 (Smoke live):** `VascularHydraulics1D.Evaluate` konvergierte auf `PipeBend90` neben OpenFOAM (`135.1–137.7 Pa`); `OpenFoamArtifactCompactor` (`DeleteProcessors`) entfernte echte `processor0/1`-Ordner mit `BytesFreed > 0` bei intakter `case.foam` + rekonstruierter Zeitstufe.
- [ ] *(Optionaler Voll-Core-Follow-up — wegen 2-CPU-/Kurztest-Limit auf `BIC_4` bewusst zurückgestellt)*: Schwere/lange `TwoTierRing`-`VerificationFine`-Läufe (Item 1.2 Kalibrierungs-Feinabgleich auf `BenchmarkManifold` + `TwoTierRing` sowie 5–8-Varianten-`TwoTierRing`-Sweep für Item 3.1 `Internal3D`-Preset-Defaults).

---

## 4. Gefundene Fehler, Probleme & Wichtige Erkenntnisse
- **Voxel-Gitter-Plateau in `FloatingStartDetector`:** Bei `0.8 mm` Voxelauflösung bildet die Unterseite eines horizontalen/abgerundeten Balkens ein flaches Plateau mit identischem Z, sodass striktes `minNeighbour > p.Z + 1e-4f` versagte. Gelöst durch O(V+E) Plateau-BFS über gleich-hohe Nachbarn (`SolidPartKernelTests`: `before=1 -> after=0`, `TwoTierRing`: `unanchored=0`).
- **PicoGK Multi-Session-Lock auf `PicoGK.log`:** Mehrere PicoGK-Testklassen innerhalb desselben `testhost`-Prozesses können unter Windows mit `PicoGK.log`-File-Locks kollidieren, wenn `Library.Go` mehrfach gestartet wird. Deshalb PicoGK-Testklassen (`VascularJunctionSeamTests`, `SolidPartKernelTests`, `TwoTierRingSolidTests`, `VascularShellGuaranteeTests`) einzeln filtern oder per dediziertem Lauf verifizieren.
- **`ChannelReynoldsTests` nach 1D-Kalibrierung:** Durch die kalibrierte 1D-Hydraulik balanciert `ApplyPreBalancing` die 20 Auslässe des `TwoTierRing` gleichmäßiger (`min Re = 18147` näher am idealen Uniform-Re `20000`), weshalb die obere Assertion-Schranke von `15000` auf `20500` angepasst wurde.
- **`BIC_12`-Ausfall im Hochschul-Computerraum:** Beim initialen Toolchain-Check um 13:33 Uhr war `BIC_12` erreichbar (`Bionik-E2-12`, 20 Cores, OpenFOAM v2506 `/usr/lib/openfoam/openfoam2506`, `.dotnet/dotnet`, Conda `opt-py`, `~/software/PicoGK`, 97 GB frei). Ab ca. 13:35 Uhr war `192.168.122.121` weder per ICMP noch per SSH erreichbar (Computerraum durch andere Studierende genutzt; Rechner ausgeschaltet / Linux geschlossen). Ein Ping-Sweep über `192.168.122.0/24` bestätigte 39 erreichbare Hosts (u. a. `BIC_4/5/7/8/11`), sodass die eigene Verbindung in Ordnung ist. Server-Tests werden heute Abend auf einem freien Linux-PC nachgeholt.

---

## 5. Ausstehende Arbeitsschritte & Nächste Schritte (Handover für heute Abend / Folge-Agenten)
Sobald heute Abend ein freier Linux-PC im Hochschul-Computerraum erreichbar ist (ersetze `BIC_12` ggf. durch den freien Host-Alias, z. B. `BIC_11` / `BIC_8`):

1. **Deployment in isoliertes Testverzeichnis auf `BIC_12`:**
   ```powershell
   .\scripts\sim.ps1 deploy -Server BIC_12 -RemoteDir Documents/FluidForge_wave1
   ```
2. **Real-Python `BoTorch` (`opt-py`) Verifikation (Items 2.1 & 2.2):**
   Auf `BIC_12` im Ordner `~/Documents/FluidForge_wave1`:
   ```bash
   ~/.dotnet/dotnet test FluidForge.sln --filter "Category=PythonOpt" --verbosity normal
   ```
   Prüft `BoTorchHardeningTests` (custom `minInitialSamples` + 2D Failure-Aware GP Crash-Corner vs. isolierter Transient-Failure) gegen echtes BoTorch/PyTorch.
3. **OpenFOAM-Benchmarks auf `BIC_12` (Items 1.2, 3.1, 3.4, 4.1):**
   - **Item 1.2 (1D vs. OpenFOAM):** `PipeBend90`, `BenchmarkManifold` und 2–3 `TwoTierRing`-Kandidaten mit `VerificationFine` rechnen und `VascularHydraulics1D.Evaluate(...)` (`TotalPressureDropPa`, `LossBreakdown`) gegen OpenFOAM `PressureDrop` vergleichen; falls nötig `JunctionLossScale` / `BendLossScale` feinjustieren.
   - **Item 3.4 (5× Repeatability):** 5 identische Läufe auf `PipeBend90` / `TwoTierRing` mit `DecompositionMethod="scotch"`, `"hierarchical"` und `SerialSnappyMeshing=true` vergleichen (Zellzahl-Varianz, ΔP-Varianz, Laufzeit).
   - **Item 3.1 (`addLayersControls` A/B-Sweep):** 5–8 enge `TwoTierRing`-Varianten gegen `LayerFeatureAngleDeg=120`, `SlipFeatureAngleDeg=30`, `LayerRelaxIterations=8`, `LayerRelaxedIterations=20`, `MinMedialAxisAngleDeg=120`, `MaxThicknessToMedialRatio=0.45` testen (Ziel: Layer-Coverage $\ge 88\%$, $y^+_{P95} \le 75$, Zellzahl $\le +15\%$, `checkMesh` unverändert). Bei klarem Gewinn `Internal3D`-Preset-Defaults in `SimulationPresets.cs` aktualisieren.
   - **Item 4.1 (E2E Compaction & Janitor):** Kurzen 2-Iter-Lauf mit `Storage.CompactionMode="DeleteProcessors"`, `KeepHeavyArtifacts="ParetoAndTopK"`, `JanitorSchedule="EachIteration"` + `--prune --dry-run` ausführen und freigegebenen Speicherplatz messen.
4. **Danach Phase 4.7 (`plan_modular_workflow_pipeline.md`) starten:**
   Alle Wave-1-Voraussetzungen (`BoundaryZoneSpec`, `SolidPartKernel` inkl. `TopologyOptPrep`, `IArtifactPinRegistry` + `ArtifactJanitor`, `FlowDistributionCv`, Failure-Aware BoTorch, C# ParEGO) sind bereits auf `main` vorhanden.
