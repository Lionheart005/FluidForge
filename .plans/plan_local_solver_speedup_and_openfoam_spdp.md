# Local Solver Speedup (`ccx_pardiso`) & OpenFOAM Mixed Precision (`SPDP`) — Plan & Handover

## 1. Ziel & Kontext
- **Branch:** `feat/phase7-5-consolidation`
- **Umgebung:** WSL2 `Ubuntu-24.04`, Intel Core Ultra 7 255H (16 Kerne: 6P+8E+2LP-E, AVX2/FMA, kein AVX-512), 23 GiB WSL-RAM, kein passwordless `sudo`.
- **Auftrag:**
  1. **FEM-Speedup (Punkt 1):** Lokal kompilierte parallele CalculiX-Binary (`ccx_pardiso`, v2.21, Intel MKL PARDISO + ARPACK + SPOOLES, `-O3 -march=native`) rootless in WSL bauen und als `ccx_pardiso` im `PATH` bereitstellen, inkl. sauberer MKL-Erkennung, ARPACK-Schutz & Threading in FluidForge.
  2. **OpenFOAM Mixed Precision (`SPDP`) für `FastAndDirty` & `Medium`:** In FluidForge einbauen (ohne OpenFOAM neu zu bauen, mit sicherem Fallback auf `DP`).
  3. **Phase-8-Docker-Plan aktualisieren:** Vor Umsetzung des Docker-Setups verpflichtenden Versions-Check aller externen Tools/Solver eintragen.
  4. **Schnelle Tests & sauberes Aufräumen:** Nur schnelle Unit-Tests + 2 kleine FEM-Benchmarks (keine langen Läufe), temporäre Build-/Test-Dateien sauber aufräumen. SU2 bleibt unberührt.

---

## 2. Architektur & Entscheidungen (inkl. Reviewer-Konsens)
- **Pre-Decision Review (`reviewer`, `Claude Opus 5.6`, `medium`, read-only, `session_id=f8e99a1c-ac28-4ead-a7b6-e99e9d02af20`):** `RECONSIDER` → alle Punkte umgesetzt.
- **Post-Implementation Review (`reviewer`, `Claude Opus 5.6`, `medium`, `session_id=f8e99a1c-ac28-4ead-a7b6-e99e9d02af20`):** `RECONSIDER` → 4 Nachbesserungen (Solver-only SPDP, `OpenFoam_UsedSpdp` in `PassiveParameters`, sichtbare Fallback-/Versionsmeldungen, `nm -D --undefined-only` `pardiso_`-Guard) umgesetzt.
- **Delta Review (`reviewer`, `Claude Opus 5.6`, `medium`, `session_id=f8e99a1c-ac28-4ead-a7b6-e99e9d02af20`):** **`APPROVE`** (Dual-Approval erreicht).
- **Wesentliche Entscheidungen:**
  1. **CalculiX 2.21 mit Intel MKL PARDISO + ARPACK + SPOOLES (rootless):** Gebaut mit `-O3 -march=native -mtune=native -fopenmp -DPARDISO -DSPOOLES -DARPACK` gegen dauerhaftes Conda-Runtime-Env `~/miniconda/envs/ccx-mkl` (`mkl-devel`, `arpack`, `-Wl,-rpath`) + System-`libspooles.so.2.2`; abgelegt unter `~/software/bin/ccx_pardiso` + Symlink `~/.local/bin/ccx_pardiso`.
  2. **Robuste PARDISO-/ARPACK-Erkennung & MKL-Threading:** `CalculixSolverCapabilities` erkennt `libmkl_core`/`libmkl_gf`, prüft bei MKL-only-Treffern per `nm -D --undefined-only` auf `U pardiso_?` (verhindert Falscherkennung bei MKL-BLAS-only-Binaries) und verlangt für Eigenwert-Schritte (`*BUCKLE`/`*FREQUENCY`) `requireArpack: true`. `CalculixSolver` setzt bei PARDISO zusätzlich `MKL_NUM_THREADS` und `MKL_THREADING_LAYER=GNU`. `scripts/sim-runner.sh doctor` erkennt `ccx_pardiso` und `libmkl_core`/`libmkl_gf`.
  3. **OpenFOAM Mixed Precision (`SPDP`) nur für Strömungslöser in `FastAndDirty` & `Medium`:**
     - `OpenFoamOptions.MixedPrecision` (`bool`, Default `false`, `WhenWritingDefault`) ist in `FastAndDirty` & `Medium` für `External3D:Turbulent`, `Internal3D:Turbulent` und `Thermal:Convection` aktiv (`StandardFine` bleibt auf `DP`, `StandardFine`-Fingerprints unverändert).
     - `Thermal:CHT*` & `Thermal:CHTLaminar*` bleiben gemäß Reviewer-Konsens standardmäßig auf `DP` (empfindliche gekoppelte Energiebilanz-Gates `<= 2%`), können aber bei Bedarf per `MixedPrecision: true` manuell aktiviert werden.
     - `OpenFoamProcessRunner.IsMixedPrecisionTargetCommand` beschränkt `SPDP` strikt auf Strömungslöser (`simpleFoam`, `buoyantSimpleFoam`, `potentialFoam`, `chtMultiRegionSimpleFoam`, `foamRun`); Meshing (`blockMesh`, `snappyHexMesh`, `checkMesh`, `decomposePar`, `reconstructPar`, `splitMeshRegions`) bleibt stets in `DP` (sicher dank `writeFormat ascii;`).
     - Suchreihenfolge: expliziter `OpenFoamSpdpBashrcPath` → `platforms/*SPDP*/bin` unter DP-Root → `~/software/openfoam-spdp/OpenFOAM-*` (mit `WM_PROJECT_VERSION`-Abgleich) → sauberer Fallback auf `DP` mit einmaliger Meldung.
     - `OpenFoamSimpleSolver` schreibt `OpenFoam_UsedSpdp` (`1` = SPDP, `0` = DP inkl. Fallback) in `record.PassiveParameters`.
  4. **Phase-8-Docker-Versionscheck:** Verbindliche Vorabprüfung aller externen Tools/Solver auf neuere/bessere Versionen vor dem Bau der Docker-Images in `.plans/LONG_TERM_OUTLOOK.md`, `.plans/ROADMAP.md` und `.plans/FUTURE_IMPROVEMENTS.md` verankert.

---

## 3. Arbeitsstand & Worker-Nachweise
- [x] **Pre-Decision Peer Review** — Reviewer: `Claude CLI (model=opus, effort=medium, session_id=f8e99a1c-ac28-4ead-a7b6-e99e9d02af20)` (`RECONSIDER` → vollständig berücksichtigt)
- [x] **WP 1a & 1b (FEM `ccx_pardiso` v2.21 Build + MKL/ARPACK/Threading + `nm`-Guard)**
  - Dateien: `src/FluidForge/Solvers/Fem/CalculixSolverCapabilities.cs`, `src/FluidForge/Solvers/Fem/CalculixSolver.cs`, `scripts/sim-runner.sh`, `tests/FluidForge.Tests/FemSolverCapabilitiesTests.cs`, lokales Binary `/home/leonardo/software/bin/ccx_pardiso` (+ `~/.local/bin/ccx_pardiso`, Runtime-Env `/home/leonardo/miniconda/envs/ccx-mkl`)
  - Worker: `Claude CLI (model=opus, effort=low, session_id=f832040b-6ec2-4a70-89bf-d4988d0ee073)` (Erstlauf + Delta-Nachbesserung) + 3-Zeilen-Fix in `scripts/sim-runner.sh` (`ccx_pardiso` im `doctor`) durch Supervisor
- [x] **WP 2 (OpenFOAM Mixed Precision `SPDP` + Presets + Schemas + Doku + Tests)**
  - Dateien: `src/FluidForge/Solvers/OpenFoam/OpenFoamOptions.cs`, `src/FluidForge/Solvers/OpenFoam/OpenFoamProcessRunner.cs`, `src/FluidForge/Solvers/OpenFoam/OpenFoamSimpleSolver.cs`, `src/FluidForge/Core/Configuration/SimulationPresets.cs`, `schemas/openfoam.schema.json`, `schemas/native-keywords.json`, `docs/config-reference.md`, `docs/physics-presets.md`, `tests/FluidForge.Tests/OpenFoamSolverTests.cs`, `tests/FluidForge.Tests/PresetAndSchemaTests.cs`
  - Worker: `Claude CLI (model=opus, effort=low, session_id=c5d0c39a-4ff3-49ae-9919-bc80671cf13a)` (isoliertes Worktree `/tmp/ff-wt-openfoam-spdp`) + Delta-Nachbesserung `Claude CLI (model=opus, effort=low, session_id=51539a17-c30d-4e74-b1aa-feddd0c46f17)`
- [x] **WP 3 (Phase-8-Docker-Plan Versionscheck)**
  - Dateien: `.plans/LONG_TERM_OUTLOOK.md`, `.plans/ROADMAP.md`, `.plans/FUTURE_IMPROVEMENTS.md` (Supervisor)
- [x] **Verifikation & Cleanup:**
  - `dotnet build FluidForge.sln`: 0 Errors, 0 neue Warnings
  - `--export-schemas`: alle Schemas synchron
  - Schnelle Unit-Tests (14 Testklassen inkl. `FemSolverCapabilitiesTests` mit Live-`ccx_pardiso`-Probe, `FemBucklingAndModalTests`, `OpenFoamSolverTests`, `PresetAndSchemaTests`, `HandbookCoverageTests`, `NativeSettingsTests`, `ArchitectureBoundaryTests`, `ReproducibilityAndResumeTests`): **283/283 Passed, 0 Failed (648 ms)**
  - Schnelle Live-FEM-Benchmarks (`--verify-fem --preset Fem:StaticLinear:Medium`):
    - `Cantilever`: **PASS** (`EquationSolverUsed=Pardiso`, Equilibrium `3.68e-13`, Energy `1.12e-7`, Tip Deflection `-1.06%`)
    - `ThickCylinderLame` (40.260 Gleichungen): **PASS** (`EquationSolverUsed=Pardiso`, Equilibrium `1.85e-8`, Energy `4.18e-8`, `u_r` `-0.22%`, von Mises `-0.93%`); Head-to-Head Solve-Zeit: **PARDISO 6 Threads `0.635 s` vs. System-SPOOLES 1 Thread `2.078 s` (= 3,3× schneller bereits auf kleinem Medium-Netz)**
  - Aufräumen: Temporäres Git-Worktree, `/tmp/ccx-2.21-build`, `/tmp/claude-1000/ccx-build`, `/tmp/ff-verify-pardiso` und alle temporären Hilfsskripte in `/tmp/` entfernt. `~/miniconda/envs/ccx-mkl` & `ccx_pardiso` verifiziert intakt.
- [x] **Post-Implementation & Delta Peer Review** — Reviewer: `Claude CLI (model=opus, effort=medium, session_id=f8e99a1c-ac28-4ead-a7b6-e99e9d02af20)` → **`APPROVE`**

---

## 4. Fehler, Risiken & Erkenntnisse (inkl. nicht-blockierender Reviewer-Hinweise)
- **Runtime-Umgebung von `ccx_pardiso`:** `/home/leonardo/miniconda/envs/ccx-mkl` ist die dauerhafte Shared-Library-Heimat (`-Wl,-rpath`) für MKL/ARPACK und darf **nicht** gelöscht werden, solange `ccx_pardiso` genutzt wird.
- **Folge-Hinweise für den späteren ersten echten SPDP-Build & Phase-8-Docker:**
  1. Vor dem ersten produktiven OpenFOAM-SPDP-Einsatz sollte `OpenFoam_UsedSpdp` idealerweise direkt aus der von `BuildIsolatedBashScript` / `IOpenFoamCommandRunner` beim Solver-Aufruf tatsächlich gesourcten Umgebung übernommen werden (statt erneuter Auswertung von `ResolveEffectiveEnvironment` nach dem Lauf).
  2. Im Phase-8-Docker-Image `binutils` (`nm`) mit einplanen, damit der `nm -D --undefined-only`-Guard für MKL-PARDISO im Container ebenfalls greift.
  3. Optional später ein eigenes `SimulationLog.Info` ergänzen, damit die automatische SPDP→DP-Fallback-Meldung (derzeit `Console.WriteLine`) auch in strukturierte Log-Sinks geht.

---

## 5. Nächste Schritte (Handover)
- Änderungen sind lokal auf Branch `feat/phase7-5-consolidation` bereit zur Durchsicht / zum Commit (nichts gepusht oder committet).
- Wenn später tatsächlich ein OpenFOAM-`SPDP`-Build gewünscht ist, reicht es, OpenFOAM v2506 in `~/software/openfoam-spdp/OpenFOAM-v2506` mit `WM_PRECISION_OPTION=SPDP` zu bauen (oder `OpenFoamSpdpBashrcPath` zu setzen) — FluidForge erkennt ihn in `FastAndDirty` & `Medium` dann automatisch und weist `OpenFoam_UsedSpdp = 1` aus.
