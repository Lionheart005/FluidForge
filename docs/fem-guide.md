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

`MaterialLibrary` provides curated isotropic engineering materials (case-insensitive lookup via `Material.Preset` or `Material.Name`; explicit numeric fields override preset values):

| Preset | $E$ (MPa) | $\nu$ | $\rho$ (kg/m³) | $\sigma_y$ (MPa) |
|---|---:|---:|---:|---:|
| `PLA` | 3,500 | 0.36 | 1,240 | 50 |
| `PETG` | 2,100 | 0.38 | 1,270 | 45 |
| `PA12_SLS` | 1,700 | 0.40 | 1,010 | 48 |
| `AlSi10Mg` | 70,000 | 0.33 | 2,670 | 240 |
| `Steel_316L` | 193,000 | 0.30 | 7,990 | 290 |
| `Ti6Al4V` | 114,000 | 0.34 | 4,430 | 880 |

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
