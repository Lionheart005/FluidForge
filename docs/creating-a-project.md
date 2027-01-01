# Creating a New Project (3D & 2D)

> **See also:**
> - [Physics Presets & Layer Overrides](physics-presets.md)
> - [Complete Configuration Key Reference](config-reference.md)
> - [Server Workflow (`sim.ps1`)](server-workflow.md)
> - [3D Modeling with PicoGK](../src/FluidForge/Kernels/PicoGk/README.md) | [2D Modeling with `Planar2D`](../src/FluidForge/Kernels/Planar2D/README.md)

Every component project lives in its own folder under `src/projects/<Name>/`. **The folder name is the project name** — `ProjectRegistry` discovers `IProjectDefinition` classes automatically via reflection with no manual registration.

> **Core Integrity Rule (for Humans & AI Agents):** Project-specific modifications, workarounds, or hacks inside `src/FluidForge/` are **strictly forbidden**. All project-specific geometry, constraints, fitness formulas, and settings belong exclusively inside `src/projects/<Name>/`. If a genuinely problem-independent improvement or bugfix to `src/FluidForge/` core is needed, implement it on a dedicated feature branch with unit tests and merge it cleanly as a framework update — never silently patch core code to tune a single project.

---

> **Projects stay local (not in the public repository):** `.gitignore` excludes every folder under `src/projects/` except the templates and the example `TwoTierRing`. A new project is therefore never committed by accident; it still deploys to the server (`sim.ps1` packs files from disk, not from git). Project tests go into `src/projects/<Name>/Tests/` (compiled by `FluidForge.Tests`, excluded from the app), so a clone without the project still builds. To publish a project deliberately, add a `!src/projects/<Name>/` line to `.gitignore`.

## 1. Scaffold from a Template

```bash
dotnet run --project src/FluidForge -- --new-project Propeller --template 3D           # External 3D (PicoGK -> Gmsh 3D -> SU2)
dotnet run --project src/FluidForge -- --new-project MyAirfoil --template 2D           # External 2D (Planar2D -> Gmsh 2D -> SU2)
dotnet run --project src/FluidForge -- --new-project MyPipe --template Internal3D      # Internal 3D (PicoGK + ShapeKernel -> OpenFOAM)
dotnet run --project src/FluidForge -- --new-project MyManifold --template Vascular3D  # Organic branched channels (Kernels.Vascular -> OpenFOAM)
dotnet run --project src/FluidForge -- --new-project MyBracket --template Fem         # Structural FEM (PicoGK solid -> CalculiX, no CFD)
```

The same command runs behind the Control Room's *New project* dialog and the Windows wrapper `.\scripts\new-project.ps1 <Name> -Template <Key>` (default `3D`). It never overwrites an existing folder and never changes the template.

This creates `src/projects/<Name>/` containing:

| File | Responsibility |
|---|---|
| `project.json` | **Single Source of Truth** for parameters, bounds, targets, and dimensional keys |
| `simulation.json` | Preset selection (`Preset`), budget, cores, and framework overrides |
| `solvers/su2.json` | Fluid properties, freestream velocity, and result metric mappings (SU2 projects) |
| `solvers/gmsh.json` | Optional mesher overrides (SU2 projects; defaults come from the active `Preset`) |
| `solvers/openfoam.json` | Fluid properties, inlet/outlet BCs, `snappyHexMesh`/`simpleFoam` settings (`OpenFoamProjectDefinition`) |
| `<Name>Project.cs` | Project wiring (`Name`, `CreateGeometry`, `CreateFitness`; inherits `CfdProjectDefinitionBase`, `Cfd2DProjectDefinition`, or `OpenFoamProjectDefinition`) |
| `<Name>GeometryGenerator.cs` | Parametric C# geometry builder (`IGeometryGenerator`) |
| `<Name>FitnessCalculator.cs` | Scalar objective formula (`IFitnessCalculator`) |

---

## 2. Configure Parameters (`project.json` — Single Source of Truth)

Templates do **not** duplicate parameters in C# (`CreateDefaults()` defaults to an empty `ProjectConfig` in `IProjectDefinition` / `CfdProjectDefinitionBase`). Define everything once in `project.json`:

```jsonc
{
  "$schema": "../../../schemas/project.schema.json",
  "BaseParameters": { "WidthRatio": 0.6, "HeightRatio": 0.4 },
  "ParameterBounds": {
    "WidthRatio":  { "Min": 0.2, "Max": 1.2 },
    "HeightRatio": { "Min": 0.1, "Max": 0.8 }
  },
  "OptimizationTargets": { "ReferenceLengthMm": 100.0 },
  "DimensionalParameters": []
}
```

- **`MaxDeviations` is optional:** If omitted for a parameter in `ParameterBounds`, `ProjectConfigDto` automatically derives `max((Max - Min) * 0.1, 1e-4)`.
- **Recommended parameterization (fixed reference size + relative parameters + `"UseRubberBandScaler": false`):** Fix one physical reference dimension (e.g., component length, chord, or port diameter in `OptimizationTargets` or fixed bounds) and optimize **dimensionless/relative shape ratios** (`WidthRatio`, `ThicknessRatio`, `BendRadiusRatio`, `TaperRatio`) while setting `"UseRubberBandScaler": false` and `"UseStlSmoothing": false` in `simulation.json`. This keeps Reynolds number $Re_L$ comparable, avoids scale-based reward hacking, preserves exact millimeter wall thicknesses/ports (crucial for `Internal3D`), and eliminates `MetricScaling` errors.
- **`DimensionalParameters` (opt-in only when `UseRubberBandScaler = true`):** Only needed if you intentionally keep `RubberBandScaler` enabled for multi-scale geometries; list physical lengths (mm) only — never list angles (e.g. `AngleOfAttackDeg`), counts, or dimensionless ratios.
- **Optimizing angle of attack:** Add `"AngleOfAttackDeg"` to `BaseParameters` and `ParameterBounds` (not `DimensionalParameters`). `Su2Solver` intercepts it automatically and rotates the freestream vector.

---

## 3. Implement Geometry (`<Name>GeometryGenerator.cs`)

- **3D (PicoGK):** Build `Lattice` / `Voxels` / `Mesh`, export STL, optionally smooth via `StlSmoother`, measure via `PicoGkMeshMetrics.Measure(...)`, and register metrics on `GeometryResult`:
  ```csharp
  result.AddMetric("Volume", measurement.Volume, MetricScaling.Volume);
  result.AddMetric("FrontalArea", measurement.GetFrontalArea(config.UseProjectedFrontalArea), MetricScaling.Area);
  result.AddMetric("Span", measurement.Bounds.Size.Y, MetricScaling.Linear);
  result.AddMetric("AspectRatio", span / length, MetricScaling.None);
  ```
- **3D Internal Flow (`LEAP71_ShapeKernel` + `MultiPatchFluidExporter`):** For internal flow projects such as `PipeBend90` (`OpenFoamProjectDefinition`), build the fluid volume using `LEAP71_ShapeKernel` (e.g. `ShapeKernelPipeBuilder`) and export a multi-solid STL via `MultiPatchFluidExporter.Export(...)` with labeled `SurfacePatches` (`inlet`, `outlet`, `wall`) and an interior `FluidSeedPoint` (`locationInMesh` for `snappyHexMesh`).
- **2D (`Planar2D`):** Build a `Shape2D`, export contour JSON (`shape.SaveContour(..., cornerAngleDeg: 35.0f)`) and optional SVG, measure via `shape.Measure()`, and return `GeometryKind.Contour2D`.

> **Get `MetricScaling` right:** `Volume` scales as $s^3$, `Area` as $s^2$, `Linear` as $s^1$, and `None` unscaled. An incorrect dimension silently mis-scales values without throwing an error.

---

## 4. Implement Fitness (`<Name>FitnessCalculator.cs`)

The optimizer **always maximizes `record.Fitness`**:
- Always check `record.SimulationFailed` first and assign a small positive fallback (e.g. `0.0001f`).
- Declare all metrics read by your formula in `RequiredMetrics` so `WorkflowController` aborts immediately after variant 1 if a key is missing, and so `Bayes` (`SurrogateTarget = "Metrics"`) can model each physical quantity separately.
- Constants belong in `OptimizationTargets` in `project.json`, validated in the calculator constructor.

---

## 5. Choose a Preset & Verify Locally

Select a preset in `simulation.json` (e.g. `"Preset": "External3D:Turbulent:StandardFine"`; for FEM stages `"Fem:StaticLinear:StandardFine"`). **`StandardFine` is the production default**; use `FastAndDirty`/`Medium` only while developing the pipeline — their results are labelled `Exploration` (see [preset policy](physics-presets.md#0-preset-policy--standardfine-is-the-production-default-phase-51)). Choose the optimizer budget (`MaxIterations`, `VariantsPerIteration`, `AutoStop`) for your problem; presets do not set it.

Keep only the physics and the load case in your files: fluid properties and result metrics in `solvers/openfoam.json`/`su2.json`; material, supports and loads in `solvers/fem.json`. Mesh sizes, element order and quality gates belong to the preset — an override is reported as `[PRESET-OVERRIDE]` by `--check`/`--print-config` and makes the result `Exploration`. A structural load that follows from the flow can be derived per candidate from an earlier stage's metrics (`LoadFromMetrics`, e.g. drag coefficient × frontal area × ½ρv²γ); document the formula in `fem.json`.

Validate locally before deploying:

```powershell
dotnet build FluidForge.sln
dotnet test FluidForge.sln --filter "Category!=Integration"
dotnet run --project src\FluidForge --no-build -- <Name> --print-config
dotnet run --project src\FluidForge --no-build -- <Name> --smoke-test
```

`--smoke-test` generates geometry at 6 deterministic parameter probes (`Base`, `Min`, `Mid`, `Max`, plus 2 LHS points), verifies mesh watertightness / 2D contour validity, evaluates pre-CFD constraints, and checks ±5 % parameter sensitivity.

Add `--render` (`--smoke-test --render`) to also write the **Engineering Inspection Sheet** (`results/<Name>/inspection/inspection-sheet.png` and `parameter-strip.png`, see [Modular Workflows §3](modular-workflows.md#3-cli-commands)). Look at it before spending server hours: boundary zones, wall thickness and the Min/Max parameter extremes must make physical sense.
