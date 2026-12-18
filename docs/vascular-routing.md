# Vascular Routing — New Vascular Part in 5 Steps

FluidForge can grow **organic, branched channel networks** (manifolds, cooling channels, distributors) for any 3D build
space: you declare *where the fluid enters and leaves*, *where the part may be* and *what it must avoid*; the general
vascular kernel (`src/FluidForge/Kernels/Vascular/`) builds a smooth, printable tree, the pipeline meshes it with
`snappyHexMesh`, solves it with `simpleFoam`, and BoTorch (qNEHVI) optimizes **pressure drop vs. outlet flow imbalance**.

You never edit the kernel for a new part. The template `src/projects/_TemplateVascular3D/` (a 1-to-6 box cooling
manifold) contains everything else; the `TwoTierRing` showcase (1 inlet, 20 outlets in two tiers) was
built on top of the exact same kernel.

## Step 1 — Create the project

```bash
dotnet run --project src/FluidForge -- --new-project MyManifold --template Vascular3D
```

(Windows: `.\scripts\new-project.ps1 MyManifold -Template Vascular3D`; Control Room: *New project*.)

This copies the template to `src/projects/MyManifold/` and renames classes, namespaces and JSON headers.

## Step 2 — Declare ports (`MyManifoldProblem.cs`)

Each port is a `VascularPort(name, position, inwardTangent, radiusMm, FlowWeight, StraightLeadInMm, FixedBoreMm)`:

- **position** lies on the keep-in surface, **inwardTangent** points into the part (it may be tilted up to 45° against
  the surface normal; the kernel bores the port straight until it has fully entered the build space).
- **FlowWeight** is the flow share (outlets with weight 2 get twice the flow of weight 1; the inlet weight is the sum).
- **StraightLeadInMm** is a straight stub at the port before the channel may bend.
- **FixedBoreMm** > 0 (outlets only): the last millimetres of the channel have exactly the port radius, so every outlet has
  the same opening; the pre-balancing then throttles the channel upstream of this bore. Keep the total outlet area at about the
  inlet area or smaller: wide outlets leave the ports next to the inlet without flow.
- One inlet is the default (`inlet`); several inlets are supported by the kernel (each outlet is fed by its nearest
  inlet), but the OpenFOAM case generator currently expects a single `inlet` patch.

Outlets are exported as patches `outlet_01`, `outlet_02`, … in port order.

## Step 3 — Declare build space and obstacles (`MyManifoldProblem.cs`)

**Keep-in** (where the part, including its wall, must stay) — `ISdfKeepIn`:

| Primitive | Use |
| :--- | :--- |
| `AxisAlignedBoxKeepIn(min, max)` | plates, blocks |
| `OrientedBoxKeepIn(center, halfExtents, VascularFrame3)` | rotated blocks, tilted plates |
| `AnnularRingKeepIn(...)` | rings around a core (inner radius 0 = full cylinder) |
| `SphereKeepIn(center, outerR, innerR)` | spheres and hollow spherical shells |
| `ExtrudedPolygonKeepIn(origin, frame, polygon, wMin, wMax)` | any prismatic outline (L, T, U shapes) — exact, preferred for non-convex outlines |
| `CompositeKeepInSdf(children)` | intersection of keep-ins |
| `UnionKeepInSdf(children)` | union (conservative inside re-entrant corners; prefer `ExtrudedPolygonKeepIn`) |

**Keep-out** (bolts, cables, tool access) — `VascularObstacleSpec(name, ISdfObstacle, requiredClearanceMm)` with
`CylinderObstacleSdf`, `CapsuleObstacleSdf`, `HalfSpaceObstacleSdf`, `OrientedBoxObstacleSdf`, `SphereObstacleSdf`.
Obstacles may touch walls and stand at any angle.

Also set in `BuildSpec`: the **wall law** `WallThicknessEvaluator` (fluid radius → wall thickness) and the
`RoutingUpAxis` / build direction (used by the 45° teardrop profile and by `ObstacleOverpassBias`). Examples of every
primitive in real 3D settings (ports on all faces, oblique ports, hollow sphere, L-shape, tilted rod field) are in
`tests/FluidForge.Tests/VascularScene3D.cs`.

A shape that is not covered can be added **inside the project** by implementing `ISdfKeepIn` / `ISdfObstacle`
(signed distance, positive inside the keep-in / outside the obstacle, plus the gradient).

## Step 4 — Parameters and fluid (`project.json`, `solvers/openfoam.json`)

`project.json` holds the optimizable **DNA** (all continuous, all optional):

| Parameter | Effect |
| :--- | :--- |
| `BranchingAlpha` | transport exponent of the branching tree: low = long shared trunks, high = early splits / direct paths; also decides the tree topology |
| `MurrayExponent`, `BaseChannelScale` | channel radii (Murray's law) and overall size |
| `MinBendRadiusRatio` | preferred bend radius / diameter (soft) |
| `PathBalanceWeight` | lengthens short paths to equalize outlet resistance |
| `HydraulicBalanceGain`, `ResidualThroatTilt` | 1D pre-balancing of the terminal radii (flow uniformity) |
| `ObstacleOverpassBias` | prefer passing obstacles above/below (along `RoutingUpAxis`) |
| `TargetBranchAngleDeg` | soft preference for the junction opening angle (weak effect on the angle itself, but it adds morphological variety) |

Narrow a bound only where the build space physically cannot route it (the box template limits
`MurrayExponent >= 2.3` and `BaseChannelScale <= 1.12` because thick trunks do not fit between its 7 mm pillars).
`OptimizationTargets`: `CrossSectionProfile` (1 = circular, FDM default; 0 = self-supporting 45° teardrop for metal
LPBF), `CrossSectionAspect`, `WallThicknessMm`, `ExportPrintableSolid` (1 = also write `*_printable.stl`),
`AdditivePreBalancing` (1 = default: the 1D pre-balancing adds a smooth end-radius correction to the synthesized
radius profile; 0 = former mode that rebuilds the terminal profiles as one ramp — slightly lower 1D pressure drop,
less uniform outlet flow).

`solvers/openfoam.json`: fluid density / viscosity and the inlet volumetric flow rate. Mesh and solver settings come
from the preset `Internal3D:Turbulent:Medium` (`docs/physics-presets.md`).

## Step 5 — Verify and run

```powershell
dotnet build FluidForge.sln
dotnet run --project src\FluidForge --no-build -- MyManifold --smoke-test   # 6 probes: watertight STLs, every DNA parameter EFFECTIVE
.\scripts\sim.ps1 run -Project MyManifold                                   # OpenFOAM + BoTorch on the server
```

Every design is checked before meshing by the kernel's **hard gates** (keep-in and obstacle clearance, no self
intersection or unintended merge, no sliver gaps, minimum branch radius, taper slope, minimum bend radius, fluid volume);
they appear as constraints `Gate_<Name>` (normalized margin, ≥ 0 passes). Infeasible designs cost well below a second and
no CFD time. The 1D prediction (`PredictedPressureDropPa`, `PredictedFlowImbalanceCv`) is logged for every design. Before meshing, the smallest and
largest channel Reynolds number are logged (also in `results.csv`: `ChannelReynoldsMin` / `ChannelReynoldsMax`), with a
warning when they do not fit the preset (`docs/physics-presets.md`, section 2.1). The 1D calculation assumes water at
10 L/min unless a `VascularFluidProperties` is passed to `VascularEngine.Build`; a warning reports a mismatch with
`solvers/openfoam.json`.

## What the kernel guarantees, and its limits

- Deterministic (bit-identical on the same machine), no exceptions or NaN on 5800+ random 3D problems, measured raw
  feasibility 93–99 % on the reference parts (plan `phase4_3a_vascular_v5_general_3d_engine.md`, sections 9.9–9.10).
- The printable shell always contains fluid + wall (also at junction blends); mesh dust below 1 mm³ is removed.
- Tested limits: port tilt up to 45°, up to 24 outlets; many outlets (≥ 17) in small build spaces reach 88–93 %.
- The 1D pressure drop (`VascularHydraulics1D`) reports the calibrated total-to-total pressure drop (`TotalPressureDropPa`),
  alongside `StaticToTotalPressureDropPa` and `LossBreakdown` (`FrictionPa`, `BendPa`, `JunctionPa`, `ExitDynamicPa`), with
  a smooth laminar–turbulent transition, discretization-independent windowed bend loss, and `JunctionLossScale = 0.5f`
  for smooth filleted bifurcations. Still use CFD for final design decisions.

## Printable Solid & Topology-Optimization Preparation (`Kernels/PicoGk/SolidPart`)

To turn a `VascularTopologyGraph` into a complete manufacturable part or FEA/topology-optimization input without duplicating
voxel boilerplate in every project, compose `PrintableSolidBuilder` / `VascularPartPreset` (`FluidForge.Kernels.PicoGk.SolidPart`):

- **`DirectPrintable`:** Builds the fluid + shell volumes, attaches declarative features (`RingFlangeFeature`, `BoltDomeFeature`,
  `BoltHoleFeature`, `ORingGrooveFeature`, `PortNozzleFeature`, `HexBossFeature`, `PlanarCutFeature`, `InletBoreFeature`, etc.),
  generates 45° self-supporting arches, pillars, and conduit-bridging roofs (`SelfSupportingStructureGenerator`), applies organic
  voxel closing/smoothing, iteratively repairs unsupported local Z-minima (`FloatingStartDetector`), and subtracts the fluid
  volume last so internal passages stay strictly open.
- **`TopologyOptPrep`:** Skips manual supports, exports the protected Non-Design STL (shell + functional interfaces minus fluid)
  and optional Design-Envelope STL, and emits solver-agnostic `BoundaryZoneSpec` records (`FluidForge.Core`) for downstream
  structural analysis or topology optimization.

