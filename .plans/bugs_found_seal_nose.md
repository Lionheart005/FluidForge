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
6. **O7 local Re estimate (`ṁ·D_h/(μ·A_min)`):**
   - Currently `OpenFoamChtPostProcessor` estimates `Re` from `U_in` and `D_h`. Narrow internal feeders can exceed `Re = 2000` locally even when `U_in` is laminar. Using `A_min` from `TwoFluidShapeDescriptor` is recommended as a follow-up.
7. **O12 triangle count on Ø110 × 200–290 mm at 0.2 mm:**
   - Full TPMS-like area (~2–3 m²? No, ~0.2–0.3 m²) at 0.2 mm Marching Tetrahedra produces many tens of millions of triangles (>25 M target without QEM). Document actual voxel/decimation choice in `export-manifest.json`.
8. **Environment notes:**
   - Global `python3` in WSL has no `numpy` (use stdlib `math`/`struct` or Blender Python).
   - Non-login `claude-worker.sh` shell lacks `/home/leonardo/.dotnet` on `PATH` (Supervisor runs `dotnet build`/`dotnet test`).
   - Full `FluidForge.Tests` without `--filter` takes >19 min in Debug due to heavy PicoGK/Vascular sweeps.
