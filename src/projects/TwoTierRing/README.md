# TwoTierRing — two-tier ring distributor (Scenario A)

A ring-shaped water distributor (one inlet, 20 outlets on two tiers) with a vascular channel network, printed in
AlSi10Mg (LPBF, stress relieved). Parameters: vascular routing DNA (`project.json`).

## Pipeline

`workflow.json`: CFD **Optimize** (`CfdForward`, `Internal3D:Turbulent:VerificationFine`; objectives pressure drop and
outlet flow imbalance) → **Select** (ParetoSpread, 3) → **TopoOptPrep** (non-design channels, fluid void, zones) →
**Voxel-SIMP** with the Langelaar overhang filter (45°, `Cross5`) → **PicoGK reconstruction** → **CalculiX validation**
(`Fem:StaticLinear:VerificationFine`).

The former reverse-flow stage and objective (flow into one of the 20 outlets) were removed in Phase 5.1: there is no
engineering use case for it in a distributor.

## Load case and its physical origin

| Item | Value | Origin |
|---|---|---|
| Internal design pressure | p = (1.0 MPa + Δp_CFD) · 1.5 = 1.5 MPa + 1.5·10⁻⁶ · `CfdForward_PressureDrop` [Pa] | PN10 system pressure plus the CFD pressure drop of the candidate, safety factor 1.5 (`solvers/fem.json`, `LoadFromMetrics`) |
| Pressure surfaces | all fluid-wetted faces (`fluid_wetted`: faces within 0.4 mm of the exported fluid void) | `TwoTierRingTopoOptPrepTransformer` |
| Port thrust | not restrained by the piping: the unbalanced port areas are reacted by the bolts (conservative) | — |
| Supports | 4 bolt holes fixed | `solvers/fem.json` |
| Installation load | 300 N on the inlet hex (SW22) in −Z | `solvers/fem.json` |
| Self-weight | 9.81 m/s² in −Z | `solvers/fem.json` |
| Structural limits | σ_vM ≤ 160 MPa, displacement ≤ 2 mm | `TwoTierRingFemValidateEvaluator` |

The same zones and loads drive the SIMP step and the CalculiX validation (identical resultants, see
`CrossSolverLoadConsistencyTests`).

## Known limitation: the topology step is an exploration result

The non-design channel walls are 1.8 mm thick; the voxel grid must resolve them with ≥ 2 voxels
(`VoxelSizeMm ≤ 0.9 mm`). Measured at 2 mm: 186 k active voxels, 11.2 GB peak memory, 17 min for 45 iterations.
0.9 mm means about 11 × more voxels (~2 M) and memory beyond 100 GB, far more than the Python voxel solver has on a
workstation. The topology step therefore runs at `VoxelSizeMm: 2.0` with
`VoxelSizeGuard: Warn` (`TopoOpt_VoxelSizeGuardViolated = 1`). The reconstructed part is still validated at
`VerificationFine` with CalculiX, so its stresses are design results for that geometry; the topology itself is not
mesh-converged. Remedy (later work package): a matrix-free/GPU voxel solver or local grid refinement.

## Plausibility run (Phase 5.1, 2026-12-17, 1 iteration × 2 variants)

| Step | Result |
|---|---|
| CFD (`VerificationFine`, 2 variants, 2 h 9 min) | Δp = 73.8 kPa for the selected candidate; flow-distribution CV 32 % |
| Design pressure | 1.5 MPa + 1.5·10⁻⁶ · 73 824 Pa = 1.611 MPa on `fluid_wetted` (= (1.0 MPa + Δp) · 1.5) |
| Voxel-SIMP (2 mm voxels, 17 min, 11.2 GB) | applied force (174.0, 64.4, −149.5) N; reaction = −applied to 2·10⁻⁴ N; volume fraction 0.349; voxel overhang violation 0.16 % |
| Reconstruction | floating starts 5 before / 0 after repair; facet overhang violation 5.15 % |
| CalculiX validation (`Standard`, live via pre-Gmsh QEM surface remesh) | **passed all physics gates**: `1,883,372 → 59,548` facets (`0.062 %` vol error, `0.524 mm` max dev), `303,940` C3D10 elements (`462,802` nodes, `h = 2.114 mm`, `minJac = 0.014`, `P01 = 0.184`, `slivers = 0.019 %`, 45.9 s mesh); `σ_vM = 7.01 MPa` (`SF = 23.54`), `u_max = 0.0018 mm`, equilibrium error `4.01 × 10⁻⁶`, energy error `1.78 × 10⁻⁷` (`IterativeCholesky`, 325.4 s solve) |

**Horizontal SIMP pressure resultant (185 N):** Exact port integration `−p · Σ(A · n)` over the open inlet (`132.24 mm²` along `−X`) and the 20 outlets (10 axial along `−Z`, 10 radial nearly balanced) at `1.611 MPa` yields `(+202.9, 0.0, +110.6) N`. The SIMP pressure component `(+174.0, +64.4, +167.5) N` therefore physically reproduces the unrestrained inlet pressure thrust (`+X`) and the axial outlet thrust (`+Z`). Because `Σ(A · n) ≡ 0` on a closed voxel grid, the `64.4 N` in Y (~10 voxel faces of `4 mm²` ≈ 0.23 % of the wetted area) and the `+57 N` deviation in Z stem specifically from port-opening truncation / `fluid_wetted` masking on the 2-mm grid.

**Surface remeshing of the PicoGK reconstruction (WP5.2.2):** Before WP5.2.2, `reconstructed_solid.stl` (~1.88 M Marching-Cubes facets) failed Gmsh `ClassifySurfaces`/`CreateGeometry` and exploded in the `0.4 h` voxel-resample fallback to 6.49 M tetrahedra (`Standard`) / > 2 M budget (`VerificationFine`). `StlSurfaceRemesher` now decimates over-tessellated STLs deterministically in pure C# (Garland–Heckbert QEM with link-condition, normal-flip, fold-over, and sliver guards, plus Delaunay edge flips and Gauss–Seidel Taubin smoothing) to `0.8 h` (`surface_remeshed.stl`, never modifying the manufacturing STL) with hard watertightness and `±1 %` volume gates. Live `Standard` validation on `Gen1_Var2/reconstructed_solid.stl` completes in 45.9 s meshing + 325.4 s CalculiX PCG with `Fem_UsedSurfaceRemesh = 1`, `Fem_SurfaceRemeshMaxDevMm = 0.524 mm`, `303,940` C3D10 elements (Attempt 1, no budget scaling), `σ_vM = 7.01 MPa` (limit 160 MPa, `SF = 23.54`), `u_max = 0.0018 mm` (limit 2 mm), equilibrium error `4.01 × 10⁻⁶`, and Clapeyron energy error `1.78 × 10⁻⁷`.
