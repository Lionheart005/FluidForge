# Phase 7 Execution — Plan & Handover

## 1. Ziel & Kontext
- **Branch:** `feat/phase7-heat-exchanger` (abgezweigt von `main` @ `c4ff692`, projektfrei von `Iso4401Manifold`).
- **Umfang (User A3 + A4):**
  - **7A:** Wiederverwendbarer PicoGK Fin & Heat-Exchanger Kernel (`src/FluidForge/Kernels/PicoGk/HeatExchanger/`) + Unit-/PicoGK-Tests.
  - **7B:** 1-Region konvektive Wärmeübertragung in OpenFOAM v2506 (`buoyantSimpleFoam`, vereinheitlicht!) + Presets `Thermal:Convection:*` + Live-WSL-Benchmarks (laminar duct `Nu` < 5%, turbulent Gnielinski `Nu` < 10%) + Showcase `src/projects/OrganicHeatSink/`.
  - **7C.1–7C.3:** Multi-Region Conjugate Heat Transfer (`chtMultiRegionSimpleFoam`, konformes `splitMeshRegions`-Meshing mit `cellZoneInside inside`) + Presets `Thermal:CHT:*` + Live-WSL-Benchmark (Fin-Efficiency `η_f = tanh(mL)/(mL)` < 5%) + Showcase `src/projects/CounterflowHeatExchanger/`.
  - **7C.4 `RocketInjectorDome`:** **Explizit ausgelassen** (kein Simulationslauf, Plan-Notiz bleibt offen).
- **Sicherheitsstrategie:** Nach jedem fertigen Paket sofort committen und nach `origin/feat/phase7-heat-exchanger` pushen.

## 2. Architektur & Entscheidungen (inkl. Reviewer-Konsens)
- **Pre-Decision Review (`reviewer`, `Gemini Neon (High)`):** `RECONSIDER` -> alle Punkte übernommen:
  1. **Shared `Solvers/Common/ThermalMaterials.cs`** vor Worktree-Split angelegt (`ArchitectureBoundaryTests`-konform, keine Querkopplung `OpenFoam` ↔ `Fem`).
  2. **Ein einziger 7B-Solver: `buoyantSimpleFoam`** (`equationOfState`: `rhoConst` mit `g=(0 0 0)` für inkompressible erzwungene Konvektion, `Boussinesq`, `perfectGas`); `p_rgh` in Pa (`101325`); natives `wallHeatFlux` [W/m²], `externalWallHeatFluxTemperature`, `compressible::alphatJayatillekeWallFunction`, ~90% Reuse mit `chtMultiRegionSimpleFoam`.
  3. **Bulk-Temperatur zwingend massenstromgewichtet** (`surfaceFieldValue` mit `weightField phi`).
  4. **Benchmarks:** Laminar voll ausgebildet (`L/Dh >> 0.05*Re*Pr` oder entwickeltes Profil + lokale Auslass-Auswertung); turbulent Gnielinski Buffer-Layer `5 < y+ < 30` meiden, `Prt = 0.85`.
  5. **7C CHT-Interface:** Konformes Mesh über eine äußere Domain + eingebettete Trennfläche (`cellZoneInside inside`) + `splitMeshRegions -cellZones -overwrite` (keine zwei getrennten PicoGK-STLs mit Sub-Voxel-Spalt!).
  6. **7A Dual-Fluid-Dichtheit:** `dilate(hot, t_min) ∩ cold == ∅` prüfen.
  7. **7B Guard & Schemas:** `R_th`/`Nu` gegen `Q <= 0` absichern; alle neuen `OpenFoamOptions`/`ThermalOptions`-Properties mit `[Setting]`/`[NativeKey]` annotieren.

## 3. Arbeitsstand
- [x] Shared `src/FluidForge/Solvers/Common/ThermalMaterials.cs` — Supervisor
- [ ] **Pkg 7A** `Kernels/PicoGk/HeatExchanger/` + `HeatExchangerKernelTests.cs` — Claude CLI (`sonnet/high`, `../.ff-wt-7a`)
- [ ] **Pkg 7B** `Solvers/OpenFoam/Thermal/` + Presets/Schemas + Live-WSL-Benchmarks — Claude CLI (`opus/medium`, `../.ff-wt-7b`)
- [ ] Merge 7A+7B -> Verifikation + Live-OpenFOAM-Tests -> Commit & Push
- [ ] **Pkg 7C** `OpenFoamChtMesher` / `chtMultiRegionSimpleFoam` + Presets + Fin-Efficiency-Benchmark — Claude CLI (`opus/medium`)
- [ ] Showcases `src/projects/OrganicHeatSink/` & `src/projects/CounterflowHeatExchanger/` + kurze WSL-Läufe
- [ ] Post-Implementation Review (`reviewer`) -> Finale Doku -> Commit & Push

## 4. Fehler, Risiken & Erkenntnisse
- OpenFOAM v2506 liefert Tutorials für `buoyantSimpleFoam` (`circuitBoardCooling`, `buoyantCavity`) und `chtMultiRegionSimpleFoam` (`heatExchanger`, `cpuCabinet`).
- `PresetAndSchemaTests` prüft `SimulationPresets.All.Count` (von `12` auf `15` in 7B, dann `17` in 7C aktualisieren).

## 5. Nächste Schritte (Handover)
- `ThermalMaterials.cs` committen & pushen, Worktrees `7a` & `7b` anlegen, beide Worker parallel starten.
