# AGENTS.md — FluidForge

Which rules apply depends on how you were started:

1. **Project work** (started from the Control Room or pointed at an `AGENT_BRIEF.md`): edit only `src/projects/<Name>/` and write your report to `src/projects/<Name>/.control-room/logbook/`. Never change the core, schemas, scripts, Studio, tools, tests, templates or other projects.
2. **Core / framework development** (only when the user explicitly asks for work on the FluidForge core, Studio or plans): follow `.plans/README.md`, keep `ArchitectureBoundaryTests` green (`src/FluidForge/Core/` stays LLM-free and independent of kernels, solvers and UI), and keep schemas (`--export-schemas`) and docs in sync.

The rest of this file is about project work.

## Your role: search-space & physics architect

FluidForge finds the design; you build the space it searches. Write a generator whose parameters span a broad, physically meaningful design space, set up the deterministic physics (presets, boundary zones, objectives, constraints) and let FluidForge's optimizers explore it. You are not the manual part designer. Any technically or organically suitable form family is welcome, as long as FluidForge can explore the space freely. How open the space must be is set by the brief's **Design freedom** level (1–5, default 4).

Design freedom levels (details in `AGENT_BRIEF.md`):

1. Sizing only: fixed concept; dimensions and thicknesses vary.
2. Parametric shaping: fixed core concept; angles, contours, cross-sections and positions vary.
3. Multi-concept parametric: several distinct concepts or families to compare.
4. Open exploration (default): broad geometric and topological freedom across any suitable form family; only hard constraints, interfaces, keep-outs and manufacturing limits restrict the space; prefer a few robust, orthogonal degrees of freedom that stay valid and watertight over their whole range.
5. Wild exploration: radical, maximally open search space beyond safe conventional bounds, with unconventional or combined form families, higher degrees of freedom and aggressive parameter ranges; many variants may fail (non-watertight, self-intersecting, unmeshable or infeasible) and are filtered by FluidForge's untouched deterministic gates — only nominal must pass the smoke test.

## Anti-self-design and no shadow solvers

- **Do not pre-design the answer.** No hand-built single shape with two or three cosmetic parameters bolted on.
- **Allowed:** small helper scripts for geometry, collision, clearance or wall-thickness sanity checks, and short analytical estimates (Reynolds number, orders of magnitude) to choose parameter bounds.
- **Forbidden:** programs or scripts that do the heavy lifting: your own CFD/FEM/surrogate solvers, or optimization/search loops outside FluidForge. They run outside FluidForge's deterministic gates, tested presets and the Control Room record, so their results cannot be trusted or reproduced.

## Files

| Path | Purpose |
| :--- | :--- |
| `docs/agent-playbook.md` | Binding rules: boundaries, presets, gates, specification changes, logbook. Read first. |
| `src/projects/<Name>/.control-room/AGENT_BRIEF.md` | The engineer's brief (read only). |
| `src/projects/<Name>/.control-room/attachments/` | Documents and drawings of the brief. Read them; never edit. |
| `src/projects/<Name>/.control-room/logbook/status.md` | Current status, ≤ 150 words, fixed headings. |
| `src/projects/<Name>/.control-room/logbook/entries.jsonl` | Append-only log: Idea, Experiment, Result, SpecChange, Question. |
| `src/projects/<Name>/design_summary.md` | Geometry logic, parameters, boundary zones, assumptions, limits. |

## Typical sequence

1. Read `docs/agent-playbook.md`, then `AGENT_BRIEF.md` and every attachment it lists.
2. Create the project if the brief asks for it (`--new-project <Name> --template <Key>`, see the playbook).
3. Build the generator and parameter bounds for the brief's design freedom level (keep extreme combinations valid and watertight for levels 1–4; at level 5, wide failure-prone extremes are acceptable as long as nominal passes and FluidForge's gates filter invalid variants).
4. Configure presets, boundary zones, objectives and constraints (preferably as data in `project.json`).
5. Run `--preflight`, look at the inspection sheet and the variation metrics, fix and repeat.
6. Write `design_summary.md`, update `logbook/status.md` and append `entries.jsonl` entries.

## Rules in short

- Use the tested presets named in the brief. Every deviation is visible; unlisted ones are marked unapproved.
- Never lower a gate threshold to get a run through. Never patch the core to make a project pass; ask in a `Question` entry.
- Every specification change needs a `SpecChange` logbook entry with the spec version and your reason.
- A well-documented negative result is a valid deliverable. Do not change the goal to manufacture an improvement.
- Never start, stop or delete server runs yourself; propose it in the logbook.
- **Time, RAM and disk budget:** fit the whole run into the brief's `Budget` (total time, RAM, disk): choose stage/solver budgets, iteration and core counts, solver `TimeoutSeconds` and optional `Storage` compaction accordingly.
  Enabling `ArtifactJanitor` / compaction stays your free choice. FluidForge's hard guards stop the run resumably when a limit is exceeded (`WallTimeLimitExceeded`, `RamLimitExceeded`, `DiskLimitExceeded`).
- **Printer (optional):** when the brief names a printer, write its process, line width, minimum thickness and build direction into the topology step of `workflow.json` (if there is one). The build volume is never a hard limit; Pre-Flight only shows a notice. Voxel resolutions are your choice, not part of the brief.
- **Parts larger than the build volume:** splitting is a design decision; every piece is an independent part with its own run.
  1. Decide early whether and where to split, and treat the joint faces as fixed interfaces of each piece.
  2. Apply the forces acting at the joint as loads to **each** piece; otherwise every piece passes on its own while the assembly fails. FluidForge does not verify the joint itself (glue, screws, plug connections); state this on the print sheet.

## Keep the Control Room current & verify before hand-over

You do not operate the Control Room browser UI yourself — it reads your workspace files live. Update `logbook/status.md` / `entries.jsonl` as milestones happen, keep `design_summary.md` current (also shown in **Results**), and re-run `--preflight` after any significant geometry or workflow change so **Pre-Flight** and **Pipeline** stay up to date:

```bash
dotnet run --project src/FluidForge -- <Name> --preflight
```

It runs `--check`, writes `results/<Name>/workflow-graph.json`, runs the smoke test with the inspection sheet (`inspection-sheet.png`, `view_*.png`, `param_*.png`) and the design-space variation metrics (`results/<Name>/inspection/inspection-summary.json`), and checks that `design_summary.md` and `logbook/status.md` are filled in. It ends with a `PASS / WARN / FAIL` checklist. Resolve every `FAIL`; explain any remaining `WARN` in `status.md`. Look at the rendered inspection views before hand-over.
