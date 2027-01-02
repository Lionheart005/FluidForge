# Agent Playbook — Working on a FluidForge Project

> **Audience:** any AI coding agent (Claude Code, Codex, Cursor, Antigravity, …) or human engineer who builds or refines a FluidForge project on behalf of an engineer. Model-agnostic: everything here is a file or a CLI command.
> **See also:** [Creating a Project](creating-a-project.md) · [Physics Presets](physics-presets.md) · [Configuration Reference](config-reference.md) · [Modular Workflows](modular-workflows.md) · [Control Room](control-room.md)

FluidForge is **agent-authored, deterministically verified**: you write the project (geometry, parameters, configs, evaluator); FluidForge's deterministic core (meshing, OpenFOAM/SU2/CalculiX, gates, optimizers) computes every number; the Control Room (`studio/`) independently shows the engineer what you changed. FluidForge itself contains no LLM and never asks one for physics.

---

## 0. Creating the Project

The engineer usually creates the project in the Control Room (*New project*) and writes the brief. If the brief asks you to create it, use the same command (Linux, WSL, macOS or Windows):

```bash
dotnet run --project src/FluidForge -- --new-project <Name> --template <Internal3D|Vascular3D|3D|2D|Fem>
```

It copies `src/projects/_Template<…>/` to `src/projects/<Name>/` and replaces the placeholder name in file names, classes, namespaces and JSON headers. The name must be a C# identifier (letter first, then letters, digits, `_`). It never overwrites a folder. Pick the template from the brief's `PhysicsIntent`: `InternalCfd` → `Internal3D`, `Vascular3D` → `Vascular3D`, `External3D` → `3D`, `Planar2D` → `2D`, `StructuralFem` → `Fem` (PicoGK solid → CalculiX, no CFD). Coupled problems start from the template of their flow part and add FEM stages in `workflow.json` ([Modular Workflows](modular-workflows.md)). **Never edit a `_Template*` folder**: templates are public and read-only. On Windows, `scripts/new-project.ps1 <Name> -Template <Key>` wraps the same command.

**Your role.** You are the *search-space & physics architect*, not the manual part designer: build a generator whose parameters span a broad, physically meaningful design space, set up the physics deterministically, and let FluidForge explore. How open the space must be is set by the brief's **Design freedom** level (1–5, default 4; level 4 is standard open exploration with robust bounds, level 5 allows wild failure-prone spaces filtered by FluidForge's gates; see `AGENT_BRIEF.md`). The short entry point for every agent is [`AGENTS.md`](../AGENTS.md).

### Anti-self-design and no shadow solvers

- **No pre-designed answer:** never hand-build a single shape and bolt on two or three cosmetic parameters.
- **Allowed:** small helper scripts for geometry, collision, clearance or wall-thickness sanity checks, and short analytical estimates (Reynolds number, orders of magnitude) to choose parameter bounds.
- **Forbidden:** programs that do the heavy lifting: own CFD/FEM/surrogate solvers, or optimization/search loops outside FluidForge. They bypass FluidForge's deterministic gates, tested presets and the Control Room record.

## 1. Workspace Boundaries

| Path | You may | Notes |
| :--- | :--- | :--- |
| `src/projects/<Name>/` | **edit freely** | geometry generator, `project.json`, `simulation.json`, `solvers/*.json`, `workflow.json`, evaluator, `design_summary.md` |
| `src/projects/<Name>/.control-room/logbook/` | **write** | your report to the engineer (§5) |
| `src/projects/<Name>/.control-room/project_brief.json`, `constraints_lock.json`, `approvals.json`, `AGENT_BRIEF.md` | **read only** | written by the engineer / the Control Room |
| `src/projects/<Name>/.control-room/attachments/` | **read first, never edit** | documents, images and drawings the engineer attached to the brief (listed in `AGENT_BRIEF.md`; *binding* ones state requirements). Changes after sign-off are reported. Not in git, not on the server. |
| `src/FluidForge/**`, `schemas/**`, `scripts/**`, `studio/**`, `tools/**`, `tests/**`, `src/projects/_Template*/`, other projects | **never edit** | any change is shown as a red *Core Modified* badge and blocks run launch in the Control Room |
| `results/**`, `server-results/**` | **read only** | run outputs. Finished runs are read-only files; never remove the flag. The Control Room compares every result row with what it saw before and shows any later change red. |

**Watching runs on a server:** use only the read-only key the engineer gave you (`scripts/README.md`, "Read-only key for an agent"): `ssh <alias> "SIM_PROJECT=<Name> status"`, `... log 200`, `... "pack-stream <Name> meta" > meta.tar.gz`. Never start, stop, resume or delete runs yourself; propose it in a `Question` logbook entry.

If you believe the core has a genuine, problem-independent bug: stop, describe it as a `Question` entry in the logbook (§5) and continue within the project. Never patch the core to make one project pass.

## 2. Keeping the Control Room Up to Date & Verification

You never need to open or click the Control Room browser UI yourself — `studio/` reads the workspace files directly. Because the engineer may follow along in the Control Room while you work, keep its views current as you go (not only at the very end):

| Control Room view | Updated by | When to update |
| :--- | :--- | :--- |
| **Pre-Flight** & **Pipeline** | `dotnet run --project src/FluidForge -- <Name> --preflight` | After every significant geometry, parameter, preset or `workflow.json` change, and before hand-over |
| **Logbook** | `.control-room/logbook/status.md` & `entries.jsonl` | Immediately whenever the goal, phase, finding or specification changes (§5) |
| **Run** & **Config** | FluidForge runs + `dotnet run --project src/FluidForge -- <Name> --diagnose` | Automatically during runs; run `--diagnose` after a finished run if missing |
| **Results** | `src/projects/<Name>/design_summary.md` (+ optional images in `src/projects/<Name>/media/`) | After setting up the design space and after a completed run (§6) |

Run this from the repository root whenever geometry or workflow changes, and before you hand over (`<Name>` = your project):

```bash
dotnet run --project src/FluidForge -- <Name> --preflight
```

`--preflight` runs `--check`, writes `results/<Name>/workflow-graph.json`, runs the smoke test with the **Engineering Inspection Sheet** (`results/<Name>/inspection/inspection-sheet.png` plus individual high-res views `view_*.png` and `param_*.png` when pyvista is installed) and the design-space variation metrics (`Variation` in `inspection-summary.json`, always written), and checks that `design_summary.md` and `logbook/status.md` are filled in. It ends with a `PASS / WARN / FAIL` checklist and exits 1 only for a failed check or smoke test. Resolve every `FAIL`; explain remaining `WARN`s in `status.md`. Look at the inspection sheet: boundary zones, wall thickness and parameter extremes must make physical sense before anybody spends server hours. A small variation spread for the chosen design freedom, or non-watertight extremes on levels 1–4 (at level 5, partial extreme failures are acceptable while nominal must pass and gates filter invalid variants), is shown as a warning in the Control Room.

The individual commands, for reference:

```bash
dotnet run --project src/FluidForge -- <Name> --check                          # config, workflow, presets, schemas
dotnet run --project src/FluidForge -- <Name> --explain-workflow --format json --out results/<Name>/workflow-graph.json  # pipeline graph
dotnet run --project src/FluidForge -- <Name> --smoke-test --render            # one nominal geometry + inspection sheet (needs pyvista)
dotnet run --project src/FluidForge -- <Name> --diagnose                       # diagnose.json of the latest run (after a run)
```

## 3. Presets, Overrides and Gates

1. **Use the tested presets named in the brief.** `*:StandardFine` is the production default; `FastAndDirty` / `Medium` are for trying things out and always produce `ResultGrade = Exploration`.
2. **Overrides are visible, not forbidden.** Every deviation from a preset appears in `preset-diff.json` and in the Control Room's *Preset & Overrides* table. Deviations listed in the brief's *Allowed Deviations* are shown as approved (amber); all others as unapproved (red).
3. **Never lower a gate threshold to get a run through** (`MinLayerCoveragePercent`, `LayerCoverageGate`, `MaxMassBalanceErrorPercent`, `ClampExclusionRadiusMm`, …). Gates protect physical plausibility. If a gate blocks valid physics, write a `Question` logbook entry.

## 4. Specification Changes

The **specification** is everything that defines *what is measured and what counts as good*: objectives (metric, direction, weight), constraints / acceptance limits, load cases and boundary conditions, material, preset tier and gate thresholds, workflow structure, and the evaluator code. You **may** change it — problems nobody anticipated need that — but never silently:

- FluidForge fingerprints the specification of every run and records a `SpecVersion` (`v1`, `v2`, …) in `results.csv` and `spec-history.json`, with a deterministic plain-language diff. You cannot suppress this.
- Changes are classified: **requirement relaxed** (constraint limit moved in the permissive direction, load case/BC changed, preset tier lowered, gate threshold changed) · **objective changed** (weights, objective set, evaluator code, workflow) · **logged only** (design space: geometry, parameters, bounds).
- Prefer declaring objectives and constraints **as data** in `project.json` (`Objectives`, `Constraints`, see [config-reference](config-reference.md#2-projectjson-projectconfigdto)). Then diffs read as "Max. von Mises 160 → 220 MPa" instead of "evaluator code changed".
- **Every specification change needs a `SpecChange` logbook entry** that names the new `specVersion` and says *why*. Without it the Control Room shows *"No justification given"*.
- With `SpecChangePolicy = ApprovalRequired` the runner pauses before the next evaluation until the engineer approves the new version in the Control Room.

**Champion only under the current specification.** A variant is the champion only under the specification version it was evaluated with. After a specification change the previous best variant is no longer the champion: `diagnose.json` lists it as `FormerChampion` ("not re-evaluated under vN") and the Control Room shows it that way. Never report it as the champion of the new version. Re-evaluating it under the current specification costs server hours, so **do not start that on your own**: propose it in a `Question` logbook entry (which variant, why, estimated cost) and let the engineer start it.

**Honest outcomes.** A run is classified against the reference specification as `Improved`, `NoSignificantImprovement` (nothing beat the baseline by more than the numerical uncertainty band) or `Infeasible` (no variant met the reference requirements). A well-documented negative result is a valid, complete deliverable. Do not change the goal to manufacture an improvement; if the goal itself looks wrong, say so in a `Question` entry.

## 5. Logbook (Your Report to the Engineer)

File-only contract under `src/projects/<Name>/.control-room/logbook/` (schema: [`schemas/logbook.schema.json`](../schemas/logbook.schema.json)):

- **`status.md`** — overwrite it whenever the situation changes. At most ~150 words, exactly these headings (template: [`docs/templates/logbook-status.template.md`](templates/logbook-status.template.md)):
  `## Current goal` · `## What is being tested and why` · `## Last result` · `## Next step` · `## Questions for you`
  This is what the engineer reads after ten hours away. Write it for them.
- **`entries.jsonl`** — append-only, one JSON object per line:

  ```json
  {"timestamp":"2026-12-18T03:12:00Z","type":"SpecChange","title":"Relaxed max. stress to 220 MPa","text":"The 160 MPa limit came from cast aluminium; the brief specifies LPBF AlSi10Mg (yield 230 MPa, safety 1.05 on the FEM peak).","specVersion":"v2","runId":"TwoTierRing/cfd_opt"}
  ```

  | Field | Required | Rule |
  | :--- | :--- | :--- |
  | `timestamp` | yes | ISO 8601 UTC |
  | `type` | yes | `Idea` · `Experiment` · `Result` · `SpecChange` · `Question` |
  | `title` | yes | ≤ 80 characters |
  | `text` | yes | ≤ 600 characters |
  | `specVersion` | for `SpecChange` | the version label from `spec-history.json` |
  | `runId`, `variantIds` | optional | e.g. `"TwoTierRing/cfd_opt"`, `["Gen3_Var2"]` |
  | `attachments` | optional | file names inside `logbook/media/` (PNG or SVG you generated) |

  Invalid or oversized entries are shown collapsed with a hint.

**Writing style.** Plain language, short sentences, units always. Abstract the situation; do not dump logs, stack traces or parameter tables (the Control Room shows those from FluidForge data next to your text). One entry per meaningful event — no progress spam. State uncertainty honestly; never claim "verified" without the command and its observed output.

## 6. `design_summary.md`

Every project has `src/projects/<Name>/design_summary.md` (template: [`docs/templates/design_summary.template.md`](templates/design_summary.template.md)) with exactly these sections:

1. `## Geometry logic` — how the generator builds the part, in 3–8 sentences.
2. `## Parameters` — a table `| Name | Unit | Min | Max | Physical effect |` covering every parameter in `ParameterBounds`.
3. `## Boundary zones` — inlets, outlets, walls, supports, loads and keep-outs, and how they are tagged.
4. `## Modeling assumptions` — physics simplifications, material, load cases.
5. `## Known limitations` — what the model cannot represent.

## 7. Hand-over Checklist

- [ ] All edits are inside `src/projects/<Name>/` (project folders are local and gitignored; the Control Room's *Core Integrity* badge checks everything else).
- [ ] `--preflight` shows no `FAIL`; the workflow graph shows the intended pipeline and the inspection sheet is plausible.
- [ ] The design space matches the brief's design freedom level; no shadow solver or external search loop was used.
- [ ] `design_summary.md` is complete.
- [ ] `logbook/status.md` is current; every specification change has a `SpecChange` entry.
