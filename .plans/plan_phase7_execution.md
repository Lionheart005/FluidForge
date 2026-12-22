# Phase 7 Execution — Plan & Handover

## 1. Ziel & Kontext
- **Branch:** `feat/phase7-heat-exchanger` (abgezweigt von `main` @ `c4ff692`, projektfrei von `Iso4401Manifold`).
- **Vorab-Arbeit (Part 1, auf `origin/main` @ `c4ff692` gepusht):** Alle 18 ISO4401-Bugs/Einschränkungen, alle 3 UI-Wünsche aus `.plans/Kommentare.txt` (Resizable Workspace Tiles, lokal abhakbare Core Breaches, `Results`-Reiter), `.plans/` aus Core-Integrity ausgeschlossen, SI-10 (`src/projects-private/`) und SI-11 (`Gmsh3DGeoScriptBuilder` Threshold-Krümmung) umgesetzt, verifiziert und von `reviewer` (`APPROVE`) abgenommen. Siehe [plan_iso4401_fixes_and_ui.md](plan_iso4401_fixes_and_ui.md).
- **Umfang Phase 7:** 7A + 7B + 7C.1–7C.3 inkl. Live-WSL-Benchmarks und Showcase-Projekten `OrganicHeatSink` & `CounterflowHeatExchanger` (**7C.4 `RocketInjectorDome` bewusst ausgelassen**).

## 2. Architektur & Entscheidungen (inkl. Reviewer-Konsens)
- **Pre-Decision Review (`reviewer`, `Gemini Neon (High)`):** `RECONSIDER` -> alle Punkte umgesetzt:
  1. Shared `src/FluidForge/Solvers/Common/ThermalMaterials.cs` (`ArchitectureBoundaryTests`-konform, `OpenFoam` ↔ `Fem` entkoppelt).
  2. Einheitlicher 7B-Solver `buoyantSimpleFoam` (`rhoConst`/`Boussinesq`/`perfectGas`, `p_rgh` in Pa, `PCG+DIC` + `PBiCGStab+DILU` gegen GAMG-Auslöschung bei `101325 Pa`).
  3. Massenstromgewichtete Bulk-Temperaturen (`weightField phi`), `wordRe`-Regex `"(<p1>|<p2>)"` bei Multi-Patch, arithmetisches Mittel `ΔT` für `ConstantHeatFlux`.
  4. Konformes 7C-Meshing (`faceType internal;` + `cellZoneInside inside;` + einzelnes `locationInMesh` für Hintergrundregion + `splitMeshRegions -cellZones -overwrite`), `PCG+DIC` für `p_rgh`/Solid-`h`, `linearUpwind grad(h)`, `kLowReWallFunction` (`TargetYPlus <= 5`), `omegaWallFunction blending binomial`, 2-Fluid Solid-Betragssumme + Nettobilanz.
  5. 7A: Coarse-to-Fine `FindSeedPoint`, `BuildTpms` `lx`/`cell`/`s0`-Clamp, Dual-Fluid-Dichtheitsgate (`dilate(hot, t_min) ∩ cold == ∅`), `FloatingStartDetector`, lokales watertight `ExportBinaryStl`.

## 3. Arbeitsstand & Worker-Nachweise
- [x] Shared `src/FluidForge/Solvers/Common/ThermalMaterials.cs` (`c74a258`) — Supervisor
- [x] **Pkg 7A** `Kernels/PicoGk/HeatExchanger/` + `HeatExchangerKernelTests.cs` (`d8d834b` / `c94494d` + Reviewer-Fixes `7b65d23`) — Code: `Claude CLI (model=sonnet, effort=high, session_id=e975931e-d27d-412a-95a7-ac7d9998e8ba, rc=1 5h-limit resets 20:20 Europe/Berlin)` → Verifikation/Fixes: Fallback `Gemini Helium (High)` → **20/20** `HeatExchangerKernelTests`, **8/8** `ArchitectureBoundaryTests` → `reviewer` **`APPROVE`**
- [x] **Pkg 7B** `Solvers/OpenFoam/Thermal/` (`buoyantSimpleFoam`) + Presets `Thermal:Convection:{FastAndDirty,Medium,StandardFine}` + Schemas/Docs + Live-Benchmarks (`ed9ecf1` / `fe2aa31` + Reviewer-Fixes `c1f36f1`) — Code-Basis: `Claude CLI (model=opus, effort=medium, gestoppt bei hängendem GAMG-Benchmark)` → Abschluss/Root-Cause-Fix/Benchmarks: Fallback `Gemini Helium (High)` → **256/256** Unit-Tests, **3/3** Live-Benchmarks (`Nu`: Isotherm **−0.05%**, Isoflux **+0.01%**, Gnielinski **+1.17%**, EB **0.09–1.58%**, **3.08 min**) → `reviewer` **`APPROVE`**
- [x] **Showcase 7B** `src/projects/OrganicHeatSink/` (`a36219b` / `e0b54fa`) — Fallback `Gemini Helium (High)` (nach Claude-5h-Limit) → `--check` VALID, `--smoke-test` 6/6 wasserdicht, Live-Vergleich `StraightPlate` vs `GrowingLamellae`: **Q +17.9%**, **R_th −15.2%**, **Masse −19.0%**, **ΔP +3.0%**, EB **0.21%** (68/83 s)
- [x] **Pkg 7C** `OpenFoamCht{Options,Mesher,CaseWriter,PostProcessor}` (`chtMultiRegionSimpleFoam`) + Presets `Thermal:CHT:{Medium,StandardFine}` + Schemas/Docs + Live-Benchmarks (`d682c00` / `bab546c` + Reviewer-Fixes `0dd8376`) — Fallback `Gemini Helium (High)` (nach Claude-5h-Limit) → **128/128** Unit-Tests (+ neuer 2-Fluid-Test), **2/2** Live-Benchmarks (`η_f = 0.6387` vs `0.6402` = **0.229%**, `max|T−T_ana| = 0.109 K`, EB **0.0934%**, `0` Orphan-Faces, **7 s**) → `reviewer` **`APPROVE`**
- [x] **Showcase 7C** `src/projects/CounterflowHeatExchanger/` (`81323b4` / `4dc4623`) — Fallback `Gemini Helium (High)` (nach Claude-5h-Limit) → `--check` VALID, `--smoke-test` 6/6 wasserdicht (`HotColdLeakVoxels=0`, 4/4 Param. EFFECTIVE), direkter `snappyHexMesh`-Test auf Dual-Fluid-STLs **13,440↔13,440 Faces (0 Orphans)**, Live-3-Regionen-CHT: **Q_hot/cold ±52.42 W (0.0000%)**, **Enthalpie vs Interface 0.0148%**, **0 Orphans** (7.4 s)
- [ ] **7C.4 `RocketInjectorDome`** — **bewusst nicht gestartet / ausgelassen** (User-Vorgabe)

## 4. Bekannte Follow-Ups & Risiken
- `OpenFoamChtMesher.SplitMeshRegionsCommand`: nutzt `-cellZones`; für mehrschichtige getrennte Zonen (z. B. `AlternatingLayers`) spaltet `-cellZonesOnly` sauberer in exakt `fluid_hot`/`fluid_cold`/`solid` (bei `snappyHexMesh` braucht `solid` zusätzlich eine explizite `cellZone`).
- `OpenFoamMeshQualityParser.ParseLayerCoverage`: prüft aktuell nur `"wall"`, nicht `heated_walls`/`adiabatic_walls`.
- `HeatExchangerPartAssembler`: bei `0.4 mm` Voxel-Auflösung klassifiziert Marching-Cubes-Kantenrundung einen schmalen Randstreifen von `inlet.stl` als `heated_walls` (ohne spürbaren Einfluss auf `Q`, `ΔP`, EB).
- `OpenFoamChtPostProcessor`: Solid-Nettobilanz berücksichtigt aktuell keine `VolumetricHeatSourceWm3 != 0`.
- `OrganicHeatSink` / `CounterflowHeatExchanger` liegen nur auf `feat/phase7-heat-exchanger` (über `git add -f`), **`origin/main` bleibt projektfrei** von Beispielen.
- `SU2_CFD` lokal nicht installiert (SI-11 per `.geo`-Test verifiziert); `pyvista` fehlt im Standard-Python (`render_inspection_sheet.py` optional übersprungen).
- Claude CLI 5h-Limit reset: `20:20 Europe/Berlin`.

## 5. Nächste Schritte (Handover)
- Phase 7 (`feat/phase7-heat-exchanger`) ist vollständig bereit für Review/Merge nach `main` (ggf. vorher entscheiden, ob die beiden Showcase-Projekte auf dem Branch bleiben oder in `src/projects-private/` wandern).
- Bei Bedarf ab `20:20` oder auf Wunsch des Nutzers **7C.4 `RocketInjectorDome`** separat anstoßen.
- Optionales Follow-up: `-cellZonesOnly` Option in `OpenFoamChtMesher`, `ParseLayerCoverage` für Multi-Wall-Patches, `OpenFoamCaseGenerator` CHT-Optimizer-Loop-Verdrahtung, README-Umbau (laut `.plans/Kommentare.txt` auf „später“).
