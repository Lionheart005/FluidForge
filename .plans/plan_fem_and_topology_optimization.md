# Phase 5 Implementation Plan: Structural FEM (`CalculiX`) & Overhang-Free Topology Optimization

> **Scope:** Brings production-grade, physically verified **Structural FEM (`CalculiX` + `Gmsh`)** — including **curated, benchmark-tested FEM presets** — and **Support-Free 3D-Printable Topology Optimization (`VoxelSimpLangelaar` behind a pluggable `ITopologyOptimizer` interface)** into FluidForge's modular workflow architecture. Completed **before** Phase 6 (Engineering Control Room UI & Agent-Ready Verification Harness) and Phase 7 (Heat-Exchanger Fin Kernel & Thermal OpenFOAM), so the full CFD + FEM + AM-Topology foundation is stable and verified first.  
> **Prerequisites:**
> - `[Done — Wave 1]` Reusable PicoGK Printable-Solid Kernel ([`.oldOrNotPursued/plan_backlog_vascular_and_solid_kernel.md`](.oldOrNotPursued/plan_backlog_vascular_and_solid_kernel.md) — already on `main`, emitting `geometry.solid`, `geometry.non_design`, `geometry.design_envelope`, and `BoundaryZoneSpec[]`),
> - `[Next — Phase 4.7]` Two-Level Modular Pipeline ([`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md) — Level 1 `StagePipeline` + Level 2 `WorkflowGraph`).

---

## 1. Strategic Architecture & Tool Choices

### 1.1 Structural FEM Solver: `CalculiX` (`ccx`) + `Gmsh` (`C3D10`)
- **Solver (`ccx`):** Open-source, lightweight, industry-proven (powers FreeCAD-FEM and PrePoMax), available rootless on **`conda-forge` (`calculix`, plus `ccx2paraview`) for both `linux-64` and `win-64`** — meaning full local Windows testing AND zero-`sudo` Linux server deployment via [`setup_server.sh`](../src/FluidForge/setup_server.sh).
- **Mesher (`Gmsh`):** Already bundled and integrated into FluidForge! Gmsh generates high-quality 3D solid meshes with quadratic 10-node tetrahedra (`C3D10`, critical to avoid shear locking in bending-dominated thin walls!) and exports directly to CalculiX `.inp` format.
- **Initial Physical Scope (Extensible by Design):**
  - **Phase 5a (Core Delivery):** Linear-static isotropic elasticity under fixed/parametric boundary loads (concentrated force, distributed surface pressure, gravity/body load, fixed/pinned/sliding supports) with robust stress evaluation (clamping-singularity exclusion masks), displacement, compliance, mass, and safety factor.
  - **Clean Extension Points (Already Modeled in Schema & Architecture):** `AnalysisType` enum (`StaticLinear`, future `Buckling`, `Frequency`, `Thermal`, `ThermoMechanical`), `MaterialModel` (`IsotropicLinear`, future `OrthotropicFdm` / `Plasticity`), and `LoadSource` (`Fixed`, future `CfdSurfacePressureField` for 1-Way FSI mapping from OpenFOAM/SU2!).

### 1.2 Overhang-Free 3D Topology Optimization: Why Modern Voxel-SIMP + Langelaar AM Filter (Not `ToPy`, Not Unstructured Tet-Overhangs)
A core requirement for FluidForge's biomimetic/3D-printed parts is that topology-optimized structures remain **printable without external support structures** while leaving internal fluid channels 100% untouched:

1. **Why legacy `ToPy` is replaced:** `ToPy` is effectively unmaintained (legacy Python 2 / `PySparse` roots, difficult to install on modern Python 3.11+/`conda-forge`, poor 3D solver scaling above ~50k elements).
2. **Why structured Voxel-SIMP with Langelaar's (2016) AM Overhang Filter is strictly superior for printability (same mathematical core used by `gaberdiel3d/Voxwerk`):**
   - On an **unstructured tetrahedral mesh** (`CalculiX`-coupled tet-SIMP), enforcing a strict $45^\circ$ downward overhang angle across irregular tetrahedra requires complex downward cone-search projections that are noisy, slow, and prone to jagged unprintable lips.
   - On a **structured regular voxel grid**, **Matthijs Langelaar's layer-wise AM filter** operates strictly layer-by-layer along the print build direction $z$: each voxel's physical density $\xi_{i,j,k}$ is smoothly bounded by the smooth-max support available in its $3 \times 3$ (or configurable-angle cone) footprint on layer $k - 1$.
   - The forward sweep (bottom-up $k = 1 \dots N_z$) and exact adjoint chain-rule sensitivity sweep (top-down $k = N_z \dots 1$) take **milliseconds**, are **100% differentiable**, and cause the SIMP optimizer to *organically grow self-supporting $45^\circ$ arches and struts* directly along the structural load paths — plus naturally support optional **FDM Z-layer orthotropic stiffness**!
3. **The Hybrid FluidForge Advantage (Best of Both Worlds):**
   - **Step A (`TopologyOptimizeStep` — `VoxelSimpLangelaar`):** Runs fast, modern Python 3D Voxel-SIMP (`numpy` + `scipy` + `pyamg` algebraic multigrid CG inside `opt-py`, zero legacy deps) directly on voxelized masks from PicoGK:
     - `NonDesign` voxels (channel walls, flanges, bosses, bolt domes) are pinned to $\rho = 1$,
     - `FluidVoid` and `KeepOut` voxels are pinned to $\rho = 0$,
     - Active `DesignEnvelope` voxels optimize compliance under target volume fraction + Langelaar AM overhang filter ($\theta_{\max} = 45^\circ$ default, configurable).
   - **Step B (`TransformStep` — PicoGK Reconstruction Bracket):** Imports the smooth SIMP iso-surface back into `PicoGK`:
     $$\text{Solid}_{\text{final}} = \Big(\big(\text{SIMP}_{\text{iso}} \cup \text{NonDesignShell}\big) \setminus \text{FluidVoid}\Big) \setminus \text{KeepOuts}$$
     followed by functional datum cuts (`CutFunctionalFaces`) and a `FloatingStartDetector` sanity check. This **mathematically and geometrically guarantees** that fluid channels are not altered by a single micrometer AND produces a smooth, watertight, printable STL!
   - **Step C (`EvaluateStep` — `CalculiX` `C3D10` Validation FEM):** Meshes the exact smooth reconstructed STL with Gmsh quadratic tetrahedra (`C3D10`) and runs CalculiX (`ccx`) with the exact curved boundary conditions to **independently verify** that the optimized part satisfies real stress, displacement, and safety-factor limits (eliminating any voxel-staircase approximation error from Step A!).
   - **Pluggable `ITopologyOptimizer` Interface:** Because the workflow interacts only with `ITopologyOptimizer`, external adapters (such as a headless `Voxwerk` CLI adapter if suitable, or a future `CalculiX` tetrahedral BESO/SIMP backend for CNC-milled / non-AM parts) can be plugged in anytime without touching the pipeline!

---

## 2. Part A — Structural FEM Subsystem (`src/FluidForge/Solvers/Fem/`)

### 2.1 Geometry-Attached Boundary Conditions (`BoundaryZoneSpec`)
Because parametric optimization changes the part geometry on every variant, hardcoded node IDs cannot work. Extending the `BoundaryZoneSpec` contract defined in [`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md):

- Geometry generators (and `PrintableSolidBuilder` / `VascularPartPreset`) attach `BoundaryZoneSpec` entries to `GeometryResult.BoundaryZones`:
  - **Geometric selectors (evaluated in physical millimeters after scaling):**
    - `BoxZone(Min, Max)`
    - `CylinderZone(CenterStart, CenterEnd, Radius, InnerRadius = 0)`
    - `PlaneZone(Point, Normal, DistanceToleranceMm, OptionalRadiusClip)` (ideal for flange faces, bolt seats, tower base, nozzle tips)
    - `SurfacePatchZone(PatchName)` (ideal for internal fluid wall pressure loads when `MultiPatchFluidExporter` or named solid patches exist!)
  - **Roles:** `FixedSupport`, `PinnedSupport`, `SlidingSupport`, `ForceLoad`, `PressureLoad`, `NonDesign`, `ExcludeFromStressEval`.
- **Singularity-Safe Stress Evaluation (Critical Engineering Rule from `fem_ausblick.md`):**
  - Sharp re-entrant corners and rigid fixed-support edges exhibit mathematical stress singularities that diverge with mesh refinement (an optimizer would chase mesh noise).
  - `CalculixSolver` therefore computes and reports **both**:
    - `Fem_MaxVonMisesRawMPa` (global peak for diagnostics),
    - `Fem_MaxVonMisesMPa` (evaluated outside `ExcludeFromStressEval` / clamping buffer radius — e.g., excluding nodes within $2 \cdot h_{\text{elem}}$ of `FixedSupport` faces — AND/OR volume-weighted $P_{99}$ Von-Mises `Fem_VonMisesP99MPa`),
    - `Fem_MaxDisplacementMm`, `Fem_ComplianceJ`, `Fem_MassKg`, `Fem_MinSafetyFactor` ($\sigma_{\text{yield}} / \sigma_{\text{vM}}$).

### 2.2 `GmshFemMesher : IMeshGenerator, IMeshMetricsSource`
- **Units:** Consistent SI-mm structural system throughout CalculiX: **mm** (length), **N** (force), **MPa = N/mm²** (stress & Young's modulus), **tonne/mm³** (density, e.g. PLA $1.24 \times 10^{-9}\,\text{t/mm}^3$, AlSi10Mg $2.67 \times 10^{-9}\,\text{t/mm}^3$, Ti-6Al-4V $4.43 \times 10^{-9}\,\text{t/mm}^3$), **mJ** (strain energy).
- **Meshing Pipeline:**
  1. Scales input `geometry.solid` STL back to real physical millimeters via `request.ScaleFactor` and `MeshUnit`.
  2. Runs Gmsh 3D volume meshing with configurable `ElementOrder = 2` (`C3D10` quadratic tetrahedra, default) or `1` (`C3D4` fast concept screening), respecting `RefinementFactor`, `MinElementSizeMm`, `MaxElementSizeMm`, and local curvature refinement (`MeshSizeFromCurvature`).
  3. Exports `.inp` (or `.msh` converted cleanly to CalculiX `.inp` node/element tables) and classifies surface nodes / element faces matching each `BoundaryZoneSpec` into named CalculiX `*NSET` and `*SURFACE` blocks!
  4. Validates mesh quality (zero inverted elements, non-empty required `*NSET`/`*SURFACE` for every active BC — throwing `MeshGenerationException("FemZoneEmpty")` cleanly if a variant geometry drifted outside a declared boundary zone!).
  5. Publishes `MeshCells` (= element count), `Fem_Nodes`, `Fem_Elements`, `Fem_MinJacobian` via `IMeshMetricsSource`.

### 2.3 `CalculixSolver : ISimulationSolver` & `FemOptions` (`solvers/fem.json`)
- **Configuration (`src/FluidForge/Solvers/Fem/FemOptions.cs`):**
  ```json
  {
    "$schema": "../../../schemas/fem.schema.json",
    "AnalysisType": "StaticLinear",
    "CalculixPath": "ccx",
    "ElementOrder": 2,
    "TargetElementSizeMm": 2.5,
    "MinElementSizeMm": 0.8,
    "Material": {
      "Name": "AlSi10Mg",
      "YoungsModulusMPa": 70000.0,
      "PoissonsRatio": 0.33,
      "DensityKgM3": 2670.0,
      "YieldStrengthMPa": 240.0
    },
    "BoundaryConditions": [
      { "Zone": "flange_bolts", "Type": "Fixed" },
      { "Zone": "fluid_wall", "Type": "Pressure", "PressureMPa": 0.5 },
      { "Zone": "top_load", "Type": "TotalForce", "ForceN": [0.0, 0.0, -500.0] }
    ],
    "Gravity": [0.0, 0.0, -9810.0],
    "ClampExclusionRadiusMm": 2.0,
    "ExportVtu": true,
    "Threads": 4
  }
  ```
  - **Curated, Tested FEM Solver Presets (`FemPresetLibrary` / `SimulationPresets.cs`):** Analogous to FluidForge's verified 3×3 CFD preset matrix, FEM exposes ready-to-use, benchmark-tested solver presets so engineers and external AI agents can pick a verified baseline with one key (while keeping every setting overridable and auditable via `effective-config.json` & the Phase 6 Control Room Preset-Diff):
    | Preset Name | Elements | Mesh & Stress Strategy | Intended Use & Verification Gate |
    | :--- | :--- | :--- | :--- |
    | `Fem:StaticLinear:FastConcept` | `C3D4` (1st-order tet) | Coarser target element size, clamping-singularity exclusion `2*h` | Rapid early screening / cheap fail-fast gate (explicitly flagged in diagnostics as stiffness-biased screening, not final certification) |
    | `Fem:StaticLinear:Standard` *(default)* | `C3D10` (2nd-order quadratic tet) | Curvature-aware sizing, `ClampExclusionRadiusMm = 2*h`, $P_{99}$ + excluded-peak Von-Mises, strict Jacobian & rigid-body gates | Default production structural optimization & validation preset (verified $< 3\%$ on Cantilever & Lamé) |
    | `Fem:StaticLinear:VerificationFine` | `C3D10` (2nd-order quadratic tet, fine) | Fine element size + optional mesh-refinement / GCI verification check, strict Jacobian & zero-inverted-element gates | Final Bouncer / publication-grade structural sign-off (verified $< 2\%$ on analytical Cantilever & Lamé benchmarks) |
  - Includes curated **Material Presets** (`PLA`, `PETG`, `PA12_SLS`, `AlSi10Mg`, `Steel_316L`, `Ti6Al4V`) alongside full custom overrides!
  - Sets `OMP_NUM_THREADS` cleanly for CalculiX's multi-threaded Spooles/Pardiso solver.
- **Deck Generation (`CalculixDeckGenerator.cs`) & Parsing (`CalculixResultParser.cs`):**
  - Generates clean master `.inp` deck including mesh, `*MATERIAL`/`*ELASTIC`/`*DENSITY`, `*BOUNDARY`, `*CLOAD`/`*DLOAD`, `*STATIC`, `*NODE PRINT` / `*EL PRINT` / `*NODE FILE` / `*EL FILE`.
  - Executes `ccx` via injectable `IFemCommandRunner` (fully mockable for unit tests!).
  - Parses `.dat` / `.frd` outputs (computing nodal/element Von-Mises stress, displacement magnitude, total strain energy / compliance, mass, excluded-zone peak stress, and $P_{99}$ stress).
  - Checks hard verification gates (non-zero exit code, NaN/Inf displacement, rigid-body unconstrained mechanism detection where `maxDisp > 10 * bboxDiag`).
  - Optional ParaView export (`ccx2paraview` or lightweight built-in C# `.frd -> .vtu` writer for zero extra dependency!).
  - Registers `FemCase_*` directory as compactable/prunable artifact for `ArtifactJanitor`.

### 2.4 Analytical Verification Benchmarks (Phase 5a Gate — Matching Phase 4 Rigor)
Before running any multi-physics optimization, verify `GmshFemMesher` + `CalculixSolver` against exact closed-form mechanics solutions (automated integration tests under `Category=FemIntegration`):
1. **3D Cantilever Beam (`CantileverBeam`):** Fixed root, end tip shear load $F$. Compare `Fem_MaxDisplacementMm` against Timoshenko/Euler-Bernoulli beam deflection $\delta = \frac{F L^3}{3 E I} + \frac{F L}{\kappa G A}$ and mid-span bending stress $\sigma = \frac{M y}{I}$ (excluding clamping singularity zone). Target: **$< 2\%$ error** with `C3D10`.
2. **Thick-Walled Pressurized Cylinder (`PressurizedCylinder`):** Internal pressure $p_i$ on inner bore, axial symmetry/end constraints. Compare hoop/Von-Mises stress against **Lamé's analytical equations**. Target: **$< 2\%$ error** with `C3D10`.

---

## 3. Part B — Overhang-Free 3D Topology Optimization (`VoxelSimpLangelaar`)

### 3.1 Pluggable Contract (`ITopologyOptimizer` in `Core/Workflow/`)
```csharp
public interface ITopologyOptimizer
{
    string Name { get; }
    TopologyOptResult Optimize(TopologyOptRequest request, CancellationToken ct = default);
}
```
- `TopologyOptRequest` contains:
  - Paths to `DesignEnvelopeStl`, `NonDesignStl` (pinned $\rho = 1$), `FluidVoidStl` & `KeepOutStl` (pinned $\rho = 0$),
  - `BoundaryZones` JSON manifest + `FemOptions` (material, loads, supports),
  - `TopologyOptConfig`: `VoxelSizeMm`, `TargetVolumeFraction`, `PenaltyExponent` ($p = 3.0$), `FilterRadiusVoxels`, `EnableOverhangFilter` (`true`), `MaxOverhangDeg` (`45.0`), `BuildDirection` (`[0, 0, 1]`), `FdmZStiffnessRatio` (`1.0` isotropic default, e.g. `0.7` for FDM anisotropy), `MaxIterations` (`60`), `ConvergenceTol` (`0.01`).
- `TopologyOptResult` returns:
  - `RawIsoSurfaceStlPath` (marching-cubes smooth iso-surface at $\xi = 0.5$),
  - `DensityFieldPath` (`.npz` / `.vti` for ParaView inspection),
  - Metrics: `TopoOpt_Iterations`, `TopoOpt_FinalCompliance`, `TopoOpt_VolumeFraction`, `TopoOpt_GraynessPercent`, `TopoOpt_OverhangViolationPercent`, `TopoOpt_Converged`.

### 3.2 Primary Backend: `scripts/topology/voxel_simp_langelaar.py`
Runs inside the existing `opt-py` Conda environment (`numpy`, `scipy`, `pyamg` / `scikit-image` or `trimesh`, added cleanly to [`scripts/optimizers/environment_opt.yml`](../scripts/optimizers/environment_opt.yml)):

1. **Exact Voxelization from PicoGK STLs:**
   - Voxelizes `DesignEnvelope`, `NonDesign`, `FluidVoid`, and `KeepOut` onto a shared axis-aligned 3D Cartesian grid aligned with `BuildDirection` (+Z), with active-element compaction (only solving DOFs for voxels inside `DesignEnvelope ∪ NonDesign`, skipping empty air/fluid cells to cut RAM and CPU dramatically!).
   - Maps `BoundaryZoneSpec` supports and loads onto the active voxel boundary nodes (converting total force or distributed pressure into consistent nodal loads).
2. **Fast 3D Elasticity Solver:**
   - Assembles sparse global stiffness matrix $K(\xi)$ using exact analytical 8-node hexahedral (`H8`) element stiffness matrix $K_0$ (with optional orthotropic Z-stiffness scaling for FDM!).
   - Solves $K(\xi)\,\mathbf{u} = \mathbf{f}$ via **Algebraic Multigrid Preconditioned Conjugate Gradient (`pyamg.smoothed_aggregation_solver` + `scipy.sparse.linalg.cg`)** with warm-starting from the previous SIMP iteration's displacement vector $\mathbf{u}^{(k-1)}$! (Solves 50k–150k active 3D voxels in a few seconds per iteration on CPU.)
3. **Density Filter + Langelaar (2016) Layer-Wise AM Overhang Filter:**
   - Standard sensitivity/density conic filter $\rho \mapsto \tilde{\rho}$ (prevents checkerboarding and enforces minimum feature thickness $r_{\min}$).
   - **Langelaar AM Filter $\tilde{\rho} \mapsto \xi$:**
     - Layer $z = 0$ (build plate / supported base): $\xi_{i,j,0} = \tilde{\rho}_{i,j,0}$.
     - Layers $z = 1 \dots N_z - 1$: for each voxel $(i,j,z)$, compute the smooth-max ($P$-norm / soft-max with $P = 40$) over its downward printable cone footprint $S(i, j, z-1)$ determined by `MaxOverhangDeg` (e.g., $3 \times 3$ neighborhood for $45^\circ$ on cubic voxels):
       $$\Xi_{i,j,z} = \text{smax}_{P}\!\big(\{\xi_{a,b,z-1} : (a,b) \in S(i,j)\}\big), \qquad \xi_{i,j,z} = \text{smin}_{Q}\!\big(\tilde{\rho}_{i,j,z},\; \Xi_{i,j,z}\big)$$
     - Pin `NonDesign` voxels to $\xi = 1$ (always solid & able to support upward growth where appropriate; optionally treat overhanging non-design roofs as needing support from below too so SIMP automatically grows printable struts under flat fluid channels!).
   - **Exact Adjoint Backpropagation:** Compute $\frac{\partial C}{\partial \xi_e} = -p\,\xi_e^{p-1}(E_0 - E_{\min})\,\mathbf{u}_e^T K_0 \mathbf{u}_e$, then propagate $\frac{\partial C}{\partial \tilde{\rho}}$ top-down ($z = N_z - 1 \to 0$) through the exact analytical derivatives of $\text{smin}_Q$ and $\text{smax}_P$, and update $\rho$ via Optimality Criteria (OC) / MMA subject to volume fraction constraint.
4. **Smooth Iso-Surface Export:**
   - Apply gentle Gaussian smoothing on $\xi$ (preserving `NonDesign` boundary), run Marching Cubes at $\xi = 0.5$, and export `simp_raw.stl` + `density_field.vti` (ParaView-ready).

### 3.3 Mandatory PicoGK Fluid-Protection Bracket (`PicoGkSimpReconstruct` Transformer)
Implemented as a built-in `IVariantTransformer` in `src/FluidForge/Kernels/PicoGk/SolidPart/SimpReconstructionTransformer.cs`:
1. Loads `simp_raw.stl` into PicoGK `Voxels` (at project voxel resolution) and applies light morphological smoothing (`SmoothMm`).
2. `BoolAdd(nonDesignVoxels)` — restores crisp channel walls, flanges, hex bosses, and nozzle outer shells.
3. `BoolSubtract(fluidVoxels)` & `BoolSubtract(keepOutVoxels)` — **hard geometric guarantee** that internal fluid channels and clearance bores are 100% untouched.
4. Applies `CutFunctionalFaces` (datum planes, bolt bores, O-ring grooves) and runs `FloatingStartDetector` verification (reporting `Reconstructed_FloatingStarts` — should be `0` thanks to Langelaar's filter!).
5. Exports final watertight, support-free printable `geometry.solid` STL for the downstream **CalculiX `C3D10` Validation FEM** step!

---

## 4. Part C — Mandatory Dual-Scenario Validation (Scenarios A & B)

Both multi-physics patterns from our roadmap will be implemented and verified end-to-end as reference projects / integration suites:

### 4.1 Scenario A (First Target — Sequential Multi-Loop End-to-End): `TwoTierRing` (Fluid → Solid → SIMP → Validation FEM)
1. **Step 1 (`Optimize`):** Vascular parameter optimization with **2 CFD stages per variant**:
   - `CfdForward` (fine OpenFOAM in nominal flow direction: `CfdForward_PressureDrop`, `CfdForward_FlowDistributionCv`),
   - `CfdReverse` (coarse OpenFOAM reverse flow check: `CfdReverse_PressureDrop`),
   - With `ArtifactJanitor` active (`ParetoAndTopK`, pinned for downstream Top-3 selection!).
2. **Step 2 (`Select`):** `ParetoSpread(3)` selects the 3 best feasible fluid channel topologies.
3. **Step 3 (`Transform`):** `VascularPartPreset` (`TopoOptPrep` mode) builds `geometry.non_design` (1.8 mm channel walls + base flange + bolt domes + inlet hex boss + nozzles), `geometry.design_envelope` (allowed outer structural volume minus keep-out center/conduits/rib), and `BoundaryZoneSpec[]` (bolt mounts, flange base, internal fluid pressure / nozzle loads).
4. **Step 4 (`TopologyOptimize`):** `VoxelSimpLangelaar` optimizes the supporting structural skeleton under `MaxOverhangDeg = 45°` (`BuildDirection = +Z`) — organically growing self-supporting load-bearing struts/arches instead of hand-coded uniform pillars!
5. **Step 5 (`Transform`):** `PicoGkSimpReconstruct` merges SIMP structure with `NonDesign`, subtracts `FluidVoid` & `KeepOuts`, cuts functional faces, and verifies 0 floating starts.
6. **Step 6 (`Evaluate`):** `CalculixSolver` (`C3D10`, `Fem:StaticLinear:Standard` / `VerificationFine`) runs full linear-static validation FEM on all 3 reconstructed solids and ranks the final fluid+structure champions (`CfdForward_PressureDrop`, `CfdForward_FlowDistributionCv`, `FemValidate_MaxVonMisesMPa`, `FemValidate_MaxDisplacementMm`, `FemValidate_MassKg`).

> **Note on Wave 1 Follow-Up:** Running Scenario A end-to-end on a full-core Linux server naturally doubles as the optional full-core validation for Wave 1's `TwoTierRing` `addLayersControls` profile and 1D hydraulic ΔP calibration cross-check (no separate standalone Wave 1 server sweep is required beforehand).

### 4.2 Scenario B (Second Target — Coupled Single-Loop & FEM-First Workflows)
Create a lean, clean coupled multi-physics benchmark project (e.g., `src/projects/HydroShell/` — streamlined pressure-hull / finned body, **or** `WindTower` — cantilevered aerodynamic mast) validating **both** remaining workflow patterns:
1. **Single-Loop Coupled CFD + FEM with Fail-Fast Gate (`simulation.json` `Stages[]`):**
   - Stage 1: `FemStatic` (external hydrostatic pressure or static gravity load, ~5 seconds, **Gate:** `MaxVonMisesMPa <= Yield/1.5`),
   - Stage 2: `CfdHydro` (OpenFOAM/SU2 external drag evaluation — skipped immediately if Stage 1 fails the structural gate!),
   - Multi-objective Pareto front: minimize `CfdHydro_Drag` vs. minimize `FemStatic_MassKg` subject to stress/displacement constraints.
2. **FEM-First → CFD-Second Two-Loop Workflow (`workflow.json`):**
   - Step 1 (`Optimize`): Fast FEM-only optimization (`FemStatic`) → Step 2 (`Select`: Top-5 light & stiff shapes) → Step 3 (`Evaluate`: External wind/hydro CFD on the 5 structural winners), proving arbitrary physics ordering works seamlessly!

---

## 5. Work Packages & Execution Order

### Phase 5a — CalculiX + Gmsh Structural FEM Core
- [ ] **5A.1 — Toolchain Setup:** Add `calculix` (and optional `ccx2paraview`) to [`src/FluidForge/setup_server.sh`](../src/FluidForge/setup_server.sh), [`scripts/optimizers/environment_opt.yml`](../scripts/optimizers/environment_opt.yml), `ToolVersionProbe.cs`, and `scripts/sim.ps1 doctor`.
- [ ] **5A.2 — `FemOptions`, Tested FEM Presets, Material Library & `GmshFemMesher`:** Create `src/FluidForge/Solvers/Fem/` with `FemOptions.cs`, `FemPresetLibrary.cs` (`Fem:StaticLinear:FastConcept`, `Standard`, `VerificationFine` integrated with `SimulationPresets.cs` & `effective-config.json` override tracking), `MaterialLibrary.cs`, and `GmshFemMesher.cs` (`C3D10`/`C3D4` `.inp` mesh + `BoundaryZoneSpec` node/surface tagging + quality & non-empty-zone validation + `IMeshMetricsSource`).
- [ ] **5A.3 — `CalculixDeckGenerator`, `CalculixResultParser` & `CalculixSolver`:** Implement CalculiX deck emission, process runner (`IFemCommandRunner`), `.dat`/`.frd` stress/displacement/compliance/mass parser with clamping-singularity exclusion mask, rigid-body sanity check, optional VTU export, and `SolverStageFactory` registration (`"CalculiX"`).
- [ ] **5A.4 — Analytical Verification & Preset Validation Suite:** Implement `CantileverBeam` and `PressurizedCylinder` verification tests (`FemAnalyticalVerificationTests.cs`, `Category=FemIntegration`) verifying `< 2%` agreement for `Fem:StaticLinear:VerificationFine` and `< 3%` for `Fem:StaticLinear:Standard` against closed-form Euler-Bernoulli/Timoshenko and Lamé theory, plus preset-resolution tests (`FemPresetValidationTests.cs`) and full offline mocked unit tests (`FemSolverTests.cs`).
- [ ] **5A.5 — Schema & Documentation:** Generate `schemas/fem.schema.json`, add `docs/fem-guide.md`, update [`docs/config-reference.md`](../docs/config-reference.md).

### Phase 5b — Overhang-Free Voxel-SIMP Topology Optimization (`VoxelSimpLangelaar`)
- [ ] **5B.1 — Python Worker (`scripts/topology/voxel_simp_langelaar.py`):** Implement STL voxelization with active-cell compaction, `NonDesign`/`FluidVoid`/`KeepOut` pinning, `H8` finite-element assembly (isotropic + optional FDM orthotropic Z-stiffness), `pyamg` multigrid-PCG solver, density filter + **Langelaar (2016) layer-wise AM overhang filter with exact adjoint sensitivities**, OC/MMA update, Marching Cubes STL + `.vti` export, and `--check` self-test.
- [ ] **5B.2 — C# Bridge & PicoGK Reconstruction Bracket:** Implement `ExternalTopologyOptimizer` (`ITopologyOptimizer` subprocess transport mirroring `ExternalProcessOptimizer`) and `SimpReconstructionTransformer` (`PicoGkSimpReconstruct` in `Kernels/PicoGk/SolidPart/`).
- [ ] **5B.3 — Standalone Topology-Opt Benchmark Tests:**
  - Classic 3D MBB beam / cantilever bridge test (`Category=PythonOpt`): compare `EnableOverhangFilter = false` vs. `true` (`45°`), asserting:
    1. Compliance converges smoothly,
    2. Target volume fraction is met within $\pm 2\%$,
    3. `NonDesign` and `FluidVoid` regions remain 100% preserved,
    4. Overhang-filtered result exhibits self-supporting $45^\circ$ arches and **0 floating starts** in `FloatingStartDetector`,
    5. Subsequent `CalculiX` `C3D10` validation FEM agrees cleanly on stiffness/stress trends.

### Phase 5c — Dual-Scenario End-to-End Integration (Scenario A & Scenario B)
- [ ] **5C.1 — Scenario A End-to-End (`TwoTierRing` Full Multi-Physics Pipeline):** Configure `workflow.json` (2-Case CFD → Select Top-3 → `VascularPartPreset` → `VoxelSimpLangelaar` → `PicoGkSimpReconstruct` → `CalculiX` Validation FEM) with `ArtifactJanitor` enabled; run end-to-end on the Linux server and verify a watertight, support-free, fluid+FEM-verified printable `.stl`!
- [ ] **5C.2 — Scenario B End-to-End (Coupled Single-Loop + FEM-First Workflows):** Implement the coupled benchmark project (`HydroShell` / `WindTower`) demonstrating both (1) single-loop `[FemStatic (Gate) -> CfdHydro]` and (2) two-loop `[FemStatic Optimize -> Select -> Cfd Evaluate]`, verifying fail-fast gating, Pareto optimization, and zero hardcoded physics ordering.
- [ ] **5C.3 — Future Extension Readiness Audit:** Verify that adding `Buckling`, `Frequency`, `Thermal`, or `OneWayFsi` (`field.<stage>.surface_pressure -> CalculiX *DLOAD`) requires adding files only under `Solvers/Fem/` and `Composition/` with **zero** changes to `Core/`.

---

## 6. Verification Checklist
- [ ] `dotnet build FluidForge.sln` & `dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5"` pass.
- [ ] `ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests` pass.
- [ ] `Category=FemIntegration`: `CantileverBeam` and `PressurizedCylinder` pass analytical verification (`< 2%` with `Fem:StaticLinear:VerificationFine`, `< 3%` with `Fem:StaticLinear:Standard`) and all FEM presets validate cleanly through `PresetAndSchemaTests`.
- [ ] `Category=PythonOpt`: `voxel_simp_langelaar.py` produces convergent, overhang-free 3D structures with exact `NonDesign`/`FluidVoid` preservation.
- [ ] Both **Scenario A** (sequential CFD → Top-3 → Solid → AM-SIMP → Validation FEM) and **Scenario B** (single-loop coupled CFD+FEM with gate + FEM-first → CFD-second) execute cleanly end-to-end.
