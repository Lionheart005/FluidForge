# Bugs, Gotchas & Findings During Open Two-Fluid Kernel & `SealNoseHeatExchanger`

Collected autonomously during implementation of `.plans/plan_open_two_fluid_kernel.md` (O1–O13) and `.plans/brief_seal_nose_heat_exchanger.md` (2026-12-23 / 2026-12-24).

## 1. Real Bugs / Pitfalls Found & Fixed in This Branch
1. **PicoGK `Voxels.bClosestPointOnSurface` narrow-band limit (O5):**
   - Returns distances clipped to the narrow band (~3 voxels ≈ 1.5 mm at `vox=0.5 mm`). Channels wider than ~3 mm reported `MedianMm ≈ 2.2 mm` instead of `6.0 mm`.
   - **Fix (`fbf3802`):** Replaced with an exact O(N) 3D Euclidean Distance Transform (Felzenszwalb–Huttenlocher) in `TwoFluidShapeDescriptor.cs`.
2. **Medial-axis detector along constant channel axes (O5):**
   - Checking `d >= dPrev && d >= dNext` marked wall-adjacent points along straight tubes as medial axis.
   - **Fix (`fbf3802`):** Require at least one strictly lower neighbour (`d > dPrev || d > dNext`) on the peaking axis.
3. **`BlendNormalized` discontinuity at `t == 0` / `t == 1` (O2):**
   - Returning raw `a`/`b` at clamped blend borders caused a step jump in `|φ|` → gradient spike → solid seam inside O1.
   - **Fix (`c294e33`):** When `_normalize` is active, evaluate `Normalized(_a, p)` / `Normalized(_b, p)` even at `t == 0` / `t == 1`.
4. **`SurfaceReinforcementBuilder.ApplyToSolid` port-sealing bug (O10):**
   - Adding `dOuter ∈ (-MinWallMm, 0]` laid a global skin over bare surfaces and sealed outer ports.
   - **Fix (`12bf875`):** Only add voxels where `h > 1e-4` and `dOuter >= -0.5 * vox`, plus optional `portExclude` predicate; project surface sample points to `dOuter == 0` so narrow Gaussian ribs keep their exact target height instead of decaying (`x = 2·exp(-x²) ≈ 0.85 mm`).
5. **`TwoFluidScreeningSolver` Gauss-Seidel stiffness & `Nu` length scale (O6):**
   - `h = Nu·k/w` missed the `D_h = 2·w` factor for parallel plates (`Nu = 7.54`).
   - `TransverseMixingFactor = 50` made transverse conduction 276× stiffer than `ṁ·cp`, stalling point Gauss-Seidel at `bal ≈ 12%` and giving unphysical `Q > C_min·ΔT_max`.
   - **Fix (`f8ebc4c`):** Switched to exact Jacobi-preconditioned BiCGStab on CSR matrix `A·T = b`, `h = Nu·k/max(2w, dx)`, `TransverseMixingFactor = 10`, and zero-coupling fast path (`if (pairUa.Count == 0)`).
6. **`Thermal:CHTLaminar:*` missing from schema & unverified Re staying `Final` (O7):**
   - **Fix (`d8414f5`):** Added presets to `schemas/simulation.schema.json` and `docs/physics-presets.md`; emit `Cht_ReynoldsUnknown = 1` when laminar Re cannot be computed and downgrade both `Cht_LaminarRegimeExceeded` and `Cht_ReynoldsUnknown` to `Exploration` in `ResultGrading.ForResult`.
7. **`HeatExchangerPartAssembler` dummy boundary zones & `OuterShellThicknessMm` sealing thin `PlaneDisc` ports (O1):**
   - **Fix (`bc04a04`):** Emit `PatchStl` zones for `ExplicitPorts` and project near-boundary points onto `domainSdf == 0` when opening port windows in the outer skin.

## 2. Open Library / FluidForge Quirks (Documented, Not Altered in Upstream)
1. **PicoGK 26.2 `Voxels.CalculateProperties` over-reports thin-walled volume (+30 % observed):**
   - On `p1_box_gyroid` (28×20×20 mm box, 16 mm Gyroid, 1.5 mm wall/shell), `solid.CalculateProperties` returned `10,087 mm³` while exact `MeshMetrics.Measure` on the watertight STL returned `7,762 mm³` (`+30 %`). The sum `solid + hot + cold` via `CalculateProperties` (`13,811 mm³`) exceeded the entire bounding box (`11,200 mm³`).
   - **Impact:** Always use `MeshMetrics.Measure` (STL mesh volume) when reporting final volumes, and keep margins on voxel-based `ThinVolume` checks.
2. **PicoGK 26.2 `Voxels.voxOffset(-0.25f)` at `vox = 0.5 mm` over-erodes narrow channels:**
   - Sub-voxel erosion (`-0.25 mm` at `0.5 mm` voxels) removed ~86 % of a ~1.7 mm wide Gyroid channel (`hot=1757 → erod=242`). Likely voxel-grid quantization. Works cleanly at `vox <= 0.4 mm` or wider gaps.
3. **PicoGK `BoolSubtract` non-manifold pinch edges:**
   - When a curved TPMS sheet meets a flat inner shell face at a single grid vertex (e.g. unshifted 14 mm Gyroid at `vox=0.5 mm`), `Solid` can show ~26 non-manifold pinch edges (`openEdges=0, nonManifoldEdges=26`). Slight phase shift or `vox=0.4 mm` eliminates them cleanly.
4. **Multiplicative normalization cost (`BlendNormalized` × `ApplyNormalized` × O1):**
   - Nesting `BlendNormalized` (7× eval per child) inside `ApplyNormalized` (7×) inside O1 `SignedDistance` (7×) multiplies evaluations by ~340–686× per voxel (`p3_cylinder_cppn`: 214 s build, 27 s screening).
   - **Rule of thumb:** Normalize **once** (only `ApplyNormalized` at the outer level, plain `Blend` inside); dropped `p3` from 214 s → **41 s** (5.2× faster) and screening 27 s → **7.0 s**!
5. **Sharp opposing port-edge transition (`EdgeBlendMm = 1 mm`):**
   - Adjacent hot/cold ports on the same face with `Strength = 2 mm` and `EdgeBlendMm = 1 mm` create `|∇bias| = 4`, triggering thin separator spots (15 leak voxels at `Wall = 1.2 mm`). Using `EdgeBlendMm >= 2 mm` (or physical divider rib between ports) keeps walls clean and leak-free.
6. **O7 `EstimateRegionReynolds` ignores `VolumetricFlowRate` (found in SealNose scaffold review):**
   - `OpenFoamChtPostProcessor.EstimateRegionReynolds` (`OpenFoamChtPostProcessor.cs:650`) requires `region.InletVelocityMs > 0`. Cases using `VolumetricFlowRate` (`flowRateInletVelocity`, like `SealNoseHeatExchanger`) always emit `Cht_ReynoldsUnknown = 1`, downgrading even laminar core winners to `Exploration`. Setting `InletVelocityMs` is NOT a workaround because `OpenFoamChtCaseWriter` switches the BC from `flowRateInletVelocity` to fixed velocity.
   - **Recommended fix:** Add optional `ReynoldsReferenceAreaM2` (or read measured inlet patch area) and compute `Re = rho * (Q / A_ref) * D_h / mu` when `InletVelocityMs <= 0 && VolumetricFlowRate > 0`. Also add `A_min` from `TwoFluidShapeDescriptor` to catch narrow internal feeders.
   - Note for `SealNoseHeatExchanger`: in the Ø40 mm hose stubs, `Re_stub ≈ 9,600` (turbulent!), whereas inside the Ø110 × 200 mm core `Re_core ≈ 200–350` (laminar!). Always report stub turbulence & analytical minor losses separately alongside the laminar core CHT result.
7. **O12 triangle count on Ø110 × 200–290 mm at 0.2 mm:**
   - Full TPMS-like area (~2–3 m²? No, ~0.2–0.3 m²) at 0.2 mm Marching Tetrahedra produces many tens of millions of triangles (>25 M target without QEM). Document actual voxel/decimation choice in `export-manifest.json`.
8. **Environment notes:**
   - Global `python3` in WSL has no `numpy` (use stdlib `math`/`struct` or Blender Python).
   - Non-login `claude-worker.sh` shell lacks `/home/leonardo/.dotnet` on `PATH` (Supervisor runs `dotnet build`/`dotnet test`).
   - Full `FluidForge.Tests` without `--filter` takes >19 min in Debug due to heavy PicoGK/Vascular sweeps.
9. **`OpenFoamChtMesher.WriteSnappyHexMeshDict` hardcodes `addLayers false`:**
   - Even when `AddLayers = true` is configured on `OpenFoamOptions` (e.g. `Thermal:CHTLaminar:StandardFine`), the CHT mesher currently writes `addLayers false` in `snappyHexMeshDict`. Documented as a limitation / deviation in Phase 4 reports.
10. **`SealNoseHeatExchanger` Phase 0 findings (visual inspection + O6 physics check):**
    - `HalfFacePorts` on the 40 mm axial slice split purely axial families (`plates_baseline`, `folded_wave`, `vascular_coral`) along `x = 0`, cutting off channels and collapsing `rec` to `0.000–0.014` (`plates_baseline` `bal = 191 %` at `dx = 2.0 mm` aliasing). Fix: switch slice spec to unbiased `FullFacePorts` (pure counterflow across full disc) → `plates_baseline` jumped to `0.283`, `tpms_hybrid` to `0.306`, all 7 families `bal = 0.00 %`!
    - `PortBias` `12 mm` left stray opposite-fluid islands inside `cppn_organic`, `pattern_sponge`, `voronoi_ribbon`, `folded_wave` stub mouths. Raised to `RangeMm = 25 mm, Strength = 25 mm` (`ApplyNormalized`).
    - Full Ø110×290 mm `plates_baseline` build at `vox = 0.5 mm` with `MinWall = 0.8 mm` ran >360 s (709 % CPU) with empty output dir because (a) `SignedDistance` (7×) × `BlendNormalized` (7×) × `BoundaryNormal` (7×) exploded to billions of evals (fixed by O3b `06ce945`), and (b) `vox = 0.5 mm` with `MinWall = 0.8 mm` triggers the hard wall-resolvability gate after meshing before `CreateDirectory`! Use `vox = 0.4 mm` (or `MinWall >= 1.0 mm` for `vox = 0.5 mm`).
11. **O6 `TwoFluidScreeningSolver` non-physical recovery on severely choked geometries (Phase 1):**
    - Out of 252 Phase 1 variants, 12 connected variants hit extreme pressure drop (>60 Pa) or energy balance error (>5 %); worst case `cppn_organic_s017` reported `HeatRecoveryCold = 18.601` at `dP = 351.07 Pa` (`bal = 0.00 %`!). `folded_wave_s014` reported `dP = 2069.56 Pa, bal = 144.52 %`.
    - **Mitigation:** Always filter O6 screening outputs by `rec ∈ [0, 1] && bal <= 5 % && dP <= 60 Pa` before `DiverseTopK` ranking (applied in `SealNoseExplorer.SelectPhase2Candidates`).
12. **`HeatExchangerPartAssembler.Build` scales poorly on Ø110 mm dense multi-plate slices (`vox = 0.4 mm`):**
    - Even a 40 mm slice of `plates_baseline_s033` (~55 dense plates) ran >600 s with 4.9 GiB RAM and empty output dir because `FloatingStartDetector`, `FluidConnectivityAnalyzer`, and `TwoFluidShapeAnalyzer` run single-threaded on multi-million-triangle meshes before `Directory.CreateDirectory` (line 291).
    - **Workaround:** Use O12 `TwoFluidHiresExporter.ExportSdfSlabbed` (`ExportCandidateSliceStlsFast`) for fast, streaming, multi-threaded watertight STL export directly from the SDF.
13. **OpenFOAM CHT `0/solid/T` missing outer box patches after `splitMeshRegions`:**
    - `OpenFoamCaseGenerator.Generate` calls `OpenFoamChtCaseWriter.WriteCase` *before* `splitMeshRegions` runs, so `0/solid/T` only lists `solid_to_hot`/`solid_to_cold` and crashes `decomposePar -allRegions` with `Cannot find patchField entry for xmin`!
    - **Fix in `SealNoseCfdRunner`:** Re-invoke `OpenFoamChtCaseWriter.WriteCase(caseDir, effective, ...)` right after `OpenFoamChtMesher.Run(...)` finishes (same pattern as `OpenFoamSnappyMesher.cs:217`).
14. **Slice end caps sealed by `OuterShellThicknessMm`:**
    - `SealNoseExplorer.FluidSdfs` applied `dom(p) + shell` on all faces including `z = ±20 mm`, sealing `hot.stl` and `cold.stl` inside a 1.6 mm solid lid so neither fluid exposed `zmin`/`zmax` patches in `OpenFOAM`.
    - **Fix:** Added `openAxialEnds: true` to `FluidSdfs` for axial OpenFOAM slices (shell wraps radial wall only; fluids sit flush at `z = ±20.000 mm`).
15. **Windows `manage_task kill` leaves WSL child processes orphaned:**
    - Cancelling `wsl.exe` tasks killed only the Windows wrapper, leaving Linux `testhost.dll` and `snappyHexMesh` processes burning 14/16 CPU cores and 8.2 GiB RAM!
    - **Rule:** Whenever cancelling a WSL background task, always verify and clean up matching Linux PIDs with `ps aux --sort=-%mem` / `kill -9`.
16. **`SealNoseFemRunner` `OutOfMemoryException` on 381k-tri STL:**
    - `gmsh` with `General.NumThreads = 0` + default verbosity on a 381k-tri STL flooded `RunProcess`'s unbounded `StringBuilder`, aborting `testhost.dll` with OOM.
    - **Fix:** Capped `RunProcess` output to a 64 KB rolling buffer, set `General.Verbosity = 1` + `General.NumThreads = 4`; later replaced `gmsh` (which also segfaulted on 2 degenerate Marching Tetrahedra triangles) with a crash-free direct conforming `C3D8I` hex mesher (`22 s` for all 4 shell modes!).
17. **`chtMultiRegionSimpleFoam` `SIGFPE` divergence on coarse curved-wall CHT meshes:**
    - `vascular_coral_s029` (`716k` cells) and `tpms_hybrid_deep_08` (`609k` cells, `BaseCell = 1.8 mm`, `SurfaceLevel = [1,1]`) both meshed cleanly with **`0` orphan interface faces** and then diverged with `SIGFPE` (exit 136). Root cause candidate: coarse `1.8 mm` hex/snappy cells crossing thin `0.91 mm` twisted curved walls cause high non-orthogonality / skewness without finer `SurfaceLevel ≥ 2`, non-orthogonal correctors, or gentler under-relaxation (`p_rgh`/`U`).
    - `voronoi_ribbon_s011` (`615k` cells) failed at `decomposePar -allRegions` (exit 136, likely non-manifold/empty-region decomposition edge case — investigate in follow-up).

## 3. V1 Postmortem Forensics (Preserved Before Deleting 15 GB `results/SealNoseHeatExchanger/`)
Recorded on 2026-12-24 from `results/SealNoseHeatExchanger/final/export-manifest.json` (`tpms_hybrid_deep_08`, seed 109) before Phase 0 cleanup for V2 rebuild:
- **B1 — Double gradient normalization (CRITICAL):** `PortManifold.BuildFullSpec` applied `TwoFluidPortBias.ApplyNormalized` (`φ / max(|∇φ|, 0.05)`), and `SealNoseSdfs.From` / `TwoFluidFieldBuilder` / `TwoFluidScreeningSolver` divided by `|∇ψ|` a *second* time. Result: channels collapsed to ~0.6–0.9 mm and solid fraction exploded to **66.7 %** (`parts/core.stl = 1,044.16 cm³` vs. `parts/fluid_hot.stl = 241.84 cm³` + `parts/fluid_cold.stl = 279.24 cm³` = `521.08 cm³`; `full.stl = 1,765.34 cm³`).
- **B2 — CHT `SIGFPE` on curved 3D walls (CRITICAL):** Unbounded `Gauss linear` / `linearUpwind` from iter 1, `nNonOrthogonalCorrectors = 1`, aggressive relaxation (`0.3 / 0.7 / 0.95`), and `0.90 mm` surface cells (`BaseCell = 1.8 mm`, `SurfaceLevel = [1,1]`) over `0.91 mm` curved walls caused `SIGFPE` on `tpms_hybrid_deep_08` and `vascular_coral_s029`.
- **B3 — Coarse 0.65 mm STL export masked by SDF renders (CRITICAL):** Final bundle was exported at `VoxelSizeMm = 0.65 mm` (only ~1.4 voxels across a `0.91 mm` wall; `full.stl` still reached `33.05 M` tris / `1.65 GB`, total bundle `96.43 M` tris / `4.82 GB` due to tiny `6.62 mm` TPMS cells). Hero PNGs were rendered via SDF raymarching instead of real STL triangles, hiding jagged faceted lamellae.
- **B4 — Overly tiny TPMS cell scale (HIGH):** `CellSizeMm = 6.62 mm`, `StretchZ = 2.87`, `Twist = -0.75 °/mm` produced high drag (`5.95 Pa` vs. `2.37 Pa` for plates), massive triangle counts, and noisy aesthetics. V2 targets `11–18 mm` cells, `2.2–4.5 mm` channels, `1.0–1.4 mm` walls.
- **B5 — Side-by-side end stubs (`x = ±25 mm`) incompatible with axial lamellae (HIGH):** Forced 50 % cross-flow at end faces and prevented full-part 3D CFD of axial families. V2 switches to axial hot ports + slanted `45°` side cold ports with annular plenums + mandatory full-part 3D CFD.
- **B6 — Weak V1 families (HIGH):** `vascular_coral` (`rec = 0.022`, lumpy center), `folded_wave` (needle-spike star), `voronoi_ribbon` (`rec = 0.071`, 30 mm blobs), `cppn_organic` (choked `Re = 5753`, `EB = 79 %`). Replaced in V2 by 6 evenly-spaced organic/laminar-friendly families.

## 4. V2 Findings Caught During Live Pilot #1 (2026-12-25)
18. **Coincident `solid.stl` + `hot.stl` + `cold.stl` in `snappyHexMesh` breaks `cellZoneInside inside` and stalls snapping for 11 h:**
    - When `solid.stl` (exact geometric complement of `hot.stl` + `cold.stl`, sharing 100 % of internal wall faces at 0.000 mm distance) was added as a 3rd `refinementSurface` alongside `hot.stl` and `cold.stl` (with `ambient` as 4th background region), `snappyHexMesh` spent **11.4 hours** on `detectNearSurfacesSnap` across 3.4 M coincident triangles and assigned `hot = 0 cells`, `solid = 0 cells`, `ambient = 4.40 M cells`, `cold = 1.82 M cells` (caught cleanly by the new K2 B9 `polyMesh/owner` guard!).
    - **Fix:** NEVER pass a coincident `solid.stl` into `snappyHexMesh`. Pass ONLY disjoint `hot.stl` and `cold.stl` (`≥ 1.1 mm` apart everywhere), and let `solid` (`PA12`, `k = 0.23 W/(m·K)`) be the background region (`SurfaceFile = ""`), assigned via `topoSetDict.background` (`boxToCell` minus `hot` minus `cold`).
19. **O12 `TwoFluidHiresExporter.FindZero` corner-snap pinch edges:**
    - Clamping `t` to `[0f, 1f]` allowed exact `f == 0` grid corners to snap multiple incident cube edges to the same vertex coordinate (±1 float32 ULP ≈ 1.9 nm), producing 1–2 non-manifold `count=4` pinch edges on large curved STLs (`openEdges = 0`).
    - **Fix (`d6f7807`):** Clamp `t` strictly inside `[2e-3f, 1f - 2e-3f]` (0.44 µm off grid corners at 0.22 mm voxel) in `FindZero`/`Interpolate` → `0` degenerate triangles, `0` non-manifold pinch edges, `0` open edges by construction.
20. **True root cause of B2 (`chtMultiRegionSimpleFoam` `SIGFPE` exit 136 on curved 3D walls):**
    - Live stack trace on iteration 1 (`DICPreconditioner::calcReciprocalD`) + `checkMesh -allRegions` proved that `snappyHexMesh` produces tiny 1–15 cell disconnected fluid micro-pockets along curved outer walls (e.g. `12` cells in `hot`, `15` cells in `cold` out of `532k` cells = `0.003 %`). Because these wall-only pockets have NO inlet/outlet Dirichlet `p_rgh` patch, their pressure Laplacian diagonal is `D[i] = 0.0` → `1.0 / 0.0` `SIGFPE` on iteration 1!
    - **Live-proven fix (K2b):** Before `splitMeshRegions`, run exact BFS over `constant/polyMesh/{owner, neighbour, boundary, cellZones}` for every fluid region, keeping only cells reachable from both inlet and outlet patches and moving disconnected micro-pockets cleanly to the background `solid` `cellZone`, plus `GAMG` (`GaussSeidel`) for `p_rgh`. On `bio_lamella_ribbon_s025` (1.84 M cells), pruning removed 1,513 dead `hot` cells (0.284 %) and 15 `cold` cells (0.003 %), eliminating `SIGFPE` completely (`1.3 s/iter` on 8 MPI cores, `GAMG` 4–7 iters, `T ∈ [268.15, 293.15] K`).



