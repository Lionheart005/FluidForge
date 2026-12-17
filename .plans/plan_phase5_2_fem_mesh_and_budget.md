# Phase 5.2 Implementation Plan: Practical FEM Completion (Budget Scaling, Surface Remeshing, Multi-Load Cases, AM Realism & Notch Evaluation)

> **Status:** **Complete (2026-12-17)** — all 5 work packages implemented, Peer-Reviewer approved, live-verified against `gmsh` + `ccx` in WSL, and committed atomically (`e4c95aa`..`17374f3`). Phase 5.3 (`plan_phase5_3_fem_multiphysics_and_solver_speed.md`) is also **Complete**; proceed to **Phase 6** ([`plan_control_room_and_agent_harness.md`](plan_control_room_and_agent_harness.md)).
> **Origin:** Follow-ups from Phase 5.1 ([`plan_phase5_1_physics_hardening.md`](plan_phase5_1_physics_hardening.md) §6.8), user review (`Kommentare.txt`, 2026-12-17), and practical FEM capability audit (2026-12-17).
> **Binding Principles:** All Phase 5.1 principles remain strictly in force:
> 1. `VerificationFine` is the production default; anything degraded or uncapped-converged is honestly graded `ResultGrade: "Exploration"`.
> 2. Gates protect physical plausibility and are **never** lowered per project.
> 3. `src/FluidForge/Core/` stays 100% solver-free and LLM-free; new config keys update `schemas/` and `docs/config-reference.md`.
> 4. One atomic local commit per work package on `main` (no `Co-Authored-By`, no push), with reproducible test/benchmark evidence.

---

## 1. Goal & Context

Phase 5.1 hardened the FEM presets, physics gates, SIMP load consistency, and 36-run verification suite (`34/36` pass, `11/12 VerificationFine`, `WindTower` VF `Final`). Five concrete gaps still limit real-world, day-1 engineering use of static FEM & AM-SIMP:

1. **Hard abort on `MaxElements`:** `GmshFemMesher` discards valid variants when `N > MaxElements` instead of scaling cleanly to the finest feasible mesh.
2. **Marching-cubes surface lock-in on PicoGK/SIMP parts:** `TwoTierRing`'s reconstructed STL (1.9 M facets, 650 cm³) cannot be reparametrized by Gmsh and blows up the resample fallback (`6.49 M` tets).
3. **Last 2/36 FEM benchmark checks (`PlateWithHole @ VF` +2.39 %, `KirschSmallHole @ Standard` +5.08 %):** Conservative C3D10 Gauss-point-to-node extrapolation + 48-segment STL faceting at `ν = 0`.
4. **Single load case & missing everyday load primitives:** Real parts almost always need **multiple load cases** (cross-winds, operating vs. hydrotest pressure, wrench torque; single-load SIMP creates mechanisms that fail under cross-loads!) plus **moments/torque / remote forces** (`*COUPLING, TYPE=DISTRIBUTING`, which also avoids fake clamp singularities at bolt seats) and **centrifugal loads** (`*DLOAD, CENTRIF` for rotors/impellers).
5. **AM / Polymer failure realism:** Today only isotropic elasticity and ductile von Mises stress are evaluated. 3D-printed FDM parts are strongly orthotropic (`*ELASTIC, TYPE=ENGINEERING CONSTANTS`), and brittle polymers / layered prints fail by **maximum principal tensile stress (Rankine)** and **interlayer Z-tensile stress ($\sigma_{zz}$ along build direction)** rather than von Mises alone.

*(Advanced extensions — 1-way CFD→FEM spatial pressure mapping `CfdSurfacePressureField`, linear buckling `*BUCKLE`, modal frequency `*FREQUENCY`, and fast parallel `PaStiX` solver integration — are cleanly scoped in `FUTURE_IMPROVEMENTS.md` §2.5 as Phase 5.3 so Phase 5.2 stays crisp and directly executable.)*

---

## 2. Work Packages

### WP5.2.1 — Controlled Element-Budget Scaling (`ElementBudgetPolicy`)
**Problem**
- `GmshFemMesher.EnsureElementBudget` (`GmshFemMesher.cs:169`) and the post-Gmsh check (`:232`) throw `FemTooManyElements` whenever `N > MaxElements` (2 M for `VerificationFine`, 1 M for `Standard`).
- Silently coarsening individual variants inside an optimization loop would bias the optimizer (apples-to-oranges discretization error) and violate the `VerificationFine` guarantee if unmarked.

**Fix**
1. Add `ElementBudgetPolicy` enum (`Fail` | `ScaleToFit`, default `Fail` for strict preset compliance or opt-in `ScaleToFit` — confirm default during Pre-Decision Review) to `FemOptions` (`src/FluidForge/Solvers/Fem/FemOptions.cs`), `schemas/fem.schema.json`, and `docs/config-reference.md`.
2. In `GmshFemMesher.cs`:
   - When `ElementBudgetPolicy == ScaleToFit` and either the pre-mesh estimate (including the `h/1.5` convergence mesh when `MeshConvergenceCheck == true`) or the actual Gmsh mesh exceeds `MaxElements`:
     - Compute $h_{\text{fit}} = h \cdot (N / (0.9 \cdot N_{\max}))^{1/3}$ (with at most 1–2 bounded retries if curvature refinement pushed actual $N$ over `MaxElements`).
     - **Hard physical floor:** If $h_{\text{fit}} > t_{\min}$ (fewer than `1.0` element through the minimum wall thickness, e.g. thin aircraft wing shells), still fail fast with `FemTooManyElements` and the shell-element hint — never produce an unphysical sub-1-element-thick mesh.
     - Log clearly: `[MESH] Scaled FEM target size h = X -> Y mm to fit MaxElements = N_max (Fem_BudgetCapped = 1)`.
     - Publish `Fem_BudgetCapped = 1` (else `0`) and `Fem_BudgetScaleFactor = h_fit / h_preset` in mesh metrics.
3. In `ResultGrading.cs` (`src/FluidForge/Core/Configuration/ResultGrading.cs`):
   - Treat `Fem_BudgetCapped >= 0.5f` analogously to `Fem_AbsoluteSizingOverride`: grade as **`Exploration`** unless the WP2.5 mesh-convergence check (`Fem_MeshConverged >= 0.5f`) proves that the capped mesh is still converged.
4. **Optimization-loop consistency:** Document (and optionally emit a warning when `Fem_BudgetCapped == 1` triggers mid-loop) that for multi-variant optimization runs where the base design already hits `MaxElements`, a consistent run-level scaling should be used so all variants share the same discretization fidelity.
5. **OpenFOAM parity audit (lightweight):** Check `OpenFoamOptions.MaxGlobalCells` vs. `snappyHexMesh` behavior and document clearly in `docs/physics-presets.md` / `docs/config-reference.md` (flagging when `snappyHexMesh` hits `maxGlobalCells` instead of silently leaving unrefined regions).

**Acceptance**
- Unit tests in `tests/FluidForge.Tests/FemHardeningTests.cs` and `ResultGradingTests`:
  - `Fail` mode rejects `N > MaxElements` identically to Phase 5.1.
  - `ScaleToFit` rescales $h$ to fit $\le N_{\max}$, sets `Fem_BudgetCapped = 1`, and still rejects thin shells where $h_{\text{fit}} > t_{\min}$.
  - `ResultGrading.ForResult` returns `Exploration` when `Fem_BudgetCapped = 1` and `Fem_MeshConverged = 0`, and `Final` when `Fem_MeshConverged = 1` (with zero other exploration reasons).
- Schemas regenerated and `PresetAndSchemaTests` green.

---

### WP5.2.2 — Surface Remeshing of PicoGK / SIMP Reconstructed Parts before Gmsh
**Problem**
- Reconstructed marching-cubes STLs from PicoGK (e.g. `TwoTierRing` `reconstructed_solid.stl`: 1.9 M facets, 650 cm³) fail Gmsh's `ClassifySurfaces` / `CreateGeometry` ("Wrong topology of boundary mesh").
- The current ray-parity resample fallback meshes at `0.4 × h` (0.85 mm) as a discrete surface kept 1:1 by Gmsh → `6.49 M` tets even at `Standard` numerics.

**Fix**
1. Evaluate and select the cleanest deterministic, zero-external-bloat surface remeshing path during Pre-Decision Review:
   - **Option A (preferred if available/lightweight):** Isotropic surface remeshing / QEM decimation to target edge length `~0.8 × h` (e.g. via Python `pyfqmr` / `trimesh` / `mmgs` in the existing opt-py environment, or pure-C# QEM/edge-collapse + Laplacian smoothing preserving sharp features and watertightness).
   - **Option B:** Export a FEM-targeted voxel resolution from PicoGK (`SimpReconstructionTransformer`) + clean isotropic remeshing, keeping the high-res STL for manufacturing export (`geometry.reconstructed`) and the remeshed watertight surface for FEM (`GmshFemMesher`).
2. Integrate into `GmshFemMesher` fallback path (only when direct Gmsh meshing of high-facet/marching-cubes STLs fails or facet count vastly exceeds target `h` surface area) with strict geometry preservation checks:
   - Watertight & manifold check,
   - Volume preservation within `±1 %`,
   - Hausdorff / max surface deviation check (logged as `Fem_SurfaceRemeshMaxDevMm` and `Fem_UsedSurfaceRemesh = 1`).
3. Live-verify on `TwoTierRing`'s `reconstructed_solid.stl` (at `Standard` and/or with WP5.2.1 `ScaleToFit` at `VerificationFine`): confirm Gmsh meshes cleanly within `MaxElements` and CalculiX solves with passing equilibrium & energy gates!

**Acceptance**
- Synthetic marching-cubes / high-facet STL unit & integration test: volume preserved within 1 %, watertight, Gmsh produces element count consistent with target `h` (not locked to input facet size).
- Live `TwoTierRing` reconstructed-part FEM validation completes and passes equilibrium & energy gates (recorded in `src/projects/TwoTierRing/README.md`).

---

### WP5.2.3 — C3D10 Notch Stress Evaluation & 3D `ν > 0` Hole-Plate Reference
**Problem**
- 34/36 `--verify-fem` checks pass; the only 2 failures are `PlateWithHole @ VerificationFine` (`+2.39 %` nodal peak vs. 2 % tol; mid-plane hole edge `+1.82 %`) and `KirschSmallHole @ Standard` (`+5.08 %` nodal peak vs. 5 % tol; hole edge `+1.25 %`).
- Both use `ν = 0` (`Steel_nu0`), so `σ_zz ≡ 0` everywhere and exact 3D = 2D. The overshoot comes from CalculiX's C3D10 Gauss-point-to-node stress extrapolation at the curved hole-face edge (plus 48-segment STL faceting).

**Fix**
1. Investigate CalculiX `*EL PRINT, ELSET=EALL` `S` (integration-point stresses) vs. nodal `.frd` extrapolation in `CalculixResultParser.cs`:
   - Report integration-point peak (`Fem_MaxVonMisesIpMPa`) alongside conservative nodal peak (`Fem_MaxVonMisesMPa`) — keeping nodal peak as the conservative default for safety factors unless reviewer consensus prefers superconvergent recovery.
   - Check whether increasing hole-arc discretization in `BenchmarkGeometry.QuarterPlateWithHole` (e.g. smooth analytical curve / finer angular segments on the hole arc without changing `h`) eliminates the 48-segment STL faceting contribution cleanly.
2. Add an optional 3D `ν = 0.3` finite-thickness hole-plate reference benchmark (Sternberg & Sadowsky 1949 / Folias & Wang 1990) to `FemBenchmarkSuite.cs` so 3D triaxiality is also covered explicitly.
3. Re-run `--verify-fem`, update `docs/verification/fem-verification-report.json` and `docs/fem-guide.md` §6.

**Acceptance**
- Full `--verify-fem` report updated with honest, untuned numbers (targeting 36/36 pass or clearly documented physical reason).
- Full unit test suite green in WSL and Windows.

---

### WP5.2.4 — Multiple Load Cases (`LoadCases[]`), Distributing Coupling (Torque/RemoteForce) & Centrifugal Loads
**Problem**
- `FemOptions` currently supports only one flat `BoundaryConditions[]` list (one `*STEP`). Checking operating vs. hydrotest pressure, ±X/±Y wind directions, or wrench torque requires duplicating entire stages and re-meshing every time; single-load SIMP produces designs vulnerable to cross-loads.
- No way to apply **torque / bending moments** (`MomentNm`), **eccentric/remote loads** (or singularity-free bolt-seat couplings via `*COUPLING, TYPE=DISTRIBUTING`), or **centrifugal body loads** (`*DLOAD, CENTRIF` for impellers/rotors).

**Fix**
1. **Multi-load-case support (`LoadCases[]`):**
   - Add optional `List<FemLoadCaseSpec>? LoadCases` (`Name`, `Weight` for SIMP, `BoundaryConditions[]`, optional `GravityMmS2`, optional `Centrifugal`) to `FemOptions` (100 % backward-compatible: if `LoadCases` is null/empty, treat top-level `BoundaryConditions` + `GravityMmS2` as a single load case).
   - **CalculiX (`CalculixDeckGenerator.cs`, `CalculixResultParser.cs`, `CalculixSolver.cs`):** Mesh **once**, emit one `*STEP` (`*STATIC`) per load case (`*BOUNDARY, OP=NEW`, `*CLOAD, OP=NEW`, `*DSLOAD, OP=NEW`, `*DLOAD, OP=NEW`), check equilibrium & energy gates for **every** load case, and report both per-case metrics (`Fem_LC_<Name>_MaxVonMisesMPa`, etc.) and worst-case envelopes (`Fem_MaxVonMisesMPa`, `Fem_MinSafetyFactor`, `Fem_MaxDisplacementMm`, `Fem_GoverningLoadCase`).
   - **SIMP (`voxel_simp_langelaar.py` + `VoxelSimpTopologyOptimizer.cs`):** Support multiple load cases sharing the same assembled/factorized stiffness matrix $K(\xi)$, minimizing weighted compliance $\sum_k w_k f_k^T u_k$ with exact summed adjoint sensitivity.
2. **Distributing Coupling (`Moment` / `RemoteForce`):**
   - Add `FemBoundaryConditionType.Moment` (`MomentNm[3]`, optional `ReferencePointMm[3]`, default zone centroid) and `FemBoundaryConditionType.RemoteForce` (`ForceN[3]`, `ReferencePointMm[3]`).
   - Emit CalculiX `*NODE` (reference node) + `*SURFACE` (zone faces) + `*COUPLING, REF NODE=..., SURFACE=..., TYPE=DISTRIBUTING` + `*DISTRIBUTING` + `*CLOAD` (DOFs 1–3 for force, 4–6 for moment). Include applied moments/remote forces in the equilibrium gate (`ΣM` / `ΣF`).
3. **Centrifugal Body Load (`Centrifugal`):**
   - Add optional `FemCentrifugalSpec` (`Rpm`, `AxisOriginMm[3]`, `AxisDirection[3]`) emitting `*DLOAD` `EALL, CENTRIF, ω², x1, y1, z1, x2, y2, z2` (with $\omega = 2\pi \cdot \text{RPM}/60$ in rad/s, consistent with SI-mm tonne/mm³ → N/mm³!). Include exact centrifugal resultant in equilibrium gate.
4. Update `schemas/fem.schema.json`, `docs/fem-guide.md`, and `docs/config-reference.md`.

**Acceptance**
- Analytical verification tests (`FemIntegration`):
  - Cantilever under pure tip **moment** $M$ (`Moment` via distributing coupling): tip deflection $u = M L^2 / (2 E I)$ and bending stress $\sigma = M c / I$ within ≤ 2 % at `VerificationFine`.
  - Rotating solid disk / ring (`Centrifugal`): radial & hoop stress vs. Timoshenko analytical rotating-disk formula within ≤ 2 % at `VerificationFine`.
  - 2-load-case cantilever (+Z and +Y) produces exact envelope metrics and equilibrium pass for both cases on a single mesh.
  - Multi-load SIMP Python unit test: finite-difference adjoint check (`< 1e-6`) and symmetric 2-load design.

---

### WP5.2.5 — AM Material Realism: Orthotropic FDM Elasticity & Principal / Interlayer Stress Metrics
**Problem**
- `FemMaterialModel.OrthotropicFdm` exists in `FemOptions.cs:21` but is ignored by `CalculixDeckGenerator` (always emits isotropic `*ELASTIC`).
- Only ductile von Mises stress is reported, missing tensile brittle failure (Rankine maximum principal stress $\sigma_1$) and interlayer delamination ($\sigma_{\text{build}}$ along the print build axis $Z$) for FDM polymers and anisotropic LPBF parts.

**Fix**
1. **Orthotropic elasticity (`OrthotropicFdm`):**
   - Extend `FemMaterialOptions` / `MaterialLibrary` with optional orthotropic constants (`YoungsModulusZMPa`, `ShearModulusXZMPa`, `PoissonsRatioXZ`, `BuildDirection[3]` default `[0,0,1]`, `YieldStrengthZMPa`) — keeping full backward compatibility for isotropic materials.
   - When `Model == OrthotropicFdm`, emit CalculiX `*ELASTIC, TYPE=ENGINEERING CONSTANTS` (9 constants: $E_1, E_2, E_3, \nu_{12}, \nu_{13}, \nu_{23}, G_{12}, G_{13}, G_{23}$) + `*ORIENTATION` aligned with `BuildDirection` (validated for thermodynamic positive-definiteness!).
2. **Principal & Interlayer Stress Metrics (`CalculixResultParser.cs`, `CalculixVtuWriter.cs`):**
   - Compute exact 3×3 symmetric stress-tensor eigenvalues at every node (from the 6 stress components already parsed from `.frd`!) to report:
     - `Fem_MaxPrincipalStressMPa` (maximum tensile $\sigma_1$, Rankine criterion for brittle polymers/ceramics),
     - `Fem_MinPrincipalStressMPa` (maximum compressive $\sigma_3$),
     - `Fem_MaxBuildDirStressMPa` ($\sigma_{nn} = \mathbf{b}^T \boldsymbol{\sigma} \mathbf{b}$ along `BuildDirection`, plus `Fem_MinInterlayerSafetyFactor` when `YieldStrengthZMPa` is set).
   - Export `MaxPrincipal_MPa` and `BuildDirStress_MPa` into `job.vtu` alongside `VonMises_MPa`.
3. Update `schemas/fem.schema.json`, `docs/fem-guide.md`, and `docs/config-reference.md`.

**Acceptance**
- Unit tests: 3×3 principal-stress eigenvalue accuracy (hydrostatic, uniaxial, pure shear, rotated tensor), positive-definiteness validation for orthotropic constants, deck generation with `*ELASTIC, TYPE=ENGINEERING CONSTANTS` + `*ORIENTATION`.
- Live CalculiX test (`FemIntegration`): orthotropic bar pulled along XY vs. Z reproduces $E_{xy}$ vs. $E_z$ deflection within 1 % and exact $\sigma_{\text{build}}$ = applied tensile stress.

---

## 3. Recommended Execution Order (for a New Chat)

1. **WP5.2.1** (`ElementBudgetPolicy: ScaleToFit` + `ResultGrading` + OpenFOAM `maxGlobalCells` audit) — self-contained core feature, fast to verify.
2. **WP5.2.4** (Multi-load cases `LoadCases[]` in CalculiX & SIMP + `Moment`/`RemoteForce` distributing coupling + `Centrifugal`) — highest practical day-1 engineering impact.
3. **WP5.2.5** (`OrthotropicFdm` engineering constants + `MaxPrincipal` & `BuildDirStress` metrics + `.vtu`) — small, clean, immediately valuable for 3D-printed parts.
4. **WP5.2.2** (PicoGK/SIMP surface remeshing before Gmsh + live `TwoTierRing` FEM validation) — unblocks full AM-topoopt → CalculiX validation.
5. **WP5.2.3** (C3D10 notch stress evaluation / Gauss-point metric + `ν > 0` 3D reference + `--verify-fem` rerun).
6. Update `.plans/ROADMAP.md` and `.plans/FUTURE_IMPROVEMENTS.md` → proceed to **Phase 6** (`plan_control_room_and_agent_harness.md`).

---

## 4. Checklist

- [x] WP5.2.1: `ElementBudgetPolicy` (`Fail` | `ScaleToFit`, default `ScaleToFit`), `t_min` floor, `Fem_BudgetCapped` + `ResultGrading` (prefix-scoped), OpenFOAM `maxGlobalCells` audit (`Mesh_BudgetCapped`), unit tests & schema. *(Done & Reviewer `APPROVE`)*
- [x] WP5.2.2: Deterministic pure-C# QEM surface remeshing (`StlSurfaceRemesher`) for high-facet/PicoGK STLs with watertight/volume/deviation checks + `FemZoneMatcher.PatchStlIndex` spatial grid; live `TwoTierRing` reconstructed-part CalculiX validation (`1.88 M -> 59.5 k` facets, `0.062%` vol err, `303.9 k` C3D10 tets in `45.9 s`, eq `4.01e-6`, en `1.78e-7`). *(Done & Reviewer `APPROVE`)*
- [x] WP5.2.3: C3D10 notch extrapolation / integration-point evaluation (`OutputIntegrationPointStress` -> `Fem_MaxVonMisesIpMPa`, `-0.95%` / `-1.78%` at VF) & `ν = 0.3` 3D hole-plate reference (`PlateWithHole3D`, 3/3 PASS, `+0.79%` VF); pre-remesh threshold raised to `100,000`; `--verify-fem` report & `docs/fem-guide.md` updated. *(Done & Reviewer `APPROVE`)*
- [x] WP5.2.4: Multi-load-case `LoadCases[]` (single-mesh CalculiX multi-`*STEP` envelope + multi-load SIMP, FD adjoint `6.65e-11`), `Moment` / `RemoteForce` (`*COUPLING, TYPE=DISTRIBUTING` `1, 6`, cantilever moment `-0.58%` u / `-0.00%` σ), `Centrifugal` (`*DLOAD, CENTRIF`, rotating disk `+0.06%`/`-0.02%` vs Timoshenko), analytical benchmarks & tests. *(Done & Reviewer `APPROVE`)*
- [x] WP5.2.5: `OrthotropicFdm` (`*ELASTIC, TYPE=ENGINEERING CONSTANTS` + `*ORIENTATION`), `Fem_MaxPrincipalStressMPa` / `Fem_MinPrincipalStressMPa` / `Fem_MaxBuildDirStressMPa` / `Fem_MinInterlayerSafetyFactor` + `.vtu` export & live CalculiX tests (`0.0001–0.0002%` err). *(Done & Reviewer `APPROVE`)*
- [x] Handover: `ROADMAP.md` & `FUTURE_IMPROVEMENTS.md` updated; `1625/1625` C# unit tests + `25/25` Python `test_voxel_simp.py` green in WSL, Windows .NET 9 Release build 0 errors.
