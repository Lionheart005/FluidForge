# `_TemplateFem` — Structural FEM Project Template

> **Step-by-step guide for creating a project:** [`docs/creating-a-project.md`](../../../docs/creating-a-project.md) | [`src/projects/README.md`](../README.md)  
> **FEM presets & load cases:** [`docs/physics-presets.md`](../../../docs/physics-presets.md) | [`docs/modular-workflows.md`](../../../docs/modular-workflows.md)  
> **Complete JSON Key Reference:** [`docs/config-reference.md`](../../../docs/config-reference.md)

This folder is **not a standalone project**, but the minimal template for structural-only parts (PicoGK solid → Gmsh FEM mesh → CalculiX), with no CFD stage at all. Copy it via:

```bash
dotnet run --project src/FluidForge -- --new-project MyBracket --template Fem
```

This copies the template to `src/projects/MyBracket/` and replaces the `MyFemProject` placeholder in all file names, class names, namespaces and JSON comment headers.

## What the template contains

| File | Purpose |
| :--- | :--- |
| `MyFemProjectProject.cs` | Wiring (`IProjectDefinition`, `PicoGkKernel`); falls back to one CalculiX stage with `Fem:StaticLinear:StandardFine` when no stage is declared. |
| `MyFemProjectGeometryGenerator.cs` | Tapered cantilever bracket with a lightening hole; exports `geometry.solid` and the boundary zones `fixed_support` (root face) and `load_face` (tip face). |
| `MyFemProjectFitnessCalculator.cs` | Minimizes `Fem_MassKg` subject to `Fem_MaxVonMisesMPa ≤ AllowableStressMPa`. |
| `project.json` | Parameters (`HeightRatio`, `WidthRatio`, `TaperRatio`, `HoleRatio`), bounds, `LengthMm`, `AllowableStressMPa`. |
| `simulation.json` | Optimizer budget only; deliberately **no CFD `Preset`**. |
| `solvers/fem.json` | Material preset and boundary conditions on the named zones. Numerics come from the stage preset. |
| `workflow.json` | One `Optimize` step with a single CalculiX stage (`Id: "Fem"`, `Preset: "Fem:StaticLinear:StandardFine"`) reading the primary geometry (the solid STL). |

## Template notes

- **Excluded from the main app build, compiled by tests:** like every `_Template*` folder, it is excluded in `src/FluidForge/FluidForge.csproj` and compiled by `tests/FluidForge.Tests/`, so interface changes fail on `dotnet test` and the placeholder never appears in `--list-projects`.
- **Boundary zones are the contract:** `solvers/fem.json` references zones by name. When you replace the geometry, keep emitting named `BoundaryZoneSpec`s for every support and load.
- **Verify a new project:** `dotnet run --project src/FluidForge -- <Name> --check` must print `VALID`; `--preflight` renders the inspection sheet with the zones.
