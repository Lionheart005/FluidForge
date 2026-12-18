# Known Issues

> **See also:** [Physics Presets §2.4 (gate audit)](physics-presets.md#24-gate-audit-phase-51) · [FEM guide §6](fem-guide.md#6-verification-benchmarks) · [Control Room: what is protected](control-room.md#what-is-protected--and-what-is-not) · [CONTRIBUTING](../CONTRIBUTING.md)

Tests that fail for a known, documented reason carry the category **`KnownIssue`**. They are excluded from the
regular runs (unit filter and the full integration run) and stay red until the cause is fixed — they are never made
green by raising a tolerance or loosening a gate. Run them explicitly:

```bash
dotnet test FluidForge.sln --filter "Category=KnownIssue"
```

Status of 2026-12-18 (WSL, all solvers installed; each test run alone):

| Test | Observed | Cause | Next step |
| :--- | :--- | :--- | :--- |
| `FemAnalyticalVerificationTests.Known_Issue_Hole_Plate_Nodal_Peak_At_StandardFine` (`PlateWithHole`, `KirschSmallHole` at `Fem:StaticLinear:StandardFine`) | nodal von Mises peak `+2.37 %` / `+2.29 %` vs. Peterson/Howland, tolerance 2 % | C3D10 Gauss-point-to-node stress extrapolation at the curved hole edge overshoots; the Gauss-point peak is within 2 % (`−0.95 %` / `−1.78 %`), the 2D reference is exact for `ν = 0` (FEM guide §6). The nodal peak errs on the safe side. | Decision E7: known fail, tolerance **not** raised. Open question (test audit): the 2 % is a preset accuracy target, not a literature value, and a one-sided (conservative) check would match what a nodal peak can promise. |
| `Symmetry3DIntegrationTests.DoubleWedge3D_Full_Vs_Y0_HalfModel_…` | `|CD_half − CD_full| / CD_full = 1.51 %` (limit 1 %) | The full model does not become steady (SU2: "unsteady but statistically stationary", tail-window mean); the symmetry plane suppresses the asymmetric part of the wake. The two meshes are generated independently (72,087 vs. 2 × 34,482 cells), not mirrored. | Rebuild the test on a mirrored mesh and a steady case, then keep the 1 % limit. |
| `TopologyOptimizationLiveBenchmarkTests.CantileverBridge_5B3_…` | SIMP and reconstruction pass (overhang violation 5.4 % → 0 %); CalculiX step stops at the FEM mesh validity gate: 14 elements with scaled Jacobian < 0.01 | The test fixes `TargetElementSizeMm = 3 mm` on thin reconstructed struts. The gate is correct. (Its earlier failure was a stale metric name, `TopoOpt_FinalCompliance` → `TopoOpt_ComplianceNmm`; fixed.) | Let the test use the preset's relative sizing or the surface remesher, as the TwoTierRing workflow does. |
| `ScenarioATwoTierRingLiveTests.TwoTierRing_ScenarioA_Full_6Step_…` | steps 1–5 pass; step 6 (`fem_validate`): Gmsh/HXT "No elements in volume 1" | The test shortens the run with `VoxelSizeMm = 5 mm`, which FluidForge itself reports as unable to resolve the 1.8 mm non-design walls; the reconstructed surface is not watertight. The real Scenario A run (`workflow.json`, 2 mm voxels) completes all six steps. | Run the test at a voxel size that resolves the walls (memory: 2 mm needs about 11 GB), or give it a smaller geometry. |

Not a failure but separated as well: `VascularRuntimeTests.…_Runtime_Under_150ms` is a wall-clock benchmark in the
category **`Performance`**; run it alone on an idle machine.

Other documented limitations:

- **Reference re-evaluation (E5).** A change card's flag "meets the reference requirements" stays pending when setup,
  preset or gates changed; FluidForge does not re-run the champion under the reference setup automatically yet
  ([Control Room](control-room.md#what-is-protected--and-what-is-not)).
- **Control Room protection** guards against accidental and casual changes, not against a determined process with
  your user rights ([Control Room](control-room.md#what-is-protected--and-what-is-not)).
