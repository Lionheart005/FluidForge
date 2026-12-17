# WindTower — aerodynamic mast (Scenario B)

Hollow tapered mast with an elliptical, airfoil-like cross-section (AlSi10Mg LPBF, stress relieved), standing on the
ground. Parameters: root chord, thickness ratio, tip taper, wall thickness, height (`project.json`).

## Pipeline

`workflow.json`: **Optimize** (`CfdWind` → `FemStatic`) → **Select** Top-3. Both stages run at `VerificationFine`
(production default). CFD runs first because the structural load is derived from the candidate's drag coefficient.

## Load case and its physical origin

| Item | Value | Origin |
|---|---|---|
| Flow (CFD) | air, ρ = 1.225 kg/m³, 15 m/s along +X, k-ω SST (`External3D:Turbulent:VerificationFine`) | `solvers/openfoam.json` |
| Ground | `SymmetryPlane: Z0` = slip ground plane at the mast base; the body is not cut, so C_D refers to the full frontal area | `solvers/openfoam.json` |
| Design wind load | F = C_D · ½ρv² · A · γ with v = 40 m/s, γ = 1.5, C_D = `CfdWind_Drag` of the same candidate, A = `FrontalArea`; along +X (drag direction) | `solvers/fem.json` (`LoadFromMetrics`, `LoadMetricScale` = 1.47·10⁻³ N per C_D·mm²) |
| Load distribution | area-weighted over the lateral outer skin (`wind_surface`), not over the inner wall or the base | `WindTowerGeometryGenerator` |
| Support | base face fixed (`tower_base`) | `solvers/fem.json` |
| Self-weight | 9.81 m/s² in −Z | `solvers/fem.json` |
| Structural limits | σ_vM ≤ 160 MPa (stage gate), displacement ≤ 5 mm | `simulation.json`, `project.json` |

Assumptions: C_D from 15 m/s is used at 40 m/s (Reynolds-number independence of a streamlined body, Re 6·10⁴ → 1.6·10⁵;
γ = 1.5 covers part of this); steady wind, no gusts or vortex-shedding resonance. The base face is clamped, so the
clamped base edge is a genuine stress singularity: `VerificationFine` detects and reports it (`Fem_StressSingularity*`)
instead of hiding the root section in an exclusion zone.

## Run time at `VerificationFine` (measured, 8 cores, 23 GB WSL)

- Mesh for the base design (chord 60 mm, height 160 mm): 11.4 M cells (snappyHexMesh about 40 min, up to 18.6 GB).
- simpleFoam: about 14.7 s per iteration, i.e. about 4 h per 1000-iteration convergence block. With `EndTime` 10 000, one variant can take up to ~41 h if the convergence judge does not stop it earlier.
- Plan budgets and machines accordingly. The run time is not a reason to switch to an exploration preset for final results.

## Plausibility run (Phase 5.1)

See `.plans/plan_phase5_1_physics_hardening.md` §6 for the recorded loads, stresses, safety factor and result grade.
