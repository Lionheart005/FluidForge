# Phase 7.5 — FEM & Topology Optimization Improvements Implementation Plan

> **Status:** **Implementation-Ready Plan (Phase 7.5 — FEM Track)**  
> **Parent Milestone:** [Phase 7.5 — Consolidation, Agent Guardrails, Resource Boundaries & Control Room UX](plan_phase7_5_consolidation_and_ux.md)  
> **Key Decisions Locked In:**
> 1. **Retire the Python topology optimizer completely:** Remove `scripts/topology/voxel_simp_langelaar.py` (and its Python/PyAMG/SuperLU subprocess bridge) and build a **new native C# (.NET 9) AM topology optimizer ("Grower")** inside `src/FluidForge/Solvers/Fem/`.
> 2. **Grower math intentionally open at plan time:** This plan locks in the C# grower's **workflow role, functional requirements, architecture boundaries, inputs/outputs, performance targets, and verification gates** — while leaving the **exact internal mathematical/algorithmic formulation** (multigrid/preconditioner design, smoother, OC vs. MMA update, exact filter/precision details) open for a focused math-design step before implementation.
> 3. **Solve all structural FEM bottlenecks systematically:** Binary/compressed outputs & cleanup (`WP 7.5-FEM.1`), native C# grower (`WP 7.5-FEM.2`), preset redesign + optimization/verification decoupling + local thickness-aware sizing (`WP 7.5-FEM.3`), and an **independent standalone FEM-AMR work step** (`WP 7.5-FEM.4`, FEM-only; CFD-AMR explicitly out of scope).

---

## 1. End-to-End Structural Workflow & Division of Labor

Every agent working on this plan must preserve FluidForge's clear separation between **fast internal topology growth** and **independent high-fidelity structural verification**:

```text
  (Optional) Upstream CFD Stage (OpenFOAM / SU2)
             Provides wall pressure fields or scalar aerodynamic/hydraulic loads
                    │
                    ▼
  Step 1: Domain & Boundary Preparation (PicoGK / Project Generator)
             Emits: DesignEnvelope, NonDesign (mounts/flanges/thin walls),
                    FluidVoid / KeepOut, and BoundaryZoneSpec[] (zones.manifest)
                    │
                    ▼
  Step 2: Native C# (.NET 9) AM Topology Optimizer ("Grower")  [WP 7.5-FEM.2]
             Self-contained fast internal voxel-mechanics loop (does NOT call CalculiX upfront):
             • Starts from material distribution inside DesignEnvelope \ (FluidVoid ∪ KeepOut)
             • Solves internal voxel elasticity across load cases, redistributes material,
               and enforces 45° self-supporting AM printability along BuildDirection
             • Exports watertight raw topology STL + compressed binary density field
                    │
                    ▼
  Step 3: Solid Reconstruction (PicoGkSimpReconstruct)
             Smoothly reconstructs and fuses topology with NonDesign interfaces
                    │
                    ▼
  Step 4: Independent Structural Verification (Gmsh + CalculiX C3D10)  [WP 7.5-FEM.1, .3, .4]
             Independent "test rig" on smooth quadratic tetrahedra:
             • Evaluates real notch/peak von Mises & principal stresses, safety factors,
               displacements, optional buckling (*BUCKLE) and modal (*FREQUENCY)
             • Enforces hard physics gates (equilibrium, Clapeyron energy, Jacobian validity,
               mesh convergence & singularity detection)
```

---

## 2. Binding Engineering & Architecture Guardrails

1. **Core Independence:** `src/FluidForge/Core/` and `src/FluidForge/Core/Workflow/` must never reference `Solvers/Fem/`, `PicoGK`, or any specific topology algorithm. All orchestration flows strictly through `ITopologyOptimizer`, `IMeshGenerator`, `ISimulationSolver`, `ISolverArtifactCompactor`, and typed artifact keys (`ArchitectureBoundaryTests`).
2. **100% Deterministic & Zero-LLM:** All meshing, solving, topology growth, error estimation, and gates are strictly deterministic and reproducible.
3. **`StandardFine` Production Policy:** Verified final champions and standalone production checks must meet `StandardFine` accuracy and pass all physics gates; gates may never be lowered to force a run through.
4. **Environment-Independent Unit Tests:** Non-integration unit tests must pass cleanly on Windows, macOS, and Linux without requiring `ccx`, `gmsh`, `mmg3d`, or Python (`dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5"`).
5. **Schema & Handbook Sync:** Every added or changed configuration property must update `schemas/*.json` (`--export-schemas`), `docs/config-reference.md`, and `docs/fem-guide.md` (`PresetAndSchemaTests`, `HandbookCoverageTests`).

---

## 3. Work Packages

### WP 7.5-FEM.1 — Binary/Compressed FEM Outputs & Intermediate Artifact Cleanup (80–95% Disk Reduction)

**Problem Solved:** Today, `CalculixVtuWriter.cs` writes uncompressed Float64 ASCII `.vtu` files, `GmshFemMesher.cs` leaves ASCII `mesh.msh` + `size_field_*.pos` + duplicated `refined/input_mm.stl` behind, and `CalculixSolver.PruneRawFiles` only deletes `.frd/.cvg/.sta/.12d`. Across 50–100 optimization variants, FEM cases balloon into tens or hundreds of GB with zero physical benefit.

**Concrete Solution:**
- **Compressed Binary `.vtu` Writer (`src/FluidForge/Solvers/Fem/CalculixVtuWriter.cs`):**
  - Upgrade `CalculixVtuWriter` from uncompressed ASCII XML to **VTK XML `UnstructuredGrid` with zlib-compressed raw binary `<AppendedData encoding="raw">` (or Base64-encoded zlib blocks)** using .NET 9's built-in `System.IO.Compression.ZLibStream` (zero external dependencies).
  - Store visualization fields (`Displacement_mm`, `VonMises_MPa`, `MaxPrincipal_MPa`, `BuildDirStress_MPa`, mode shapes) in compact `Float32` (with an opt-in precision flag if `Float64` export is ever requested) and node connectivity / `StressExcluded` flags in `Int32`/`UInt8`.
  - Ensure 100% compatibility with ParaView and PyVista (`pyvista.read("job.vtu")`).
- **Eliminate Duplicate STLs & Temporary Mesh Files (`GmshFemMesher.cs`, `CalculixSolver.cs`):**
  - In `GmshFemMesher.cs`, stop copying `input_mm.stl` into `refined/input_mm.stl` during convergence checks; reference the parent case's `input_mm.stl` directly (or remove temporary copies immediately after meshing).
  - Extend `CalculixSolver` post-solve cleanup / `ISolverArtifactCompactor` (`Compact`) to remove bulky intermediate files once results and physics gates are parsed and saved into `fem_summary.json`:
    - Always safe to prune after successful parse (unless an explicit debug flag `KeepMeshIntermediates = true` is set): `mesh.msh`, `size_field_*.pos`, `.frd`, `.cvg`, `.sta`, `.12d`, and temporary `refined/` mesh/intermediate files (retaining `fem_summary.json`, `mesh_meta.json`, and the reported compressed `job.vtu`).
    - When `StorageConfig` / `ArtifactJanitor` compacts non-champion optimization variants, prune `mesh.inp` and non-champion `job.vtu` while strictly keeping all metrics, CSV/journal metadata, `fem_summary.json`, `mesh_meta.json`, and manufacturing STLs.
- **Compressed Binary Density Exports:** Require the new C# topology optimizer (`WP 7.5-FEM.2`) to write zlib-compressed binary `.vti` (`ImageData`) — never uncompressed ASCII density dumps.

**Files Affected:**
- `src/FluidForge/Solvers/Fem/CalculixVtuWriter.cs`
- `src/FluidForge/Solvers/Fem/GmshFemMesher.cs`
- `src/FluidForge/Solvers/Fem/CalculixSolver.cs`
- `src/FluidForge/Solvers/Fem/FemOptions.cs` (optional `KeepMeshIntermediates` debug flag, default `false`)
- `tests/` (new binary VTU format & decompression round-trip tests + cleanup verification tests)

**Acceptance Criteria:**
- [ ] Compressed binary `job.vtu` is **≥ 5× smaller** than the legacy ASCII `.vtu` on a 100k+ element mesh and loads cleanly in VTK/ParaView/PyVista.
- [ ] No `refined/input_mm.stl` duplication, and `mesh.msh` / `size_field_*.pos` are cleaned automatically when `KeepMeshIntermediates = false`.
- [ ] All numerical FEM metrics, gates, and `--verify-fem` benchmarks remain unchanged.

---

### WP 7.5-FEM.2 — Native C# (.NET 9) AM Topology Optimizer ("Grower") — Complete Replacement of Python Worker

**Problem Solved:** The legacy Python worker (`scripts/topology/voxel_simp_langelaar.py`) is single-core capped (`OMP_NUM_THREADS=1`), relies on explicit sparse matrix assembly + per-iteration CSR→BSR/PyAMG rebuilds, silently falls back to slow single-threaded SuperLU on thin frames (18 s vs. >150 s), stalls toward fine voxels (~0.6 mm), and forces heavy Python/Conda dependencies (`pyamg`, `trimesh`, `skimage`).

**Hard Decision:** **Completely retire and remove the Python Langelaar grower** and replace it with a **native, multi-core C# (.NET 9) AM topology optimizer** directly inside `src/FluidForge/Solvers/Fem/Topology/`.

#### A. Removal / Cleanup Scope
- Delete `scripts/topology/voxel_simp_langelaar.py` and `scripts/topology/test_voxel_simp.py`.
- Remove the subprocess Python transport (`ProcessTopologyOptimizerTransport` / `ITopologyOptimizerTransport`) from `VoxelSimpTopologyOptimizer.cs` (or replace cleanly with the native C# engine behind `ITopologyOptimizer`).
- Update `scripts/optimizers/environment_opt.yml`, `src/FluidForge/setup_server.sh`, `scripts/sim-runner.sh`, and `scripts/sim.ps1`: remove `pyamg` (used exclusively by the retired Python grower), and check `GmshFemMesher.cs`'s voxel-resample fallback before removing `trimesh` or `scikit-image`.
- Remove stale references to `voxel_simp_langelaar.py` across `docs/`, `README.md`, `scripts/README.md`, `src/projects/TwoTierRing/`, and `tests/`.

#### B. Functional Requirements, Contracts & Boundaries (Locked In)
- **Location & Architecture:**
  - Implement under `src/FluidForge/Solvers/Fem/Topology/` implementing `FluidForge.Core.Workflow.ITopologyOptimizer`.
  - Keep `src/FluidForge/Core/` 100% decoupled (no direct references to `Solvers/Fem/Topology`).
  - Maintain backward-compatible `workflow.json` registration (`BackendName` / alias handling in `WorkflowRegistryFactory.cs` so existing `VoxelSimpLangelaar` workflows route cleanly to the native C# implementation).
  - **Zero external dependencies:** builds with `dotnet build` and runs natively on Windows, macOS, WSL, and rootless Linux servers — **no Python, no Conda, no Rust/C++ toolchain**.
- **Inputs & Geometry Contract:**
  - Consumes the existing candidate artifact & config contract:
    - Required: `geometry.design_envelope` (fallback: primary geometry STL),
    - Optional: `geometry.non_design`, `geometry.fluid_void`, `geometry.keep_out`, `zones.manifest` (`BoundaryZoneSpec`: `Box`, `Cylinder`, `Ring`, `HalfSpace`, `Plane`, `PatchStl`),
    - `FemOptions` (resolved via `LoadCaseRef`): material (`YoungsModulusMPa`, `PoissonsRatio`, `DensityKgM3`), single or multi-load `LoadCases[]` with weights, `Fixed`/`Pinned`/`Sliding` supports (axis-aligned validation in build frame), `TotalForce`, wetted-face `Pressure`, and design-dependent `GravityMmS2`.
  - Preserve `RejectUnsupportedLoads`: explicitly reject `Moment`, `RemoteForce`, and `Centrifugal` with actionable replacement instructions rather than silently dropping loads.
- **AM Manufacturability & Design Controls:**
  - Support arbitrary `BuildDirection` (rotated cleanly into local build frame and rotated back on STL export).
  - Enforce **self-supporting AM overhang-free growth** (45° printability along `BuildDirection`, `EnableOverhangFilter`, `SupportNonDesignOverhangs` with island-bypass protection for `NonDesign` features over `FluidVoid`/`KeepOut`).
  - Physical `FilterRadiusMm` (voxel-size-independent minimum feature size), `TargetVolumeFraction`, `VoxelSizeMm`, `FdmZStiffnessRatio` (transversely isotropic Z stiffness), and configurable convergence / iteration caps.
  - Keep a clear, transparent thin-wall resolution check (warn or fail cleanly when `VoxelSizeMm` cannot resolve critical `NonDesign` walls — never silently drop thin walls).
- **Outputs & Metrics Contract:**
  - Export guaranteed-watertight world-coordinate binary STL (`geometry.topopt` and `geometry.solid`),
  - Export zlib-compressed binary VTK `ImageData` `.vti` (`field.topopt.density`) + compact compressed density archive (`field.topopt.field` / binary grid metadata),
  - Publish full `TopoOpt_*` metrics (`TopoOpt_Iterations`, `TopoOpt_ComplianceNmm`, `TopoOpt_StrainEnergyJ`, `TopoOpt_VolumeFraction`, `TopoOpt_GraynessPercent`, `TopoOpt_OverhangViolationPercent`, `TopoOpt_FilterRadiusMm`, `TopoOpt_Converged`, `TopoOpt_ActiveVoxels`, `TopoOpt_FreeDesignVoxels`, `TopoOpt_EquilibriumError`, `TopoOpt_WallTimeSeconds`, and per-load-case applied/reaction force bookkeeping).
- **Performance, Parallelism & Safety Boundaries:**
  - **Multi-core native CPU execution** (`Parallel.For` / SIMD vectorization, respecting configured thread count and deterministic reduction order where required).
  - **Low memory footprint:** avoid assembling massive global sparse matrices where feasible; respect FluidForge's `MaxRamGb` and `TimeoutSeconds` boundaries cleanly.
  - **No silent degradation:** never fall back silently to a slow serial solver; log solver iterations, residual norms, wall time, and convergence status transparently, and fail fast if equilibrium or convergence gates fail.
  - **Target runtime:** realistic thin-frame / bracket cases at `1.5 mm` voxel pitch complete in **seconds** on multi-core CPU, and fine thin-wall grids down to **`~0.6 mm`** remain practically solvable within workstation/server RAM budgets.

#### C. Exact Mathematical & Algorithmic Formulation — **Intentionally Left Open (Pre-Coding Design Step)**
> **Instruction to implementing agent:** Before writing the solver implementation for WP 7.5-FEM.2, present a short, crisp mathematical & algorithmic design proposal (and get user sign-off) specifying:
> 1. **Elasticity linear solver & preconditioner:** e.g., matrix-free Geometric Multigrid (GMG) preconditioned CG vs. semi-coarsened GMG vs. alternative coarse-grid / deflated preconditioners, smoother choice, coarse-grid solver, and floating-point precision strategy (`float32`/`float64` mixed vs. pure `float64`).
> 2. **Optimization & continuation method:** e.g., Optimality Criteria (OC) vs. Method of Moving Asymptotes (MMA), penalty continuation schedule, projection / crisp-boundary strategy, and handling of design-dependent self-weight sensitivities.
> 3. **Overhang filter & sensitivity propagation:** exact AM overhang operator & adjoint derivation (e.g., Langelaar 2016 `Cross5`/`Moore9` or an improved smooth variant) and how inner volume-bisection overhead is kept fast.
> 4. **C# voxelization & watertight isosurface extraction:** exact closed-mesh inside test (parity/winding without external libraries) and watertight Marching Cubes / Dual Contouring STL export.

#### D. Mandatory Quantitative Verification Suite (C# xUnit)
- [ ] **Sensitivity / Adjoint Verification:** Finite-difference gradient check against analytical sensitivities (including density filter, overhang filter, projection, and self-weight) to `< 1e-4` relative error.
- [ ] **Equilibrium Gate:** $\|\Sigma F + \Sigma R\| / \text{scale} \le 10^{-3}$ verified across single-load and multi-load cases.
- [ ] **Physics Agreement vs. CalculiX:** Cantilever & MBB beam compliance/deflection validated against `CalculiX C3D10` reference values.
- [ ] **AM Printability & Watertightness:** `TopoOpt_OverhangViolationPercent` near 0% under both `[0,0,1]` and rotated `BuildDirection`; exported binary STL is strictly watertight and non-inverted.
- [ ] **Thin-Frame Stress Benchmark:** Thin-frame test cases at `1.5 mm` and `0.6 mm` converge cleanly without stalls or silent slow fallbacks, demonstrating clear multi-core scaling and low memory usage.
- [ ] **Determinism & Cleanup:** Repeated runs with identical inputs produce identical metrics; zero legacy Python grower files or references remain.

---

### WP 7.5-FEM.3 — FEM Preset Redesign, Optimization-vs-Verification Decoupling & Local Geometry-Aware Sizing

**Problem Solved:** Current FEM presets (`Fem:StaticLinear:*` in `SimulationPresets.cs`) are calibrated on textbook solids:
1. A single global scalar $t_{\min}$ (`WallThicknessEstimator`) forces `ElementsThroughThickness = 3` globally across the whole part, triggering `MaxElements` collisions and `Exploration` downgrades on thin-walled/ribbed parts.
2. `StandardFine` runs **two full solves (`h` and `h/1.5`, ~4.4× total work)** on **every single variant** in an optimization loop (unlike CFD's calibrate-once + verify Top-K Champions workflow).
3. Complex PicoGK STLs accumulated ad-hoc exceptions (`ResolveCurvatureElementsPerCircle` throttling 48 → 12; `skipCurvatureField` disabling curvature refinement completely on pre-remeshed STLs > 5,000 facets), making real organic parts behave differently from the 13 analytical benchmarks.
4. Hardware limits (`MaxElements`) are hardcoded inside physics accuracy presets, and preset names are restricted to `Fem:StaticLinear:*` despite `Buckling`/`Frequency` support and the new C# grower.

**Concrete Solution:**
- **Decouple Optimization-Loop Runs from Double-Mesh Convergence Verification:**
  - Mirror FluidForge's CFD architecture:
    - **Optimization loop evaluations** run a **single calibrated production mesh** per variant (avoiding 3.4× `h/1.5` solves on every dominated candidate).
    - **Reference / Calibration & Top-K Champions (`ChampionVerification`)** run the full `h` vs. `h/1.5` convergence + stress-singularity check; champions passing it receive `ResultGrade: Final`.
    - Standalone single-part `StandardFine` checks keep the full `h` vs. `h/1.5` check enabled by default.
- **Decouple Hardware Limits (`MaxElements`) from Physics Accuracy Presets:**
  - Move `MaxElements` out of physics-preset overrides and derive/bound it from the user's hardware/RAM budget (`MaxRamGb` from `plan_phase7_5_consolidation_and_ux.md` WP 7.5.5) or machine config, keeping physics presets focused purely on discretization accuracy.
- **Local Thickness-Aware Sizing & Consistent PicoGK STL Pipeline:**
  - Upgrade `WallThicknessEstimator.cs` from returning only one global scalar $t_{\min}$ to producing a **per-vertex / local surface thickness field** $t(\mathbf{x})$ (clamped cleanly against slivers/noise).
  - Combine local thickness sizing $h_{\text{thick}}(\mathbf{x}) = t(\mathbf{x}) / n_t$ with `CurvatureSizeField` $h_{\text{curv}}(\mathbf{x})$ into a single smooth, graded Gmsh `.pos` background size field $h(\mathbf{x}) = \min(h_{\text{global}}, h_{\text{thick}}(\mathbf{x}), h_{\text{curv}}(\mathbf{x}))$ (with controlled spatial gradation so thin ribs/walls get locally resolved while massive bulk blocks stay coarse!).
  - Align `StlSurfaceRemesher.cs` with this local sizing field (adaptive target edge length per region instead of one uniform global `0.8 * h`) so fine PicoGK STLs can be decimated cleanly **without** losing thin features or forcing `skipCurvatureField` / `CurvatureThrottle` workarounds.
- **Clean Preset Naming & Topology Optimizer Presets:**
  - Generalize structural FEM preset names across `StaticLinear`, `Buckling`, and `Frequency` (e.g., `Fem:Structural:FastAndDirty|Medium|StandardFine` or per-analysis aliases while preserving `Fem:StaticLinear:*` as backward-compatible aliases).
  - Add curated presets for the new native C# topology optimizer (`TopoOpt:FastAndDirty`, `TopoOpt:Medium`, `TopoOpt:StandardFine` — defining voxel resolution guidance, filter ratio, overhang policy, and convergence tolerances).
- **Schema & Documentation Sync:** Update `SimulationPresets.cs`, `schemas/fem.schema.json`, `docs/fem-guide.md`, `docs/physics-presets.md`, `docs/config-reference.md`, and Control Room preset catalog (`studio/shared/presets.ts`, `briefHelp.ts`).

**Acceptance Criteria:**
- [ ] All 13 analytical cases in `--verify-fem` pass within documented accuracy tolerances (`<= 2%` `StandardFine`, `<= 5%` `Medium`, `<= 15%` `FastAndDirty`).
- [ ] New **multi-thickness ribbed PicoGK part benchmark** demonstrates drastic element reduction compared to uniform global $t_{\min}/3$ sizing while preserving peak stress accuracy within tolerance and avoiding `skipCurvatureField` divergence.
- [ ] Optimization loops run ~3–4× faster by verifying `h` vs. `h/1.5` only on reference & Top-K Champions while preserving `ResultGrade: Final` integrity.
- [ ] `PresetAndSchemaTests` and `HandbookCoverageTests` pass cleanly.

---

### WP 7.5-FEM.4 *(Independent Standalone Work Step)* — Error-Driven FEM Adaptive Mesh Refinement (FEM-AMR)

> **Independence & Scope:** This work package is strictly **independent and modular** — it can be implemented and validated on its own **after** WP 7.5-FEM.1–3 are merged. Scope is strictly **FEM-only** (CFD-AMR is intentionally excluded due to turbulent boundary-layer prism constraints and low ROI on internal/CHT flows).

**Problem Solved:** Even with local geometry-aware sizing (WP 7.5-FEM.3), the mesher does not know *a priori* where the highest stress gradients and load paths occur under a given load case. Solution-driven AMR concentrates elements strictly where the discretization error is high, reducing element counts by **50–80%** (and correspondingly RAM, runtime, and disk space) at the same stress accuracy — 100% deterministically, with zero ML training and zero GPU requirement.

**Concrete Solution (Deterministic 2-Pass Static/Iterative AMR):**
- **Configuration (`FemAdaptationOptions` on `FemOptions`):**
  - `Enabled` (`false` by default until benchmark-verified, then opt-in or integrated into presets),
  - `MaxPasses` (default `1` or `2` adaptation cycles),
  - `TargetRelativeError` (default `0.02` = 2% energy-norm error target),
  - `MinElementSizeMm` (hard lower bound $h_{\min}$ to prevent runaway refinement),
  - `MaxRefinementRatioPerPass` (e.g., `2.5`–`3.0` for smooth gradation),
  - `Backend`: `"GmshPos"` (default, zero new dependencies) or `"Mmg3d"` (optional LGPLv3 CLI backend).
- **Pass 1 — Fast Coarse Solve:**
  - Generate an inexpensive coarse `C3D10` mesh and run `CalculiX` (typically a few seconds).
- **Deterministic Error Estimator (`src/FluidForge/Solvers/Fem/FemErrorEstimator.cs`):**
  - Compute per-element discretization error using **Zienkiewicz–Zhu (ZZ / Superconvergent Patch Recovery)** stress jump (comparing element Gauss-point stresses against recovered continuous nodal stresses in the energy norm) and/or strain-energy gradient.
  - Convert local error ratios into a smooth target element size field $h_{\text{adapt}}(\mathbf{x})$, intersected with geometry sizing (`min(h_geom, h_adapt)`) and strictly clamped by `[h_min, h_max]`.
  - **Singularity Guard (Critical):** Integrate with `FemSingularityDetector` / high-growth sharp-corner detection so elastic stress singularities (sharp re-entrant corners, rigid clamp edges) are capped and never drain the element budget.
- **Remeshing Backends:**
  - **Stage A — `GmshPos` (Zero New Dependencies, Implement First):**
    - Write `adapt_size_field.pos` (reusing existing `CurvatureSizeField.WritePos` infrastructure) and invoke `Gmsh` for clean isotropic adapted `C3D10` remeshing.
  - **Stage B — `Mmg3d` (Optional Upgrade, LGPLv3 CLI Worker):**
    - Add an isolated `Mmg3dRemesher` invoking `mmg3d_O3` on Medit `.mesh`/`.sol` files (supporting both isotropic and **anisotropic** metric tensors — stretched elements along thin walls/fillets with sharp-edge preservation), followed by quadratic `C3D10` mid-edge node elevation + Jacobian validation.
    - Keep `mmg3d` strictly optional (detected via capability probe like `ccx_pastix`; fails fast with clear message if explicitly requested while unavailable).
- **Pass 2 — Adapted Solve & Full Physics Gates:**
  - Solve the adapted `C3D10` mesh in `CalculiX`, run full equilibrium, Clapeyron energy, and Jacobian validity gates, and report `Fem_AmrPasses`, `Fem_AmrEstimatedError`, and `Fem_AmrElementReductionRatio`.
- **Optional Deterministic Warm-Start in Optimization Loops:**
  - Allow spatial interpolation of the converged AMR sizing field from the reference/nearest previous candidate as the initial background field for subsequent similar candidates (purely deterministic, zero NN/GNN overhead).

**Acceptance Criteria:**
- [ ] Unit tests for `FemErrorEstimator` (zero error on uniform tension / constant-stress patch test; localized refinement strictly around stress raisers; hard $h_{\min}$ & singularity cap enforced).
- [ ] `--verify-fem` with `Adaptation.Backend = "GmshPos"` reaches `StandardFine` accuracy ($\le 2\%$) on `PlateWithHole`, `KirschSmallHole`, `PlateWithHole3D`, and filleted `L-bracket` with **50–80% fewer elements** than uniform sizing.
- [ ] Sharp-corner `L-bracket` (Williams singularity) does **not** trigger runaway refinement and still flags the singularity cleanly.
- [ ] (Stage B) `Mmg3d` backend passes the same verification suite when `mmg3d` is installed and skips/fails cleanly when absent.

---

## 4. Recommended Implementation Order

1. **WP 7.5-FEM.1** *(Quick Win, Low Risk)* — Compressed binary `.vtu` + intermediate cleanup → immediate 80–95% disk relief across all FEM runs.
2. **WP 7.5-FEM.2** *(Core Upgrade — after brief math-design sign-off)* — Remove Python grower, ship native multi-core C# (.NET 9) AM topology optimizer with full verification suite.
3. **WP 7.5-FEM.3** *(Preset & Sizing Overhaul)* — Decouple optimization vs. champion convergence, decouple `MaxElements` from physics presets, implement local thickness-aware sizing & consistent PicoGK STL remeshing.
4. **WP 7.5-FEM.4** *(Independent Standalone Step)* — Add error-driven FEM-AMR (`GmshPos` first, optional `Mmg3d` second).

---

## 5. Overall Verification Checklist

- [ ] `dotnet build FluidForge.sln` and `dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5"` pass with zero regressions.
- [ ] `ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests` pass.
- [ ] `scripts/topology/voxel_simp_langelaar.py` and legacy Python topology transport are completely removed.
- [ ] Native C# grower passes all 6 verification test categories (adjoint/FD, equilibrium, CalculiX agreement, overhang/watertightness, 1.5 mm & 0.6 mm thin-frame benchmark, determinism).
- [ ] `--verify-fem` suite passes all presets and verifies both local thickness-aware sizing and standalone FEM-AMR accuracy/element savings.
