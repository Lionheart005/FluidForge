# Phase 7.5 — FEM & Topology Optimization Improvements Implementation Plan

> **Status:** **Implemented & Verified on `feat/phase7-5-consolidation` (2027-01-02; Peer Reviewer `APPROVE`; Stage B `Mmg3d` intentionally deferred per Stage A scope)**  
> **Parent Milestone:** [Phase 7.5 — Consolidation, Agent Guardrails, Resource Boundaries & Control Room UX](plan_phase7_5_consolidation_and_ux.md)  
> **Key Decisions Locked In:**
> 1. **Retire the Python topology optimizer completely:** Remove `scripts/topology/voxel_simp_langelaar.py` (and its Python/PyAMG/SuperLU subprocess bridge) and build a **new native C# (.NET 9) AM topology optimizer ("Grower")** inside `src/FluidForge/Solvers/Fem/`.
> 2. **Grower math decided (2026-12-30):** The grower finds the **least material that meets the requirements**; the user no longer guesses a volume fraction. Formulation: MMA, matrix-free multigrid, 45° printability filter with short bridges (`WP 7.5-FEM.2`, sections C–E). CalculiX results are fed back to the grower (`WP 7.5-FEM.2B`).
> 3. **Solve all structural FEM bottlenecks systematically:** Binary/compressed outputs & cleanup (`WP 7.5-FEM.1`), native C# grower (`WP 7.5-FEM.2`) with CalculiX feedback (`WP 7.5-FEM.2B`), verification strategy, local thickness-aware sizing and preset redesign as three separate packages (`WP 7.5-FEM.3A–C`), and an **independent standalone FEM-AMR work step** (`WP 7.5-FEM.4`, started only if measurements after 3B show the need; FEM-only; CFD-AMR explicitly out of scope).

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
             • Minimizes material while meeting all requirements in every load case
             • Enforces 45° self-supporting AM printability (plus short bridges) along BuildDirection
             • Exports the compressed binary density field as its primary result
                    │
                    ▼
  Step 3: Solid Reconstruction (PicoGkSimpReconstruct)
             Builds the solid directly from the interpolated density field and fuses NonDesign interfaces
                    │
                    ▼
  Step 4: Independent Structural Verification (Gmsh + CalculiX C3D10)  [WP 7.5-FEM.1, .3, .4]
             Independent "test rig" on smooth quadratic tetrahedra:
             • Evaluates real notch/peak von Mises & principal stresses, safety factors,
               displacements, optional buckling (*BUCKLE) and modal (*FREQUENCY)
             • Enforces hard physics gates (equilibrium, Clapeyron energy, Jacobian validity,
               mesh convergence & singularity detection)
             • Feeds its findings back to Step 2 (max. 3 corrections)         [WP 7.5-FEM.2B]
             • Accepted design is delivered with STL + print sheet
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
- [x] Compressed binary `job.vtu` is **≥ 5× smaller** than the legacy ASCII `.vtu` on a 100k+ element mesh and loads cleanly in VTK/ParaView/PyVista. *(Measured: 12.67× smaller on 105k-elem mesh, Live-PyVista verified; commit `35e9601`.)*
- [x] No `refined/input_mm.stl` duplication, and `mesh.msh` / `size_field_*.pos` are cleaned automatically when `KeepMeshIntermediates = false`.
- [x] All numerical FEM metrics, gates, and `--verify-fem` benchmarks remain unchanged.

---

### WP 7.5-FEM.2 — Native C# (.NET 9) AM Topology Optimizer ("Grower") — Complete Replacement of Python Worker

**Problem Solved:** The legacy Python worker (`scripts/topology/voxel_simp_langelaar.py`) is single-core capped (`OMP_NUM_THREADS=1`), relies on explicit sparse matrix assembly + per-iteration CSR→BSR/PyAMG rebuilds, silently falls back to slow single-threaded SuperLU on thin frames (18 s vs. >150 s), stalls toward fine voxels (~0.6 mm), and forces heavy Python/Conda dependencies (`pyamg`, `trimesh`, `skimage`).

**Hard Decision:** **Completely retire and remove the Python Langelaar grower** and replace it with a **native, multi-core C# (.NET 9) AM topology optimizer** directly inside `src/FluidForge/Solvers/Fem/Topology/`.

#### A. Removal / Cleanup Scope
> **Order:** keep the Python worker as a comparison reference until the C# grower passes section F, then delete it as the last step of this work package. Python itself stays required for the BoTorch/pymoo optimizers.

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
  - `BuildDirection` is set by the user; the grower does not search over orientations.
  - Enforce **self-supporting AM overhang-free growth** (45° printability plus short bridges, see C.2 and C.9, `EnableOverhangFilter`, `SupportNonDesignOverhangs` with island-bypass protection for `NonDesign` features over `FluidVoid`/`KeepOut`).
  - **Default objective: least material** under the given requirements (C.1). `TargetVolumeFraction` remains only as an explicit legacy mode.
  - `FilterRadiusMm`, `VoxelSizeMm`, layer stiffness, convergence and iteration caps are **proposed automatically** (section E); explicit project values always win. Resolutions are chosen freely per project.
  - Keep a clear, transparent thin-wall resolution check (warn or fail cleanly when `VoxelSizeMm` cannot resolve critical `NonDesign` walls — never silently drop thin walls).
- **Outputs & Metrics Contract:**
  - **Primary result: the density field.** `PicoGkSimpReconstruct` builds the solid directly from the interpolated field (C.11), so no separate isosurface extraction has to be written. `geometry.topopt` and `geometry.solid` stay available as watertight STLs, produced by the PicoGK reconstruction step; adapt `ProducedArtifacts` and `WorkflowValidator` accordingly.
  - Export zlib-compressed binary VTK `ImageData` `.vti` (`field.topopt.density`) + compact compressed density archive (`field.topopt.field` / binary grid metadata),
  - Publish full `TopoOpt_*` metrics (`TopoOpt_Iterations`, `TopoOpt_ComplianceNmm`, `TopoOpt_StrainEnergyJ`, `TopoOpt_VolumeFraction`, `TopoOpt_GraynessPercent`, `TopoOpt_OverhangViolationPercent`, `TopoOpt_FilterRadiusMm`, `TopoOpt_Converged`, `TopoOpt_ActiveVoxels`, `TopoOpt_FreeDesignVoxels`, `TopoOpt_EquilibriumError`, `TopoOpt_WallTimeSeconds`, `TopoOpt_MaterialVolumeMm3`, `TopoOpt_Utilization_<Requirement>`, `TopoOpt_ConnectedComponents`, and per-load-case applied/reaction force bookkeeping).
- **Performance, Parallelism & Safety Boundaries:**
  - **Multi-core native CPU execution** (`Parallel.For` / SIMD vectorization, respecting configured thread count and deterministic reduction order where required).
  - **Low memory footprint:** avoid assembling massive global sparse matrices where feasible; respect FluidForge's `MaxRamGb` and `TimeoutSeconds` boundaries cleanly.
  - **No silent degradation:** never fall back silently to a slow serial solver; log solver iterations, residual norms, wall time, and convergence status transparently, and fail fast if equilibrium or convergence gates fail.
  - **Target runtime (4-core laptop, from the prototype in C.10):** one thin-frame solve at `1.5 mm` in a few seconds; a complete run with ~180 k voxels and 2 load cases in ≤ 3 minutes and < 1 GB. Thin frames at `0.6 mm` take tens of seconds per cold solve, so a complete run takes considerably longer. TwoTierRing at the required `0.9 mm` (~2 M voxels) extrapolates linearly to roughly 20 minutes and 5 GB; this is an estimate, not a measurement.

#### C. Mathematical & Algorithmic Formulation (Decided 2026-12-30)

> Agreed with the project owner. It replaces the former "intentionally left open" design step. Items marked **[not prototyped]** need their own proof before they become default. Measured evidence is in C.10.

**C.1 Design question: least material that meets the requirements**

The legacy grower answered "what is the stiffest shape with 35 % material?", and the 35 % was a guess. The new grower answers "what is the least material that holds?":

$$\min_{x}\; M(x) = \sum_e v_e\,\xi_e(x)\,(1 + \mu\,\xi_e^{\text{prev}}) \quad \text{s.t.} \quad g_j = \frac{r_j(\xi)}{\bar r_j} - 1 \le 0 \;\; (j = 1 \dots m), \qquad K(\xi)\,u_l = f_l(\xi), \qquad 0 \le x_e \le 1$$

- $x$: design variable per free voxel; $\xi$: printed density after C.2; $l$: load case; $\mu = 0$ except when an alternative form is requested (C.8).
- Every requirement $r_j$ is a *response* that supplies a value and its derivative $\partial r_j/\partial \xi$. The optimizer knows nothing else about it, which keeps the grower open to new problems. Define a small internal interface (e.g. `ITopologyResponse`).
- **First release:** material volume, displacement at a load zone, compliance per load case. **Later, without optimizer changes:** eigenfrequency, displacement at any zone, thermal compliance.
- **Only a safety factor is given (no displacement limit):** the compliance limit of each load case is the internal set screw, starting at $\bar c_l = 2.5\,c_l(\text{solid design space})$. WP 7.5-FEM.2B then corrects it from the CalculiX result. The grower itself never claims a stress result: voxel staircases produce false stress peaks.
- **Legacy mode:** an explicitly set `TargetVolumeFraction` still selects "minimum compliance at fixed volume". It is no longer the default.

**C.2 From design variable to printable density** ($x \rightarrow \tilde\rho \rightarrow \bar\rho \rightarrow \xi$)

1. **Minimum thickness (filter, radius $R$ in mm):** $\tilde\rho_e = \sum_i w_{ei} x_i / \sum_i w_{ei}$ with $w_{ei} = \max(0, R - \lVert x_e - x_i \rVert)$.
2. **Crisp edges (projection, $\eta = 0.5$):** $\bar\rho = \dfrac{\tanh(\beta\eta) + \tanh(\beta(\tilde\rho - \eta))}{\tanh(\beta\eta) + \tanh(\beta(1-\eta))}$, with $\beta$ = off → 2 → 4 → 8 at the end of the run. **Mandatory:** without this step thin struts stay half-dense, and the cut at 0.5 removes their middle and leaves spikes at both ends.
3. **Printability (Langelaar 45° filter, layer by layer from the bed up):** $\xi_i = \operatorname{smin}(\bar\rho_i, \Xi_i)$ with
   $\Xi_i = \big(\sum_{k \in S_i} \xi_k^P\big)^{1/Q}$ over the 5 supporting voxels $S_i$ below, $P = 40$, $Q = P + \ln 5 / \ln 0.5$, and
   $\operatorname{smin}(a,b) = \tfrac12\big(a + b - \sqrt{(a-b)^2 + \varepsilon} + \sqrt\varepsilon\big)$, $\varepsilon = 10^{-4}$.
   Clamp $\xi_k \ge 10^{-5}$ before raising to $P$; a floor of $10^{-9}$ underflowed and produced NaN in the prototype.
4. **Short bridges [not prototyped]:** FDM can span short horizontal gaps when both ends rest on supported material. Replace $\Xi_i$ by $\max(\Xi_i, B_i)$, where $B_i$ is the best horizontal line through voxel $i$ of length $\le L_{br}$: $B_i = \max_{\text{lines}} \min(\Xi_{\text{start}}, \Xi_{\text{end}}, \bar\rho \text{ along the line})$, using the same smooth min/max. It only reads $\Xi$ from the layer below, so the layer-by-layer evaluation stays explicit. Starting values: $L_{br} = 5$ mm for FDM, $0$ for metal LPBF and when no printing process is given. Stays off until its own gradient and printability tests pass.

5. **Enforced minimum thickness (robust formulation, Wang, Lazarov & Sigmund 2011):** as soon as $\beta$ is on, run the chain twice from the same $\tilde\rho$: the **nominal** design $\xi$ with $\eta = 0.5$ (material, export) and a **thinner** design $\xi^E$ with $\eta_E = 0.75$ (mechanics). Requirements are evaluated on the thinner design: a strut that is too thin vanishes there, contributes nothing, and is therefore either thickened or dropped by the optimizer.
   - So that the limits still refer to the real part, use $g_j = \dfrac{r_j(\xi^E)}{\kappa_j\,\bar r_j} - 1$ with $\kappa_j = r_j(\xi^E)/r_j(\xi)$, updated every 4 iterations and before acceptance.
   - With $\eta_E = 0.75$ the guaranteed thickness is about the filter radius, therefore $R = d_{\min}$ (**not** $d_{\min}/2$) and $h \le d_{\min}/3$.

`NonDesign` voxels are fixed to 1; `FluidVoid` and `KeepOut` are excluded from the grid. Densities between 0 and 1 exist only during the search, because without them there is no usable gradient. The exported part is strictly 0/1 (cut at $\xi = 0.5$).

**C.3 Material law and voxel element**

- **SIMP:** $E(\xi) = E_{\min} + \xi^p (E_0 - E_{\min})$, $E_{\min} = 10^{-6} E_0$, $p = 1 \rightarrow 3$ in steps of 0.5. With self-weight, keep the existing law that is linear below $\xi = 0.1$ (Bruyneel & Duysinx).
- **Element:** 8-node voxel with 9 incompatible bending modes, statically condensed: $K_e = K_{uu} - K_{u\alpha} K_{\alpha\alpha}^{-1} K_{\alpha u}$. All voxels are identical cubes, so this is one precomputed 24 × 24 matrix and costs nothing at run time. The plain voxel element used today is 13 % too stiff for a wall of 2 voxels (C.10).
- **Print layers:** the elasticity matrix uses $E_z$, $G_{xz}$, $\nu_{xz}$ of the material library in the build frame. The user no longer sets `FdmZStiffnessRatio` by hand.

**C.4 Linear solver: matrix-free multigrid**

- Outer loop: preconditioned conjugate gradients in `float64`. Preconditioner: one geometric multigrid V-cycle in `float32`.
- The fine level is matrix-free (one element matrix times $E_e$). Coarse levels use exact Galerkin element matrices $K_c = \sum_{i=1}^{8} P_i^T K_i P_i$; on the first coarse level this reduces to $\sum_i E_i M_i$ with 8 precomputed matrices $M_i$. Mask supported DOFs in the fine element matrices before coarsening.
- Smoother: 4th-kind Chebyshev, degree 3, with 3 × 3 block Jacobi; $\lambda_{\max}$ from a few power iterations times 1.15.
- Coarsest level (≤ 500 nodes, always at least 2 levels): dense Cholesky after diagonal scaling. Drop near-zero pivots ($< 10^{-5}$); without this the prototype returned NaN on some grids.
- Tolerance $10^{-4}$ in the loop with warm start, $10^{-6}$ for the final evaluation. If a solve does not converge, stop with a clear error. No silent fallback.
- Determinism: two-colour z-slab assembly and fixed-block reductions, so the summation order does not depend on the thread count.
- **Known weakness:** on thin frames the iteration count varies (34–128). The likely cause is bars that do not line up with the coarse cells; this is not yet investigated.

**C.5 Sensitivities (adjoint)**

- General response: solve $K\lambda = -\partial r/\partial u$, then $\dfrac{dr}{d\xi_e} = \dfrac{\partial r}{\partial \xi_e} + \lambda^T\Big(\dfrac{\partial K}{\partial \xi_e} u - \dfrac{\partial f}{\partial \xi_e}\Big)$.
- Compliance and displacement at the loaded zone in load direction need **no** extra solve: $\dfrac{dc}{d\xi_e} = -E'(\xi_e)\,u_e^T K_0 u_e + 2\,u_e^T \dfrac{\partial f_e}{\partial \xi_e}$. The second term is self-weight.
- Chain back to $x$ in reverse order: printability filter from the top layer down, projection derivative, transposed filter.

**C.6 Update: Method of Moving Asymptotes (MMA, Svanberg 1987)**

Each iteration replaces the objective and every requirement by a convex separable approximation:

$$\tilde g_j(x) = c_j + \sum_e \Big[\frac{p_{je}}{U_e - x_e} + \frac{q_{je}}{x_e - L_e}\Big], \qquad x_e(\lambda) = \operatorname{clip}\Big(\frac{\sqrt{p_e}\,L_e + \sqrt{q_e}\,U_e}{\sqrt{p_e} + \sqrt{q_e}},\; \alpha_e,\; \beta_e\Big), \qquad p_e = p_{0e} + \sum_j \lambda_j p_{je}$$

($q_e$ analogous.) $\lambda_j \ge 0$ is the "price" of requirement $j$. A violated requirement becomes more expensive and pulls material towards the voxels that help it most.

- $p_{je} = (U_e - x_e)^2 (1.001\,g^+ + 0.001\,g^- + 10^{-5}/n)$, $q_{je} = (x_e - L_e)^2 (0.001\,g^+ + 1.001\,g^- + 10^{-5}/n)$, where $g^\pm$ are the positive and negative parts of the gradient.
- Asymptotes start at $x \pm 0.5$, then widen by 1.2 (steady) or shrink by 0.7 (oscillating). Move limit 0.2.
- If $r_j/\bar r_j > 2$, use $\ln(r_j/\bar r_j) \le 0$ instead; this keeps the first steps stable.
- The dual problem has only $m$ unknowns and is solved by cyclic bisection in $\lambda_j$.
- **Why not Optimality Criteria (OC):** OC suits one volume constraint. MMA handles several requirements with gradients of either sign, and it applies the printability filter once per iteration instead of up to 30 times in the OC volume bisection.

**One iteration:** `x → printed density ξ (C.2) → solve all load cases (C.4) → values and gradients (C.5) → MMA step (C.6)`. Start from uniform $x = 0.5$. About 50–70 iterations in total: raise $p$, let the shape settle, then raise $\beta$.

**Stop and accept:** the largest change and the constraint errors are below tolerance and the final $p$ and $\beta$ are reached. Then cut at 0.5, **solve the 0/1 design again**, and accept it only if every requirement still holds, all solid voxels are connected, and the spike check passes: no free tips and at most 5 % of the solid voxels in features only one voxel thick (starting value). If the spike check fails, continue iterating at the final $\beta$; if it still fails at the cap, report it. Never hide it by smoothing. Hitting the iteration cap is reported as "not converged".

**C.7 Self-weight and connectivity**

- Self-weight is always on. It is usually small (TwoTierRing: about 17 N next to 300 N installation load and 16 bar pressure), but without it an unloaded region has no mechanical reason to be attached.
- Hard check without parameters: flood fill over the solid voxels. Disconnected parts reject the design (`TopoOpt_ConnectedComponents` must be 1).

**C.8 Really different forms (Design Freedom 4–5)**

Different starting patterns gave nearly the same shape (79–93 % overlap). A distinct form needs repulsion: $\mu > 0$ in C.1 makes material more expensive wherever an earlier solution already has it. $\mu = 3$ gave a feasible, clearly different shape (10 % overlap) that needed 44 % instead of 31 % material. $\mu = 1$ had not met the limits after 48 iterations. Start with $\mu = 3$ and always compare alternatives by their real material use, without the repulsion term. Growing many variants coarsely and refining only the best is a later option **[not prototyped]**.

**C.9 Print supports: decision**

- **One run with the 45° rule plus short bridges.** No second "free growth + added supports" run, no support switch, no search over build directions; the user sets the build direction, because large parts often fit the printer only one way.
- Reason: free growth plus supports needed more total material in all three test cases (C.10). Supports that stay on the part are simply material, and the 45° grower already places them so that they can also carry load.
- Supports may stay on the part. They are then part of the STL and of the CalculiX check. Only `FluidVoid` and `KeepOut` must stay free, which reconstruction already guarantees.
- Not covered by the tests: very long, slender horizontal members. Revisit this decision only if a real part shows a clear disadvantage.

**C.10 Evidence from the throwaway prototype (2026-12-30)**

C# / .NET 10 on a 4-core laptop (i7-1185G7, 16 GB). Simple clamped blocks and one frame, not real parts. Not part of the repository.

| Test | Result |
|---|---|
| Gradients vs. finite differences (filter + projection + 45° filter) | relative error ≤ 3·10⁻⁶ |
| Thin frame (240 × 160 × 160 mm, 6 mm bars), one cold solve to 10⁻⁵ | 1.5 mm: 23 k voxels, 2.4 s · 1.0 mm: 77 k, 3.6 s · 0.6 mm: 358 k, 35 s, 0.8 GB |
| 184 k voxels, 2 load cases, full iteration | 1.8 s per iteration, 0.45 GB peak |
| Least material, displacement limit 2.5 × solid block | 29.6 % material found, both limits met within 0.4 %, no unsupported voxels |
| Same design after the 0/1 cut | about 5 % stiffer than required |

For scale: the Python grower is documented at 17 min for 45 iterations (about 22 s each) and 11.2 GB for 186 k voxels on TwoTierRing. That is a different geometry and possibly a different machine, so it is not a like-for-like comparison.

| Wall thickness in voxels | 1 | 2 | 3 | 4 |
|---|---|---|---|---|
| Deflection / beam theory, element used today | 0.645 | 0.873 | 0.935 | 0.959 |
| Deflection / beam theory, incompatible modes | 0.991 | 0.991 | 0.991 | 0.992 |

| Total material in % of the block (supports at 20 % density) | Strict 45° | Free growth + supports |
|---|---|---|
| Load at the bottom | **31.0** | 35.8 |
| Load at mid height | **32.5** | 37.0 |
| Load between two walls | **38.4** | 39.6 |

**Minimum thickness and spikes** (36 × 18 × 12 voxels, thin struts provoked on purpose, one run each):

| Variant | Features only 1 voxel thick | Free tips | Material | Limits before the cut |
|---|---|---|---|---|
| Legacy logic: fixed volume, no projection, $R$ = 2 voxels | 47.5 % | 6 | 25 % (prescribed) | not applicable |
| $R$ = 1.5 voxels (earlier version of this plan) | 64 % | 8 | 22.7 % | missed by up to 29 % |
| $R$ = 3 voxels | 23.4 % | 0 | 29.5 % | met |
| **$R$ = 3 voxels + enforced minimum thickness** | **3.8 %** | **0** | 33.6 % | met |

Enforcing the thickness cost about 10 % more run time and 14 % more material than the larger radius alone. All other tests in C.10 ran without it, so their material values are optimistic. The remaining 3.8 % were not investigated.

**C.11 Hand-over: from grower voxels to the printed STL and to CalculiX**

```text
Grower grid (calculation resolution)  →  density field file  →  PicoGK (part resolution, usually finer)  →  STL  →  Gmsh  →  CalculiX
```

1. The grower writes one density per voxel plus origin, voxel size and build rotation (`field.topopt.field`). No STL is involved at this point.
2. `PicoGkSimpReconstruct` wraps the field in a small C# class implementing PicoGK's `IImplicit`: for any point it returns a signed distance-like value. PicoGK evaluates it on its own, finer voxel grid through `Voxels(IImplicit, BBox3)`. The generated shape is therefore data-driven; no code geometry has to be written for it.
3. The value comes from trilinear interpolation of the **mapped-back density** $\varphi = \text{projection}^{-1}(\xi)$, i.e. the crisping step of C.2 is inverted. The surface $\varphi = 0.5$ is the same as $\xi = 0.5$, but it passes smoothly between voxel centres instead of along voxel edges. Convert to a distance with $d = (0.5 - \varphi)/\lVert\nabla\varphi\rVert$ (negative inside), limited near vanishing gradients.
4. PicoGK then adds the **exact** `NonDesign` geometry and subtracts the exact `FluidVoid` and `KeepOut`. Mounts, holes and channels never come from grower voxels.
5. PicoGK exports the STL. Material volume, mass, print sheet and the CalculiX check all refer to this STL, not to the grower voxels. The grower's own numbers are predictions; the difference in volume and displacement is reported and corrected by the feedback loop (WP 7.5-FEM.2B).
6. Loads and supports are defined by zones and applied twice: to the voxel faces in the grower and to the STL surface in CalculiX. Applied totals must agree (existing `CrossSolverLoadConsistencyTests`).

**Smoothing.** PicoGK's STL export neither smooths nor simplifies. Round surfaces come from the in-between values of step 3, not from a smoothing step.

- The Gaussian filter of the Python export is not ported.
- After the grower, PicoGK (`SmoothMm` in `PicoGkSimpReconstruct`) is the **only** place where smoothing is possible. It is optional and defaults to `0`.
- Intentional rounding of code geometry and flow channels (closing radii, junction blends) is unaffected.
- The FEM mesh keeps its simplification (WP 7.5-FEM.3B). It only affects the calculation copy; the manufacturing STL stays detailed.

Measured with PicoGK 2.3.0 on a slanted round strut of about 6 grower voxels diameter, surface roughness peak to peak (test sizes 0.7 mm grower / 0.2 mm PicoGK, examples only):

| What PicoGK receives | Roughness in grower voxels |
|---|---|
| Plain 0/1 voxels | 1.4 |
| Plain 0/1 voxels + `SmoothMm` 0.4 | 0.84, and about 15 % of the cross-section lost |
| **Interpolated density $\varphi$, no smoothing** | **0.26** |
| Interpolated density $\varphi$ + `SmoothMm` 0.4 | 0.25 |

#### D. Print Assumptions & Print Sheet

The result is only valid for the part that was calculated. FluidForge does not control the slicer, but it states its assumptions with every structural result as `print_sheet.json` plus a short readable version in the Control Room:

> Calculated for: PLA, 100 % infill, build direction Z, thinnest member 2 mm. With other print settings the strength verification no longer applies.

| Topic | How FluidForge handles it |
|---|---|
| Solid material, build direction, layer strength, 45° rule, minimum thickness | included in the calculation |
| Infill, wall lines, material, orientation in the slicer | stated as assumptions on the print sheet |
| Line paths, warping, temperature, print defects | not modelled; covered by the safety factor and a test print |

- **100 % infill is the calculation basis.** The PLA and CPE library values were measured on specimens with 100 % infill. Rough estimate for a 10 mm bar with 2 wall lines and 20 % infill: about 45 % of the tensile and 60 % of the bending stiffness remain.
- **Split parts:** each piece is verified on its own with the joint forces as loads. The joint itself (glue, screws, plug connections) is not verified, and the print sheet says so.
- **No infill mode for now.** Every pattern and printer would need its own measured values.
- **Layer model on by default for FDM materials:** `PLA_FDM_*` and `CPE_FDM_*` select `OrthotropicFdm` unless the user chooses otherwise, and `Fem_MinInterlayerSafetyFactor` counts towards the required safety factor. For PLA, stiffness across layers is only about 6 % lower, but strength is 37 % lower.

#### E. What the User Sets

1. Design space and keep-out zones
2. Loads and supports
3. Material and, optionally, printer data (process, line width, minimum thickness; Brief section "Printer" in [`plan_phase7_5_consolidation_and_ux.md`](plan_phase7_5_consolidation_and_ux.md), WP 7.5.4)
4. Safety factor and allowed displacement
5. Build direction

Everything else is derived, logged and shown on the print sheet. Expert overrides stay possible in `workflow.json` but do not appear in the Brief.

| Derived value | Rule (starting values, confirm during implementation) |
|---|---|
| Minimum member size $d_{\min}$, printer given | FDM: 5 line widths (0.42 mm → about 2 mm); metal LPBF: 1 mm |
| Minimum member size $d_{\min}$, printer-independent | 1 % of the largest design-space dimension (200 mm part → 2 mm); an explicit user value always wins |
| Filter radius $R$ | $d_{\min}$ (together with the enforced minimum thickness in C.2, step 5) |
| Grower voxel size $h$ (`VoxelSizeMm`), proposal only | $\min(d_{\min}/3,\; t_{\min,\text{NonDesign}}/2)$; if the predicted memory exceeds `MaxRamGb`: with a printer or user value, stop and state the memory needed; printer-independent, increase $d_{\min}$ to what fits and report it |
| Bridge length $L_{br}$ | from the printing process (C.2); 0 if none is given |
| $p$, $\beta$, $\mu$, tolerances, iteration cap | internal constants |

**Resolution is a free project setting, decided by the agent.** There are two independent values: the calculation resolution of the grower (`VoxelSizeMm`) and the part resolution of PicoGK (`BaseVoxelResolution`). Both are general FluidForge configuration values. The agent chooses them from the requirements in the Brief (part size, finest detail, available time and memory); FluidForge only proposes a value and reports when a choice cannot resolve the minimum thickness or a wall. No resolution is hardcoded, and all sizes in mm in this plan are examples or starting values. They are **not** Brief or Control Room settings.

**Printer-independent does not mean "no minimum thickness".** Without a minimum the calculation has no unique answer: the finer the voxels, the more and thinner the struts. The value then scales with the part instead of a printer. The 45° rule stays on, and the layer model follows the chosen material. The print sheet marks the minimum thickness as a calculation value that has to be checked against the actual printer.

If loads are small, $d_{\min}$ decides the shape instead of the limits. Report this as "minimum thickness governs" rather than as a failure.

#### F. Mandatory Quantitative Verification Suite (C# xUnit)
- [x] **Sensitivity / Adjoint Verification:** Finite-difference gradient check against analytical sensitivities (including density filter, overhang filter, projection, and self-weight) to `< 1e-4` relative error. *(Commits `7b339fd`, `57c2fd0`.)*
- [x] **Equilibrium Gate:** $\|\Sigma F + \Sigma R\| / \text{scale} \le 10^{-3}$ verified across single-load and multi-load cases.
- [x] **Physics Agreement vs. CalculiX:** Cantilever & MBB beam compliance/deflection validated against `CalculiX C3D10` reference values. *(Cantilever −0.04%, MBB −2.80%.)*
- [x] **Voxel Bending Accuracy:** walls of 1–4 voxels deflect within 2 % of beam theory. *(0.9895–0.9956 vs. Timoshenko.)*
- [x] **Least Material:** every requirement is met within 0.5 % before the 0/1 cut and still holds after it; a stricter limit never yields less material.
- [x] **Connectivity:** an unloaded `NonDesign` island ends up attached; a design with loose parts is rejected.
- [x] **AM Printability & Watertightness:** `TopoOpt_OverhangViolationPercent` near 0% under both `[0,0,1]` and rotated `BuildDirection` (separate test for bridges); the reconstructed STL is strictly watertight and non-inverted.
- [x] **Spike Test:** a load case that provokes struts below the resolution limit (large allowed displacement) ends without free tips and with at most 5 % of the solid voxels in one-voxel-thin features, at two voxel sizes and with `SmoothMm` = 0. The legacy Python grower runs on the same case for comparison until it is removed. *(Frozen reference fixture in `tests/FluidForge.Tests/Fixtures/legacy_python_spike_reference.json`.)*
- [x] **Smooth Hand-over:** a slanted round strut reconstructed by PicoGK deviates by at most 0.4 grower voxels peak to peak without smoothing; volume and displacement of the STL agree with the grower prediction within 5 %. *(Measured: 0.196 grower voxels, volume diff 1.67%, displacement diff 0.40%.)*
- [x] **Print Sheet:** every structural result carries its print assumptions, and FDM materials use the layer model by default. *(Control Room `Print assumptions` panel + Playwright E2E verified.)*
- [x] **Thin-Frame Stress Benchmark:** Thin-frame test cases at `1.5 mm` and `0.6 mm` converge cleanly without stalls or silent slow fallbacks, including bars that do not line up with the coarse grid, demonstrating clear multi-core scaling and low memory usage. *(0.6 mm: 498.8k voxels, 1.83M DOF, 35 s, 0.73 GB RAM, 4.7× speedup.)*
- [x] **Determinism & Cleanup:** Repeated runs with identical inputs produce identical metrics; zero legacy Python grower files or references remain.

---

### WP 7.5-FEM.2B — CalculiX → Grower Feedback Loop (After FEM.2 and FEM.3A)

**Problem Solved:** Today the topology step runs once per candidate and the CalculiX result never reaches the grower. A design that fails is simply a failed design, and an oversized one stays oversized: TwoTierRing, grown with the guessed 35 % material, reached a safety factor of 23.5 and 0.0018 mm displacement with 2 mm allowed.

**Status: concept agreed, not prototyped.** The local reinforcement is the least certain part, because more stiffness does not relieve every notch.

**Loop:** `grow → reconstruct → CalculiX → diagnose → adjust → continue growing from the last x`

| CalculiX finding | Grower reaction |
|---|---|
| Too weak overall | Tighten the internal limits and continue from the last shape |
| One local hot spot | Reinforce there: fix the voxels within $d_{\min}$ of the hot spot to solid (inside the design space), then continue |
| Much too strong | Relax the limits and save material; stop when $d_{\min}$ governs |
| Numerical peak at a sharp corner (`FemSingularityDetector`) | Do not chase it, only report it |

- **Limit update:** $\bar c_l \leftarrow \bar c_l \cdot \operatorname{clamp}(S_{\text{measured}}/S_{\text{required}},\, 0.5,\, 1.5)$, where $S$ is the lower of the von Mises and interlayer safety factors. Displacement limits are calibrated the same way with the ratio of grower to CalculiX displacement, so the grower learns its own model error.
- **Singularity detection needs two meshes** (`h` and `h/1.5`). Loop runs use the single production mesh from FEM.3A, which is therefore a prerequisite; run the full check when a local hot spot would trigger reinforcement, and always for the accepted design.
- **Restart:** warm start from the last design variable $x$, keep $p = 3$, set $\beta$ back to 2.
- **Budget:** at most 3 corrections. If the design still fails, discard the form, grow one clearly different form with repulsion (C.8), and allow it 3 corrections as well. If that fails too, return "not feasible in this design space" together with the requirement that blocks it. Always keep the best verified design.
- **Architecture:** Core orchestrates the loop through interfaces only. Extend `TopologyOptimizationRequest` with optional feedback data (limit scales, reinforcement regions, warm-start artifact). `Core/` must not reference `Solvers/Fem/`.
- **Traceability:** journal every cycle with its diagnosis, adjusted limits, material and safety factor (`TopoOpt_FeedbackCycles`). Respect `TimeoutSeconds` and `MaxWallTimeHours`.

**Acceptance Criteria:**
- [x] A deliberately under-designed bracket reaches the required safety factor within 3 corrections. *(Commit `10f7232`, `TopologyFeedbackLoopTests`.)*
- [x] A deliberately oversized bracket loses material and still passes CalculiX. *(Live E2E NativeGrower → PicoGK → Gmsh → CalculiX: 45.64% → 30.09% material, passed `h` vs `h/1.5`.)*
- [x] A sharp-corner case does not trigger endless reinforcement.
- [x] An impossible case ends with a clear "not feasible" message that names the blocking requirement.
- [x] ~~TwoTierRing uses less material than the 35 % design and still passes all CalculiX gates.~~ *(Out of scope per user decision 2027-01-02: `TwoTierRing` will not be touched again; live E2E material reduction `45.64 % → 30.09 %` with full `h` vs. `h/1.5` CalculiX verification is proven in `TopologyFeedbackLoopTests`.)*
- [x] Repeated runs give identical cycles and results.

---

### WP 7.5-FEM.3 — FEM Verification Strategy, Local Sizing & Presets (Three Separate Work Packages)

**Problem Solved:** Current FEM presets (`Fem:StaticLinear:*` in `SimulationPresets.cs`) are calibrated on textbook solids:
1. `StandardFine` runs **two full solves (`h` and `h/1.5`, ~4.4× total work)** on **every single variant** in an optimization loop (unlike CFD's calibrate-once + verify Top-K Champions workflow). → **3A**
2. Hardware limits (`MaxElements`) are hardcoded inside physics accuracy presets. → **3A**
3. A single global scalar $t_{\min}$ (`WallThicknessEstimator`) forces `ElementsThroughThickness = 3` globally across the whole part, triggering `MaxElements` collisions and `Exploration` downgrades on thin-walled/ribbed parts. → **3B**
4. Complex PicoGK STLs accumulated ad-hoc exceptions (`ResolveCurvatureElementsPerCircle` throttling 48 → 12; `skipCurvatureField` disabling curvature refinement completely on pre-remeshed STLs > 5,000 facets), making real organic parts behave differently from the 13 analytical benchmarks. → **3B**
5. Preset names are restricted to `Fem:StaticLinear:*` despite `Buckling`/`Frequency` support and the new C# grower. → **3C**

Each package is implemented, verified and merged on its own. In all three, the 13 analytical cases in `--verify-fem` must keep passing within the documented tolerances (`<= 2%` `StandardFine`, `<= 5%` `Medium`, `<= 15%` `FastAndDirty`), and every changed setting updates its schema and handbook entry in the same package.

#### WP 7.5-FEM.3A — Verification Strategy & Hardware Limits *(Small, Before FEM.2B)*

- **Decouple Optimization-Loop Runs from Double-Mesh Convergence Verification** (mirrors FluidForge's CFD architecture):
  - **Optimization loop evaluations** run a **single calibrated production mesh** per variant (avoiding 3.4× `h/1.5` solves on every dominated candidate).
  - **Reference / Calibration & Top-K Champions (`ChampionVerification`)** run the full `h` vs. `h/1.5` convergence + stress-singularity check; champions passing it receive `ResultGrade: Final`.
  - Standalone single-part `StandardFine` checks keep the full `h` vs. `h/1.5` check enabled by default.
- **Decouple Hardware Limits (`MaxElements`) from Physics Accuracy Presets:**
  - Move `MaxElements` out of physics-preset overrides and derive/bound it from the user's hardware/RAM budget (`MaxRamGb` from `plan_phase7_5_consolidation_and_ux.md` WP 7.5.5) or machine config, keeping physics presets focused purely on discretization accuracy.

**Acceptance Criteria:**
- [x] Optimization loops run ~3–4× faster by verifying `h` vs. `h/1.5` only on reference & Top-K Champions while preserving `ResultGrade: Final` integrity. *(Commit `bfd5847`.)*
- [x] No physics preset contains a hardware limit any more.

#### WP 7.5-FEM.3B — Local Thickness-Aware Sizing & Consistent PicoGK STL Pipeline *(Main Effort)*

- Upgrade `WallThicknessEstimator.cs` from returning only one global scalar $t_{\min}$ to producing a **per-vertex / local surface thickness field** $t(\mathbf{x})$ (clamped cleanly against slivers/noise).
- Combine local thickness sizing $h_{\text{thick}}(\mathbf{x}) = t(\mathbf{x}) / n_t$ with `CurvatureSizeField` $h_{\text{curv}}(\mathbf{x})$ into a single smooth, graded Gmsh `.pos` background size field $h(\mathbf{x}) = \min(h_{\text{global}}, h_{\text{thick}}(\mathbf{x}), h_{\text{curv}}(\mathbf{x}))$ (with controlled spatial gradation so thin ribs/walls get locally resolved while massive bulk blocks stay coarse!).
- Align `StlSurfaceRemesher.cs` with this local sizing field (adaptive target edge length per region instead of one uniform global `0.8 * h`) so fine PicoGK STLs can be decimated cleanly **without** losing thin features or forcing `skipCurvatureField` / `CurvatureThrottle` workarounds.
- **Keep the mesh simplification, show its deviation:** the simplification in `StlSurfaceRemesher` stays, including its small, bounded mesh-quality step. Report the largest deviation of the calculation surface from the manufacturing STL in `fem_summary.json` and in the results view. The manufacturing STL is never changed.

**Acceptance Criteria:**
- [x] New **multi-thickness ribbed PicoGK part benchmark** demonstrates drastic element reduction compared to uniform global $t_{\min}/3$ sizing while preserving peak stress accuracy within tolerance and avoiding `skipCurvatureField` divergence. *(Measured: 14,370 local vs. 57,379 uniform = −75% elements, `minJac 0.082` vs `0.026`; commit `858c0b1`.)*
- [x] The largest deviation of the calculation surface from the manufacturing STL is reported for every FEM run. *(`Fem_SurfaceRemeshMaxDevMm` in `fem_summary.json` & Control Room `ResultsView`.)*
- [x] The FEM.4 entry measurement (see there) is recorded on three real parts. *(Recorded in `plan_phase7_5_fem_execution.md`; grower part `> 245 s` triggered FEM.4.)*

#### WP 7.5-FEM.3C — Preset Names, Grower Presets & Documentation

- Generalize structural FEM preset names across `StaticLinear`, `Buckling`, and `Frequency` (e.g., `Fem:Structural:FastAndDirty|Medium|StandardFine` or per-analysis aliases while preserving `Fem:StaticLinear:*` as backward-compatible aliases).
- Add curated presets for the new native C# topology optimizer (`TopoOpt:FastAndDirty`, `TopoOpt:Medium`, `TopoOpt:StandardFine` — defining only accuracy: voxels per minimum member, solver tolerance and iteration cap; all other values are derived per WP 7.5-FEM.2 section E).
- **Schema & Documentation Sync:** Update `SimulationPresets.cs`, `schemas/fem.schema.json`, `docs/fem-guide.md`, `docs/physics-presets.md`, `docs/config-reference.md`, and Control Room preset catalog (`studio/shared/presets.ts`, `briefHelp.ts`).

**Acceptance Criteria:**
- [x] Existing projects with `Fem:StaticLinear:*` run unchanged. *(Identical fingerprint via `SimulationPresets.FingerprintName`; commit `ccb9550`.)*
- [x] `PresetAndSchemaTests` and `HandbookCoverageTests` pass cleanly.

---

### WP 7.5-FEM.4 *(Independent Standalone Work Step)* — Error-Driven FEM Adaptive Mesh Refinement (FEM-AMR)

> **Independence & Scope:** This work package is strictly **independent and modular** — it can be implemented and validated on its own **after** WP 7.5-FEM.1–3 are merged. It is useful with or without the grower: 3B refines where a part is thin or curved, AMR refines where the stress is actually high. Scope is strictly **FEM-only** (CFD-AMR is intentionally excluded due to turbulent boundary-layer prism constraints and low ROI on internal/CHT flows).

**Entry Condition (measure first):** After 3B, run the full `h` vs. `h/1.5` check on three real parts, including one large part with few critical spots and one grower part. Implement FEM.4 if at least one of them misses mesh convergence, exceeds `MaxRamGb`, or takes unacceptably long. Otherwise move FEM.4 to the backlog. The 50–80 % savings below are an expectation, not a measurement; local sizing from 3B will already realize part of them.

**Scope of the first version:** Stage A (`GmshPos`) only. Stage B (`Mmg3d`) stays out until Stage A proves insufficient. Also evaluate whether the adapted mesh can replace the uniform `h/1.5` mesh in the final convergence check, because that second solve is the most expensive part.

**Problem Solved:** Even with local geometry-aware sizing (WP 7.5-FEM.3B), the mesher does not know *a priori* where the highest stress gradients and load paths occur under a given load case. Solution-driven AMR concentrates elements strictly where the discretization error is high, reducing element counts by **50–80%** (and correspondingly RAM, runtime, and disk space) at the same stress accuracy — 100% deterministically, with zero ML training and zero GPU requirement.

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
- [x] Unit tests for `FemErrorEstimator` (zero error on uniform tension / constant-stress patch test; localized refinement strictly around stress raisers; hard $h_{\min}$ & singularity cap enforced). *(Commits `feae1a7`, `0bb5209`, `b6a042a`.)*
- [x] `--verify-fem` with `Adaptation.Backend = "GmshPos"` reaches `StandardFine` accuracy ($\le 2\%$) on `PlateWithHole`, `KirschSmallHole`, `PlateWithHole3D`, and filleted `L-bracket` with **50–80% fewer elements** than uniform sizing. *(Measured: 86–91% fewer elements in 1 adaptive pass, 3–10 s.)*
- [x] Sharp-corner `L-bracket` (Williams singularity) does **not** trigger runaway refinement and still flags the singularity cleanly. *(Measured: 1 pass < 3, 12,891 elems = −86.6%, 3 s, 494 capped elements.)*
- [ ] (Stage B) `Mmg3d` backend passes the same verification suite when `mmg3d` is installed and skips/fails cleanly when absent. *(Intentionally left out per user decision 2027-01-02: Stage A `GmshPos` satisfies all goals; `Mmg3d` stays out of scope for now.)*

---

## 4. Recommended Implementation Order

1. **WP 7.5-FEM.1** *(Quick Win, Low Risk)* — Compressed binary `.vtu` + intermediate cleanup → immediate 80–95% disk relief across all FEM runs.
2. **WP 7.5-FEM.2** *(Core Upgrade)* — Ship the native multi-core C# (.NET 9) grower with its full verification suite, print sheet and layer model default, then remove the Python grower. Short bridges follow as the last sub-step.
3. **WP 7.5-FEM.3A** *(Small, High Value)* — Single mesh in the loop, double-mesh check only for reference and champions, `MaxElements` out of the physics presets.
4. **WP 7.5-FEM.2B** *(Needs 2 and 3A)* — CalculiX → grower feedback loop.
5. **WP 7.5-FEM.3B** *(Main Meshing Effort)* — Local thickness-aware sizing & consistent PicoGK STL remeshing, followed by the FEM.4 entry measurement on three real parts.
6. **WP 7.5-FEM.3C** — Preset names, grower presets, documentation and Control Room catalog.
7. **WP 7.5-FEM.4** *(Independent, Only If the Measurement Shows the Need)* — Error-driven FEM-AMR, first with `GmshPos` only.

---

## 5. Overall Verification Checklist

- [x] `dotnet build FluidForge.sln` and `dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5"` pass with zero regressions. *(2,260 passed, 0 failed, 1 skipped under `xvfb-run -a`.)*
- [x] `ArchitectureBoundaryTests`, `PresetAndSchemaTests`, and `HandbookCoverageTests` pass.
- [x] `scripts/topology/voxel_simp_langelaar.py` and legacy Python topology transport are completely removed.
- [x] Native C# grower passes the complete verification suite in WP 7.5-FEM.2 section F.
- [x] CalculiX feedback loop passes all WP 7.5-FEM.2B acceptance criteria *(TwoTierRing excluded per user decision 2027-01-02; live E2E verified in `TopologyFeedbackLoopTests`)*.
- [x] `--verify-fem` suite passes all presets and verifies local thickness-aware sizing, plus FEM-AMR accuracy/element savings if FEM.4 is implemented. *(13/13 `Fem:Structural:Medium` PASS + 22/22 `FemAmr` tests + Studio 0 TS errors / 126 Vitest / 34 Playwright E2E.)*
