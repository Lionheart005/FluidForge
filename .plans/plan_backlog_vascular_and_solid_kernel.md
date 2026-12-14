# Detailed Implementation Plan: Vascular Geometry, 1D Hydraulic Calibration & Reusable Solid-Part Kernel

> **Scope:** Implements [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) Items **1.1** and **1.2**, and adds a reusable **PicoGK Printable-Solid Kernel (`Kernels/PicoGk/SolidPart/`)** so projects can assemble self-supporting, 3D-printable solid housings, functional features, and downstream FEM/SIMP zones via clean kernel presets instead of re-implementing hundreds of lines of voxel logic per project.  
> **Milestone Position:** Wave 1 (Post-Release Hardening & Geometry Foundations) — Item **1.1** should be completed before OpenFOAM boundary-layer tuning ([`plan_backlog_openfoam_and_storage.md`](plan_backlog_openfoam_and_storage.md), Item 3.1), and the Solid-Part Kernel feeds directly into the Modular Pipeline ([`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md)) and FEM / Topology Optimization ([`plan_fem_and_topology_optimization.md`](plan_fem_and_topology_optimization.md)).  
> **Implementation Status:** **Implemented & locally verified** (`9d3cf2a`, `836d9e0`, `9cdc654`; unit & PicoGK tests green). **Linux server CFD validation (Item 1.2.A OpenFOAM reference cross-check) is UNTESTED / pending** — `BIC_12` was shut down in the university lab during student use; server runs are postponed until evening when a free Linux host is available (see [`wave1_execution_status.md`](wave1_execution_status.md)).

---

## 1. Item 1.1 — Thick-Branch Junction Seam Defect

### 1.1 Problem Diagnosis
In [`src/FluidForge/Kernels/PicoGk/InternalFlow/VascularVoxelBuilder.cs`](../src/FluidForge/Kernels/PicoGk/InternalFlow/VascularVoxelBuilder.cs) (`BuildVoxels`, lines 106–182, and `BuildEdgeSweepData`, lines 526–583):
- Each edge is swept once with a double-reflection rotation-minimizing frame (RMF) and terminated by a flat end-cap plane perpendicular to the edge tangent at the exact junction center `node.Position`.
- An inscribed spherical seam core (`ComputeInscribedSeamCoreRadius`, lines 136–159) is then unioned at `node.Position`, followed by localized morphological closing (`ApplySmoothJunctionBlend`, lines 208–238).
- When two or more **thick branches** meet at an **acute angle** (e.g., $\theta < 60^\circ$) or with a steep Murray radius jump, the flat RMF end-cap plane of a thicker branch terminates abruptly at the junction center while its cross-section extends laterally beyond the inscribed core sphere of radius $r_{\text{core}}$. This leaves a visible geometric step/seam exposing the sphere surface underneath. Even though the STL stays watertight, the sharp step causes local prism-layer collapse in `snappyHexMesh`.

### 1.2 Target Design
Eliminate flat end-cap step discontinuities at junction nodes without enlarging the fluid channel outside its intended envelope or breaching clearance/wall-thickness limits:

1. **Tapered / Hemispherical Junction Over-Sweep (`BuildEdgeSweepData` & `ConstructSweptEdgeVoxels`):**
   - At any edge endpoint whose incident node has `node.Kind == VascularNodeKind.Junction` (never at `Inlet` or `Outlet` ports, which already have cylindrical overhangs):
     - Compute an adaptive junction extension length $L_{\text{ext}} = \min(0.65 \cdot r_{\text{end}},\, 0.85 \cdot r_{\text{core}},\, L_{\text{edge}} \cdot 0.35)$ along the incoming unit tangent (past `node.Position` into the junction core).
     - Append 3–5 ring samples over $[0, L_{\text{ext}}]$ following an elliptical/cosine hemispherical cap profile:
       $$r(s) = r_{\text{end}} \cdot \sqrt{\max\!\left(0.05^2,\; 1 - \left(\frac{s}{L_{\text{ext}}}\right)^2\right)}$$
       while fading the cross-section shape smoothly to circular (`fade -> 0`) so teardrop roofs blend isotropically into the junction core without creating downward-facing overhangs inside the hub.
     - Keep `BuildLocalStubSweepData` (lines 585–620, used by `BuildLocalJunctionBlend`) using the **exact same** junction-cap helper so the local fillet mask sees the identical capped stub geometry as the full sweep.
2. **Core Sphere Sizing Audit (`ComputeInscribedSeamCoreRadius`):**
   - Verify that `rCore` is strictly bounded so it never protrudes outside the smooth hull of the largest incident branch, while still sealing the center of asymmetric Murray bifurcations (e.g., $r_{\text{parent}} = 10\,\text{mm}$ splitting into $r_1 = 8\,\text{mm}, r_2 = 5\,\text{mm}$).
   - Ensure the shell (`IncludeWallOffset == true`) applies the identical hemispherical extension with `r_shell = r_fluid + EvaluateWallThickness(r_fluid)` and continues to satisfy the wall-containment guarantee in `ApplySmoothJunctionBlend`.
3. **Configuration Compatibility:**
   - Add an internal/optional option on `VascularVoxelBuildOptions`: `bool EnableTaperedJunctionCaps = true` (default `true`; allows exact A/B comparison in unit tests against the legacy flat-cap behavior without touching `simulation.json`).

### 1.3 Work Packages & Files
- [x] **1.1.A — Helper Extraction:** Add `AppendJunctionHemisphereCap(...)` in [`VascularVoxelBuilder.cs`](../src/FluidForge/Kernels/PicoGk/InternalFlow/VascularVoxelBuilder.cs) and wire it into both `BuildEdgeSweepData` and `BuildLocalStubSweepData` (only at `VascularNodeKind.Junction` endpoints). *(Commit `9d3cf2a`)*
- [x] **1.1.B — Shell Wall-Containment Verification:** Verify `BuildShellVoxels` minus `BuildFluidVoxels` maintains minimum wall thickness everywhere around acute thick junctions (exact normal-offset shell cap; `leak=0.0000mm³`, `minWallBreach=0.0000mm³`). *(Commit `9d3cf2a`)*
- [x] **1.1.C — Geometric Smoothness & Regression Tests:** Added `tests/FluidForge.Tests/VascularJunctionSeamTests.cs` (30°/45°/60°, Circular & SmoothTeardrop45; FULL sharp>35° dropped to `0.00%`). *(Commit `9d3cf2a`)*
  - Synthetic thick-branch acute Y-junction ($30^\circ$, $45^\circ$, $60^\circ$, branch radii 6–10 mm, asymmetric Murray radii):
    1. Mesh is watertight (zero open boundary edges, single connected fluid component).
    2. Local dihedral-angle / surface-normal step metric near `node.Position` drops significantly compared to `EnableTaperedJunctionCaps = false`.
    3. Wall thickness (`shell - fluid`) meets `spec.EvaluateWallThickness(r)` tolerance at the junction.
    4. Port planes (`Inlet`/`Outlet`) remain 100% untouched and planar.

---

## 2. Item 1.2 — 1D Hydraulic Network $\Delta P$ Calibration

### 2.1 Problem Diagnosis
In [`src/FluidForge/Kernels/Vascular/VascularHydraulics1D.cs`](../src/FluidForge/Kernels/Vascular/VascularHydraulics1D.cs), the 1D Picard nodal solver currently overpredicts absolute $\Delta P$ on branched 3D trees by roughly ~2× compared to 3D RANS OpenFOAM (`VerificationFine`). Inspection of `SolveCore` (lines 161–258), `BuildEdgeData` (lines 267–310), `EvaluateEdgeResistance` (lines 312–325), and `AccumulateJunctionResistances` (lines 331–355) reveals **four distinct physical suspects** that must be separated rather than hidden behind a single arbitrary fudge factor:

1. **Static vs. Total Pressure Mismatch at Outlets (`rExit`, line 209):**
   - `SolveCore` sets `pNode[outlet] = 0` and adds `rExit = 0.5 * rho * |Q| / A_out^2` to terminal edges. That makes `pNode[inlet]` equal to $p_{\text{tot,in}} - p_{\text{stat,out}}$ (including exit dynamic pressure $\frac{1}{2}\rho v_{\text{out}}^2$).
   - By contrast, [`OpenFoamPostProcessor.cs`](../src/FluidForge/Solvers/OpenFoam/OpenFoamPostProcessor.cs) (lines 263–288) reports `PressureDrop` as **mass-flux weighted total pressure drop** $\Delta p_{\text{tot}} = p_{\text{tot,in}} - p_{\text{tot,out}}$ (excluding exit dynamic pressure, plus reporting `PressureDropStatic` separately).
   - If the inlet and outlet velocities are high, counting $\frac{1}{2}\rho v_{\text{out}}^2$ as a dissipative loss inflates $\Delta P$ directly!
2. **Idelchik Sharp-Edge Junction Loss (`AccumulateJunctionResistances`, line 352):**
   - Uses $\Delta p_{\text{junc}} = K_j \cdot \frac{1}{2}\rho \|\mathbf{v}_{\text{in}} - \mathbf{v}_{\text{out}}\|^2$ with default `JunctionLossScale = 1.0`.
   - That formula models a **sharp-edged abrupt tee/manifold**. FluidForge's vascular trees have **variational $C^2$ spline tangents** and **morphological smooth-blend junction fillets**, whose effective bifurcation loss coefficient in literature (Idelchik / Miller) is typically $0.35\text{–}0.65\times$ the sharp-edge value.
3. **Bend Loss Superposition (`BuildEdgeData`, lines 301–308):**
   - `bendZeta` sums incremental $\Delta\theta_k$ step-by-step along spline segments using `0.21 / sqrt(Rc/Dh)`. Summing local 90°-elbow correlations over many short consecutive curved segments can overcount curvature losses relative to a smooth continuous bend (Idelchik/Miller recommend angle correction factors and avoiding double-counting skin friction already integrated along `ds`).
4. **Turbulent Friction & Taper/Effective-$D_h$ Transitions (`EvaluateEdgeResistance`, lines 317–322):**
   - Uses `max(64/Re, 0.3164 * Re^-0.25)` (hard corner at $Re \approx 1188$, Blasius smooth-pipe correlation) and ignores gradual diffuser/nozzle pressure recovery vs. abrupt step losses.

### 2.2 Target Design & Calibration Methodology
1. **Explicit Pressure-Drop Definition Parity (`VascularHydraulicResult`):**
   - Expose **both** `TotalPressureDropPa` ($p_{\text{tot,in}} - p_{\text{tot,out}}$, matching OpenFOAM's `PressureDrop`) **and** `StaticToTotalPressureDropPa` ($p_{\text{tot,in}} - p_{\text{stat,out}}$, including exit dynamic head — needed when solving coupled outlet pressure boundaries where outlets discharge to fixed $p_{\text{stat}} = 0$!).
   - Crucial distinction: **keep `rExit` inside the nodal flow-splitting solve** (because OpenFOAM sets fixed `p_stat = 0` at every outlet patch, so exit kinetic energy *does* affect flow split across unequal-area outlets!), then **subtract the mass-flux-weighted outlet dynamic head** $\frac{\sum_k Q_k \cdot \frac{1}{2}\rho v_{k,\text{out}}^2}{\sum_k Q_k}$ when reporting `TotalPressureDropPa`!
   - *Sanity check:* For a straight constant-diameter pipe with fixed `p_stat = 0` at the outlet, subtracting $\frac{1}{2}\rho v_{\text{out}}^2$ immediately removes the false 1-dynamic-head offset and matches $\Delta p_{\text{tot}} = f \frac{L}{D} \frac{\rho v^2}{2}$ exactly!
2. **Smooth Friction Transition & Bend/Junction Loss Audit:**
   - Replace the hard laminar/Blasius corner with a smooth transitional Churchill or Haaland/laminar-blended friction factor (preserving exact $64/Re$ in laminar flow and Blasius/Haaland at high $Re$).
   - Separate pure curvature secondary-flow loss from straight-wall friction in `bendZeta` (using Miller/Idelchik smooth-bend factor for continuous splines, avoiding segment-discretization dependence).
   - Calibrate `VascularFluidProperties.JunctionLossScale` (and optional `BendLossScale`) systematically across **at least 3 distinct benchmark geometries** (never overfitting to one part):
     1. Straight pipe (pure friction, zero bend, zero junction) — target $< 3\%$ error vs. OpenFOAM & Darcy-Weisbach.
     2. $90^\circ$ smooth pipe bend (`PipeBend90`, friction + bend, zero junction) — target $< 10\%$ error vs. OpenFOAM.
     3. Branched 3D manifolds (`BenchmarkManifold` 1-to-5 + `TwoTierRing` 1-to-20 candidates, e.g., Candidates A/B/C from the Technical Report) — target $< 20\%$ absolute $\Delta P$ error AND Spearman rank correlation $\rho_s \ge 0.90$ without degrading `ApplyPreBalancing` (`FlowImbalanceCv`).
3. **Diagnostic Breakdown Output:**
   - Add an optional breakdown struct `VascularLossBreakdown(FrictionPa, BendPa, JunctionPa, ExitDynamicPa)` on `VascularHydraulicResult` so future diagnostics (and LLM agents in Phase 6) can see *why* a tree has high pressure drop.

### 2.3 Work Packages & Files
- [ ] **1.2.A — Reference Dataset Assembly (UNTESTED on Linux server — postponed until evening):** Collect OpenFOAM `VerificationFine` reference values (`PressureDrop`, `PressureDropStatic`, `FlowDistributionCv`) for Straight Pipe, `PipeBend90`, `BenchmarkManifold` (5-outlet), and 3–5 `TwoTierRing` candidates on a free lab Linux host (`BIC_*`) and cross-check against `VascularHydraulicsCalibrationTests.cs`.
- [x] **1.2.B — Exit Dynamic Head Separation & Loss Breakdown:** Refactored `SolveCore` in [`VascularHydraulics1D.cs`](../src/FluidForge/Kernels/Vascular/VascularHydraulics1D.cs) to preserve `p_stat = 0` flow-splitting physics while computing exact mass-flux-weighted `TotalPressureDropPa` ($p_{\text{tot,in}} - p_{\text{tot,out}}$), `StaticToTotalPressureDropPa`, and `LossBreakdown`. *(Commit `836d9e0`)*
- [x] **1.2.C — Friction, Bend & Junction Loss Calibration (analytical/literature calibration done; live OpenFOAM cross-check pending):** Implemented discretization-invariant windowed bend loss (`0.00–0.04%` spread), smooth laminar-turbulent transition (`0.000%` laminar, `0.33%` vs. Colebrook-White), and `JunctionLossScale = 0.5f` + `BendLossScale = 1.0f`. *(Commit `836d9e0`)*
- [x] **1.2.D — Pre-Balancing Regression Check:** Verified `VascularHydraulics1D.ApplyPreBalancing` (`Cv: 0.0536 -> 0.0103`, `ChannelReynoldsTests` & `VascularKernelTests` green). *(Commit `836d9e0`)*

---

## 3. New Kernel Module: Reusable PicoGK Printable-Solid Engine (`Kernels/PicoGk/SolidPart/`)

### 3.1 Motivation
Today, generating a watertight, support-free 3D-printable solid part around internal fluid channels requires ~380 lines of project-specific voxel code (see [`src/projects/TwoTierRing/TwoTierRingSolidBuilder.cs`](../src/projects/TwoTierRing/TwoTierRingSolidBuilder.cs)). Most of that logic is **completely problem-independent**:
- Wrapping a vascular graph with a printable wall shell and subtracting the fluid void,
- Generating self-supporting $45^\circ$ arches and pillars underneath horizontal/overhanging channels while bridging around crossing obstacles/conduits,
- Detecting downward-facing mid-air starts (`FindFloatingStarts`) and adding targeted support columns automatically,
- Adding standard mechanical mounting features (flanges, bolt domes + tool-clearance counterbores, O-ring grooves, nozzle bosses, hex wrench flats, planar datum cuts),
- Cleaning dust components and exporting a verified solid STL,
- **Crucially for Phase 5 (FEM & SIMP):** Automatically producing **consistent `BoundaryZones` (mounts, loads, excluded stress-singularity regions)** and **voxel masks (`DesignSpace`, `NonDesignMask`, `FluidVoidMask`, `KeepOutMask`)** directly from the same declarative part specification!

Putting this into a clean, domain-neutral kernel library (`src/FluidForge/Kernels/PicoGk/SolidPart/`) creates a **"Kernel Preset" for printable solid part construction**: a new project only declares its ports, flange/mount features, and keep-outs in ~40–60 lines of declarative code or JSON, and immediately gets a printable solid + FEM zones + SIMP masks.

### 3.2 Architecture & Core Boundary Compliance
- Lives strictly in `src/FluidForge/Kernels/PicoGk/SolidPart/` (depends only on `PicoGK`, `Leap71.ShapeKernel`, `FluidForge.Core`, and `FluidForge.Kernels.Vascular`; **zero** dependency from `Core/` back into `Kernels/` — preserving all `ArchitectureBoundaryTests` invariants).
- **Core Interfaces / Data Records (in `FluidForge.Core` or `SolidPart`):**
  - `SolidPartSpec` (declarative recipe):
    - `PrintBedZ` (float, build plate plane), `MaxOverhangDeg` (default `45f`), `ClosingRadiusMm`, `SmoothMm`
    - `List<PartFeatureSpec>` (extensible primitives: `RingFlangeFeature`, `BoltHoleFeature` with tool clearance, `ORingGrooveFeature`, `PortBossFeature` / `HexBossFeature`, `NozzleFeature`, `PlanarCutFeature`, `ObstacleClearanceFeature`)
    - `SupportGenerationOptions` (`Enabled`, `PillarRadiusMm`, `PillarPitchMm`, `ConduitBridgeClearanceMm`, `DetectFloatingStarts`, `MaxFloatingStartPasses`, `FootLandingBounds`)
  - `SolidPartBuildResult`:
    - `SolidStlPath` (string)
    - `SolidVolumeMm3` (float)
    - `FloatingStartCountFixed` (int)
    - `NonDesignStlPath` / optional `DesignEnvelopeStlPath` (for downstream SIMP topology optimization!)
    - `IReadOnlyList<BoundaryZoneSpec>` (geometric regions — cylinders, boxes, half-space planar faces, or named patch STLs — automatically tagged as `Mount`, `Load`, `FluidWall`, `NonDesign`, `ExcludeFromStressEval`)

### 3.3 Modular Building Blocks in `src/FluidForge/Kernels/PicoGk/SolidPart/`
1. **`FunctionalFeatureOps.cs`:** Stateless PicoGK voxel helpers extracted and generalized from `TwoTierRingSolidBuilder`:
   - `AddRod`, `AddBox`, `AddRingFlange`, `AddHexBoss`, `AddPortNozzle`, `CutBoltWithToolAccess`, `CutORingGroove`, `CutHalfSpace`, `CutConduitClearance`.
   - Every mounting feature optionally registers its exact geometric `BoundaryZoneSpec` (e.g., bolt seat cylinder → `Mount`, flange underside → `CompressionSupport`, internal channel wall → `FluidWall` + `NonDesign`).
2. **`SelfSupportingStructureGenerator.cs`:**
   - `AddChannelArches(Lattice, VascularTopologyGraph, VascularProblemSpec, SupportGenerationOptions)`: generates $45^\circ$ spandrels and pillars under flat channel segments, clamping feet onto declared landing zones (e.g., flange ring or build plate).
   - `AddObstacleBridgingPillar(...)`: splits vertical pillars into $45^\circ$ pointed arches over crossing cylindrical/box keep-outs.
   - `AddPortNozzleSupports(...)`: adds $45^\circ$ gussets or columns under cantilevered nozzles.
3. **`FloatingStartDetector.cs`:**
   - Generalized `FindFloatingStarts(Voxels solid, FloatingStartOptions options)`: detects downward-facing local Z-minima above the build plate (excluding configurable bridgeable narrow grooves/spans) and iteratively anchors them with self-supporting columns.
   - Also exposes a **Printability Pre-Check Metric** (`UnanchoredFloatingStarts`) usable as a geometry constraint!
4. **`PrintableSolidBuilder.cs` & `VascularPartPreset.cs`:**
   - Fluent / declarative pipeline:
     1. Build inner fluid voxels (`VascularVoxelBuilder.BuildFluidVoxels`) and protected channel shell (`BuildShellVoxels`).
     2. Add declared structural features (`Flanges`, `Bosses`, `Nozzles`).
     3. Optional: generate self-supporting arches/pillars (`SelfSupportingStructureGenerator`) — **or skip manual pillars when handing off to SIMP topology optimization**, exporting instead `DesignEnvelope` + `NonDesignMask` (channel shell + flanges + bosses) so SIMP grows the optimal support structure itself!
     4. Morphological closing + smoothing (`voxOverOffset` + `voxSmoothen`).
     5. Cut functional faces, bolt bores, O-ring grooves, conduit clearances, and subtract `fluid` last (guaranteeing 100% intact fluid passages).
     6. Optional iterative `FloatingStartDetector` repair pass.
     7. Remove dust (`StlComponentFilter.RemoveDust`) and export binary STL + `SolidPartBuildResult` (volume, masks, `BoundaryZoneSpec[]`).
   - Provides a ready-to-use `VascularPartPreset` AND a `TransformStep` adapter (`VascularToSolidTransformer : IVariantTransformer` — connects directly into Level 2 of [`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md)!).

### 3.4 Work Packages & Files
- [x] **SK.1 — Feature & Floating-Start Modules:** Created `FunctionalFeatureOps.cs`, `SelfSupportingStructureGenerator.cs`, and plateau-BFS `FloatingStartDetector.cs` under `src/FluidForge/Kernels/PicoGk/SolidPart/`. *(Commit `9cdc654`)*
- [x] **SK.2 — Declarative `SolidPartSpec`, `PrintableSolidBuilder` & `VascularPartPreset`:** Implemented `Core/Models/BoundaryZoneSpec.cs` + `SolidPartSpec.cs`, `PrintableSolidBuilder.cs`, and `VascularPartPreset.cs` supporting `DirectPrintable` and `TopologyOptPrep` modes. *(Commit `9cdc654`)*
- [x] **SK.3 — Showcase Validation (Refactor `TwoTierRingSolidBuilder`):** Refactored [`src/projects/TwoTierRing/TwoTierRingSolidBuilder.cs`](../src/projects/TwoTierRing/TwoTierRingSolidBuilder.cs) from 378 to 182 lines; watertight STL (`185,889.6 mm³`), 1 component, `unanchored=0`. *(Commit `9cdc654`)*
- [x] **SK.4 — Tests & Documentation:** Added `tests/FluidForge.Tests/SolidPartKernelTests.cs`, verified `TwoTierRingSolidTests` & `ArchitectureBoundaryTests`, and updated [`src/FluidForge/Kernels/PicoGk/README.md`](../src/FluidForge/Kernels/PicoGk/README.md) & [`docs/vascular-routing.md`](../docs/vascular-routing.md). *(Commit `9cdc654`)*

---

## 4. Verification Checklist
- [x] `dotnet build FluidForge.sln` succeeds cleanly.
- [x] Local unit & PicoGK suites pass (`1374/1374` non-PicoGK + `VascularJunctionSeamTests`, `VascularShellGuaranteeTests`, `SolidPartKernelTests`, `TwoTierRingSolidTests`).
- [x] `ArchitectureBoundaryTests` confirms `Core/` remains 100% independent of `PicoGK` and `SolidPart`.
- [x] `TwoTierRing` solid export produces a clean, watertight, zero-floating-start printable STL.
- [ ] **Linux server OpenFOAM cross-check (Item 1.2.A)** — untested; postponed until evening when a lab Linux PC is available.
