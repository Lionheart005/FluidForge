# Structural FEM Guide (CalculiX + Gmsh C3D10)

FluidForge integrates **Gmsh** (3D tetrahedral volume meshing) and **CalculiX (`ccx`)** for linear static structural finite-element analysis (`Solvers/Fem`). It runs standalone or as a stage inside Level-1 multi-stage and Level-2 DAG workflows (`"Solver": "CalculiX"` or alias `"Fem"`).

---

## 1. Consistent Unit System (SI-mm)

All FEM inputs, meshes, CalculiX decks, and outputs follow the **SI-mm** convention:

| Quantity | Unit | Notes |
|---|---|---|
| Length / Coordinates / Displacement | `mm` | Input STLs are automatically rescaled to physical `mm` using `ScaleFactor` and `GeometryResult.MeshUnit`. |
| Force | `N` | Concentrated nodal loads (`*CLOAD`) and total zone forces (`ForceN`). |
| Stress / Young's Modulus / Pressure | `MPa` (`N/mm²`) | `*ELASTIC`, `*DSLOAD` pressure `P`, and `Fem_*VonMises*MPa`. |
| Density (config) | `kg/m³` | Configured in `DensityKgM3`; converted internally to `tonne/mm³ = DensityKgM3 * 1e-12` for `*DENSITY`. |
| Gravity | `mm/s²` | `GravityMmS2` (e.g. `[0, 0, -9810]`); `null` by default for clean analytical benchmarks. |
| Strain Energy / Compliance | `J` | CalculiX `ENER` (`N·mm = mJ`) is converted to Joules (`* 1e-3`). |
| Mass | `kg` | Computed from mesh/CalculiX volume (`mm³`) × `DensityKgM3 * 1e-9`. |

---

## 2. Curated FEM Presets

Three curated presets live in `SimulationPresets` (shorthand `"Fem"` maps to `"Fem:StaticLinear:Standard"`):

| Preset | Element | Target / Min / Max (mm) | Netgen Opt | Clamp Exclusion | Intended Use |
|---|---|---|---|---|---|
| `Fem:StaticLinear:FastConcept` | `C3D4` (Order 1) | `4.0 / 1.5 / 12.0` | `false` | `2.0 × h` | Fast screening & smoke tests |
| `Fem:StaticLinear:Standard` | `C3D10` (Order 2) | `2.5 / 0.8 / 10.0` | `true` | `2.0 × h` | Production optimization (`Auto` calibration, Top-3 verification) |
| `Fem:StaticLinear:VerificationFine` | `C3D10` (Order 2) | `1.5 / 0.5 / 6.0` | `true` | `2.0 × h` | High-accuracy verification & analytical benchmarks (`Manual`, calibration off) |

Per-stage presets can also be set on individual `StageConfigDto` entries via `"Preset": "Fem:StaticLinear:Standard"` in `simulation.json` or `workflow.json`.

---

## 3. Built-in Material Library

`MaterialLibrary` provides curated isotropic **design values**: the minimum over build directions and parameter sets of the cited datasheet, or the specification minimum of the cited standard — never best-case typical values. Process-dependent materials are split by condition, because the difference between e.g. LPBF as-built and stress-relieved AlSi10Mg (205 vs. 165 MPa) or FDM XY and Z (52.5 vs. 33.1 MPa for PLA) is far larger than any discretization error FluidForge verifies against.

Select an entry with `Material.Preset` (case-insensitive). Explicit numeric fields override single values (the deck then records "with user overrides"). **Without a preset, all four properties (`YoungsModulusMPa`, `PoissonsRatio`, `DensityKgM3`, `YieldStrengthMPa`) are required**; a missing one is a `[CONFIG]` error and is never filled in from another material. The deck/report name is `Name ?? Preset ?? "CustomMaterial"`, and every `job.inp` starts with a `** Material: <name> | condition | source` line.

| Preset | Condition | $E$ (MPa) | $\nu$ | $\rho$ (kg/m³) | Design strength (MPa) | Source |
|---|---|---:|---:|---:|---:|---|
| `PLA_FDM_XY` | FDM, in build plane | 3,250 | 0.36 | 1,240 | 52.5 (yield) | Ultimaker PLA TDS v2.00 (2022-04-20), ASTM D3039 |
| `PLA_FDM_Z` | FDM, across layers | 3,071 | 0.36 | 1,240 | 33.1 (break, no yield) | Ultimaker PLA TDS v2.00 |
| `CPE_FDM_XY` | FDM co-polyester (PETG-type), in plane | 1,863 | 0.38 | 1,270 | 45.3 (yield) | Ultimaker CPE TDS v2.00 (2022-04-20), ASTM D3039 |
| `CPE_FDM_Z` | FDM co-polyester, across layers | 1,632 | 0.38 | 1,270 | 18.4 (break, no yield) | Ultimaker CPE TDS v2.00 |
| `PA12_SLS` | SLS as-sintered, min over X/Y/Z | 1,650 | 0.40 | 930 | 42 (Z tensile strength) | EOS PA 2200 Balance MDS (ISO 527) |
| `AlSi10Mg_LPBF_AsBuilt` | LPBF as-built | 68,000 | 0.33 | 2,670 | 205 | Colibrium Additive X Line 2000R AlSi10Mg MDS Rev A (2024-11-12), ASTM E8; min over H/V and 40/60 µm |
| `AlSi10Mg_LPBF_StressRelieved` | LPBF, SR1 (295 °C / 2 h) | 66,000 | 0.33 | 2,670 | 165 | same; meets ASTM F3318 SR1 limits per manufacturer |
| `Steel_316L_Wrought` | wrought, annealed | 193,000 | 0.30 | 8,000 | 170 | ASTM A240 (UNS S31603) specification minimum |
| `Steel_316L_LPBF` | LPBF as manufactured | 193,000 | 0.30 | 7,970 | 450 | EOS StainlessSteel 316L MDS (EOS M 290), lowest listed Rp0.2 (vertical) |
| `Ti6Al4V_Wrought` | wrought, annealed | 113,800 | 0.342 | 4,430 | 828 | ASTM B348 Grade 5 specification minimum |
| `Ti6Al4V_LPBF` | LPBF, heat-treated | 110,000 | 0.34 | 4,430 | 825 | ASTM F2924 specification minimum |

Notes:
- Poisson's ratio of the polymers, density of AlSi10Mg, and $E$ of LPBF 316L are not given in the cited sheets; typical handbook values are used and marked in the `Source` string of the library entry.
- **Polymers:** `YieldStrengthMPa` is a *design strength*. FDM parts are strongly anisotropic (Z strength ≈ 60 % of XY for PLA, ≈ 40 % for CPE). The isotropic solid does **not** model this; use the `_Z` entry whenever the critical stress crosses layer interfaces. SIMP covers stiffness anisotropy only partly via `FdmZStiffnessRatio`.
- **Former names** (`PLA`, `PETG`, `AlSi10Mg`, `Steel_316L`, `Ti6Al4V`) still resolve, with a one-time `[CONFIG] [WARNING]`, to the **conservative** entry of the family (`PLA_FDM_Z`, `CPE_FDM_Z`, `AlSi10Mg_LPBF_StressRelieved`, `Steel_316L_Wrought`, `Ti6Al4V_LPBF`).
- Datasheet values are typical/lower-bound values of one machine and parameter set. For a final design, use the values of your own process qualification as an explicit override.

---

## 4. Meshing, Node Reordering & Quality Gates

1. **Gmsh Remeshing:** `GmshFemMesher` first invokes `ClassifySurfaces{40*Pi/180, 1, 1}; CreateGeometry;` to enable fine remeshing even on coarse primitive STLs, with an automatic fallback to direct `Surface Loop(1)={1}; Volume(1)={1};`.
2. **C3D10 Node Mapping:** Gmsh MSH 2.2 element type `11` stores mid-edge nodes `(9=34, 10=24)`, whereas CalculiX `C3D10` expects `(9=24, 10=34)`. `GmshFemMesher` swaps local nodes 9 and 10 automatically.
3. **Orientation & Jacobian Check:** Every tetrahedron's signed volume is verified. Negative-volume elements are repaired consistently (swapping vertices `1 <-> 2` and corresponding C3D10 mid-edge nodes `4 <-> 6`, `8 <-> 9`). Any remaining degenerate/inverted element (`scaledJacobian <= 0` or `< MinJacobianThreshold`) aborts with `MeshGenerationException("FemInvertedElement")`.
4. **Boundary Zones:** Supports all `BoundaryZoneShape` primitives (`Box`, `Cylinder`, `Ring`, `HalfSpace`, `Plane`, `PatchStl`) against exterior surface nodes and tet faces (`S1..S4`). Any BC referencing an empty zone fails fast with `MeshGenerationException("FemZoneEmpty")`.
5. **Consistent Load Integration:** `TotalForce` on quadratic `C3D10` (T6) faces distributes `0` to corner nodes and `A/3` to each of the 3 mid-edge nodes; on linear `C3D4` (T3) faces it distributes `A/3` to each corner node.
6. **Rigid-Body & NaN Gates:** Non-finite results fail with `FemNonFiniteResult`; displacements exceeding `RigidBodyDisplacementMultiplier × bboxDiagonal` fail with `FemRigidBody`.

---

## 5. Singularity Exclusion & Reported Metrics

Fixed/pinned clamp boundaries introduce artificial mathematical stress singularities. `CalculixResultParser` excludes:
- All nodes in zones with `BoundaryZoneRole.ExcludeFromStressEval`, and
- All nodes within `effectiveClampExclusionRadiusMm` (`ClampExclusionRadiusMm > 0 ? ClampExclusionRadiusMm : ClampExclusionMultiplier * effectiveTargetElementSizeMm`) of any `Fixed` or `Pinned` support node. `Sliding` symmetry planes are **not** excluded.

Reported `PassiveParameters`:
- `Fem_MaxVonMisesMPa` — peak von Mises stress (MPa) outside excluded clamp/singular zones
- `Fem_MaxVonMisesRawMPa` — raw peak von Mises stress (MPa) across all nodes
- `Fem_VonMisesP99MPa` — 99th-percentile von Mises stress (MPa) on non-excluded nodes
- `Fem_MaxDisplacementMm` — maximum nodal displacement magnitude (mm)
- `Fem_ComplianceJ` — total elastic strain energy (J)
- `Fem_MassKg` — structural mass (kg)
- `Fem_MinSafetyFactor` — $\sigma_{\text{yield}} / \max(\sigma_{\text{vM}}, 10^{-6})$
- `MeshCells`, `Fem_Nodes`, `Fem_Elements`, `Fem_MinJacobian`

When `ExportVtu = true` (default), `CalculixVtuWriter` writes a native VTK XML `job.vtu` (`VTK_TETRA` / `VTK_QUADRATIC_TETRA`) containing `Displacement_mm` and `VonMises_MPa` with zero external dependencies.

---

## 6. Analytical Verification Benchmarks

Verified live against CalculiX 2.21 + Gmsh (`tests/FluidForge.Tests/FemAnalyticalVerificationTests.cs`, trait `Category=FemIntegration`):

1. **`CantileverBeam`:** 100 × 10 × 10 mm `AlSi10Mg` cantilever beam (`X=0` Fixed, `X=100` `TotalForce = [0, 0, -100] N`). Tip deflection compared to Timoshenko beam theory $\delta = \frac{FL^3}{3EI} + \frac{FL}{\kappa GA}$ and peak bending stress outside the clamp-exclusion zone compared to $\sigma(x) = \frac{M(x) c}{I}$: **< 2%** (`VerificationFine`) and **< 3%** (`Standard`).
2. **`PressurizedCylinder`:** Thick-walled pressurized cylinder ($r_i = 20\,\text{mm}, r_o = 35\,\text{mm}, H = 40\,\text{mm}$, internal pressure $p_i = 10\,\text{MPa}$ via `*DSLOAD`, quarter-cylinder symmetry with `Sliding` planes on `X=0`, `Y=0`, `Z=0`). Inner-wall von Mises stress compared to **Lamé's thick-wall solution** ($\sigma_\theta(r_i) = p_i\frac{r_o^2+r_i^2}{r_o^2-r_i^2}$, $\sigma_r(r_i) = -p_i$): **< 2%** (`VerificationFine`) and **< 3%** (`Standard`).
