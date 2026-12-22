# Phase 7 Hardening & Organic HeatExchanger Kernel Overhaul — Plan & Handover

## 1. Ziel & Kontext
- **Branch:** `feat/phase7-heat-exchanger` (auf `origin/feat/phase7-heat-exchanger` gepusht; **bewusst NICHT nach `main` gemergt**, da der Nutzer als Nächstes das Beispielprojekt auf diesem Branch aufsetzt).
- **Modus:** Vollautonom (`/delegate`, Watchdog-Timer, Dual-Approval mit `reviewer` `Gemini Neon High`, gezielte Modell-/Token-Staffelung: Supervisor + Peer Reviewer `Gemini Neon High`, Kernpakete `Claude Opus High`, Tests/Showcases `Claude Sonnet`, Read-Only-Research `Gemini Helium Medium`).
- **Ausgangsbasis:** `1913c86` (Phase 7 + Phase-8 Quick Wins WP 8.4 Teil 1, WP 8.1 Teil 1, WP 8.3).

---

## 2. Architektur & Entscheidungen (inkl. Reviewer-Konsens)
- **Pre-Decision Review (`reviewer`, `Gemini Neon High`):** `RECONSIDER` -> alle 5 Punkte vollständig umgesetzt:
  1. **Konservatives Overhang-Gate & `BuildDirection`:** `MaxOverhangAreaFraction` Default auf `0.05f` (5%); `OverhangAreaAnalyzer` & `FloatingStartDetector` prüfen gegen konfigurierbare `BuildDirection` (Default `+Z`) und schließen Druckbett-Kontaktflächen (`<= minAlongBuild + 1.5*vox`) sauber aus; geschlossene Strukturen nutzen 45°-Giebel/Spitzbögen.
  2. **Deterministischer 3D-Connected-Component / Trapped-Powder-Check:** `FluidConnectivityAnalyzer` zerlegt `new Mesh(fluid)` per Kanten-Adjazenz (analog `FloatingStartDetector`) in geschlossene Shells und berechnet exakte Vorzeichen-Volumina per Divergenzsatz ($\frac{1}{6}\sum v_0\cdot(v_1\times v_2)$): Hauptshell muss Inlet+Outlet verbinden (`InletOutletConnected == true`); übrige positive Shells = Trapped Fluid (`MaxTrappedFluidVolumeFraction = 0.005f`).
  3. **CHT `-cellZonesOnly` + Post-Split `WriteCase`:** Nach `snappyHexMesh` erstellt `topoSet -dict system/topoSetDict.background` eine explizite `cellZone` für Solid/Background (alle Zellen minus Fluid-`cellZones`), sodass `splitMeshRegions -cellZonesOnly -overwrite` exakt die deklarierten Regionen erzeugt; `OpenFoamSnappyMesher` ruft `OpenFoamChtCaseWriter.WriteCase` danach erneut auf, damit alle `<r1>_to_<r2>` `mappedWall`-Patches exakt in `0/<region>/*` und `controlDict` stehen.
  4. **Ehrliche CHT-Presets & 2-Fluid `PressureDrop`:** `Thermal:CHT:*` setzen `AddLayers = false` ehrlich (Surface-Refinement statt fragiler Baffle-Layers in v2506) + neues `Thermal:CHT:FastAndDirty` (Exploration); primäre 2-Fluid-`PressureDrop` = `max(Δp_hot, Δp_cold)` plus explizite Per-Region-Metriken (`Cht_<region>_PressureDrop`, `MassBalanceError`, `YPlus_P95`).
  5. **Dual-Fluid-TPMS-Manifolds:** Default `CrossFlow` (Hot `XMin→XMax`, Cold `YMin→YMax` mit glatt versiegelten Stirnseiten und soliden Außenwänden → 0 Lecks, volle Konnektivität, druckbar) + optionale `Counterflow`-Variante mit 45°-Headern.
- **Live-WSL-OpenFOAM-v2506-Entdeckungen (direkt mitbehoben):**
  1. `decomposePar -allRegions` liest `system/<region>/decomposeParDict` je Region (kein Fallback auf `system/`) → `OpenFoamSimpleSolver.SolveCht` kopiert `system/decomposeParDict` vorab in jedes Regionsverzeichnis.
  2. OpenFOAM v2506 `surfaceFieldValue` (`surfaceFieldValue.C:1199`) liest `name` als `keyType::LITERAL` (nicht Regex!) und `names` als `wordRes`-Liste → Multi-Patch-`surfaceFieldValue` in `OpenFoamThermalCaseWriter` & `OpenFoamChtCaseWriter` auf `name <first>; names (<p1> <p2>);` korrigiert.
- **Post-Implementation Review (`reviewer`, `Gemini Neon High`):** **`APPROVE`** (keine Blocker).

---

## 3. Arbeitsstand & Worker-Nachweise
- [x] **Vorarbeit — Phase-8 Quick Wins** (`00e1890`, `79c51e5`, `a8679d7`, `1913c86`) — siehe [plan_phase8_quickwins_and_phase7_audit.md](plan_phase8_quickwins_and_phase7_audit.md)
- [x] **Track 1 — Stufe 1: OpenFOAM 7B + 7C CHT End-to-End, Gates, Compactor & Presets** (`e2a1db9`)
  - 18 Dateien (`OpenFoamCaseGenerator`, `OpenFoamSnappyMesher`, `OpenFoamSimpleSolver`, `OpenFoamMeshQualityParser`, `OpenFoamArtifactCompactor`, `OpenFoamThermalCaseWriter`, `OpenFoamCht{Options,Mesher,CaseWriter,PostProcessor}`, `SimulationPresets`, `schemas/openfoam.schema.json`, `schemas/simulation.schema.json`, `docs/config-reference.md`, `docs/physics-presets.md`, `OpenFoamPhase7Stage1Tests.cs` mit 31 neuen zweiseitigen Tests).
  - Worker-Nachweis: Produktivcode/Schemas/Doku `Claude CLI (model=opus, effort=high, session_id=c733a671-cef1-4000-8529-64c2b4d4384e, turns=101 max_turns)` → Warm-Resume Unit-Tests `Claude CLI (model=sonnet, effort=high, session_id=c733a671-cef1-4000-8529-64c2b4d4384e, rc=0)` + Supervisor 2-Zeilen-Fix `writeFields false;` → **293/293** Tests grün → `reviewer` **`APPROVE`**.
- [x] **Track 2 — Stufen 2 & 3: 3D-Druckbarkeit by Design & Problemoffener Organischer `HeatExchanger`-Kernel** (`1512750`)
  - 8 Dateien (`HeatExchangerSpec.cs`, `TechnicalFinBuilder.cs`, `OrganicFinFieldBuilder.cs`, `HeatExchangerPartAssembler.cs`, `FloatingStartDetector.cs`, NEU `FluidConnectivityAnalyzer.cs`, NEU `HeatExchangerComposer.cs`, `HeatExchangerKernelTests.cs` mit 34 Tests = 20 bestehende geschärft + 14 neue PicoGK-Tests).
  - Worker-Nachweis: Kernel-Overhaul `Claude CLI (model=opus, effort=high, timeout nach 2323s mit komplett gebautem Kernel + 28/28 grünen Bestandstests)` → Feature-Audit + 14 neue PicoGK-Tests & Edge-Case-Feinschliff `Claude CLI (model=sonnet, effort=high, timeout nach 1451s am Ende des finalen Testlaufs)` → Supervisor-Verifikation `xvfb-run dotnet test` → **42/42** Tests grün (34 `HeatExchangerKernelTests` + 8 `ArchitectureBoundaryTests`) → `reviewer` **`APPROVE`**.
- [x] **Track 3 — Showcases, README & Live-WSL-OpenFOAM-v2506-Fixes** (`03cb0e8`)
  - 12 Dateien (`OrganicHeatSink`, `CounterflowHeatExchanger` auf `ThermalMaterials` & strikte Defaults, `README.md`, `src/FluidForge/README.md`, `OpenFoamSimpleSolver.cs` `decomposeParDict`-Replikation, `OpenFoamThermalCaseWriter.cs` & `OpenFoamChtCaseWriter.cs` OpenFOAM-v2506 `names (...)`-Fix, `OpenFoamChtUnitTests.cs` + 4 kleine Compiler-Warnungen bereinigt).
  - Worker-Nachweis: `Claude CLI (model=sonnet, effort=medium, live CHT-Kalibrierung bis Timeout 1476s)` + Supervisor-Diagnose/Fix & Live-Verifikation → `reviewer` **`APPROVE`**.

---

## 4. Verifikationsergebnisse (auf `feat/phase7-heat-exchanger`)
- **Build (`dotnet build FluidForge.sln`):** **0 Errors, 0 neue Warnings** (nur 2 vorbestehende xUnit-Warnings in unberührten Dateien).
- **Fast Unit-Test-Suite (OpenFOAM + Phase 8 + Presets + Schemas + Handbook + Architecture + Reproducibility + Workflow):** **370/370 Passed, 0 Failed, 0 Skipped** (8 s).
- **PicoGK Kernel + Architecture Tests (`xvfb-run dotnet test`):** **42/42 Passed, 0 Failed, 0 Skipped** (34 `HeatExchangerKernelTests` inkl. `DualFluidLayout.TpmsGyroid`, `CustomVoxels`, Cylindrical/Annular organisch, 2-stufige 45°-`GrowingLamellae`, 3D-`SpatiallyGradedField`, `FluidConnectivityAnalyzer`, Overhang-Default-Gate, `HeatExchangerComposer`, Base-Fillets, Twist-Analyse).
- **Live WSL OpenFOAM v2506 Benchmarks (`OpenFoamThermalIntegrationTests` + `OpenFoamChtIntegrationTests`):** **5/5 Passed**:
  - `StraightRectangularFin_AlSi10Mg_Water_Matches_Analytical_Efficiency_And_Profile` (7 s)
  - `SnappyHexMesh_CellZoneInside_SplitMeshRegions_Is_Conformal_ZeroOrphans` (1 s)
  - `TurbulentPipe_Re20000_Air_MatchesGnielinski` (MassErr 0.000%, Q=0.6962 W, EnergyErr 0.24%)
  - `LaminarParallelPlates_IsothermalWalls_MatchesNu754` (MassErr 0.000%, Q=0.046 W, EnergyErr 1.58%)
  - `LaminarParallelPlates_UniformHeatFlux_MatchesNu824` (MassErr 0.000%, Q=0.01344 W, EnergyErr 0.09%)
- **Showcases (`--check`, `--smoke-test` & Live-End-to-End-CHT):**
  - `OrganicHeatSink`: `--check` VALID (0 Errors), `--smoke-test` 6/6 Probes wasserdicht (`Open=0 NonMan=0`) unter den neuen strikten Printability-Defaults.
  - `CounterflowHeatExchanger`: `--check` VALID (0 Errors, 0 Preset-Overrides), `--smoke-test` **PASS (6/6 Probes, 4/4 Parameter EFFECTIVE)**; Live-End-to-End 3-Regionen-CHT lief erfolgreich über mehrere Designs mit **0 Orphan-Faces**, `TotalHeatTransfer` & `PressureDrop`.

---

## 5. Optionale Mini-Follow-Ups (aus Reviewer-`APPROVE`, nicht blockierend)
1. `OpenFoamSimpleSolver.SolveCht`: Exit-Code von `reconstructPar -allRegions -latestTime` analog `Solve()` als Warning loggen.
2. `OpenFoamSnappyMesher.GenerateChtMesh`: Failure-Code `"ChtInterface"` nur bei `mesh.InterfaceAudit is { Passed: false }` setzen, bei allgemeinem Mesher-Fehler `"MeshFailed"`.
3. `OpenFoamChtPostProcessor.Evaluate`: Bei künftigen 3+-Fluid-Systemen `TotalFluidQ` verallgemeinern (aktuell exakt für 1- und 2-Fluid); `HasReconstructedFieldFiles` optional auf *alle* Regionen prüfen.
4. **Nächster Schritt:** Nutzer setzt das neue Beispielprojekt direkt auf Branch `feat/phase7-heat-exchanger` auf (kein Merge nach `main`).
