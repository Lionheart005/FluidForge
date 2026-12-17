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

- **CFD** (`External3D:Turbulent:VerificationFine`): ~5.5 h for the base design (12.32 M cells, 1000 iterations; snappyHexMesh ~40 min, up to ~18.6 GB RAM; simpleFoam ~14.7 s/iter; with `EndTime` 10 000, one variant can take up to ~41 h if the convergence judge does not stop it earlier).
- **FEM** (`Fem:StaticLinear:VerificationFine`): ~56 min including the `h/1.5` convergence mesh (~2.0 GB / ~4.4 GB RAM with PCG).
- Plan budgets and machines accordingly. The run time is not a reason to switch to an exploration preset for final results.

## Plausibility run (Phase 5.1)

Verified `VerificationFine` results for the base design (`RootChordMm = 60`, `ThicknessRatio = 0.36`, `TipTaperRatio = 0.65`, `WallThicknessMm = 4`, `MastHeightMm = 160`, `ResultGrade: Final`, 0 preset overrides):

- **CFD (`External3D:Turbulent:VerificationFine`, 8 cores, ~5 h 33 min):** `12.32 M` cells, max non-orthogonality `64.94°`, boundary-layer coverage `97.5 %`, converged after `1000` iterations; `C_D = 0.21872 ± 0.00138`, `FrontalArea = 2851.2 mm²`, mass-balance error `3.25e-6`.
- **Coupled load (`LoadFromMetrics`):** `F = C_D · A · 1.47e-3 = 0.9167 N` along `+X` (40 m/s design wind, γ = 1.5); self-weight `0.1617 kg` (`1.586 N` in `−Z`).
- **FEM (`Fem:StaticLinear:VerificationFine`, `TimeoutSeconds: 3600`, ~56 min for primary + `h/1.5` convergence mesh with PCG, ~2.0 / 4.4 GB RAM):**
  - Primary mesh (`h = 1.145 mm`): `392 555` C3D10 elements (`minJac = 0.031`, `P01 = 0.223`, sliver `0.001 %`, 1 attempt).
  - Convergence mesh (`h/1.5 = 0.763 mm`): `877 260` C3D10 elements (`minJac = 0.029`, `P01 = 0.246`, sliver `0.0005 %`).
  - Mesh convergence: `Fem_MeshConverged = 1` (`ΔCompliance = 0.007 %`, `ΔDisplacement = 0.018 %`, `ΔPeakStress = 0.30 %`).
  - Physics gates: equilibrium error `5.32e-7`, energy error `3.08e-7`, solver warnings `0`.
  - Singularity detection: detected at the clamped base edge `(28.46, 3.11, 1.75) mm` (`+89.9 %` growth, 16 nodes + 1 layer excluded, `0.016 %` volume).
  - Stresses & safety: `Fem_VonMisesP99MPa = 0.0149 MPa`, `Fem_VonMisesPNormMPa = 0.0131 MPa` (hand estimate for root bending ~`0.02 MPa`), `Fem_MaxVonMisesMPa = 0.0657 MPa`, `Fem_MaxDisplacementMm = 6.89e-5 mm`, `Fem_MinSafetyFactor = 2511` (`ResultGrade: Final`).

Note: After the `MeshSizeExtendFromBoundary = 0` core fix and setting `TimeoutSeconds: 3600`, the `FemStatic` stage was re-run through the production path (`SolverStageFactory`, `solvers/fem.json`) directly on the already-converged `VerificationFine` CFD result (`Gen1_Var1`).

Details: `.plans/plan_phase5_1_physics_hardening.md` §6.
