# Design Summary — Iso4401Manifold

## Geometry logic

`Iso4401Manifold` generates a 2-station high-pressure hydraulic valve manifold for two ISO 4401-03-02-0-05 (CETOP 3 / NG6) 4/3 directional valves (`ΔX = 56 mm`, mounting plate at `Z = 68 mm`, thickness `10 mm`, build direction `+Z`). The generator (`Iso4401Layout` + `Iso4401VoxelBuilder`, built on PicoGK `Voxels` and `MultiPatchFluidExporter`) routes all six internal networks (`P`, `T`, `A1`, `B1`, `A2`, `B2`) as 3D Hermite/Bezier splines with a rounded-crest 45° self-supporting teardrop cross-section (`R_crest ≈ 0.18·R`) inside the manifold, transitioning to straight circular 6 mm vertical port bores at the ISO 4401 face and ≥ 12 mm straight circular ISO 1179 lead-in stubs at the external ports (`P_in` G3/8 Ø10 mm at `X = 0`, `T_out` G3/8 Ø10 mm at `X = 130`, `A1/B1/A2/B2` G1/4 Ø7.5 mm at `Y = 0`). Hard keep-outs protect all `F1..F4` M5 threads (Ø5.5 mm × 12 mm, incl. Poka-Yoke offset on `F2`/`F4`), `G` dowel pins (Ø4.0 mm × 6 mm), and four M8 corner mounting bolts (`mount_bolt_0..3`). A built-in `UseDrilledBaseline` mode (and `workflow_baseline.json`) builds the 1:1 conventional 90°-drilled rectangular block with identical interfaces and ports for direct comparison.

## Parameters

| Name | Unit | Min | Max | Physical effect |
| :--- | :--- | ---: | ---: | :--- |
| `SplitXOffset` | mm | -6.0 | 6.0 | Shifts the `P`-gallery bifurcation point along X (0 = midpoint between stations 1 and 2); balances branch lengths and pressure drop between `P1` and `P2`. |
| `SplitYOffset` | mm | -1.5 | 3.0 | Shifts the `P`-gallery bifurcation point along Y (base `Y = 57 mm`, behind the A/B ports); trades bend angle against clearance to rear keep-outs. |
| `SplitZ` | mm | 24.0 | 34.0 | Height of the `P`-gallery bifurcation; controls vertical climb slope and separation from `T` and `A/B` channels. |
| `BendRadiusRatio` | - | 0.7 | 1.4 | Scales Hermite tangent lengths at internal bends; higher values give gentler bends (lower minor loss) when space permits. |
| `InletTangentLength` | mm | 12.0 | 26.0 | Tangent length leaving the external G3/8 ports (`P_in`, `T_out`); controls transition smoothness from the straight lead-in. |
| `OutletTangentLength` | mm | 8.0 | 20.0 | Tangent length approaching the vertical ISO 4401 valve ports (`P`, `T`); softens the entry into the 6 mm machining bore. |
| `BranchDiameterRatio` | - | 0.9 | 1.2 | Scales internal branch diameter relative to Ø7.5 mm (range Ø6.75–Ø9.0 mm, always ≥ 6.5 mm); reduces friction loss at the expense of fluid volume and wall clearance. |
| `GalleryLayerOffsetZ` | mm | 4.0 | 10.0 | Vertical staggering between `P` trunk (`Z = 20 − x`) and `T` collector (`Z = 42 + x`); increases inter-channel separation at crossings. |

## Boundary zones

- **CFD — `SupplyP` (`cfd_opt`, prefix `P_`):** `inlet` (`P_in`, G3/8 Ø10 mm at `(0, 50, 18)`, outward normal `-X`, `VolumetricFlowRate = 0.001 m³/s`), `outlet_1` (`P1`, Ø7.5 mm at `Z = 68`), `outlet_2` (`P2`, Ø7.5 mm at `Z = 68`), `wall` (wetted surfaces). Explicit `FluidSeedPoint = (6, 50, 18)`.
- **CFD — `ReturnT` (`cfd_return_t`, prefix `T_`):** merged `inlet` (`T1 ∪ T2`, Ø7.5 mm caps at `Z = 68`, outward normal `+Z`, combined flow `0.001 m³/s`), `outlet` (`T_out`, G3/8 Ø10 mm at `(130, 31, 42)`), `wall`. Explicit `FluidSeedPoint = (124, 31, 42)`.
- **Structural FEM & SIMP (`zones_manifest.json`):** `mount_bolt_0..3` (`Fixed` M8 corner through-holes, Ø8.5 mm, collar Ø18 mm × 10 mm), `fluid_wetted_hp` (`PatchStl` of `P, A1, B1, A2, B2`), `fluid_wetted_lp` (`PatchStl` of `T`), `valve_pad_1` / `valve_pad_2` (2.5 kN clamping/switching `TotalForce` per NG6 station), `port_p_in` (25 N·m `Moment` via distributing coupling in `solvers/fem.json`; statically equivalent `[0, 0, 2083]` N `TotalForce` at 12 mm lever in `solvers/fem_topopt.json`).
- **Keep-outs (`Iso4401GeometryConstraints`):** `F1..F4` (M5 Ø5.5 mm × 12 mm), `G` (Ø4.0 mm × 6 mm), corner bolt holes and tool access columns (`≥ 3.0 mm` radial clearance to every fluid channel).

## Modeling assumptions

- **Fluid & CFD:** Steady incompressible RANS (`kOmegaSST`, `Internal3D:Turbulent:StandardFine`), ISO VG 32 hydraulic oil at ~60 °C (`ρ = 855 kg/m³`, `μ = 0.010 Pa·s`), `60 L/min` (`0.001 m³/s`). At Ø10 mm `U ≈ 12.7 m/s`, `Re ≈ 10,900`; in each Ø7.5 mm branch `U ≈ 11.3 m/s`, `Re ≈ 7,300`.
- **Material & FEM:** Linear elastic isotropic `Ti6Al4V_LPBF` (`E = 110 GPa`, `ν = 0.34`, `ρ = 4430 kg/m³`, `R_p0.2 = 825 MPa`), `C3D10` quadratic tetrahedra (`Fem:StaticLinear:StandardFine`), self-weight `[0, 0, -9810] mm/s²`, companion modal analysis (`6` modes).
- **Load cases:** `LC_ProofHighPressure` (`52.5 MPa` HP + `1.5×ΔP_P` / `4.5 MPa` LP + `1.5×ΔP_T`, capped conservatively at `54.0 / 5.25 MPa` in `solvers/fem.json` because Level-2 `Evaluate` steps do not forward upstream metrics to `LoadFromMetrics`), `LC_OperatingAndInstall` (`35.0 MPa` HP / `2.0 MPa` LP + allowances, `2.5 kN` per valve pad, `25 N·m` moment on `P_in`).
- **Topology optimization:** `VoxelSimpLangelaar` (`VoxelSizeMm = 1.5`, `VoxelSizeGuard = "Error"`, `TargetVolumeFraction = 0.30`, `MaxOverhangDeg = 45°`, `BuildDirection = [0, 0, 1]`, `WallThicknessMm = 3.5 mm`).

## Known limitations

- **Branch Reynolds number:** At `60 L/min` and `μ = 0.010 Pa·s`, `Re ≈ 7,300` in the Ø7.5 mm branches lies below the `Re ≈ 10,000` wall-function validation band of `Internal3D:Turbulent:StandardFine`.
- **Core workarounds:** (1) `OpenFoamCaseGenerator` ignores `Stages[].InputGeometry` when `SurfacePatches` is set, so `SupplyP` and `ReturnT` run as separate Level-2 steps (`GeneratorName`). (2) `VoxelSimpTopologyOptimizer` rejects `Moment`, requiring `solvers/fem_topopt.json` with an equivalent `TotalForce`. (3) Level-2 `Evaluate` steps do not forward candidate metrics to `LoadFromMetrics`, so `solvers/fem.json` uses conservative fixed pressure-drop allowances (`1.0 MPa` HP / `0.5 MPa` LP) enforced as upstream constraints. (4) `ReturnT` merges `T1` and `T2` into one `inlet` patch, so `ResolveSmallestPortArea` sees the combined equivalent diameter (`10.61 mm` rather than `7.5 mm`).
- **Drilled baseline & consumer channels:** `A1, B1, A2, B2` are included in the structural `fluid_void` and FEM pressure load but are not yet separately simulated in CFD. The drilled baseline geometry is fixed (independent of the 8 routing parameters).
- **Structural scope:** Linear static and modal only (no fatigue, transient water-hammer, thread engagement contact, or residual AM thermal stress).
