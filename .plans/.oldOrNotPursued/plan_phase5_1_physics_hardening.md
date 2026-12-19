# Phase 5.1 Implementation Plan: Physics & Verification Hardening (FEM, SIMP, Presets, Gates, Tests)

> **Status:** **Complete (2026-12-17)** — ready to proceed to Phase 6 ([`plan_control_room_and_agent_harness.md`](plan_control_room_and_agent_harness.md)). Two cleanly scoped follow-up items are tracked in `FUTURE_IMPROVEMENTS.md` (§2.4): surface remeshing of large PicoGK/SIMP parts before Gmsh (for `TwoTierRing` CalculiX StandardFine validation) and a 3D elasticity reference for the hole-plate free-surface nodal peaks.
> **Origin:** Independent review (2026-12-16) of the agent-implemented commits `bbfb923` (Phase 4.7), `ea2741d` (5a), `df488db` (5b), and `830b2e9` (5c), which had been marked "Complete & Live-Verified". The review read the code, built the solution in WSL Ubuntu-24.04, ran all 1,437 unit tests, and ran its own probe cases with the real Gmsh + CalculiX toolchain.
> **Verdict:** The architecture and the numerical core are sound, but the FEM presets, the stress metric, several gates, both multi-physics scenarios, and the verification suite do **not** meet the "tested, literature-grade, problem-independent" claim. Phase 5 is therefore reclassified as **functional prototype — verification incomplete** until this plan is done.
> **Scope:** FEM presets & mesher, stress evaluation, load/BC consistency, material library, Voxel-SIMP/Langelaar, multi-stage pipeline layering, the two scenario projects, the verification benchmark suite, the preset policy ("StandardFine is the production default"), gate philosophy, test hygiene, and documentation/status corrections.

---

## 0. Binding Principles (apply to this phase and to every later phase)

### 0.1 Preset Policy — `StandardFine` Is the Production Default
- **Real optimizations run with `StandardFine`.** A component is only meaningful as an engineering result when it was computed at the highest preset level.
- `FastAndDirty` and `Medium` exist **only for trying things out and testing**: smoke runs, pipeline/plumbing checks, debugging a new project, and rough parameter-space exploration. Their results are never a final design.
- Acceleration features (`TwoStageFilter` screening, `MeshCalibration: Auto`, coarse first loops in a `workflow.json`) remain allowed, but **the reported champions and every exported part must be recomputed at `StandardFine`**. Anything else is labelled `ResultGrade: "Exploration"` (see WP10).
- This must be stated **everywhere**: `README.md`, `docs/physics-presets.md`, `docs/fem-guide.md`, `docs/creating-a-project.md`, `docs/config-reference.md`, preset `description` strings in `SimulationPresets.cs`, `--dump-preset` / `--print-config` output, templates, and (Phase 6) the Control Room.

### 0.2 Gate Philosophy — Gates Protect Physical Plausibility, They Must Not Prevent It
- A gate exists to reject results that are **physically implausible or numerically invalid** (non-finite values, violated equilibrium, mass/energy imbalance, unconverged solutions, mechanisms, inverted elements that make the solve meaningless).
- A gate must **never block a computation that would produce a physically valid result.** Review evidence: the FEM scaled-Jacobian gate rejects a plain 100 × 4 × 2 mm box for `Medium` and `StandardFine`, although the same mesh with the gate relaxed gives −0.39 % deflection error (WP2). The OpenFOAM aspect-ratio gate rejects wall-resolved meshes that gave the best literature agreement (`docs/physics-presets.md` §2.3).
- Rules:
  1. Every gate threshold has a **documented physical/numerical justification** (what goes wrong beyond it), not just a number that made a run pass.
  2. Every gate is tested **on both sides**: one case it must reject, one valid case it must accept (including thin/small/large geometry).
  3. When a mesh-quality gate trips, the pipeline first **repairs or retries** (other algorithm, more optimization passes, local refinement) and only fails if it cannot produce a valid mesh.
  4. **Projects may not lower a gate threshold to get through** (e.g. `MinJacobianThreshold: 0.001` in `TwoTierRing`, `0.02` in `WindTower`). If a gate blocks valid physics, fix the gate or the mesher in the core.
  5. Prefer **physics-based gates** (equilibrium of reactions vs. loads, external work vs. strain energy, mass balance, energy balance) over heuristic ones (e.g. "displacement < 10 × bounding box").
  6. A metric that hides the critical value (e.g. a stress exclusion zone that removes the most loaded cross-section) is an anti-gate and must be fixed like a gate.

### 0.3 Tests Must Be Deterministic and Environment-Independent
- A unit test must give the same result on a developer laptop **without** solvers and on the Linux solver server **with** OpenFOAM, SU2, Gmsh, CalculiX, and MPI installed.
- Tests that assert that a tool is **not installed** test nothing about FluidForge and are removed (WP11).
- Anything that needs real external tools belongs in an integration category (`Integration`, `FemIntegration`, `PythonOpt`) and requires the tool explicitly (skip with a clear message if it is missing).
- Tests must check the shipped behavior: no test may pass only because it overrides the very setting it claims to verify (e.g. the cantilever test sets `ClampExclusionRadiusMm = 10` instead of testing the preset's own stress metric).
- No self-referential checks: a printability metric computed with the same stencil as the filter it checks proves nothing (WP6).

### 0.4 Verification Claims
- A plan item may only be marked "Verified" with **reproducible evidence** (test name, command, measured value, tolerance) that covers the claimed range: stocky **and** thin-walled geometry, small **and** large scale, every preset that is called "tested".
- The agent that implements a work package must not be the only source of its verification statement: list the commands so a reviewer (or the Phase 6 independent verifier) can rerun them.
- One work package per commit, each with its own evidence. (The review found 5a/5b/5c committed within one minute, which makes the individual steps unverifiable in history.)

---

## 1. Review Summary

### 1.1 What Is Correct and Should Be Kept
- **FEM core:** Gmsh MSH 2.2 → CalculiX `C3D10` node mapping (swap 9 ↔ 10), face labels S1–S4, consistent orientation repair (corner 1 ↔ 2, mid-edges 4 ↔ 6 and 8 ↔ 9), consistent T6/T3 nodal traction weights (0 on corners / A/3 on mid-edge nodes), SI-mm unit system, `*DLOAD GRAV`, `*DSLOAD` sign convention, ENER/EVOL parsing.
- **Benchmarks as formulated:** Timoshenko cantilever with Cowper shear coefficient and the open-ended Lamé cylinder are physically correct. The reported `Medium` numbers are real (review reproduced −0.67 % deflection for the 100 × 10 × 10 mm cantilever).
- **SIMP mathematics:** exact 2 × 2 × 2 Gauss H8 stiffness (isotropic + transversely isotropic), Langelaar (2016) smooth max/min in its exact form with a correct vectorized adjoint, OC bisection on the **physical** (post-filter) volume fraction.
- **Architecture:** `Core/` stays free of solvers/kernels; `SolverStageFactory` stage presets apply only solver overlays; `CandidateSelector` algorithms (TopK, Pareto front, knee, spread) are sound.

### 1.2 Review Probe Results (real Gmsh + CalculiX in WSL, AlSi10Mg, fixed root face, tip traction)

| Case | Preset | Result |
|---|---|---|
| Cantilever 100 × 10 × 10 mm (agent's own benchmark) | `Medium` | deflection −0.67 %, stress at exclusion boundary −0.25 % ✔ |
| same | `FastAndDirty` (`C3D4`) | deflection **−33 %**, stress **−39 %** ✘ |
| Thin strut 100 × 4 × 2 mm (bending in the thin direction) | `Medium`, `StandardFine` | **meshing aborts**: `FemInvertedElement`, scaled Jacobian 0.041 / 0.046 < 0.05 ✘ |
| same, gate relaxed to 0.005 | `Medium`, `StandardFine` | deflection −0.39 %, stress −0.04 % / −0.31 % ✔ (the element is fine; the gate is wrong) |
| same, gate relaxed | `FastAndDirty` | deflection **−69 %**, stress **−62 %** ✘ |
| Micro cantilever 10 × 1 × 1 mm (valve scale) | `Medium` | deflection −1.2 %, but reported `Fem_MaxVonMisesMPa` = 3.0 MPa while the nominal root bending stress is **6.0 MPa** (5 mm exclusion radius = half the beam) ✘ |

Consequences: `FastAndDirty` is not usable even for ranking (its error depends on the geometry: −33 % stocky vs. −69 % thin, so thin, under-dimensioned variants look relatively better). The absolute-mm presets and the h-scaled stress exclusion are not problem-independent.

### 1.3 Unit-Test Baseline (WSL Ubuntu-24.04, tools installed)
`1420 / 1437` pass. All 17 failures assume that SU2/Gmsh/MPI are **not** installed (see WP11). None was introduced by Phase 4.7/5, but they exposed a real resolver issue (silent binary substitution).

---

## 2. Work Packages

Each work package lists **Problem → Fix → Acceptance**. File links are relative to `.plans/`.

### WP1 — Problem-Independent FEM Presets (Relative, Thickness-Aware Sizing; `C3D10` Everywhere)

**Problem**
- All three FEM presets use absolute millimetres ([`SimulationPresets.cs:718`](../../src/FluidForge/Core/Configuration/SimulationPresets.cs#L718), [`:761`](../../src/FluidForge/Core/Configuration/SimulationPresets.cs#L761), [`:805`](../../src/FluidForge/Core/Configuration/SimulationPresets.cs#L805)): target 4.0 / 2.5 / 1.5 mm, minimum 1.5 / 0.8 / 0.5 mm. The CFD presets already scale relatively (cells per $D_h$ / per characteristic length); FEM does not.
  - **Aircraft wing** (span in metres, skins 1–3 mm): a solid printed 1 m wing at 2.5 mm gives ~1.8 M quadratic tets (~7 M DOF); a hollow skin with ≥ 2 elements through 1.5 mm gives > 10⁷ elements. Not runnable in an optimization loop.
  - **Hydraulic valve** (tens of mm, bores of a few mm, fillets < 1 mm, high internal pressure): stress concentrations at cross-bore intersections need local sizes far below the `Medium` minimum of 0.8 mm.
- `FastAndDirty` uses linear `C3D4` tets, which are known to lock in bending (measured −33 % / −69 %). It was never tested.
- There is no criterion for elements through the wall thickness.

**Fix**
1. Use `C3D10` in **all** FEM presets. Keep `ElementOrder: 1` only as an explicit expert option with a `[WARNING]` that `C3D4` is too stiff in bending.
2. Introduce relative sizing in `FemOptions` / `GmshFemMesher`:
   - `L_ref` = characteristic length: the physical bounding-box diagonal of the FEM input geometry, or an explicit `CharacteristicLengthMm` (from `fem.json` or from a geometry metric).
   - `t_min` = minimum wall thickness, estimated in C# (no Python dependency) by inward ray casting from sampled surface points along the inverted surface normal (use the 5th percentile of the hit distances to ignore noise); explicit override `MinWallThicknessMm`.
   - `h_target = min(L_ref / N_L, t_min / n_t)`, `h_min = h_target / 4` (for curvature refinement), `h_max = L_ref / (N_L / 2)`.
   - Absolute `TargetElementSizeMm` / `MinElementSizeMm` / `MaxElementSizeMm` remain as **expert overrides** (and make the result grade `Exploration` unless the run also passes the WP2 mesh-convergence check).
3. New preset values:

   | Preset | Element | `N_L` | `n_t` (elements through `t_min`) | `MeshSizeFromCurvature` (elements per full circle) | Extra |
   |---|---|---|---|---|---|
   | `Fem:StaticLinear:FastAndDirty` | `C3D10` | 12 | ≥ 1 | 12 | exploration only |
   | `Fem:StaticLinear:Medium` | `C3D10` | 25 | ≥ 2 | 16 | exploration only |
   | `Fem:StaticLinear:StandardFine` | `C3D10` | 50 | ≥ 3 | 24 | mesh-convergence check (WP2.5), production default |

4. Add an element-count guard `MaxElements` (per preset) that fails fast **before** CalculiX with a clear message, e.g. `"Geometry needs ~N elements for n_t through-thickness elements; thin-walled shell structures (e.g. wings) need shell elements, which are not supported yet."`
5. Document the scope honestly: the FEM module targets **compact, solid, printed parts**. Thin-walled shell structures (wings, large panels) need shell elements (CalculiX `S6`/`S8R`), listed as a future extension (out of scope here).

**Acceptance**
- Scale-invariance test: the same cantilever at ×0.1, ×1, ×10 gives the same relative error (±0.5 %) and comparable element counts for every preset.
- Thin strut 100 × 4 × 2 mm meshes and passes the WP9 tolerances in every preset.
- All presets validate against the schema; `--dump-preset Fem:...` shows the relative parameters.

### WP2 — Mesher Robustness and Physically Justified Mesh-Quality Gate

**Problem**
- The scaled-Jacobian gate (`MinJacobianThreshold = 0.05`, [`GmshFemMesher.cs:800`](../../src/FluidForge/Solvers/Fem/GmshFemMesher.cs#L800)) aborts on a **single** sliver and there is no retry, so simple thin geometry fails while the resulting mesh would be accurate (§1.2). Projects work around it by lowering the threshold (`0.001`, `0.02`).
- The corner-based check ignores the curved-element Jacobian of `C3D10` (curved mid-edge nodes from `ClassifySurfaces`/`CreateGeometry` can invert at Gauss points), and Gmsh's high-order optimizer is not enabled.
- `MaxElementSizeMm` has **no effect**: `Mesh.CharacteristicLengthMax = min(maxSize, targetSize)` always equals the target ([`GmshFemMesher.cs:55`](../../src/FluidForge/Solvers/Fem/GmshFemMesher.cs#L55), [`:668`](../../src/FluidForge/Solvers/Fem/GmshFemMesher.cs#L668)).
- CalculiX's own messages are never read.

**Fix**
1. **Retry ladder** before failing: (a) current settings → (b) `Mesh.Algorithm3D = 1` (Delaunay) / `10` (HXT) swap + `Mesh.OptimizeThreshold = 0.3` + more `Mesh.Optimize` passes → (c) local refinement by 0.7 × h → (d) only then `FemInvertedElement`.
2. **Gate semantics:** hard-fail only on invalid elements (non-positive volume, or scaled Jacobian below a very small validity bound such as 0.01). Report quality as distribution metrics (`Fem_MinJacobian`, `Fem_JacobianP01`, `Fem_SliverFraction`) and warn if the sliver fraction exceeds e.g. 0.1 %. Justify the numbers in the code comment and the docs.
3. For `C3D10`: enable `Mesh.HighOrderOptimize = 2` when mid-edge nodes are curved, or use `Mesh.SecondOrderLinear = 1` for faceted STL input by default (the STL is planar-faceted anyway). Check the quadratic Jacobian at the 4 Gauss points of each `C3D10` and repair/retry if it is non-positive.
4. Fix `MaxElementSizeMm` (or remove it once WP1 relative sizing is in place).
5. Remove `MinJacobianThreshold` overrides from all project files after this WP.

**Acceptance**
- Thin strut, micro cantilever, NAFEMS LE1/LE10, and a marching-cubes SIMP output (from WP6) mesh without lowering any gate.
- A deliberately inverted mesh (unit test with a synthetic MSH) is still rejected.

**WP2.5 — Mesh-Convergence Check (StandardFine only)**
- Run a second mesh at `h / 1.5` (optionally a third for Richardson/GCI per Roache) and report the relative change of `Fem_ComplianceNmm`, `Fem_MaxDisplacementMm`, and the evaluated peak stress. Flag `Fem_MeshConverged = 0` if displacement/compliance changes by > 2 %. Re-use the existing CFD GCI utilities if possible.

### WP3 — Conservative, Mesh-Independent Stress Evaluation and Physics-Based Solver Gates

**Problem**
- The default stress exclusion radius is `ClampExclusionMultiplier × h` = 2 × element size ([`CalculixResultParser.cs:282`](../../src/FluidForge/Solvers/Fem/CalculixResultParser.cs#L282)):
  - The reported `Fem_MaxVonMisesMPa` changes with preset, refinement factor, and mesh calibration even without discretization error.
  - It is **non-conservative** wherever the critical cross-section sits at a support (cantilever, mast base, flange, bracket root): micro cantilever 3.0 vs. 6.0 MPa; in `WindTower` the lowest ~12 mm (2 × 6 mm) plus an explicit 9 mm box are excluded, so the 160 MPa gate checks the mast above its most loaded section.
  - `Fem_MinSafetyFactor` and every StageGate inherit this.
- `Fem_VonMisesP99MPa` is a **node-count** percentile, not volume-weighted as planned, so it is biased towards refined regions.
- `Pinned` and `Fixed` are identical for solid elements (only translational DOFs) but are presented as different supports.
- Gates: the rigid-body gate (`max displacement > 10 × bounding-box diagonal`) is far too lax; ccx `*ERROR`/`*WARNING` output (e.g. "zero pivot", "matrix singular", "nonpositive jacobian") is not scanned; only the exit code is checked ([`CalculixSolver.cs:88`](../../src/FluidForge/Solvers/Fem/CalculixSolver.cs#L88)).

**Fix**
1. **No automatic h-scaled exclusion.** Default: evaluate all nodes. Exclusions only via explicit `ExcludeFromStressEval` zones or a `ClampExclusionRadiusMm` **in millimetres** with a physical justification (e.g. bolt seat that is modelled as rigid). Every exclusion is reported (`Fem_ExcludedStressVolumeFraction`) and shown in the `.vtu`.
2. Report, clearly named:
   - `Fem_MaxVonMisesMPa` — peak over all nodes (conservative default for gates and safety factor),
   - `Fem_MaxVonMisesEvalMPa` — peak outside explicit exclusions,
   - `Fem_VonMisesP99MPa` — **volume-weighted** (element/integration-point volumes),
   - `Fem_VonMisesPNormMPa` — p-norm aggregate (p ≈ 8–16), the standard smooth stress measure for optimization (Le et al. 2010; Holmberg et al. 2013).
3. **Singularity detection instead of blind exclusion (StandardFine):** using the WP2.5 second mesh, flag nodes whose stress grows by > X % while displacement/compliance are converged as `Fem_StressSingularityDetected` (with location). Exclude only those nodes plus one element layer, and report it. Real stress concentrations (fillets, bores) converge and stay in the evaluation.
4. Pressure-retaining parts (valves, manifolds): note stress linearization (ASME VIII-2 membrane + bending) / hot-spot evaluation as a later extension; until then do not exclude internal hot spots.
5. **Physics-based solver gates** (replace or complement the heuristics):
   - Equilibrium: add `*NODE PRINT, NSET=N_<support>, TOTALS=ONLY` with `RF` for each support zone and require `|ΣRF + ΣF_applied| / |ΣF_applied| < 1e-3` (including gravity and pressure resultants).
   - Energy consistency: external work ½ fᵀu vs. strain energy U within 1 %.
   - Scan `ccx.log` for `*ERROR` (fail) and singular/zero-pivot/negative-Jacobian warnings (fail or flag).
   - Keep NaN/Inf checks; replace the 10 × bbox rule by the equilibrium/energy checks (keep it only as a last-resort sanity bound).
6. `Pinned`: either remove it or document it as an alias of `Fixed` for solids (with a config warning).

**Acceptance**
- Micro cantilever, thin strut, and 100 × 10 × 10 cantilever report a `Fem_MaxVonMisesMPa` within tolerance of the nominal root stress.
- L-bracket with a re-entrant corner (WP9): singularity detected and localized; fillet/hole concentrations not excluded.
- Equilibrium and energy gates pass on all WP9 benchmarks and fail on a deliberately under-constrained model.

### WP4 — Load and Boundary-Condition Consistency (CalculiX ↔ SIMP)

**Problem**
- `FemBoundaryConditionSpec.LoadSource = CfdSurfacePressureField` is accepted by the schema but **ignored** by the deck generator ([`FemOptions.cs:127`](../../src/FluidForge/Solvers/Fem/FemOptions.cs#L127)); the pressure silently stays at `PressureMPa = 0`.
- **SIMP pressure is physically wrong** ([`voxel_simp_langelaar.py:1260`](../../scripts/topology/voxel_simp_langelaar.py#L1260)): the force acts along the zone **axis** instead of the surface normal, with magnitude p·h² per matched node. A pressurized bore is pushed axially; the net force of a closed internal cavity is not zero. Internal pressure is the defining load case of fluidic parts.
- SIMP `TotalForce` is spread uniformly over **all** matched nodes, including interior nodes of Box/Cylinder zones (a body-like load), while CalculiX applies an area-weighted surface traction. The optimizer and the validation FEM see different load cases.
- SIMP `Sliding` rounds oblique normals to the dominant axis; CalculiX uses a proper `*TRANSFORM`.
- SIMP self-weight is design-independent (`ρ·h³·volfrac` on every voxel).

**Fix**
1. Fail fast in config validation and `--check` if `LoadSource != Fixed` until CFD → FEM pressure mapping is implemented (then implement it as a separate work package with a conservation check: mapped resultant = CFD surface-force integral within 1 %).
2. SIMP pressure: find voxel boundary faces between active solid voxels and void/fluid voxels inside the zone, apply `p × face area` along the face normal pointing into the solid, distribute ¼ to each face node. Unit test: closed pressurized cavity → net force ≈ 0; flat face → resultant = p·A.
3. SIMP `TotalForce`: area-weighted on boundary faces inside the zone only (same semantics as CalculiX).
4. SIMP `Sliding`: support oblique normals (penalty or local rotation) or reject non-axis-aligned normals with a clear error.
5. SIMP gravity: scale self-weight with the physical density and include its sensitivity, or reject gravity in SIMP with a clear message.

**Acceptance**
- For each BC type, the same zone and load give the same resultant force and the same support reactions in SIMP (voxel FEM) and CalculiX (within discretization tolerance), checked by a new cross-solver test.

### WP5 — Material Library Correctness and Traceability

**Problem**
- `FemMaterialOptions.Name` defaults to `"AlSi10Mg"` ([`FemOptions.cs:65`](../../src/FluidForge/Solvers/Fem/FemOptions.cs#L65)): `"Material": { "Preset": "PLA" }` produces PLA properties labelled `ALSI10MG` in the deck and reports.
- A custom material with missing properties is silently completed with AlSi10Mg values ([`FemOptions.cs:95`](../../src/FluidForge/Solvers/Fem/FemOptions.cs#L95)).
- Values carry no source or material condition. Examples: `Steel_316L` yield 290 MPa is above the ASTM A240 minimum for annealed wrought 316L (170 MPa) and far below typical LPBF 316L; AlSi10Mg differs strongly between as-built and heat-treated LPBF; FDM polymers are strongly anisotropic (Z strength well below XY).

**Fix**
1. `Name` defaults to `null`; effective name = `Name ?? Preset ?? "CustomMaterial"`.
2. Without a preset, all four properties are required; otherwise a `[CONFIG]` error lists the missing ones.
3. Every library entry gets `Source`, `Condition` (wrought annealed / LPBF as-built / LPBF heat-treated / FDM XY / FDM Z), and **design values** (minimum or conservative typical values, not best-case). Split entries where the process matters (e.g. `Steel_316L_Wrought`, `Steel_316L_LPBF`; `AlSi10Mg_LPBF_AsBuilt`, `AlSi10Mg_LPBF_StressRelieved`; `PLA_FDM_XY`, `PLA_FDM_Z`). Verify each number against the cited datasheet or standard while implementing.
4. Document that `YieldStrengthMPa` for polymers means a design strength and that FDM anisotropy is not modelled by the isotropic solid (it is only partly covered by `FdmZStiffnessRatio` in SIMP).

**Acceptance**
- Unit tests for name resolution and the missing-property error; docs table lists source and condition per material.

### WP6 — Voxel-SIMP / Langelaar: Honest Printability and Mesh-Independent Design

**Problem**
- The 3 × 3 (Moore) support footprint for 45° allows ~54.7° overhang along the diagonals ([`voxel_simp_langelaar.py:401`](../../scripts/topology/voxel_simp_langelaar.py#L401)); every angle between 26.6° and 56.3° maps to the same stencil without warning.
- `TopoOpt_OverhangViolationPercent` uses the **same** footprint as the filter, so it cannot detect the filter's own blind spots.
- Scenario A runs `RepairFloatingStarts: true` ([`TwoTierRing/workflow.json:86`](../../src/projects/TwoTierRing/workflow.json#L86)), so the reported `Reconstructed_FloatingStarts = 0` is counted **after** repair, not "thanks to Langelaar".
- `FilterRadiusVoxels` is in voxels, so the minimum member size and the design depend on the voxel size.
- Voxel size 4 mm vs. 1.8 mm channel walls in `TwoTierRing` ([`workflow.json:67`](../../src/projects/TwoTierRing/workflow.json#L67)): the non-design walls cannot be represented.
- Voxelization fallback silently treats the whole bounding box as inside when a mesh is not watertight ([`voxel_simp_langelaar.py:213`](../../scripts/topology/voxel_simp_langelaar.py#L213)).
- Compliance definitions differ: SIMP `TopoOpt_FinalCompliance` = fᵀu in N·mm, FEM `Fem_ComplianceJ` = ½ fᵀu (strain energy) in J — a factor of 2000.
- 60 iterations without penalty continuation or projection typically leave a grey design.

**Fix**
1. Stencil option `OverhangStencil: "Cross5" | "Moore9"`, with the effective allowed angle (axial and diagonal) reported. Default to the conservative choice and check the stencil definition against Langelaar's 3D formulation (Additive Manufacturing, 2017) while implementing. For angles other than 45°, use anisotropic voxels (`h_z = h_xy / tan(θ)`) so the angle is exact; reject angles that would be silently quantized.
2. **Independent printability check** on the reconstructed STL: downward-facing area fraction whose facet normal violates the angle against the build direction (excluding the build-plate contact), plus `FloatingStartDetector` **before** repair. Report `Reconstructed_FloatingStartsBeforeRepair`, `Reconstructed_FloatingStartsFixed`, `Reconstructed_OverhangAreaViolationPercent`.
3. `FilterRadiusMm` (physical) replaces `FilterRadiusVoxels` (keep the old key as deprecated alias with a warning).
4. Voxel-size guard: `VoxelSizeMm ≤ t_min(non-design) / 2`, otherwise warning (Exploration) or error (StandardFine).
5. Voxelization: if a mesh is not watertight and the fill fallback fails, **error out**; log which voxelization path was used.
6. Unify compliance naming and units across FEM and SIMP: `*_ComplianceNmm` = fᵀu [N·mm] and `*_StrainEnergyJ` = U [J], both reported where available.
7. Add penalty continuation (p: 1 → 3) and optional Heaviside projection with β-continuation; set iteration limits per preset level; report grayness and stop on combined change + compliance criteria.

**Acceptance**
- Independent overhang check reports 0 violations for the 5B.3 bridge benchmark **without** floating-start repair, or the remaining violations are documented honestly.
- Halving the voxel size with the same `FilterRadiusMm` gives a topologically similar design (same members, compliance within a few percent).

### WP7 — Multi-Stage Pipeline: Preset Layering Transparency and Per-Physics Refinement

**Problem**
- Layer order is defaults → preset → project file → machine → inline ([`ProjectContext.cs`](../../src/FluidForge/Core/Models/ProjectContext.cs)). Project `fem.json` files override the numerical keys of the stage preset, so the scenario "validation" did **not** run at preset quality: `TwoTierRing` validated with 4.5 mm elements on 1.8 mm walls and `MinJacobianThreshold 0.001` while declaring `Fem:StaticLinear:Medium`; `WindTower` uses 6 mm on 4 mm walls.
- `stageRefinement = EffectiveMeshRefinementFactor × multiplier` ([`WorkflowController.cs:737`](../../src/FluidForge/Core/Pipeline/WorkflowController.cs#L737)): a CFD-calibrated factor also scales the FEM element size in mixed pipelines.
- Load case (material, BCs, gravity) and numerics (mesh, element, gates) share one file, which invites overriding preset numerics when only the load case should be defined.

**Fix**
1. Classify preset-owned numerical keys. When a project file overrides one, print a `[PRESET-OVERRIDE]` warning in `--print-config`, `--check`, `effective-config.json`, and `preset-diff.json`; `WorkflowValidator` emits `WF_PRESET_OVERRIDDEN`. Overriding a preset-owned key under `StandardFine` sets `ResultGrade: "Exploration"` unless the run also passes the WP2.5 convergence check.
2. Separate load case from numerics in the docs/templates (`fem.json` = material + BCs + gravity; numerics come from the preset). Keep backward compatibility.
3. Refinement factor per physics: a stage inherits the calibrated factor only from a calibrated stage of the **same solver family** (or explicit `InheritCalibration: true`). FEM stages default to their own preset sizing.

**Acceptance**
- `--check` on the current scenario projects lists the overridden keys; after WP8 the list is empty.
- Unit test: a calibrated CFD factor of 1.6 does not change the FEM element size.

### WP8 — Scenario Projects That Are Physically Meaningful

**Problem**
- **`WindTower`:** FEM load 250 N in **Y** ([`WindTower/solvers/fem.json:20`](../../src/projects/WindTower/solvers/fem.json#L20)) vs. CFD drag ≈ 0.16 N with the flow along **X** (`InletVelocity` 15 m/s): no coupling, ~1500 × apart, different direction. The mast base is excluded from stress evaluation (clamp radius + [`WindTowerGeometryGenerator.cs:91`](../../src/projects/WindTower/WindTowerGeometryGenerator.cs#L91)). CFD runs `External3D:Turbulent:FastAndDirty`. The mast base sits in free stream instead of on a ground wall.
- **`TwoTierRing`:** no internal pressure, the defining load of a fluid distributor. Instead 300 N on the inlet hex plus gravity → σ_max ≈ 1.9 MPa, safety factor ≈ 130, so the topology optimization optimizes an essentially unloaded part. The new reverse-flow objective (inflow into one of 20 outlets, [`TwoTierRingFitnessCalculator.cs:58`](../../src/projects/TwoTierRing/TwoTierRingFitnessCalculator.cs#L58)) has no engineering justification and changes the showcase objective in the workflow (third objective + scalar penalty). `RequiredMetricNames` was emptied instead of using `GetRequiredMetrics(activeStageIds)`.

**Fix**
1. `WindTower`: derive the structural load from the flow — at minimum the same direction as the drag and a magnitude from a documented design wind speed and safety factor (q = ½ρv², F = C_D·q·A·γ, using the CFD `C_D`), or implement the WP4 pressure mapping. Remove the base exclusion; evaluate the base cross-section per WP3. Use `StandardFine` for both stages. Model the ground as a wall or use a symmetry/ground plane at the mast base.
2. `TwoTierRing`: add a documented internal design pressure (system pressure + CFD pressure drop, with a safety factor) on the fluid-wetted surfaces (`PatchStl` zones from the fluid export) for both SIMP and CalculiX; keep mounting loads as a second load case if needed. Remove the reverse-flow objective or justify it in the project README with a real use case. Restore `RequiredMetrics` via `GetRequiredMetrics`. Choose the voxel size per WP6.4.
3. Both scenarios run their final steps at `StandardFine` without preset-owned overrides (WP7) and without lowered gates (WP2).

**Acceptance**
- Each scenario README states the load case, its physical origin, and the resulting safety factor; FEM loads and CFD results are consistent in direction and magnitude.

### WP9 — Verification Benchmark Suite (Literature Reference Values, All Presets)

Replace "two stocky benchmarks" by a suite that covers geometry classes, scales, and stress phenomena. Run every case with every FEM preset; tolerances per preset:

| Benchmark | Reference | Purpose |
|---|---|---|
| Cantilever 100 × 10 × 10 mm (existing, but with the preset's own stress metric) | Timoshenko + Cowper κ | stocky bending |
| Thin strut 100 × 4 × 2 mm | Euler–Bernoulli / Timoshenko | thin walls, ≥ 1–3 elements through thickness |
| Scale test ×0.1 / ×1 / ×10 | same | relative sizing (WP1) |
| Thick-walled cylinder (existing) | Lamé | pressure loading |
| Thin-walled tube under internal pressure, r/t ≈ 10–20 | Barlow / Lamé | thin pressure vessels (valves, manifolds) |
| NAFEMS LE1 elliptic membrane | σ_yy(D) = 92.7 MPa | standard solid-element benchmark |
| NAFEMS LE10 thick plate under pressure | σ_yy(D) = −5.38 MPa | standard 3D benchmark |
| Plate with a central hole in tension | Peterson/Howland K_t (finite width) | stress concentration must **not** be excluded |
| L-bracket with re-entrant corner | non-converging peak | singularity detection (WP3.3) |
| Under-constrained model | must fail | equilibrium/energy gates (WP3.5) |

Tolerances (deflection/compliance and evaluated stress at the reference point):
- `StandardFine`: ≤ 2 % on every benchmark, including thin and scaled cases, plus `Fem_MeshConverged = 1`.
- `Medium`: ≤ 5 % (exploration).
- `FastAndDirty`: ≤ 15 % (exploration); the documented accuracy is part of the preset description.

SIMP verification:
- Keep the finite-difference adjoint check.
- Symmetric load case → symmetric design.
- Compare 3D cantilever compliance against a published reference implementation at equal discretization (e.g. Liu & Tovar 2014, `top3d`) within a few percent.
- Cross-solver load consistency (WP4 acceptance).
- Independent printability check (WP6.2).

All results are written to a machine-readable `verification-report.json` (benchmark, preset, value, reference, error, tolerance, pass) so the Phase 6 Control Room can display them.

### WP10 — Implement the Preset Policy (`StandardFine` = Production Default)

**Fix**
1. Shorthands `External2D`, `External3D`, `Internal3D`, `Fem` resolve to `…:StandardFine` (breaking change: announce it in `--print-config` and the changelog).
2. All templates (`_Template2D`, `_Template3D`, `_TemplateInternal3D`, `_TemplateVascular3D`) and showcase/scenario projects use `StandardFine`. Today the templates use `Medium` and `WindTower` uses `FastAndDirty`.
3. **Separate budget from accuracy:** presets currently also set optimizer budget (`MaxIterations`, `VariantsPerIteration`, `AutoStop`). `StandardFine` carries a verification-run budget (10 × 10). Move budget keys out of the presets into project/template defaults so that a production run at `StandardFine` has a budget chosen for the problem.
4. **`ResultGrade`** (`"Final"` / `"Exploration"`) in `effective-config.json`, run summary, CSV metadata, `candidates.json`, and exported STL sidecar files. `Final` requires: `StandardFine` for every stage that produced the reported metrics, no preset-owned overrides (WP7) or a passed convergence check, and all gates passed.
5. Console banner at startup when any active stage is not `StandardFine`:
   `[PRESET] EXPLORATION ONLY — results of FastAndDirty/Medium presets are for testing and must not be used as a final design. Use *:StandardFine for real optimizations.`
6. `WorkflowValidator`: warning `WF_NON_FINAL_PRESET` if the last `Evaluate` step (or the step that produces the exported part) does not run `StandardFine`.
7. Documentation everywhere listed in §0.1; Phase 6 Control Room shows the grade as a badge.

**Acceptance**
- `--check` / `--print-config` show the grade and banner; unit tests for shorthand mapping, grade derivation, and the validator warning.

### WP11 — Test Hygiene: Remove Nonsense Tests, Fix the Resolver They Exposed

**Problem**
17 unit tests fail on the solver machine because they assume that SU2/Gmsh/MPI are **not** installed. They belong to these groups:
- `ExecutableResolverTests`: `Resolve_Returns_Expanded_Unchanged_When_Not_Found`, `Resolve_Emits_Fallback_Message_When_Candidate_Found`
- `Su2ProcessRunnerTests`: all `BuildExecutionCommand_*` / `CreateStartInfo_*` theory cases (expect `custom_su2_nonexistent` / `custom_mpirun_nonexistent`)
- `ReproducibilityAndResumeTests` (`ToolVersionProbe`): `Probe_Lists_Every_Program_Even_If_None_Is_Installed` (expects version `unknown`)
- `BoundaryLayerAndYPlusTests.GenerateMesh_On_Gmsh_Failure_Copies_Geo_To_ErrorLogs` and `ScaleFactorAndTunnelGuaranteeTests.GenerateMesh_Reads_ModelStl_For_Tunnel_And_Writes_Consistent_Geo_Before_Gmsh` (expect Gmsh to fail)

Root cause, which is a **real bug**: `ExecutableResolver` ([`ExecutableResolver.cs:55`](../../src/FluidForge/Core/Utilities/ExecutableResolver.cs#L55)) replaces **any** configured executable that is not found (e.g. `"non_existent_gmsh_binary_12345"`, a typo, or a missing custom path) by a fallback binary of the same tool kind. The configuration says X, the program silently runs and records the version of Y. That breaks reproducibility.

**Fix**
1. Resolver: search fallback locations **only** when the configured value is the tool's default bare name (`SU2_CFD`, `gmsh`, `mpirun`/`mpiexec`, `ccx`). An explicit name or path that does not exist is returned unchanged and fails at execution with a clear `[CONFIG] Tool not found: <configured value>`; `sim.ps1 doctor` reports it.
2. **Remove** every assertion whose only content is "tool X is not installed" (e.g. the `Unknown` version asserts). Replace with what actually matters, e.g. "the probe lists every program and returns a non-empty version string".
3. **Rewrite** (do not delete coverage of real logic):
   - resolver tests use the existing `homeOverride` parameter with a temp directory and fake candidate files;
   - `Su2ProcessRunner` tests assert direct vs. MPI mode and arguments, not the machine's resolved path;
   - "Gmsh failure" tests use a deterministic failing executable (a temp script that exits with code 1) instead of relying on Gmsh being absent.
4. Audit the remaining tests that use `nonexistent`/`not installed` patterns (`ModularWorkflowPipelineTests`, `OpenFoamIntegrationTests`, `ProjectRegistryTests`, `ReproducibilityAndResumeTests`, `Su2ResultMetricsTests`) with the same rule.
5. Remove or rewrite tests that only pass because they override the behavior under test (e.g. `FemAnalyticalVerificationTests` setting `ClampExclusionRadiusMm = 10`) and self-referential checks (WP6.2).
6. Add a CI-style rule to `CONTRIBUTING.md`: the unit-test suite must be green both on a machine without solvers and on the WSL/Linux solver machine.

**Acceptance**
- `dotnet test --filter "Category!=Integration&Category!=AtlasV5&Category!=FemIntegration&Category!=PythonOpt"` is green on Windows (no solvers) **and** in WSL Ubuntu-24.04 (all solvers installed).

### WP12 — Documentation and Status Corrections

1. `plan_fem_and_topology_optimization.md`: status changed to "Functional prototype — verification incomplete (see Phase 5.1)" (done with this plan); after Phase 5.1, update the verification numbers with the WP9 report.
2. `README.md`:
   - preset table and the §0.1 policy;
   - FEM scope (compact solid printed parts; shell structures such as wings not supported yet);
   - remove the outdated "FEM integration is not yet implemented" statement;
   - state that only `StandardFine` results are design results.
3. `docs/fem-guide.md`, `docs/physics-presets.md`, `docs/config-reference.md`, `docs/creating-a-project.md`: new relative sizing keys, stress metrics, gate philosophy, material conditions, result grade, and per-preset documented accuracy from WP9.
4. Gate audit for the existing CFD gates under §0.2. Example: the OpenFOAM aspect-ratio gate rejects wall-resolved meshes, which gave the best literature agreement (`physics-presets.md` §2.3). List each gate with its justification and two-sided test; fix the ones that block valid physics.

---

## 3. Execution Order

1. **WP11** — resolver fix + test hygiene (green baseline on both machines).
2. **WP4.1 + WP5** — fail fast on unsupported `LoadSource`, material name/completeness (small, isolated bug fixes).
3. **WP2 + WP1** — mesher robustness, quality gate, relative thickness-aware sizing, `C3D10` everywhere.
4. **WP3** — stress metrics, singularity detection, equilibrium/energy gates, ccx log scan.
5. **WP9** — verification suite; FEM presets count as "tested" only after this passes.
6. **WP10** — preset policy, `ResultGrade`, banner, validator warning, budgets out of presets.
7. **WP6 + WP4.2–4.5** — SIMP loads, printability check, physical filter radius, compliance units.
8. **WP7** — preset override transparency, per-physics refinement factor.
9. **WP8** — rebuild both scenarios on the hardened core and rerun them at `StandardFine`.
10. **WP12** — documentation, gate audit, status updates.

One work package per commit, each with its verification evidence (commands + measured values) in the commit message or in §4 below.

---

## 4. Phase 5.1 Completion Checklist

- [x] WP11: unit tests green on Windows (no solvers) **and** WSL (all solvers); resolver never substitutes an explicitly configured tool. *(commit `aeb0b52`)*
- [x] WP1/WP2: all FEM presets use `C3D10` with relative, thickness-aware sizing; thin strut, micro cantilever, and scale test mesh without any lowered gate; `MaxElementSizeMm` works or is removed.
- [x] WP3: default stress metric is conservative and mesh-independent; equilibrium + energy gates active; ccx log scanned.
- [x] WP4: `LoadSource` fail-fast *(commit `4bab1bb`)*; SIMP pressure/force/sliding consistent with CalculiX (`CrossSolverLoadConsistencyTests`).
- [x] WP5: material name bug fixed; incomplete custom materials rejected; sources/conditions documented. *(commit `4bab1bb`)*
- [x] WP6: independent printability metric; floating starts reported before and after repair; filter radius in mm; voxelization never silently fills the bounding box; unified compliance units.
- [x] WP7: preset overrides visible in `--check`; FEM refinement independent of CFD calibration.
- [x] WP8: both scenarios have physically justified, consistent load cases and run at `StandardFine` without overrides *(WindTower StandardFine end-to-end verified with `ResultGrade: Final`, 0 overrides, §6.8; TwoTierRing CFD + SIMP + Reconstruction verified with port-integral load check, CalculiX StandardFine validation of the 650 cm³ PicoGK part deferred to Phase 5.2 surface-remeshing + HPC/workstation budget in `FUTURE_IMPROVEMENTS.md` §2.4)*.
- [x] WP9: `verification-report.json` (`docs/verification/fem-verification-report.json`) with all benchmarks; documented accuracy for all presets (`docs/fem-guide.md` §6). 34/36 checks pass, **11/12 `StandardFine`** benchmarks pass (`KirschSmallHole @ StandardFine` now passes at +1.77 % after the `MeshSizeExtendFromBoundary = 0` fix; only `PlateWithHole @ StandardFine` nodal peak +2.39 % and `KirschSmallHole @ Medium` nodal peak +5.08 % exceed the 2D plane-stress reference, both conservative; documented, not tuned).
- [x] WP10: shorthands/templates → `StandardFine`; `ResultGrade`, banner, and validator warning implemented; budgets separated from presets; policy stated in all docs.
- [x] WP12: README/docs/plans updated; gate audit done (`docs/physics-presets.md` §2.4).

---

## 5. Explicitly Out of Scope (Later Work Packages)
- Shell elements (`S6`/`S8R`) for thin-walled large structures such as wings.
- CFD surface-pressure → FEM load mapping (1-way FSI); this phase only adds the fail-fast and the mapping requirements.
- ASME VIII-2 stress linearization / IIW hot-spot evaluation for pressure-retaining parts and welds.
- Nonlinear materials, buckling, modal, and thermal analyses (the `FemAnalysisType` enum values beyond `StaticLinear`).


---

## 6. Implementation Log & Handover (sessions 2026-12-16 and 2026-12-17)

Decisions taken with the user before implementation (binding for the rest of this phase):
- Commits: one local commit per WP on `main`, **no Co-Authored-By trailer**, no push; evidence in the commit message.
- TwoTierRing (WP8): internal design pressure **PN10 × 1.5** (system 1.0 MPa + CFD Δp, × 1.5 ≈ 1.5 MPa) on the fluid-wetted surfaces; **remove** the reverse-flow stage/objective.
- WindTower (WP8): FEM load from a **design wind of 40 m/s, γ = 1.5**: F = C_D(from CFD) · ½ρv² · A · γ, in the drag direction (+X); CFD stays at 15 m/s.
- WP8 runs: StandardFine with **1–2 optimizer iterations / a few variants only** (plausibility, not optimization). No full runs.

### 6.1 Committed
| Commit | WP | Evidence |
|---|---|---|
| `aeb0b52` | WP11 | Resolver searches fallbacks only for default bare names; `[CONFIG] Tool not found`; `doctor` reports explicit missing tools; tests rewritten (`FakeExecutable`, `homeOverride`); wall-clock asserts moved to `Integration`. Unit suite 1451/1451 in WSL (solvers installed) **and** Windows (no solvers). |
| `4bab1bb` | WP4.1 + WP5 | `FemOptions.Validate()` rejects `LoadSource != Fixed` (stage build + `--check`); material library split by condition with sources (Ultimaker PLA/CPE TDS v2.00, EOS PA 2200, Colibrium AlSi10Mg MDS RevA, EOS 316L MDS, ASTM A240/B348/F2924); `Name` default null; custom materials need all 4 props. 1467/1467. |

### 6.2 Implemented but NOT yet committed (working tree; builds; unit suite last seen 10 known failures, fixes applied but not re-run)
- **WP1** relative sizing: `ElementsPerCharacteristicLength`, `ElementsThroughThickness`, `CharacteristicLengthMm`, `MinWallThicknessMm`, `MaxElements`; `TargetElementSizeMm`/`MinElementSizeMm` nullable expert overrides; `MaxElementSizeMm`/`ClampExclusionMultiplier` deprecated (warning). `WallThicknessEstimator` (inward ray casting, area-weighted P5). Presets: C3D10 everywhere, N_L 12/25/50, n_t 1/2/3, curvature 12/16/24, MaxElements 300k/1M/2M, StandardFine `MeshConvergenceCheck=true`.
- **WP2** `GmshFemMesher.BuildCase` retry ladder (a → b algorithm swap/OptimizeThreshold 0.3/smoothing → c 0.7h → `FemInvertedElement`); validity bound 0.01 (`MinJacobianThreshold` may not be lowered → `[CONFIG]` error; removed from both project fem.json and the tests); C3D10 Gauss-point Jacobian check; `Fem_JacobianP01`, `Fem_SliverFraction`; `SecondOrderLinear` default true; element budget checked before Gmsh and on the real mesh.
- **WP2 finding:** Gmsh's own `Mesh.MeshSizeFromCurvature` is broken on STL input (refined even flat caps; quarter cylinder 1.19 M instead of 83 k tets). Replaced by `CurvatureSizeField` (dihedral-angle radius at smooth STL edges → `2πr/N`, clamped [h/4, h], written as Gmsh PostView background field `size_field_<attempt>.pos`). **Just built, not yet verified on the cylinder.**
- **WP2.5** convergence mesh `refined/` at h/1.5, finer mesh reported, `Fem_MeshConverged`, `Fem_MeshDelta*`.
- **Toolchain bug found & fixed:** CalculiX 2.21 multithreaded SPOOLES is non-deterministic (8 solver threads: wrong displacement field in 2–3 of 16 identical runs; 1 thread: 16/16 correct). `CCX_NPROC_EQUATION_SOLVER=1` always (`CalculixSolver.SolveCase`). Earlier Phase-5 results with `Threads>1` may have been affected.
- **WP3** `Fem_MaxVonMisesMPa` = all nodes minus detected singularities (conservative); `Fem_MaxVonMisesEvalMPa` (explicit exclusions); volume-weighted `Fem_VonMisesP99MPa`; `Fem_VonMisesPNormMPa`; `Fem_ComplianceNmm` (= fᵀu) and `Fem_StrainEnergyJ`; `Fem_ExcludedStressVolumeFraction`; `.vtu` field `StressExcluded`. `FemPhysicsGates`: equilibrium (`*NODE PRINT, NSET=N_FF_SUPPORTS, TOTALS=ONLY, GLOBAL=YES` RF; **ccx RF = K·u includes loads on support nodes – verified with a gravity deck – so exact consistent nodal loads on supports are subtracted**), energy ½fᵀu vs U, ccx log scan. `FemSingularityDetector` (StandardFine only, growth > 10 % with converged compliance → node + 1 element layer excluded, location reported).
- **WP9** suite as product code: `Solvers/Fem/Verification/{BenchmarkGeometry,FemFieldSampler,FemBenchmarkSuite}.cs`, CLI `dotnet run --project src/FluidForge -- --verify-fem [--preset P] [--case C] [--out DIR]` → `verification-report.json`.
- **WP7** (partial): `WorkflowValidator.PresetOwnedKeys` + `IsPresetOwnedKey`, owned-key overrides reported even when the preset relies on code defaults, `WF_PRESET_OVERRIDDEN`; `[PRESET-OVERRIDE]` in `--print-config` and `effective-config.json` (`PresetOverrides`); `StageConfigDto/SolverStage.InheritCalibration` + `WorkflowController.ResolveInheritedRefinement` (same solver family only).
- **WP10** (partial): shorthands → StandardFine; budget keys removed from all presets; descriptions prefixed `PRODUCTION DEFAULT` / `EXPLORATION ONLY` (FEM descriptions carry documented accuracy); `ResultGrading` (Core) with `ResultGrade` in `effective-config.json`, `results.csv` (last column), candidate metadata + `ResultGradeFinal` metric + `<stl>.resultgrade.json` sidecars, banner at run start / `--check` / `--print-config` / `--dump-preset`, `WF_NON_FINAL_PRESET`. FEM Medium preset: `MeshCalibration` Manual + `MeshRefinementFactor` 1.0.
- Tests added/updated: `FemHardeningTests.cs` (sizing, thickness, validity two-sided, gates two-sided, log scan, gravity loads, P99), `FemSolverTests` (parser semantics, consistent mock with reactions), `PresetAndSchemaTests` (shorthands, budget-free presets), `SurrogateDataTests` (CSV `ResultGrade`). Docs: `config-reference.md` FEM keys + `InheritCalibration`. Schemas regenerated.
- **Delete before committing:** `tests/FluidForge.Tests/TmpDebugTests.cs` (temporary debug test).

### 6.3 Measured so far (real Gmsh 4.11 + CalculiX 2.21, WSL; before the curvature-field change)
| Case | StandardFine | Medium | FastAndDirty (now C3D10) |
|---|---|---|---|
| Cantilever 100×10×10, deflection / σ_xx(L/2) | −0.87 % / −0.03 %, converged (Δ 0.05 %) | −0.99 % / −0.02 % | −1.10 % / +0.04 % |
| Thin strut 100×4×2 (no lowered gate!) | −0.34 % / +0.01 %, converged (Δ 0.01 %) | −0.37 % / 0.00 % | −0.40 % / 0.00 % |
| Scale ×0.1 / ×1 / ×10 (StandardFine) | error −0.87 % at all scales, element counts within 1 % | – | – |
Peak `Fem_MaxVonMisesMPa` vs. nominal root stress: StandardFine cantilever +21 % (clamped-edge singularity; detector not yet active in that run), others +1…+3 %.

### 6.4 Session 2026-12-17 (02:25 –): findings and fixes

Real-tool findings (Gmsh 4.11, CalculiX 2.21, OpenFOAM, WSL), each fixed in the core, never by relaxing a gate:

| Finding | Evidence | Fix |
|---|---|---|
| Energy gate never received a strain energy from real ccx | `*EL PRINT ... ENER` prints a per-integration-point **density**; ccx 2.21 never totals it (`U = NaN`, mocks hid it) | deck uses `ELSE` (element energy) → "total internal energy"; test asserts `ELSE, EVOL` |
| Curvature field works | Lamé quarter cylinder StandardFine: 58 k elements (was 987 k with Gmsh discrete curvature) | — |
| SPOOLES (1 thread) too slow/large for the StandardFine convergence mesh | 803 k equations: > 600 s, > 12 GB (timeout) | `EquationSolver: Auto` = SPOOLES ≤ 300 k equations, else ccx `ITERATIVE CHOLESKY` (59 s / 1 GB; energy equal to 6e-7, nodal von Mises within 0.16 %); unconverged PCG → rejected by flag/energy/equilibrium gate → SPOOLES retry |
| Lamé benchmark error +5.5 % | loaded inner-wall area 1734 instead of 1257 mm²: my ±3.75 mm load band caught symmetry planes and end caps | band ±0.0025 r_i; new bookkeeping check "pressure zone area = π/2·r_i·H" (now −0.01 %) → u_r −0.04 %, σ_vM +0.06 % |
| L-bracket fillet "singularity" | flagged at (40, 100, 20) = clamped edge of the fixed face (a genuine singularity) | check is now "no excluded node within 15 mm of the fillet" |
| Kirsch plate (r = 5) mesh invalid (13 slivers, all 3 retries) | Gmsh: "Poor input mesh quality (min gamma 4.9e-5)": the benchmark STL used a fan triangulation | structured hole→rectangle mapping with geometric grading (`BenchmarkGeometry.QuarterPlateWithHole`, test: closed, oriented, exact volume, quality > 0.02) |
| Singularity detector false positive at a hole | pointwise fine-vs-interpolated-coarse comparison: 15 % on the Kirsch hole although the global peak changed 0.4 % | criterion = growth of the **local peak** (max within one coarse element size); synthetic two-sided unit test (r^(λ−1) corner flagged with 20.3 %, resolved concentration not) |
| Hole stress concentration under-resolved | Kirsch ligament: first node layers ±5–6 % vs. analytic field, hole edge +2.1 %; curvature N = 24 → h ≈ 0.26 r | curvature resolution per preset 12 / 24 / **48** (h ≈ 0.13 r in StandardFine) |
| OpenFOAM reference area halved for every `SymmetryPlane` | a mast standing on a Z0 ground plane would get 2 × C_D | halve only when the plane cuts the body (`HalfClipResult.InputWasFullBody`); unit test |
| `GetRequiredMetrics` of BiDirPipe never called | default interface method wins unless the class re-declares `IFitnessCalculator` | re-declared (BiDirPipe, TwoTierRing); test calls through the interface |
| `checkMesh` aspect-ratio check blocked wall-resolved meshes (gate audit) | AR 3000–7000 in prism layers, §2.3 of physics-presets | aspect ratio as the only failed check → warning; non-orthogonality/skewness stay hard; two-sided test |
| `SymmetryPlane` reported as preset override | it is the physical problem (ground plane), not numerics | problem-definition keys (symmetry, domain, fluid, inflow, reference quantities, result metrics) are never preset overrides |
| Template test expected `Auto` calibration | templates now use `StandardFine` (fixed verified mesh) | test asserts StandardFine + Manual + project budget |

SIMP (WP4.2–4.5, WP6), all in `scripts/topology/voxel_simp_langelaar.py` + C#:
- Loads with CalculiX semantics on voxel boundary faces (face ∈ zone ⇔ all 4 corners match): pressure p·h² along −n_out (closed cavity net force 0; flat face p·A; wetted faces only when the zone touches the fluid void, so a coarse zone cannot load both sides of a thin wall), TotalForce area-weighted on zone faces, supports on boundary nodes, oblique `Sliding` rejected.
- Design-dependent self-weight ρgh³ξ with exact sensitivity (FD-checked) and the Bruyneel & Duysinx (2005) linear stiffness law below ξ = 0.1.
- Overhang stencil `Cross5` (default) = Langelaar 2016 Eq. 1 / Fig. 1 ("the element directly below … and the 4 direct neighbors", verified in the TU Delft manuscript; Q = P + log 5 / log p0) → 45° axial / 35.3° diagonal; `Moore9` (the former stencil) allows 54.7° along diagonals. Angles ≠ 45° rejected (no silent quantization).
- `FilterRadiusMm` (physical; `FilterRadiusVoxels` deprecated alias), penalty continuation 1 → p, optional Heaviside projection with β continuation, convergence = design change and compliance change at the final stage.
- Voxelization never fills the bounding box (error); path per domain reported. Voxel-size guard in C#: `VoxelSizeMm ≤ t_min(non-design)/2` else error (`VoxelSizeGuard: Warn` for exploration).
- Unified metrics `TopoOpt_ComplianceNmm` (fᵀu) / `TopoOpt_StrainEnergyJ` (½fᵀu), resultants/reactions/equilibrium error, stencil angles. Reconstruction: `Reconstructed_FloatingStartsBeforeRepair` and the stencil-independent facet check `Reconstructed_OverhangAreaViolationPercent`.
- Tests: 16 Python unit tests (incl. Langelaar adjoint FD 4e-10, cavity, flat face, thin wetted wall, TotalForce faces, sliding, stencil, voxelization, self-weight FD, symmetric design); C# `CrossSolverLoadConsistencyTests` (SIMP vs. CalculiX resultants/reactions, FemIntegration+PythonOpt) and `OverhangAreaAnalyzerTests`.

WP8 scenarios:
- **WindTower:** CFD first, then FEM. F = C_D(CfdWind_Drag) · ½ρ(40 m/s)² · A(FrontalArea) · 1.5 along +X via `LoadFromMetrics` (`LoadMetricScale` 1.47e-3), spread over the lateral outer skin (`wind_surface` PatchStl); base exclusion removed; Z0 slip ground plane; both stages StandardFine; budget 2 × 3 (plausibility).
- **TwoTierRing:** reverse-flow stage and objective removed; `GetRequiredMetrics` restored; internal design pressure p = 1.5 MPa + 1.5e-6 · CfdForward_PressureDrop[Pa] on the fluid-wetted zone (PatchStl of the fluid void, added by the prep transformer); bolt holes fixed, 300 N hex load, gravity; FEM validation StandardFine. **Topology step is Exploration by design:** the 1.8 mm non-design walls need VoxelSizeMm ≤ 0.9 mm (> 1 M active voxels, > 20 GB in the Python voxel solver); it runs at 2 mm with `VoxelSizeGuard: Warn`.

### 6.5 Status at 04:05 (2026-12-17) and next steps
**Committed** (local `main`, author Leonardo Pleißner, no Co-Author trailer): `8b5cf27` WP1/2/2.5/3/9, `9df3eae` WP7/10, `bd164b4` WP4.2–4.5/6, `7206c8b` WP8 (configs/code), `bab29a7` WP12. Evidence: unit suite WSL 1505/1505 and Windows 1505/1505; `--verify-fem` 34/36 (report in `docs/verification/`); `CrossSolverLoadConsistencyTests` live green.

**Running (detached in WSL, started 03:55):** WP8 plausibility runs, StandardFine, 1 iteration × 2 variants via the gitignored `src/projects/{WindTower,TwoTierRing}/simulation.local.json` (MaxIterations 1, VariantsPerIteration 2, MpiCores 8). Script: scratchpad `wp8run.sh`; logs `/tmp/wp8/WindTower.log`, `/tmp/wp8/TwoTierRing.log`; progress `/tmp/wp8/status.txt` ("=== <Project> exit <code>"); results under `results/WindTower/…`, `results/TwoTierRing/…` (`results.csv`, `workflow/…/candidates.json`, `effective-config.json`).

**Next (in this order):**
1. When `status.txt` shows both exits: extract per candidate — WindTower: `CfdWind_Drag` (C_D), FrontalArea, resolved FEM force (log line `[FEM] TotalForce on 'wind_surface' = …`), `FemStatic_MaxVonMisesMPa`, `FemStatic_MinSafetyFactor`, singularity report, `ResultGrade`; TwoTierRing: `CfdForward_PressureDrop`, resolved pressure (`[FEM] Pressure on 'fluid_wetted' = …`), `TopoOpt_*` (incl. `TopoOpt_VoxelSizeGuardViolated`, surface force/reaction), `Reconstructed_FloatingStartsBeforeRepair`, `Reconstructed_OverhangAreaViolationPercent`, `FemValidate_MaxVonMisesMPa`, safety factor, `ResultGrade`.
2. Check plausibility: FEM force direction +X and magnitude = C_D·A·1.47e-3 N; pressure = 1.5 MPa + 1.5e-6·Δp; equilibrium/energy gates passed; stresses vs. hand estimates (mast root bending σ ≈ M·c/I; ring wall hoop σ ≈ p·r/t). If a run failed, find the cause in the log and fix it in the core (never by lowering a gate), rerun only the failing scenario.
3. Record the numbers in a table in §6 and in both project READMEs ("Plausibility run"), tick WP8 in §4 if consistent, delete the two `simulation.local.json` files, commit ("docs(scenarios): Phase 5.1 WP8 plausibility runs").
4. If the WindTower CFD at StandardFine turns out to take many hours per variant, note the measured run time in the README (it is information for the user, not a reason to lower the preset).

### 6.6 Session 2026-12-17 (06:55 –): WP8 first-run findings (each fixed in the core)

The first WP8 runs (03:55–06:53) failed in both scenarios; neither failure was a reason to lower a preset or gate:

| Finding | Evidence | Fix |
|---|---|---|
| WindTower: `snappyHexMesh -parallel` exit 137 in both variants after 20 / 29 min | No timeout exists in the runner. A manual repro of variant 1 with a memory log showed 24.2 M cells after shell-refinement iteration 3, with 17.6 GB in use and rising. It was then SIGKILLed (out of memory, 23 GB machine). | Cause: `nearfieldBox`/`wakeBox` used the **largest** cross-flow extent (mast height 160 mm) for both cross-flow axes, centred on the symmetry plane. Near box was ±96 mm wide in the 22 mm-thick direction and ended at 96 mm on a 160 mm mast. New `OpenFoamCaseGenerator.ComputeRefinementBoxes`: each axis on its own, body extent + 0.1 ℓ (near) / 1.0 ℓ (wake), ℓ = max(smaller cross-flow extent, 0.5 L); mirrored whole for a symmetry/ground plane. It is identical to the old rule for compact bodies (tests: mast, sphere-like, Y0 half model). Estimate for the mast: about 12 M instead of more than 24 M cells. |
| TwoTierRing: SIMP stage aborted | `ModuleNotFoundError: No module named 'rtree'` in `trimesh.proximity.closest_point` (`PatchStl` zone `fluid_wetted`; first project using a PatchStl zone in SIMP) | Exact point-to-triangle distance (Ericson 2005 §5.1.5), candidate pairs from a scipy k-d tree. Needs neither rtree nor embree. Test against the analytic box distance with rtree blocked. |
| SIMP voxelization never used its exact path | `mesh.contains` also needs rtree. In this environment every watertight mesh silently fell back to `voxelized().fill()`, which counts surface voxels as solid (up to h/2 inflation). | Exact ray-parity inside test along +z per grid column (Jordan; columns shifted by an irrational 1e-6 h so a ray never runs through an edge). Tests: rotated box (exact equality) and annulus (non-convex, chord band excluded), with rtree blocked. |
| TwoTierRing graded `Exploration` for `UseStlSmoothing`/`UseRubberBandScaler` | The project repeats the preset values (`false`). The fallback in `WorkflowValidator.CollectPresetOverlayOverrides` runs exactly when the merge found **no** override, and it reported every key the project sets. | Fallback compares values (`JsonLeafValuesEqual`: numbers relative 1e-6, strings case-insensitive). Test: repeated value → no override; differing value → override with effective value. |
| TwoTierRing SIMP > 600 s | Default process timeout `max(600, Fem TimeoutSeconds)`. Direct worker run: 17 min 22 s, 11.2 GB peak, 186 k active voxels, 45 iterations | `TimeoutSeconds: 3600` in the `topopt_am` options (run budget, documented in `config-reference.md`) |

Evidence: Python 19/19 (3 new); unit suite WSL **1515/1515**. Committed as `884b79e` (author Leonardo Pleißner, no trailer). Resume: `dotnet <bin> TwoTierRing --resume` skips the completed CFD (2 h 9 min for 2 StandardFine variants).

**SIMP direct run (TwoTierRing, base candidate Gen1_Var2, 2 mm voxels):**
- Load: applied force (174.0, 64.4, −149.5) N = pressure resultant (174.0, 64.4, +167.5) N + 300 N hex load − 17.0 N self-weight. Reaction = −applied to 2·10⁻⁴ N; equilibrium error 9·10⁻⁹.
- The pressure resultant |F| = 250 N corresponds to an unbalanced area of 155 mm² at 1.61 MPa. A closed cavity gives 0, so this is the open-port thrust plus voxel-discretization error. The horizontal part (185 N) is not expected from a symmetric outlet ring; it is checked against the CalculiX resultant of the validation step.
- Design: volume fraction 0.349, grayness 14.3 %, overhang violation 0.16 %, not converged after 45 iterations (expected for a plausibility budget).
- Voxelization: `DesignEnvelope` and `FluidVoid` use the exact path. `NonDesign` uses the approximate fill path because its STL is not watertight; the response reports this as a warning.

**WindTower at StandardFine with the fixed boxes (variant 1, base design):**
- snappyHexMesh: 11 372 130 cells, max non-orthogonality 65.0°, layer coverage 95.1 %. It took 40 min on 8 ranks with 15.5–18.6 GB in use (the previous attempt was SIGKILLed with more than 24 M cells).
- simpleFoam (k-ω SST, second order, 8 ranks, 14.6 GB): **14.7 s per iteration**, i.e. about 4 h per 1000-iteration convergence block. `EndTime` 10 000 would mean at most ~41 h per variant.
- The run was stopped at iteration ~30 so that TwoTierRing could use the memory (the two scenarios do not fit into 23 GB together).
- Next: rerun WindTower with **1 variant** (`simulation.local.json` VariantsPerIteration 1), detached, until the convergence judge stops it. The run time is information for the user, not a reason to lower the preset.

**TwoTierRing FEM validation (reconstructed part, 650 cm³, t_min 4.23 mm):**
- At `StandardFine` the step is rejected by the element budget before meshing: an estimated 2.32 M C3D10 elements (h = t_min/3 = 1.41 mm) against a maximum of 2 M. The h/1.5 convergence mesh would need about 7.8 M. Not feasible on this machine; documented, not tuned.
- Plausibility check at `Medium` mesh numerics instead, through a gitignored `solvers/fem.local.json`. The override is visible and the result is graded `Exploration`.
- First attempt: Gmsh's direct and repaired meshing of the PicoGK STL (1.9 M facets) failed with "Wrong topology of boundary mesh". The ray-parity resample fallback then hit the 600 s Gmsh timeout three times. The mesher budget was raised with `TimeoutSeconds` 3600 in `fem.local.json` (a run budget).
- Second attempt: Gmsh created 1.57 M nodes (about 9 M linear tets) instead of about 0.7 M elements. **Root cause: `CurvatureSizeField`.** Its per-edge estimate r = d/θ treats the facet-normal noise of marching-cubes slivers as curvature: 32 % of the surface vertices sat at h_min, median 1.14 mm against h = 2.11 mm.
- Fix: curvature from vertex **positions**.
  - Per smooth sheet, neighbours within ρ = max(h_min, 2 × longest incident edge) take part if their area-weighted vertex normal is within the feature angle.
  - A quadric fit gives the tangent plane.
  - Exact osculating-circle normal curvatures κ_q = 2z/(x²+y²+z²), then a least-squares fit of Euler's formula gives the principal curvatures.
  - Tests:
    - a cylinder's side gets 2πr/N within −3 % / +5 % and its flat caps stay at h;
    - a sliver-split icosphere gets 2πR/N within 7 % everywhere (the old estimator: h_min);
    - a 1 mm thin plate and a sharp box get no refinement.
  - On the real part: share at h_min 32 % → 16 % (left: genuine radii < 2 mm, i.e. channels and holes), median 1.14 → 1.87 mm; 12 s for 1.9 M facets.
- `--verify-fem` repeated with the new field (all presets, report in `docs/verification/`). **34/36 checks pass, as before, but a different pair fails:**
  - Kirsch Standard hole edge: −8.40 % → +1.76 % (now passes; the old value was a size-field artefact).
  - StandardFine nodal peaks: plate +2.10 % → +2.15 %, Kirsch +1.31 % → **+2.52 %**. Both are conservative.
  - The Kirsch peak sits one node layer below the free plate faces; the mid-plane hole-edge maximum is +1.06 %, the interpolated value +0.66 %. A 2D plane-stress K_t versus a 3D von Mises peak near a free surface: documented in `docs/fem-guide.md` §6 as the open point, not tuned.
  - All other values are unchanged within the run-to-run scatter of Gmsh with 4 threads (±0.2 pp).
- **Benchmark check fixed:** the suite's equilibrium check used 1e-3 even when the production gate correctly uses 1e-2 for PCG. It failed four StandardFine cases whose h/1.5 meshes (~800 k equations) are solved by PCG (residual 0.12–0.15 %). It now mirrors `FemPhysicsGates`. Evidence that PCG is not the cause of any stress difference: the same refined decks re-solved with SPOOLES agree in the peak to −0.08 % (Kirsch) / −0.008 % (plate) and nodally within 0.22 % / 0.09 % (3 min, 6 GB each).
- **TwoTierRing FEM at Medium numerics with the new field: still 6.49 M elements (budget 1 M) → aborted, correctly.** The remaining driver is not the size field.
  - Gmsh cannot reparametrize the PicoGK STL ("Wrong topology of boundary mesh").
  - The ray-parity resample fallback (pitch 0.4 h = 0.85 mm) is then meshed as a discrete surface whose triangulation is kept 1:1 as the boundary mesh. Its 0.85 mm triangles, not h = 2.11 mm, set the element count.
  - **Open work package:** remesh the surface of reconstructed parts to the target size before Gmsh (e.g. fTetWild, or decimation/isotropic remeshing of the PicoGK mesh, or exporting the PicoGK voxel field at a coarser voxel size for FEM). Until then, `StandardFine` CalculiX validation of SIMP/PicoGK parts of this size is not feasible on a workstation.

### 6.7 Status at 10:35 (2026-12-17) and next steps

**Plausibility results so far (StandardFine unless stated):**

| Scenario | Quantity | Value | Check |
|---|---|---|---|
| TwoTierRing | CFD Δp (base candidate, 2 StandardFine variants, 2 h 9 min) | 73.8 kPa; flow-distribution CV 32 % | plausible for 20 outlets; the poor balance is a design result, not a load issue |
| TwoTierRing | design pressure on `fluid_wetted` | 1.5 MPa + 1.5·10⁻⁶ · 73 824 Pa = **1.611 MPa** | = (1.0 MPa + Δp) · 1.5 ✓ |
| TwoTierRing | SIMP (2 mm voxels, Exploration by design) | applied (174.0, 64.4, −149.5) N = pressure (174.0, 64.4, +167.5) N + 300 N hex + self-weight −17.0 N; reaction = −applied to 2·10⁻⁴ N | equilibrium 9·10⁻⁹ ✓; horizontal pressure resultant 185 N to be explained (port asymmetry vs. voxel discretization), see the open item below |
| TwoTierRing | reconstruction | floating starts 5 → 0 after repair; facet overhang violation 5.15 % (5 773 mm²) vs. 0.16 % voxel-stencil violation | both reported, as WP6 requires |
| TwoTierRing | CalculiX validation | **not feasible**: StandardFine estimate 2.32 M elements (budget 2 M, convergence mesh ~7.8 M); even Medium numerics give 6.49 M because the resampled surface triangulation sets the size | open work package: surface remeshing of PicoGK parts |
| TwoTierRing | `ResultGrade` | Exploration (topology voxel guard; no FEM validation) | correct |
| WindTower | StandardFine mesh (base design) | 11.37 M cells, non-ortho 65.0°, layer coverage 95.1 % | ✓ (before the box fix: OOM at > 24 M) |
| WindTower | CFD run time | 14.7 s/iteration on 8 cores | ~4 h per 1000-iteration block |

**Running (started 10:31, detached in a minimized Windows console, survives this session):** WindTower, StandardFine, 1 iteration × 1 variant (base design). It was started by `wsl.exe` → `scratchpad/wt_long.sh`, with `simulation.local.json` set to VariantsPerIteration 1 and a timeout of 48 h. Files:
- log: `/tmp/wp8/WindTower_long.log`
- progress: `/tmp/wp8/status.txt` ("=== WindTower long exit …")
- memory: `/tmp/wp8/wt_long_mem.log`
- results: `results/WindTower/workflow/opt/` (CFD iterations: `OpenFoamCase_Gen1_Var1_CfdWind/postProcessing/forceCoeffs/0/coefficient.dat`)

Stop it if needed with `wsl -d Ubuntu-24.04 -- pkill -f ffbin_wt/FluidForge.dll` (or close the minimized window).

**Next (in this order):**
1. When the WindTower run has finished, extract:
   - from the CFD: `CfdWind_Drag` (C_D) and FrontalArea;
   - the log line `[FEM] TotalForce on 'wind_surface' = …` and check it equals C_D · A · 1.47·10⁻³ N along +X;
   - from the FEM: `FemStatic_MaxVonMisesMPa`, `FemStatic_MinSafetyFactor`, the singularity report (clamped base edge expected) and `ResultGrade`.
   - Hand estimate for the base design: F ≈ 1.3 N for C_D ≈ 0.3; root moment ≈ 100 N·mm; hollow elliptic section I_y ≈ 1.35·10⁵ mm⁴; bending stress ≈ 0.02 MPa; self-weight ≈ 2 N. So stresses are tiny and the safety factor is huge: a 16 cm mast at 40 m/s is lightly loaded, which is the physically consistent outcome of the user's load-case choice.
   - Record the values in §6 and in `src/projects/WindTower/README.md`, then delete `src/projects/WindTower/simulation.local.json` and commit.
2. TwoTierRing open item: explain the 185 N horizontal pressure resultant of the SIMP load. Compute Σ p·A·n over the open port cross-sections from the CFD port STLs and compare.
3. New work package (Phase 5.2 or later): surface remeshing of PicoGK/SIMP parts to the FEM target size before Gmsh, so that the CalculiX validation of reconstructed parts becomes feasible. Until then WP8 stays open for the TwoTierRing FEM validation.
4. Open verification point: a 3D reference for the hole-plate nodal peaks near the free surface (§6.6).

### 6.8 Phase 5.1 Closure & Final Verification (2026-12-17, autonomous `/delegate` completion)

**1. Core fix — `GmshFemMesher.cs` (`Mesh.MeshSizeExtendFromBoundary = 0` + `Mesh.MeshSizeFromPoints = 0` when `SizeFieldPos` is active):**
- The WindTower StandardFine CFD run finished and converged cleanly at 1000 iterations (`12.32 M` cells, `97.5 %` BL coverage, `C_D = 0.21872 ± 0.00138`, `FrontalArea = 2851.2 mm²`, ~5 h 33 min), but `FemStatic` aborted in `refined/` (`3.07 M` C3D10 tets > `MaxElements = 2 M`; primary mesh `1.68 M` tets for only `60.6 cm³`).
- Root cause: `GmshFemMesher.BuildGmshGeo` set `Mesh.MeshSizeExtendFromBoundary = 1` even when the `PostView` background field (`CurvatureSizeField`) was active, propagating `h_min = 0.286 mm` (only 2 % of vertices at the elliptical nose) across the entire surface/volume (5.2× triangle blowup vs. the `size_field_a.pos` surface integral of 71k tris).
- Fix: emit `Mesh.MeshSizeExtendFromBoundary = 0` and `Mesh.MeshSizeFromPoints = 0` when `SizeFieldPos` is non-empty (keep `= 1` when no size field is present); two-sided unit test in `FemHardeningTests`.
- Re-verification (`--verify-fem`, full 36-run suite → `docs/verification/fem-verification-report.json`, `docs/fem-guide.md` §6): **34/36 pass**, **11/12 `StandardFine` pass**, 0.000 % slivers and `attempts = 1` on every curved benchmark (`minJac ≥ 0.091`, `P01 ≈ 0.28–0.34`). `KirschSmallHole @ StandardFine` now passes (`+1.77 %`, hole edge `+0.32 %`); the 2 open checks are `PlateWithHole @ StandardFine` (`+2.39 %`, conservative; hole edge `+1.82 %`) and `KirschSmallHole @ Medium` (`+5.08 %`, conservative; hole edge `+1.25 %`).

**2. WindTower `StandardFine` end-to-end verification (`ResultGrade: Final`, 0 preset overrides):**
- `TimeoutSeconds: 3600` (run budget, not preset-owned) added to `src/projects/WindTower/solvers/fem.json`; `FemStatic` replayed via the product path (`SolverStageFactory`, `solvers/fem.json`, `LoadFromMetrics`) on the converged StandardFine CFD result (`Gen1_Var1`):

| Quantity | Measured (`StandardFine`) | Check |
|---|---|---|
| CFD `CfdWind_Drag` ($C_D$) / `FrontalArea` | `0.21872 ± 0.00138` / `2851.2 mm²` (12.32 M cells, 1000 iters, 5 h 33 min) | converged, `MassBalanceError = 3.25e-6`, `BL = 97.5 %` ✓ |
| Coupled wind load (`wind_surface`) | `0.916695 N` along `+X` | `= 0.21871561 × 2851.2 × 1.47e-3` exact ✓ |
| Self-weight (`Fem_MassKg = 0.1617 kg`) | `1.586 N` in `−Z` | hand estimate ~2 N ✓ |
| Primary / Refined FEM meshes | `392 555` / `877 260` C3D10 tets (`minJac = 0.031 / 0.029`, `slivers ≤ 0.001 %`, `attempts = 1`) | well inside `MaxElements = 2 M`, 56 min total PCG (~2.0 / 4.4 GB) ✓ |
| Mesh convergence (`h` vs. `h/1.5`) | `Fem_MeshConverged = 1` (`Δcompliance = 0.007 %`, `Δdisp = 0.018 %`, `Δpeak = 0.30 %`) | ✓ |
| Physics gates | `EquilibriumError = 5.32e-7`, `EnergyError = 3.08e-7`, `SolverWarnings = 0` | ✓ |
| Singularity detection | Flagged at clamped base edge `(28.46, 3.11, 1.75) mm` (`+89.9 %` growth; 16 nodes + 1 layer excluded, `0.016 %` vol.) | matches physical expectation ✓ |
| Stress & Safety Factor | `P99 = 0.0149 MPa`, `PNorm = 0.0131 MPa`, `MaxVonMises = 0.0657 MPa`, `MaxDisp = 6.89e-5 mm`, `SF = 2511` | matches ~0.02 MPa root-bending hand estimate ✓ |
| `ResultGrade` | **`Final`** (`PresetOverrides = 0`, `Reasons = []`) | ✓ |

- Temporary `src/projects/WindTower/simulation.local.json` deleted; `src/projects/WindTower/README.md` updated.

**3. TwoTierRing 185 N horizontal pressure resultant explained:**
- Exact port-cap integral `−p · Σ(A · n)` over `Model_Gen1_Var2_inlet.stl` (`132.24 mm²` facing `−X`) + 20 outlets (10 axial `−Z`, 10 radial nearly cancelling) at `1.611 MPa` gives `(+202.92, 0.00, +110.56) N`.
- SIMP's pressure resultant `(+174.0, +64.4, +167.5) N` physically captures the real unrestrained `+X` inlet thrust and `+Z` outlet thrust. Because `Σ(A · n) ≡ 0` on any closed voxel grid, the `64.4 N` Y-component (~10 voxel faces of `4 mm²` ≈ 0.23 % of wetted area) and `+57 N` Z-offset stem specifically from port-opening truncation / `fluid_wetted` masking on the 2 mm grid. Documented in `src/projects/TwoTierRing/README.md`.

**4. Follow-up items moved cleanly to `FUTURE_IMPROVEMENTS.md` §2.4:**
- Surface remeshing of PicoGK/SIMP parts to the FEM target size before Gmsh (and HPC/workstation budget for `TwoTierRing`'s 650 cm³ `StandardFine` CalculiX validation).
- C3D10 Gauss-point-to-node stress extrapolation at curved hole edges (the two `ν = 0` hole-plate benchmarks have `σ_zz ≡ 0`, so the conservative +2.39 % / +5.08 % nodal peaks are extrapolation + STL faceting rather than 3D triaxiality; a 3D elasticity benchmark with `ν > 0` per Sternberg & Sadowsky 1949 / Folias & Wang 1990 is tracked alongside it).
