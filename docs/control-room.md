# Engineering Control Room (`studio/`)

> **See also:** [Agent Playbook](agent-playbook.md) · [Configuration Reference](config-reference.md#21-specification-versioning-phase-6) · [Server Workflow](server-workflow.md) · plan: [`.plans/plan_control_room_and_agent_harness.md`](../.plans/plan_control_room_and_agent_harness.md)

The Control Room is a local web app that sits **outside** the FluidForge engine. It shows the engineer what a workspace AI agent built and what a run produced, and it checks the core independently. It contains no LLM and calls no AI API.

## Start

```bash
cd studio
npm install                  # once (project-local packages only)
npm run dev                  # API on http://127.0.0.1:5180, web app on http://localhost:5173
```

Production-style: `npm run build && npm start` (the API server then also serves the built app on port 5180). The repository root is found from the `studio/` location; override with `STUDIO_REPO_ROOT`. Other variables: `STUDIO_PORT`, `STUDIO_SYNC_DIR` (default `server-results`), `STUDIO_REMOTE_DIR` (default `Documents/FluidForge`), `STUDIO_DOTNET`, `STUDIO_STATE_DIR`.

The Control Room keeps its own state **outside the repository**, by default in `~/.fluidforge-studio/<folder>-<hash of the repository path>/` (override: `STUDIO_STATE_DIR`): the register of sign-offs and decisions (`register/<Project>.json`), run logs (`runs/`), the build copies runs start from (`bin/`) and the last visit per project. An agent working in the repository does not write there by accident.

## Views

| View | What it shows / does |
| :--- | :--- |
| **New project** | creates `src/projects/<Name>/` from a template with `FluidForge --new-project` (the command the CLI, `scripts/new-project.ps1` and the agent use): name, physics intent (suggests the template), template. Then the brief of the new project opens, with the intent and the template's production preset filled in. Templates are not listed as projects and are read-only: brief, sign-off and launch on a `_Template*` folder answer 409. |
| **Top bar** | project, source (local results or a synced server), run state, `ResultGrade`, current `SpecVersion`, outcome, for a server source the **code origin** of its results, **Core Integrity badge**. Every item links to its source. |
| **Brief** (1) | structured problem statement, tested presets, allowed deviations, objectives, constraints, budget, baseline, `SpecChangePolicy`, and **attachments** (requirement documents, images, drawings: PDF, DOCX, MD, TXT, XLSX, CSV, PNG, JPG, SVG, DXF, DWG, STEP, STL; max. 50 MB each) by drag & drop. Attachments are stored in `.control-room/attachments/`, never committed to git and never deployed to the server; `AGENT_BRIEF.md` lists them for the agent, the sign-off stores their hashes and later added, replaced or removed files are reported. *Save* writes `.control-room/project_brief.json` + `AGENT_BRIEF.md`; *Sign off* writes `constraints_lock.json` (reference specification with self-hash and the current commit). *Copy initial build prompt* / *Copy refinement prompt* put a short prompt on the clipboard for your own agent. |
| **Pre-Flight** (2) | Engineering Inspection Sheet and parameter strip (`--smoke-test --render`), measured geometry, `design_summary.md`, integrity, lock check, preset & overrides. Look here before spending server hours. |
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
- Optional: `scripts/core-lock.sh lock` / `scripts/core-lock.ps1 lock` make the core read-only during agent sessions (hygiene, not a security boundary).

## Server sync

*Sync from server* runs the same selection as `scripts/sim.ps1 pull-meta`: the server packs only CSV, JSON manifests, the journal and PNG previews (`scripts/sync/meta-filter.rules`) and the studio swaps the result into `server-results/<Server>/<Project>/`. It needs non-interactive SSH (key-based, host in `~/.ssh/config`). Render previews on the server first with `sim.ps1 pull-meta -Thumbnails` or `FluidForge <Name> --thumbnails`.

## Tests

```bash
cd studio
npm test                  # server unit tests (Vitest)
npm run test:e2e          # builds the app; Playwright flows + screenshots of every view (1920x1080, 1366x768)
```

Screenshots are written to `studio/screenshots/` (gitignored). The tests run against a temporary git repository generated from the synthetic fixture in `studio/test-fixtures/`.
