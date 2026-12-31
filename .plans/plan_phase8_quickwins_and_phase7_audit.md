# Phase 8 Quick-Wins & Phase 7 Deep Audit — Plan & Handover

## 1. Ziel & Kontext
- **Branch:** `feat/phase7-heat-exchanger` (Basis: `cd0b2ab`, Phase 7 abgeschlossen; **nicht nach `main` mergen** — Nutzer setzt danach das Beispielprojekt auf diesem Branch auf).
- **Auftrag:**
  1. Umsetzung der 3 empfohlenen Phase-8-Quick-Win-Pakete (**WP 8.4 Teil 1**, **WP 8.1 Teil 1**, **WP 8.3**) als saubere, atomare Commits auf `feat/phase7-heat-exchanger`.
  2. Gründliches Read-Only-Audit der gesamten Phase-7-Implementierung (Philosophie/Problemoffenheit, End-to-End-Logik, 3D-Druckbarkeit, Kernel-Reifegrad für komplexe organische Lamellen/Oberflächenvergrößerung).
  3. **Freigabe-Gate:** Alle gefundenen Phase-7-Unstimmigkeiten werden **erst dem Nutzer vorgelegt**, bevor Korrekturen an Phase 7 vorgenommen werden und bevor `feat/phase7-heat-exchanger` gepusht wird.

---

## 2. Architektur & Entscheidungen (inkl. Reviewer-Konsens)
- **Pre-Decision Review (`reviewer`, `Gemini Neon (High)`):** `RECONSIDER` -> alle 4 genannten Fallstricke verbindlich umgesetzt:
  1. **`ResultGrading` + `FidelityLevel`:** `ResultGrading.ForResult(...)` erhält optionales `string? fidelityLevel = null` (`FidelityLevels.IsCoarse(...)` → `Exploration`, niemals `Final`), übergeben in `SimulationContext.ExportToCsv`, `DiagnoseWriter.TryWrite`, `WorkflowOrchestrator.AnnotateResultGrades` und `DatasetManifestWriter`.
  2. **Single-Stage Coarse-Routing vs. `ChampionValidator` & `AutoStop`:** `WorkflowController` schließt `Coarse`-Kandidaten vor `ValidateChampion` und `VerifyIterationWinner` aus (reine Coarse-Batches werden nicht gegen High-Resimulation gebouncet), und `AutoStop` filtert `Coarse` immer heraus, sobald non-Coarse-Records existieren. `ExternalProcessOptimizer.LastProposedFidelity` wird bei jedem `GenerateParameters`-Aufruf (inkl. Fallback/leere Queue) und in `PrepareNextIteration` sauber zurückgesetzt.
  3. **`ConfigFingerprint`-Kompatibilität:** `StorageConfig.ExportDatasetManifest` (`bool`, Default `false`) und `ModelRecord.BouncerVerified` tragen `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]`, sodass `ConfigFingerprint` und `--resume` für bestehende Runs unverändert bleiben, während `JsonSchemaGenerator` das Feld dennoch in `schemas/simulation.schema.json` exportiert.
  4. **`ArtifactJanitor` & Dataset-Manifest-Timing:** `CollectHeavyPathsForRecord` und `IsSafeToPrune` schützen `dataset_manifest.jsonl`, `.vdb`/`.npz`/`.vtu`/`.vtp` sowie Keys mit Präfix `geometry.`, `field.`, `zones.` (plus `"Geometry"`). `SimulationContext.EffectiveConfigHash` wird aus `OptimizeCommand`/`WorkflowCommand` gesetzt; `BouncerVerified = true` ausschließlich bei tatsächlich bestätigter Stabilität; Manifest-Update nach `ValidateChampion`/`VerifyIterationWinner` und nach `VerifyFinal`.
- **Bewusste Entscheidung (`WallTimeSeconds` & CSV):** `WallTimeSeconds` wird **nicht** in `results.csv` geschrieben (um byte-identische Reproduzierbarkeit in `ReproducibilityAndResumeTests` zu erhalten), sondern auf `ModelRecord`, in `RunJournal` (`DurationSeconds`), `ExternalObservation` und `dataset_manifest.jsonl`.
- **Post-Implementation Review (`reviewer`, `Gemini Neon (High)`):** **`APPROVE`** (keine Blocker; 2 nicht-blockierende Hinweise für Folge-WPs unten dokumentiert).

---

## 3. Arbeitsstand & Worker-Nachweise (Phase-8 Quick Wins)
- [x] **WP 8.4 (Teil 1) — Worker-Manifeste & Schema** (`00e1890`)
  - Dateien: `schemas/worker-manifest.schema.json`, `scripts/optimizers/botorch_worker.manifest.json`, `scripts/optimizers/pymoo_worker.manifest.json`, `scripts/topology/voxel_simp_langelaar.manifest.json`, `src/FluidForge/Core/Optimization/WorkerManifest.cs`, `tests/FluidForge.Tests/WorkerManifestTests.cs`
  - Worker-Nachweis: Claude-CLI versucht → `Claude CLI (model=sonnet, effort=medium, session_id=3034e5dc-a705-4db0-9ca3-8e26a36b9cbf, rc=1, 5-hour limit resets 8:20pm Europe/Berlin)` → Fallback `Gemini Helium (High)` im isolierten Worktree `/tmp/ff-wt-wp84` → 68/68 Tests grün → `reviewer` **`APPROVE`**.
- [x] **WP 8.1 (Teil 1) — `WallTimeSeconds` & `ExternalCandidate.Fidelity`-Plumbing** (`79c51e5`)
  - Dateien: `ModelRecord.cs`, `ExternalOptimizerProtocol.cs`, `IFidelityAwareOptimizer.cs`, `ExternalProcessOptimizer.cs`, `ResultGrading.cs`, `SimulationContext.cs`, `DiagnoseWriter.cs`, `WorkflowOrchestrator.cs`, `WorkflowController.cs`, `ExternalOptimizerTests.cs`, `MultiFidelityTests.cs`
  - Worker-Nachweis: Claude-CLI versucht → `Claude CLI (model=sonnet, effort=high, session_id=d2c35e84-a785-49d5-bae8-94cb24fdbe63, rc=1, 5-hour limit resets 8:20pm Europe/Berlin)` → Fallback `Gemini Helium (High)` im isolierten Worktree `/tmp/ff-wt-wp81` → 103/103 + 3/3 Tests grün → `reviewer` **`APPROVE`**.
- [x] **WP 8.3 — Opt-in `dataset_manifest.jsonl` + `ArtifactJanitor`-Schutz** (`a8679d7`)
  - Dateien: `OutputConventions.cs`, `SimulationConfig.cs`, `ModelRecord.cs`, `SimulationContext.cs`, `ChampionValidator.cs`, `WorkflowController.cs`, `DatasetManifestWriter.cs`, `ArtifactJanitor.cs`, `OptimizeCommand.cs`, `WorkflowCommand.cs`, `schemas/simulation.schema.json`, `docs/config-reference.md`, `DatasetManifestTests.cs`, `ArtifactJanitorTests.cs`
  - Worker-Nachweis: Fallback `Gemini Helium (High)` im isolierten Worktree `/tmp/ff-wt-wp83` (Claude 5h-Limit aktiv bis 20:20 Europe/Berlin) → 165/165 Tests grün → `reviewer` **`APPROVE`**.
- [x] **Supervisor-Gesamtverifikation auf `feat/phase7-heat-exchanger`:** `dotnet build FluidForge.sln` (`0 Warnings, 0 Errors`) + `dotnet test` (**169/169 Passed, 0 Failed, 0 Skipped**).

---

## 4. Phase-7 Deep-Audit-Befunde (zur Entscheidung an den Nutzer — KEINE Edits ohne Freigabe)
Ausführlicher Read-Only-Audit durch `Phase 7 Deep Auditor` (`Gemini Helium (High)`), gegengeprüft mit `reviewer` (`Gemini Neon (High)`):

### A) Echte Bugs / End-to-End-Blocker
1. **A1/A3/A4 [KRITISCH/HOCH] — 7C CHT nicht End-to-End im regulären Workflow verdrahtet:**
   - `OpenFoamCaseGenerator` / `OpenFoamSnappyMesher` rufen `OpenFoamChtCaseWriter` / `OpenFoamChtMesher` nicht auf → jeder reguläre Optimizer-Lauf von `CounterflowHeatExchanger` scheitert sofort am `VerifyInterfaces`-Gate.
   - `OpenFoamChtCaseWriter` / `OpenFoamChtPostProcessor` berechnen weder `PressureDrop` noch `MassBalanceError` noch `YPlus_*` (obwohl `CounterflowHeatExchanger/project.json` `PressureDrop` als Objective definiert).
   - `OpenFoamChtMesher` nutzt nur `splitMeshRegions -cellZones -overwrite` (kein `-cellZonesOnly` für getrennte Schichten) und fällt ohne `InsidePoint` auf `locationInMesh (0 0 0)` zurück.
2. **A2 [KRITISCH] — `addLayers` & `ParseLayerCoverage` für `heated_walls`/`adiabatic_walls`:**
   - `OpenFoamCaseGenerator` schreibt `addLayersControls.layers` nur für `WallPatchName` (`"wall"`), `OpenFoamMeshQualityParser.ParseLayerCoverage` sucht nur `"wall"`/`"overall"` → 0 Prismenschichten auf `heated_walls`/`adiabatic_walls`, Layer-Coverage-Gate wird bei `NaN` still übersprungen.
3. **A5 [HOCH] — `HeatExchangerPartAssembler` Voxel-Gap-Gate:**
   - `ThinVolume` gibt `-1f` zurück wenn `< 2*vox`; `MathF.Max(0f, thinGap)` maskiert `-1f` zu `0f`, und `MinChannelGapOk` prüft nur den Nominalwert und ignoriert das Voxel-Ergebnis `thinGap`.
4. **A6–A11 [MITTEL] — Weitere Logik-Lücken:**
   - `VolumetricHeatSourceWm3` fehlt in CHT-Solid-Nettobilanz; `MaxSolverIterations` in CHT ignoriert; `OpenFoamArtifactCompactor.HasReconstructedFieldFiles` sucht nur `TopDirectoryOnly` (bricht `DeleteProcessors` für CHT); kein Ausschluss-Check bei `Thermal.Enabled && Cht.Enabled`; Marching-Cubes-Randstreifen an `inlet.stl` und `cold`-Seite bei Dual-Fluid als `heated_walls` klassifiziert; `SolveCht` prüft keine Residual-/Divergenz-Konvergenz.

### B) Philosophie- / Architektur- / Problemoffenheits-Unstimmigkeiten
- `Core/` ist 100% sauber (`ArchitectureBoundaryTests` grün).
- Im `HeatExchanger`-Kernel sind Achsen (`+Z` Build, `+X`/`+Z` Flow), Envelopes (`Rectangular`/`Cylindrical`/`Annular` — kein allgemeines `Voxels`/`IImplicit`-Envelope), Patch-Namen und `AddMountFlange` (nur Rectangular, 2 Bohrungen) starr festverdrahtet.
- `Thermal:CHT:*`-Presets setzen `BoundaryLayerLayers`/`TargetYPlus`/`SecondOrderTurbulence`, die `OpenFoamChtMesher` (`addLayers false`) und `OpenFoamChtCaseWriter` ignorieren.
- Showcases hardcodieren Materialdichten statt `ThermalMaterials` zu nutzen; `README.md:270` beschreibt Thermal/CHT noch als „planned“.

### C) 3D-Druckbarkeits-Befunde
- `MaxOverhangAreaFraction = 1f` per Default → **Überhang-Gate (45°) ist standardmäßig AUS** (auch in beiden Showcases).
- **Kein Trapped-Powder- / Connected-Component-Check** (ob alle Fluidkammern mit `inlet`/`outlet` verbunden sind — reales Risiko bei `TpmsHybrid` & `SpatiallyGradedField`).
- `GrowingLamellae` erzeugt an `SplitHeightMm` eine abrupte horizontale Stufe (`BranchGapMm`) ohne 45°-Übergang; `TpmsHybrid`-Test deaktiviert `MaxFloatingStarts` und `VerifyVoxelWallAndGap`.
- Positiv: Wasserdichtheit (`(0,0)` offene/non-manifold Kanten), lokales `ExportBinaryStl` und Dual-Fluid-Dichtheitsgate (`dilate(hot, t_min) ∩ cold == ∅`) sind stark umgesetzt.

### D) Kernel-Reifegrad für echte komplexe organische Lamellen & Oberflächenvergrößerung
- `OrganicFinFieldBuilder` funktioniert **nur für `Rectangular`** (nicht zylindrisch/annular/frei gekrümmt).
- `GrowingLamellae`: nur 1 gerade Verzweigungsstufe, kein Strömungsfeld, kein `SmoothMin`-Wurzelblend, keine X-Variation.
- `SpatiallyGradedField`: äußere Lamellen poppen abrupt auf/zu (`kLo`/`kHi`), `PitchField` ignoriert `Z`.
- `TpmsHybrid`: nicht Dual-Fluid-fähig (kein Hot/Cold-Gyroid-Kern), kein echtes 3D-Gradientenfeld, stumpfer `HeaderLengthMm`-Schnitt.
- `DualFluidCore` (`AlternatingLayers`, `Coaxial`): glatte Kanäle ohne interne Fins/Pins/TPMS und ohne Manifold-Anbindung (`Kernels.Vascular`).
- `TechnicalFinBuilder`: keine Base-Fillets, keine Louvered Fins, Wavy/Pin/OffsetStrip nicht für zylindrische/gekrümmte Hüllen.

---

## 5. Risiken, Folge-Hinweise & Nächste Schritte
- **Folge-Hinweise aus Reviewer-`APPROVE` für spätere Phase-8-WPs:**
  - **WP 8.1 Teil 2 (`qMFKG`):** `ExternalProcessOptimizer.BuildRequest` fügt `ToNumeric(Coarse)` derzeit nur bei `twoStageEnabled` zu `AvailableFidelities` hinzu — bei späterem `qMFKG` ohne `TwoStageFilter` ergänzen.
  - **WP 8.3 Feld-Export:** Künftige `.vtu`/`.vtp`-Exporter sollten Dateien außerhalb von `OpenFoamCase_*` (z. B. `analysis/`) ablegen, damit rekursives Pruning schwerer Case-Ordner keine Manifest-Artefakte entfernt.
- **Nächster Schritt (wartet auf Nutzer-Entscheidung):**
  - Rückmeldung des Nutzers einholen, welche der Phase-7-Audit-Befunde (A/B/C/D) noch vor dem `git push` auf `feat/phase7-heat-exchanger` behoben werden sollen — erst danach ggf. Korrekturen umsetzen, committen und `feat/phase7-heat-exchanger` pushen (**ohne** Merge nach `main`).
