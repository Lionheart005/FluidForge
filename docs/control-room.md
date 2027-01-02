# Engineering Control Room (`studio/`)

> **See also:** [Agent Playbook](agent-playbook.md) · [Configuration Reference](config-reference.md#21-specification-versioning-phase-6) · [Server Workflow](server-workflow.md)

The Control Room is a local web app that sits **outside** the FluidForge engine. It shows the engineer what a workspace AI agent built and what a run produced, and it checks the core independently. It contains no LLM and calls no AI API.

## Start

```bash
cd studio
npm install                  # once (project-local packages only)
npm run dev                  # API on http://127.0.0.1:5180, web app on http://localhost:5173
```

Production-style: `npm run build && npm start` (the API server then also serves the built app on port 5180). The repository root is found from the `studio/` location; override with `STUDIO_REPO_ROOT`. Other variables: `STUDIO_PORT`, `STUDIO_SYNC_DIR` (default `server-results`), `STUDIO_REMOTE_DIR` (default `Documents/FluidForge`), `STUDIO_DOTNET`, `STUDIO_STATE_DIR`.

The Control Room keeps its own state **outside the repository**, by default in `~/.fluidforge-studio/<folder>-<hash of the repository path>/` (override: `STUDIO_STATE_DIR`): the register of sign-offs and decisions (`register/<Project>.json`), run logs (`runs/`), the build copies runs start from (`bin/`) and the last visit per project. An agent working in the repository does not write there by accident.

### Running it on Windows: use WSL

Start the Control Room **inside WSL**, in the same Linux environment where `dotnet`, `git`, the solvers and the runs live:

- `studio/node_modules` contains Linux binaries after `npm install` in WSL; do not mix it with a Windows `npm install`.
- *Sync* and *Launch on server* call `ssh`/`scp` **in WSL** and use `~/.ssh/config` and the keys of WSL, not the Windows configuration that `scripts/sim.ps1` uses. Set up the host alias and key on both sides (or copy them) before the first sync.
- Runs started with *Launch run* are child processes of WSL. They stop when the WSL VM shuts down, which happens when the last WSL window or terminal closes. Keep a WSL terminal open for long local runs, or run long jobs on a server.

## Views

| View | What it shows / does |
| :--- | :--- |
| **New project** | creates `src/projects/<Name>/` from a template with `FluidForge --new-project` (the command the CLI, `scripts/new-project.ps1` and the agent use): name, physics intent (suggests the template), template. Then the brief of the new project opens, with the intent and the template's production preset filled in. Templates are not listed as projects and are read-only: brief, sign-off and launch on a `_Template*` folder answer 409. |
| **Top bar** | project, source (local results or a synced server), run state, `ResultGrade`, current `SpecVersion`, outcome, for a server source the **code origin** of its results, **Core Integrity badge**. Every item links to its source. |
| **Brief** (1) | structured problem statement, tested presets, allowed deviations, objectives, constraints, budget, baseline, `SpecChangePolicy`, and **attachments** (requirement documents, images, drawings: PDF, DOCX, MD, TXT, XLSX, CSV, PNG, JPG, SVG, DXF, DWG, STEP, STL; max. 50 MB each) by drag & drop. Attachments are stored in `.control-room/attachments/`, never committed to git and never deployed to the server; `AGENT_BRIEF.md` lists them for the agent, the sign-off stores their hashes and later added, replaced or removed files are reported. *Save* writes `.control-room/project_brief.json` + `AGENT_BRIEF.md`; *Sign off* writes `constraints_lock.json` (reference specification with self-hash and the current commit). *Copy initial build prompt* / *Copy refinement prompt* put a short prompt on the clipboard for your own agent. |
| **Pre-Flight** (2) | Engineering Inspection Sheet and parameter strip (`--preflight` or `--smoke-test --render`), measured geometry with design-space variation (informative warning when spread is small for the brief's design freedom level — default 4 — or when an extreme is not watertight on levels 1–4; level 5 explicitly allows failure-prone extremes filtered by FluidForge's gates), `design_summary.md`, integrity, lock check, preset & overrides. Look here before spending server hours. |
| **Pipeline** (3) | read-only graph from `workflow-graph.json`, coloured by `workflow-state.json`; click a step for stages, presets, overrides and gates; approve candidates at a `PauseForApproval` checkpoint. |
| **Run** (4) | *Sync from server*, live refresh, *Launch run* / *Resume* / *Launch on server* / *Stop*, KPIs (the champion is shown only for the current specification version; an earlier version's best variant appears as "not re-evaluated"), convergence / Pareto / failure plots, outcome against the reference specification, table of every evaluation with a detail drawer (thumbnail, values, the values written to the solver input, optional 3D preview). |
| **Config** (5) | integrity details, lock check, every preset key with preset vs. effective value, the native OpenFOAM / CalculiX / Gmsh / SU2 keyword it is written to (hover: explanation; `= value`: as written in the newest recorded case), the values FluidForge always writes, the full `effective-config.json`, and safe edits of `MaxIterations`, `VariantsPerIteration` and the preset tier (preview first; comments in `simulation.json` are kept). |
| **Logbook** (dock, `L`) | *Since your last visit* (from FluidForge data), the agent's `status.md`, the timeline of logbook entries and **change cards** (what changed, why, effect on the champion) with *Acknowledge as reference* / *Approve* / *Reject*. |

Keys `1`–`5` switch views, `L` toggles the logbook.

## Trust boundary

- **Core Integrity** runs `git status` itself (and, after sign-off, `git diff <sign-off commit> HEAD`). Green only when nothing outside `src/projects/<Name>/` changed — including changes an agent committed. Red blocks *Launch run* until you tick the acknowledgement. It never relies on flags reported by the C# engine.
- **A launch runs the checked code.** *Launch run* / *Resume* first runs `dotnet build` (output in the run log; a failed build starts nothing) and then starts a private copy of the build (`<state dir>/bin/<Project>/`), so a later build never replaces the binaries under a running simulation. *Launch on server* starts only when the server's `.deploy_hash` equals the hash of the local tree (same file selection as `sim.ps1 deploy`: `scripts/sync/deploy-files.rules`); otherwise it asks you to run `scripts/sim.ps1 deploy` first. *Resume on server* continues the code the run began with and logs a warning if the hashes differ. For a server source the top bar shows the code that produced the results (`run-info.json`: commit, uncommitted changes, deploy hash) next to the local tree; it is green only when the deploy hashes match.
- **Preset & overrides**: approved deviations (listed in the brief) are amber, everything else red; gate overrides carry a `GATE` tag.
- **Lock check**: the lock's SHA-256 must match its content; editing the brief after sign-off is shown; the brief's presets are compared with the presets in effect.
- **Specification changes** are never blocked, never hidden: each new `SpecVersion` gets a change card; a missing `SpecChange` logbook entry reads *No justification given*. With `ApprovalRequired` the run pauses until you approve. When the evaluator code changed, the card shows the code diff (FluidForge stores it in `spec-history.json`; project folders have no git history).
- **Register of sign-offs and approvals.** `.control-room/` lies in the agent's write area and, since projects are local, outside git. The Control Room therefore records every sign-off (content hash of `constraints_lock.json`) and every decision it writes to `approvals.json` in its register outside the repository. A lock that differs from the last recorded sign-off (even with a correctly recomputed self-hash), an approval it did not write, or a recorded decision that disappeared is a **red finding** in the integrity badge and blocks *Launch run* until acknowledged. Lock and approvals from before the register are amber until you review them and click *Adopt into register* (Config view).
- **Beyond git.** Gitignored files that still change a run are listed in the integrity panel: machine overrides (`*.local.json`, amber; red when they set a gate) and changes in other gitignored projects (red). See "What is protected" below.
- **Results changed after the fact.** The Control Room remembers every result row it has seen (`results.csv`: the value of every column) and every journal line, locally and in synced server copies, in its register outside the repository. A later change, a removed row or a rewritten journal line is a **red finding** with file, row and column. FluidForge's own legitimate changes are not reported: new rows and columns, appended journal lines, a champion disqualified by the validator, and a new run in the same folder (a new run you started outside the Control Room is amber until you accept it).
- Optional: `scripts/core-lock.sh lock` / `scripts/core-lock.ps1 lock` make the core read-only during agent sessions (hygiene, not a security boundary).

## What is protected — and what is not

| Threat | Protection |
| :--- | :--- |
| Agent edits the core, schemas, scripts or another project | Core Integrity (independent `git status` / `git diff` since sign-off): red, launch blocked until acknowledged. |
| Agent rewrites `constraints_lock.json` or `approvals.json` (e.g. to unlock an `ApprovalRequired` run) | Register outside the repository: red finding, launch blocked until acknowledged. FluidForge's runner itself cannot tell who wrote `approvals.json` and acts on it. |
| Agent edits `results.csv` or the journal of a finished run by accident or in passing | FluidForge makes finished results read-only (`run-info.json` status `completed`: CSV, JSON and journal files; Linux: write bits removed, Windows: read-only attribute) — an edit tool fails. FluidForge lifts the flag only while one of its own commands runs. |
| Results changed anyway (flag removed, other tool) | Control Room result watch: red finding with file, row and column, also for synced server copies. |
| Agent changes results on the server | Give the agent only the read-only SSH key (`scripts/sim-readonly.sh`, [scripts/README](../scripts/README.md#read-only-key-for-an-agent-phase-6-k5)): it can watch runs, not start, stop, delete or write anything. |
| Machine overrides (`*.local.json`, gitignored) change settings or gates | Every active override in `config/` and in the project folder is listed amber in the integrity panel; one that sets a gate key (`schemas/gate-keys.json`) is red and blocks launch until acknowledged. |
| Agent edits another local project (gitignored, so invisible to git) | The Control Room keeps a fingerprint of every other gitignored project (paths, sizes, modification times): a change, a new or a removed project is red until you adopt it. |

**Known limitation: reference re-evaluation (decision E5).** Flag 1 of a change card ("New champion meets the reference requirements?") is decided from the stored constraint values against the reference limits. When the new version changed the setup, a preset or a gate, the stored values were computed under different conditions; the flag then stays *pending* and the card says why. FluidForge does not yet re-run the champion under the reference setup automatically. Until it does: re-evaluate the champion yourself with the reference files, or decide with *Acknowledge as reference* / *Reject*.

**Limits, stated honestly.** Locally, the agent runs with your user rights. A process that deliberately removes the read-only flag *and* edits the register in `~/.fluidforge-studio/` before the Control Room sees the change, or edits results while the Control Room is not running and then also rewrites the register, is not detected. The combination above protects against accidental and casual changes (reward hacking the normal way: "just fix the number in the CSV"), not against a determined attacker on your own account. On the server, the read-only key excludes changes. For stronger isolation, run the agent as a separate user or in a container that mounts `results/` read-only.

You can also forbid writes to `results/` in your agent's own permissions. Example for Claude Code (in your user or project-local settings, not in this repository; check the permission syntax of your agent version):

```json
{ "permissions": { "deny": ["Edit(results/**)", "Write(results/**)"] } }
```

Shell commands are not covered by such rules; the read-only files and the result watch above are.

## Server sync

*Sync from server* runs the same selection as `scripts/sim.ps1 pull-meta`: the server packs only CSV, JSON manifests, the journal and PNG previews (`scripts/sync/meta-filter.rules`) and the studio swaps the result into `server-results/<Server>/<Project>/`. It needs non-interactive SSH (key-based, host in `~/.ssh/config`). Render previews on the server first with `sim.ps1 pull-meta -Thumbnails` or `FluidForge <Name> --thumbnails`.

## Tests

```bash
cd studio
npm test                  # server unit tests (Vitest)
npm run test:e2e          # builds the app; Playwright flows + screenshots of every view (1920x1080, 1366x768)
```

Screenshots are written to `studio/screenshots/` (gitignored). The tests run against a temporary git repository generated from the synthetic fixture in `studio/test-fixtures/`.
