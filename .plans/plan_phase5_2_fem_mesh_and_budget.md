# Phase 5.2 Implementation Plan: FEM Budget Scaling, Reconstructed-Part Surface Remeshing & Notch Evaluation

> **Status:** **Ready to start** (optional hardening step between Phase 5.1 and Phase 6, [`ROADMAP.md`](ROADMAP.md)).
> **Origin:** Follow-ups from Phase 5.1 ([`plan_phase5_1_physics_hardening.md`](plan_phase5_1_physics_hardening.md) §6.8) and user review (`Kommentare.txt`, 2026-12-17).
> **Binding Principles:** All Phase 5.1 principles remain strictly in force:
> 1. `VerificationFine` is the production default; anything degraded or uncapped-converged is honestly graded `ResultGrade: "Exploration"`.
> 2. Gates protect physical plausibility and are **never** lowered per project.
> 3. `src/FluidForge/Core/` stays 100% solver-free and LLM-free; new config keys update `schemas/` and `docs/config-reference.md`.
> 4. One atomic local commit per work package on `main` (no `Co-Authored-By`, no push), with reproducible test/benchmark evidence.

---

## 1. Goal & Context

Phase 5.1 hardened the FEM presets, physics gates, SIMP load consistency, and 36-run verification suite (`34/36` pass, `11/12 VerificationFine`, `WindTower` VF `Final`). Three concrete engineering limitations remain before large reconstructed AM parts and budget-constrained geometries run smoothly end-to-end:

1. **Hard abort on `MaxElements`:** Today `GmshFemMesher` immediately rejects any variant whose estimated or meshed element count exceeds `MaxElements` (`FemTooManyElements`), discarding valid geometry instead of scaling cleanly to the finest feasible mesh.
2. **Marching-cubes surface lock-in on PicoGK/SIMP parts:** `TwoTierRing`'s reconstructed STL (1.9 M facets, 650 cm³) cannot be reparametrized by Gmsh, and the ray-parity resample fallback fixes the boundary triangulation to 0.85 mm (`6.49 M` elements even at `Standard` numerics).
3. **Last 2/36 FEM benchmark checks (`PlateWithHole @ VF` +2.39 %, `KirschSmallHole @ Standard` +5.08 %):** Both use `ν = 0` (`σ_zz ≡ 0`, exact 3D = 2D), so their conservative nodal overshoot is C3D10 Gauss-point-to-node extrapolation + 48-segment STL faceting at the curved hole edge.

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

## 3. Recommended Execution Order (for a New Chat)

1. **WP5.2.1** (`ElementBudgetPolicy: ScaleToFit` + `ResultGrading` + tests + schema/docs) — self-contained C# core feature, fast to verify.
2. **WP5.2.2** (PicoGK/SIMP surface remeshing before Gmsh + live `TwoTierRing` FEM validation) — unblocks full AM-topoopt → CalculiX validation.
3. **WP5.2.3** (C3D10 notch stress evaluation / Gauss-point metric + `ν > 0` 3D reference + `--verify-fem` rerun).
4. Update `.plans/ROADMAP.md` and `.plans/FUTURE_IMPROVEMENTS.md` → proceed to **Phase 6** (`plan_control_room_and_agent_harness.md`).

---

## 4. Checklist

- [ ] WP5.2.1: `ElementBudgetPolicy` (`Fail` | `ScaleToFit`), `t_min` floor, `Fem_BudgetCapped` + `ResultGrading`, OpenFOAM `maxGlobalCells` audit, unit tests & schema.
- [ ] WP5.2.2: Deterministic surface remeshing for high-facet/PicoGK STLs with volume/deviation checks; live `TwoTierRing` reconstructed-part CalculiX validation passing equilibrium & energy gates.
- [ ] WP5.2.3: C3D10 notch extrapolation / integration-point evaluation & `ν > 0` 3D hole-plate reference; `--verify-fem` report & `docs/fem-guide.md` updated.
- [ ] Handover: `ROADMAP.md` & `FUTURE_IMPROVEMENTS.md` updated; unit tests green in WSL & Windows.
