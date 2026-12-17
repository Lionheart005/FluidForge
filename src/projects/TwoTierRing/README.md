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
(`VoxelSizeMm ≤ 0.9 mm`), i.e. more than 1 M active voxels for this 150 × 150 × 60 mm part — beyond the memory of the
Python voxel solver on a workstation (> 20 GB). The topology step therefore runs at `VoxelSizeMm: 2.0` with
`VoxelSizeGuard: Warn` (`TopoOpt_VoxelSizeGuardViolated = 1`). The reconstructed part is still validated at
`VerificationFine` with CalculiX, so its stresses are design results for that geometry; the topology itself is not
mesh-converged. Remedy (later work package): a matrix-free/GPU voxel solver or local grid refinement.

## Plausibility run (Phase 5.1)

See `.plans/plan_phase5_1_physics_hardening.md` §6 for the recorded loads, stresses, safety factor and result grade.
