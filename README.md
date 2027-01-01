# FluidForge — Computational Engineering & Automated CFD Shape Optimization

## Preface

Inspired by various ideas across the internet and in publications, not least by LEAP 71 and their algorithmically engineered rocket engine, I really wanted to explore what an optimization framework could look like that generates and optimizes complex shapes purely through code. Behind this lies a different approach to engineering design: complex parts are no longer drawn point by point in Computer-Aided Design (CAD), but described algorithmically; their parameters can be varied systematically and optimized automatically against physical simulations such as CFD and FEM.

For me, a student of biomimetics (the technical abstraction of biological principles), combining organic forms with modern additive manufacturing opens up new possibilities. 3D printing removes many of the geometric restrictions of conventional manufacturing, yet without the right digital tools this design freedom is difficult to use in practice.

In FluidForge, you start by only outlining a problem. To create a part, you describe what is allowed to take shape and what the part needs to achieve, leaving the path there to the algorithm. That in itself holds a biomimetic idea: nature's forms are not sketched out on paper either, but have adapted to their respective niche across countless variations.
From the first parametric description to the printable model, every step is interchangeable and adaptable. The framework can be extended freely with custom algorithms and other solvers.
There are no artificial limits on the number of parameters, the objective function, model complexity, runtime, or choice of algorithm. Today, FluidForge already pairs this strictly deterministic physics and verification engine with external AI coding agents (through the Control Room harness) that author and iteratively refine the C# geometry code, while the long-term solver roadmap extends the engine toward cost-aware multi-fidelity optimization, voxel-native GPU screening, and verified project-specific surrogates.

FluidForge is an open platform, especially for small teams and researchers, to quickly turn their own ideas into physically verified parts. Potential fields of application span from aerospace and maritime engineering to medical technology and beyond ... you name it.

Of course, a lot of this was built with the help of AI — I'm not a software developer by trade, and that's why I'm very open to feedback and constructive criticism.

### The manual workflow

You describe the shape you want to optimize in C# code and define the variables you want the optimizer to tune — for example length and height, or much more complex mathematical functions (in theory, you could just as well optimize a Mandelbrot set, for whatever reason you might want to do that). Next, you define passive parameters that aren't tuned directly but result from the generated shape, such as volume, surface area, or frontal area.
Then you decide what objective function (`Objectives` / `Fitness`) the algorithm should optimize for — plus optional constraints. Here you really have to think carefully about what you actually want. A classic example would be `Fitness = Volume / Drag` (i.e., maximizing volume while keeping drag as low as possible), or a multi-objective Pareto optimization (e.g., minimizing pressure drop while minimizing outlet flow imbalance via `BoTorch` or `pymoo`) so you can inspect the full trade-off front and pick the best compromise.

Now you send your component through the optimization loop, and at the end the algorithm outputs the parameter values that achieve the best score (fitness) among all feasible designs:

`--> "Our component works best at 30 cm length and 5 cm height to achieve the optimal ratio of volume to drag."`
And you immediately get the printable `.stl` model right along with it!


### The autonomous workflow

Modern tech and workflows are changing, so I implemented a much easier and faster way of solving problems with FluidForge. What you need here is a capable AI agent. Because FluidForge is also optimized to be steered by an agent, you don't have to write all the long pieces of code and choose all the settings yourself.
In the Control Room, you can build a brief for your agent with every important description and boundary it needs to know. Then it gets the system prompt and sets up your project. I know that the most important part of this process is to break open the black box of AI work and have intuitive control and understanding of what is happening and what it is doing. The Control Room checks whether the core of FluidForge or the presets have been touched, so that the agent cannot reward-hack a dirty and implausible solution that looks cool. You see every important step in the UI and can interrupt and correct everything.
After the work is done, you have a part that you can inspect and run your own calculations or validations on. In my experience, this workflow is much more efficient than building the whole project yourself. While you remain responsible for defining and understanding the problem, you work as a supervisor and don't have to rely on the incomplete physics understanding of AI, instead using its strengths in code writing, command execution, and workflow organization.

It works as follows: You open the Control Room UI and describe your idea and problem in as much detail as possible. You can upload all kinds of files, drawings, CAD files, .md files, and more. Then you save your brief and copy the build prompt into your agent interface. Then look into the Control Room and see what the agent is doing, including automatically rendered pictures of the geometry, pipeline, Pareto front, and so on.

For the solvers so far, I have used **SU2**, **Gmsh**, **OpenFOAM**, and **CalculiX** (`Internal3D` / Vascular 3D / `TwoTierRing`) for meshing, CFD, and FEM simulation. The 3D geometry kernel is **PicoGK** (paired with **`LEAP71_ShapeKernel`** for implicit pipes and ducts and `Kernels.Vascular` for organic branched networks), the 2D kernel is **`Planar2D`**, and optimization supports both native C# (`Bayes`, `IdwBaseline`) and hybrid Python backends (**`BoTorch`** / **`pymoo`**)!

I'm happy about any ideas, feedback, and interest!

~ Leonardo Pleißner

---

> **Technical Report (PDF):** For the full technical write-up — including the complete `TwoTierRing` optimization evaluation, physics benchmark verification against literature, and optimizer comparisons — see the **[FluidForge Technical Report (English, PDF)](docs/FluidForge_Report_EN.pdf)**.

## Example: 3D Distributor Ring (`TwoTierRing`)

### Problem Setup

A fluid is to be distributed from a single central inlet to 20 outlets arranged in a ring — ten pointing vertically downward and ten horizontally outward. The center of the ring must remain clear, and several cylindrical and rib-shaped obstacles cut through the build space (for example, a cooling unit wrapped around an axle impeded by cables and struts). The goal is to convey the fluid to all 20 outlets as evenly as possible and with as little pressure drop as possible.

<p align="center">
  <img src="docs/images/twotierring_problem.jpg" alt="TwoTierRing problem setup" width="440" /><br />
  <em>Problem setup: inlet (blue), 20 outlets (green), keep-out cylinder and obstacles (orange/yellow).</em>
</p>

### Generated Geometries

Using FluidForge's built-in vascular routing engine, the optimizer explores the parameterized design space — varying branching behavior, channel tapering, bend radii, and obstacle routing — to generate organic 3D channel networks directly around the keep-out space:

<table>
  <tr>
    <td align="center" width="33%">
      <img src="docs/images/twotierring_candidate_a.jpg" alt="Generated organic channel geometry — Candidate A" /><br />
      <sub><b>Candidate A</b> (<code>G2V8</code>)</sub>
    </td>
    <td align="center" width="33%">
      <img src="docs/images/twotierring_candidate_b.jpg" alt="Generated organic channel geometry — Candidate B" /><br />
      <sub><b>Candidate B</b> (<code>G1V6</code>)</sub>
    </td>
    <td align="center" width="33%">
      <img src="docs/images/twotierring_candidate_c.jpg" alt="Generated organic channel geometry — Candidate C" /><br />
      <sub><b>Candidate C</b> (<code>G7V7</code>, selected)</sub>
    </td>
  </tr>
</table>

<p align="center"><em>Organic fluid-channel trees generated during the optimization run (without surrounding solid body).</em></p>

### From Fluid Channels to Printable Part

Once the best channel geometry is found, PicoGK builds the complete solid part directly around it: walls are wrapped around every branch and blended smoothly at junctions, 3D-printing support struts are co-generated under overhanging channels, and mounting holes stay cleanly clear via the keep-out volume. Thanks to self-supporting channel cross-sections, the exported `.stl` prints without internal support structures:

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/twotierring_part_render.jpg" alt="Rendered complete part of Candidate C" /><br />
      <sub>Rendered complete part with inlet, base flange, integrated support struts, and outlet nozzles</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/twotierring_part_printed.jpg" alt="3D-printed PLA model of Candidate C" /><br />
      <sub>Additively manufactured PLA model (10.5 cm ring diameter)</sub>
    </td>
  </tr>
</table>

---

## Architecture & Software Overview

FluidForge serves primarily as an orchestrator and interface between the individual components, while also shipping with tools of its own. The software is built in a modular and testable way, implemented mainly in C#, and cleanly separates problem definition, geometry generation, numerical evaluation, and optimization strategy.

Each optimization step passes through a closed loop of parameter proposal, geometry generation, meshing, simulation, and evaluation, driven by transparent JSON configuration files (with VS Code JSON Schema autocomplete). Every project lives in its own folder under `src/projects/<Name>/`, so new projects, custom algorithms, geometry kernels, solvers, or optimizers can be plugged in without touching the rest of the workflow.

<p align="center">
  <img src="docs/images/architecture.png" alt="FluidForge modular software architecture and optimization loop" width="820" /><br />
  <em>Modular software architecture and closed optimization loop of FluidForge.</em>
</p>

### Geometry Kernels

Three distinct approaches are available for geometry generation, depending on the problem class:

- **3D Voxel Kernel (`PicoGK`, `LEAP71_ShapeKernel` & `SolidPart`):** For complex three-dimensional bodies, FluidForge builds on the open-source, voxel-based geometry kernel PicoGK by LEAP 71 (paired with `LEAP71_ShapeKernel` for implicit pipes and ducts). The reusable `Kernels.PicoGk.SolidPart` module adds declarative printable housings, self-supporting 45° arches/pillars, plateau-aware floating-start repair, and `TopologyOptPrep` non-design/boundary-zone export (`BoundaryZoneSpec`).
- **2D Vector Kernel (`Planar2D`):** For planar problems such as airfoil optimizations, a dedicated analytical vector-based 2D kernel built on Clipper2 is integrated.
- **Vascular Routing Engine (`Kernels.Vascular`):** A custom-developed routing engine that generates branched three-dimensional channel networks between arbitrary inlets and outlets through complex obstacle spaces while respecting geometric constraints for support-free internal 3D printing.

### Solvers & Meshing

FluidForge does not bundle its own flow solvers, instead interfacing with established open-source codes through automated adapters:

- **OpenFOAM** paired with `snappyHexMesh` (and `cfMesh`) — primary solver for `Internal3D` / Vascular 3D and optional `External3D`
- **SU2** paired with **Gmsh** (2D/3D) — primary solver for `External2D` and `External3D`

- **CalculiX** paired with **Gmsh** (quadratic `C3D10` tetrahedra) — linear static structural FEM with multiple load cases, orthotropic FDM layer model (active by default for FDM presets with `print_sheet.json`), companion linear buckling (`*BUCKLE`) and modal (`*FREQUENCY`) analyses, PaStiX/PARDISO/SPOOLES solver selection, and 1-way CFD → FEM surface-pressure mapping (`LoadSource: CfdSurfacePressureField`); standalone or as a stage after CFD, plus a **native multi-core C# (.NET 9) AM topology grower** (`VoxelSimpLangelaar` / `NativeAmGrower`) with 45° overhang printability, short bridges, and smooth PicoGK `IImplicit` reconstruction. See the [FEM guide](docs/fem-guide.md) for the verification suite (`--verify-fem`).

**Readable for solver experts.** Every setting in `solvers/openfoam.json`, `solvers/fem.json`, `solvers/su2.json` and `solvers/gmsh.json` states where it ends up in the native input — e.g. `NRelaxIter` → `system/snappyHexMeshDict` → `addLayersControls.nRelaxIter` — and whether it is written 1:1, computed by FluidForge (e.g. layer count from $y^+$) or a FluidForge-only gate ([`schemas/native-keywords.json`](schemas/native-keywords.json), editor hover, Control Room). Settings passed 1:1 carry the native name. For every generated case the values actually written are recorded in `native-values/*.json` next to the results.

### Optimization Methods

For exploring the parameter space, FluidForge offers both built-in C# algorithms and a hybrid Python bridge:

- **Bayesian Optimization (`Bayes`, built-in):** Native zero-dependency C# Gaussian-process surrogate method supporting both single-objective EI and native multi-objective **ParEGO** Pareto acquisition (`MultiObjectiveAcquisition`).
- **IDW Optimization (`IdwBaseline`, built-in):** Fast response-surface method based on Inverse Distance Weighting serving as a lightweight baseline.
- **Python Bridge (`BoTorch` & `pymoo`):** Hybrid integration via JSON ask/tell protocol with `BoTorch` (`qLogEI` / `qLogNEHVI`, configurable initialization & failure-aware heteroscedastic GP — *Linux `opt-py` server verification pending*) and `pymoo` (`NSGA-II`) for single- and multi-objective Pareto optimization.

### Additional Features

- **Automatic Mesh Calibration:** Before the main optimization run begins, progressively coarsened meshes are compared against a fine reference. As long as the deviation stays below a defined threshold and remains consistent across refinement levels, the optimizer runs on the coarser mesh to save compute time without compromising candidate comparability.
- **Two-Stage Multi-Fidelity Screening (`TwoStageFilter`):** Screens candidates cheaply before committing full fine-mesh CFD compute.
- **Champion Validation:** The best designs discovered are re-evaluated at the end on a finer mesh or under slight parameter perturbations to filter out numerical artifacts and apparent lucky hits.
- **Engineering Control Room & Agent Harness (`studio/`, Phase 6):** A local web app for the engineer: structured project brief with attachments (requirement documents, drawings, images) and 1-click prompt handover to any coding agent (no LLM inside FluidForge), pre-flight inspection sheet, pipeline graph, run monitoring and server sync, an independent Core Integrity check (git), preset & override table with the native keyword and written value of every setting, and change cards for every specification version (`SpecVersion`) with an honest outcome against the baseline. Champions count only under the current specification. See [Control Room](docs/control-room.md) and [Agent Playbook](docs/agent-playbook.md).
- **Lossless Storage Compaction & Workflow Janitor (`Storage` / `--compact` / `--prune`):** Opt-in post-evaluation OpenFOAM compaction (`DeleteProcessors`, verified `CompactVtkArchive`) and lifecycle-aware pruning of dominated heavy solver directories while preserving all CSV/journal/config reproducibility metadata, STLs, and Pareto/Top-K winners (*locally unit-tested; live Linux OpenFOAM server validation pending*).

---

## Physics & Workflow Presets

Instead of tuning dozens of solver and meshing knobs manually, `simulation.json` can select a curated Layer 1.5 preset (`Domain:FlowRegime:Accuracy`, e.g. `External3D:Turbulent:StandardFine`; all current CFD presets are `Turbulent`, steady, incompressible and isothermal). The three tiers are `FastAndDirty`, `Medium` and `StandardFine` (renamed 2026-12-18 from `FastConcept`, `StandardRans`/`Standard` and `VerificationFine`; the former names still load):

> **`StandardFine` is the production default.** It is the only level checked against literature; the shorthands (`External3D`, `Internal3D`, `Fem`, …) and all templates resolve to it. `FastAndDirty` and `Medium` are for smoke tests and screening: their results are labelled `ResultGrade: "Exploration"` and the run prints an `[PRESET] EXPLORATION ONLY` banner. Presets set accuracy, not the optimizer budget. Validity: [validity table](docs/physics-presets.md#21-validity), policy: [preset policy](docs/physics-presets.md#0-preset-policy--standardfine-is-the-production-default-phase-51).

| Domain \ Accuracy | `FastAndDirty` | `Medium` | `StandardFine` |
|---|---|---|---|
| `External2D` | 2D manual 1.5x mesh, $y^+ \approx 1.5$, 200c farfield | 2D auto-calibrated (5%), $y^+ \approx 1.0$, 500c farfield | 2D manual 0.5x mesh, $y^+ \approx 0.8$, 10k SU2 iters |
| `External3D` | 3D manual 1.5x mesh, prism $y^+ \approx 2.0$, fast budget (OpenFOAM: blockwise convergence, 30% trailing avg) | 3D auto-calibrated (5%), prism $y^+ \approx 1.5$, Top-3 verify (OpenFOAM: blockwise convergence, 30% trailing avg) | 3D manual 0.8x mesh, prism $y^+ \approx 1.0$, DetailBox on (OpenFOAM: wall functions, $y^+ \approx 30$, 30% trailing avg) |
| `Internal3D` | OpenFOAM auto-sized ($D_h$, 10 cells/$D_h$), auto layers, $y^+ \approx 50$, blockwise convergence, 30% trailing avg | OpenFOAM auto-calibrated (5%, 20 cells/$D_h$), auto layers, $y^+ \approx 50$, blockwise convergence, 30% trailing avg | OpenFOAM 32 cells/$D_h$, auto layers, $y^+ \approx 30$, 2nd-order turb., blockwise convergence, 30% trailing avg |

> **Literature agreement of `StandardFine` (2026-11):** NACA 0012 $C_D$ +1.0 % (0°) / +2.1 % (10°), straight pipe friction +1.5 %, DARPA SUBOFF drag +1.3 % (OpenFOAM) / -1.5 % (SU2), and 5-outlet `BenchmarkManifold` flow-distribution validation. Higher accuracy on smooth bodies is possible with wall-resolved OpenFOAM layers, see [Wall-resolved option](docs/physics-presets.md#23-wall-resolved-openfoam-layers-expert-option-not-a-preset).

Inspect presets and effective values anytime via CLI:
```powershell
dotnet run --project src\FluidForge -- --dump-preset
dotnet run --project src\FluidForge -- --dump-preset External3D:Turbulent:StandardFine
```

---

## Usage

FluidForge can be used in two ways. Both run the same deterministic engine; the second adds a local web app for the
engineer and lets an AI coding agent write the project.

### A — Manually with the CLI

1. **Create a project** from a template (Linux, WSL, macOS or Windows; on Windows also `.\scripts\new-project.ps1 <Name> -Template <Key>`):
   ```bash
   dotnet run --project src/FluidForge -- --new-project MyComponent --template 3D          # external 3D: PicoGK -> Gmsh 3D -> SU2
   dotnet run --project src/FluidForge -- --new-project MyAirfoil   --template 2D          # external 2D: Planar2D -> Gmsh 2D -> SU2
   dotnet run --project src/FluidForge -- --new-project MyPipe      --template Internal3D  # internal 3D: PicoGK + ShapeKernel -> OpenFOAM
   dotnet run --project src/FluidForge -- --new-project MyManifold  --template Vascular3D  # branched channels (docs/vascular-routing.md)
   ```
   The project lives in `src/projects/<Name>/` and stays local (gitignored).
2. **Describe the part:** parameters and bounds in `project.json` (single source of truth), geometry in
   `<Name>GeometryGenerator.cs`, objective in `<Name>FitnessCalculator.cs` (FluidForge maximizes `Fitness`), preset and
   the few settings that differ in `simulation.json` and `solvers/*.json`.
3. **Check before computing** (no solver needed for the first two):
   ```bash
   dotnet build FluidForge.sln
   dotnet run --project src/FluidForge --no-build -- MyComponent --check                 # configuration, workflow, presets, schemas
   dotnet run --project src/FluidForge --no-build -- MyComponent --print-config          # effective values and their origin
   dotnet run --project src/FluidForge --no-build -- MyComponent --smoke-test --render   # one geometry + inspection sheet
   ```
4. **Run** locally (`dotnet run --project src/FluidForge --no-build -- MyComponent`, results in `results/MyComponent/`)
   or on a Linux compute server with [`scripts/sim.ps1`](scripts/sim.ps1). First-time server setup:
   [`src/FluidForge/setup_server.sh`](src/FluidForge/setup_server.sh) (rootless) and an SSH host alias, see
   [`scripts/README.md`](scripts/README.md).
   ```powershell
   .\scripts\sim.ps1 doctor -Project MyComponent
   .\scripts\sim.ps1 run    -Project MyComponent      # deploy, build on the server, start
   .\scripts\sim.ps1 log
   .\scripts\sim.ps1 fetch  -Project MyComponent
   ```
5. **Evaluate:** `results.csv`, `diagnose.json` (`--diagnose`), `effective-config.json` and `preset-diff.json` in the
   run folder; [Server Workflow](docs/server-workflow.md) covers resume, calibration and rechecks.

### B — With the Control Room and an AI agent

The [Control Room](docs/control-room.md) (`studio/`) is a local web app. It contains no LLM: you bring your own coding
agent (Claude Code, Codex, Cursor, …), and the Control Room shows what the agent built and checks it independently.
Run it where `dotnet`, `git` and the runs live — on Windows that is WSL:

```bash
cd studio && npm install && npm run dev       # http://localhost:5173
```

1. **New project:** name, physics intent and template; the Control Room runs the same `--new-project` command.
2. **Brief:** problem statement, tested presets, allowed deviations, objectives, constraints, budget, baseline and
   attachments (requirement documents, drawings). *Save*, then *Sign off*: the signed brief becomes the reference
   specification.
3. **Hand over:** *Copy initial build prompt* and paste it into your agent. It builds the project inside
   `src/projects/<Name>/` following the [Agent Playbook](docs/agent-playbook.md) and reports in a logbook.
4. **Pre-Flight:** inspection sheet, measured geometry, the agent's design summary, the **Core Integrity** badge
   (nothing outside the project changed, sign-off and approvals as recorded, no gate overridden on this machine) and
   preset overrides.
5. **Launch:** locally (FluidForge is built first and runs from its own copy) or on a server (only when the server
   runs exactly the checked code; deploy with `sim.ps1 deploy`).
6. **Monitor:** run view with KPIs and plots, pipeline graph, logbook with *Since your last visit*, and a change card
   for every specification change, including the evaluator code diff and an honest outcome against the baseline.
   Results changed after the fact are flagged. An agent may watch server runs only with a read-only SSH key.
7. **Decide:** acknowledge, approve or reject specification versions; *Copy refinement prompt* for the next round.

## Documentation (`docs/` & Guides)

- **[Creating a New Project (`docs/creating-a-project.md`)](docs/creating-a-project.md)** — 2D/3D quickstart, `project.json` Single Source of Truth, geometry, fitness, and local checks.
- **[Physics Presets & Configuration Layers (`docs/physics-presets.md`)](docs/physics-presets.md)** — Preset matrix, Layer 1–4 precedence, `--print-config`, `--dump-preset`, and VS Code JSON Schemas (`schemas/`).
- **[Server Workflow (`docs/server-workflow.md`)](docs/server-workflow.md)** — Deploying, monitoring, fetching, resuming, calibrating, and rechecking with `scripts/sim.ps1`.
- **[Server, Deployment & Setup Guide (`scripts/README.md`)](scripts/README.md)** — SSH key setup, one-time rootless `setup_server.sh`, deployment internals, and troubleshooting.
- **[Configuration Reference (`docs/config-reference.md`)](docs/config-reference.md)** — Exhaustive key-by-key reference for `simulation.json`, `project.json`, `workflow.json` and `solvers/*.json` (SU2, Gmsh, OpenFOAM, FEM), with the native keyword of every solver setting ([`schemas/native-keywords.json`](schemas/native-keywords.json)).
- **[Project Folder Overview (`src/projects/README.md`)](src/projects/README.md)** — Templates (`_Template3D`, `_Template2D`, `_TemplateInternal3D`, `_TemplateVascular3D`) and showcase project (`TwoTierRing`); new projects stay local by default (`.gitignore`). See [`docs/archive/README.md`](docs/archive/README.md) for benchmarks, comparison parts, and archived legacy examples.
- **[Vascular Routing (`docs/vascular-routing.md`)](docs/vascular-routing.md)** — New organic branched-channel part (manifold, cooling channels) in 5 steps, without touching the routing kernel.
- **[3D Geometry Kernel: PicoGK (`src/FluidForge/Kernels/PicoGk/README.md`)](src/FluidForge/Kernels/PicoGk/README.md)** — Voxel modeling (`Lattice`, `Voxels`, `Mesh`, `Offset`, `StlSmoother`).
- **[2D Geometry Kernel: `Planar2D` (`src/FluidForge/Kernels/Planar2D/README.md`)](src/FluidForge/Kernels/Planar2D/README.md)** — Analytical 2D contours (`Shape2D`, `Lattice2D`, corner detection).
- **[Architecture & Developer Guide (`src/FluidForge/README.md`)](src/FluidForge/README.md)** — Clean architecture, interfaces, pipeline internals, and test suite.
- **[Engineering Control Room (`docs/control-room.md`)](docs/control-room.md)** — Phase 6 local web app (`studio/`): brief with attachments and 1-click agent handover, inspection sheet, pipeline graph, run monitoring and sync, independent Core Integrity check, native keywords and written values, change cards and agent logbook. Start with `cd studio && npm install && npm run dev`.
- **[Agent Playbook (`docs/agent-playbook.md`)](docs/agent-playbook.md)** — Rules for any workspace AI agent: creating the project, edit boundaries, verification commands, presets/gates, specification changes, logbook, read-only results.
- **[Known Issues (`docs/known-issues.md`)](docs/known-issues.md)** — Tests that fail for a documented reason (category `KnownIssue`) and other known limitations.
- **[MCP Facade (`tools/FluidForge.Mcp/README.md`)](tools/FluidForge.Mcp/README.md)** — Optional stdio MCP server exposing `--check`, `--smoke-test --render`, `--explain-workflow`, `--diagnose` and `preset-diff.json` as tools (no LLM inside).
- **[Local Override Escape Hatch (`config/README.md`)](config/README.md)** — Machine-specific `*.local.json` rules.
- **[Third-Party Notices (`THIRD_PARTY_NOTICES.md`)](THIRD_PARTY_NOTICES.md)** — PicoGK, LEAP 71 ShapeKernel, Clipper2, SU2, OpenFOAM, Gmsh, MPICH, BoTorch, and pymoo licenses.

## Limitations & Current Scope

FluidForge is in an early, actively evolving stage with several known limitations:

- **Compute time:** Full 3D CFD optimizations remain computationally demanding. Tiered presets and automatic mesh calibration ease the burden, but do not replace an adequate compute budget.
- **Physical scope:** Steady-state, incompressible, isothermal flow and linear structural FEM (solid `C3D10`: static, linear buckling, modal). CFD → FEM coupling is one-way (scalar metrics via `LoadFromMetrics`, or the mapped wall-pressure field). Thermal convection (OpenFOAM `buoyantSimpleFoam`, Phase 7B) and conjugate heat transfer (`chtMultiRegionSimpleFoam`, Phase 7C; showcases `OrganicHeatSink` and `CounterflowHeatExchanger`) are implemented for steady state; transient flow, nonlinear materials and shell elements for large thin-walled parts are not implemented.
- **Extreme geometries:** Near the boundaries of large search spaces, geometrically invalid or hard-to-mesh variants can still arise and must be caught cleanly.
- **Problem formulation:** An optimizer always finds whatever the objective function and constraints reward — carefully defining boundary conditions and restrictions remains essential engineering work.
- **Control Room trust boundary:** It makes changes visible (core, sign-off, approvals, results, machine overrides) and blocks launches until you acknowledge them, but it is tamper-evident, not tamper-proof: a process with your user rights can defeat it deliberately. See [what is protected — and what is not](docs/control-room.md#what-is-protected--and-what-is-not). A change card cannot yet re-evaluate a champion under the reference setup automatically.
- **Known failing tests:** four live/benchmark tests fail for documented reasons, e.g. the FEM hole-plate nodal stress peak at `StandardFine` lies 2.3–2.4 % above the analytical reference (tolerance 2 %, not raised). They are listed with their diagnosis in [Known Issues](docs/known-issues.md).

## Roadmap & Contributing

Contributions, bug reports, critique, and ideas are warmly welcome — not only from software engineering, but equally from **fluid mechanics**, **numerical optimization**, **additive manufacturing**, and **algorithmic geometry generation**!

- **[Contributing Guide (`CONTRIBUTING.md`)](CONTRIBUTING.md)** — Local build/test commands, the binding project rules, test criteria, coding conventions, and PR checklist.

**Roadmap**

- **Phase 7 — Heat exchangers and thermal CFD (implemented):** an organic / TPMS / dual-fluid and technical fin / lamella
  geometry kernel with printability gates, OpenFOAM 7B convection and 7C conjugate heat transfer, and the
  `SealNoseHeatExchanger` showcase.
- **Phase 7.5 — Core consolidation, agent guardrails, resource boundaries, Control Room UX & FEM improvements:** reconcile
  Phase 7 and `SealNoseHeatExchanger` core fixes, add root `AGENTS.md` + `DesignFreedom` (1–5) anti-self-design
  guardrails, user-defined total time / RAM / disk budgets with hard stop guards, individual zoomable inspection sheets,
  Brief `i` info popovers, `_TemplateFem`, collapsible/resizable Studio panels, and the FEM track (compressed binary
  VTU/cleanup, native C# AM topology grower replacing the Python worker, decoupled local-sizing presets, and standalone
  FEM-AMR).
- **Phase 7.6 — Structural FEM & C# topology-optimizer showcase:** build and compute a structural FEM + native C# AM
  grower example project, completing the three-domain showcase triad alongside `TwoTierRing` and `SealNoseHeatExchanger`.
- **Phase 7.7 — Clean `main` release, three showcases, READMEs & `.plans/` cleanup:** cleanly combine Phases 7–7.6 on
  `main` featuring `TwoTierRing` (deeply documented flagship) alongside `SealNoseHeatExchanger` and the FEM/grower
  showcase (compact inspiration examples), polish READMEs/docs, and clean up obsolete plans before Phase 8.
- **Phase 8 — Modern-solver Core foundations, cost-aware multi-fidelity & optional Docker/DevContainer:** cost-aware
  `BoTorch` multi-fidelity orchestration (`WallTimeSeconds`), first-class PicoGK voxel/SDF and VTU field artifacts,
  verified `StandardFine` dataset manifests, a unified process/container worker manifest, and optional Docker /
  DevContainer / Apptainer setup.
- **Phase 9 — Voxel-native GPU screening & extended structural multiphysics:** optional GPU-LBM screening
  (`Autodesk XLB`) directly on PicoGK voxels feeding into `StandardFine` verification, `CalculiX` shell elements
  (`S6`/`S8R`) + 1-way thermal-to-structural coupling, and optional `preCICE` 2-way FSI.
- **Phase 10 — High-dimensional adjoints & project-specific active-learning surrogates:** `SU2_CFD_AD` discrete
  adjoint gradients for high-DOF surface optimization, uncertainty-gated project-family surrogates trained on verified
  runs, and optional GPU/multiphysics topology optimization — while FluidForge Core stays 100% deterministic and free
  of LLMs.

## License

Licensed under the [MIT License](LICENSE). See [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) for third-party components.
