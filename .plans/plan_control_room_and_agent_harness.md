# Phase 6 Implementation Plan: Engineering Control Room UI & Agent-Ready Verification Harness

> **Scope:** Transforms FluidForge into an **agent-ready, transparently verifiable engineering workbench** while keeping **FluidForge itself 100% LLM-free**. Engineers define problems, select tested presets, inspect visually verified pre-flight geometry sheets, view their active simulation pipeline graphically, monitor live/synced optimization runs, and collaborate seamlessly with their own workspace AI coding agent (Claude Code, Antigravity, Codex, Cursor) via a **1-click context handover prompt** and an **independent trust-boundary verifier**.  
> **Milestone Position:** **Phase 6** — after Phase 4.7 ([`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md)), Phase 5 ([`plan_fem_and_topology_optimization.md`](plan_fem_and_topology_optimization.md)), and **Phase 5.1 Physics & Verification Hardening** ([`plan_phase5_1_physics_hardening.md`](plan_phase5_1_physics_hardening.md)), once the full CFD + FEM + AM-Topology foundation is verified. The Control Room must display the Phase 5.1 `ResultGrade` (`Final` only for `StandardFine` runs) and the `verification-report.json` benchmark results.  
> **Explicit Non-Goals (MVP Scope Guard):**
> - **No built-in LLM / API client** inside FluidForge or the Control Room MVP — the engineer simply uses their existing coding agent in the workspace, preserving FluidForge's 100% deterministic engineering identity and avoiding subscription/API lock-in.
> - **No interactive drag-and-drop workflow builder** in MVP — instead, once the agent (or engineer) authors `workflow.json` / `simulation.json`, the Control Room **renders the verified pipeline visually (read-only)** from `workflow-graph.json`.

---

## 1. Strategic Positioning: "Agent-Authored, Deterministically Verified"

Engineering software faces a sharp divide:
- Established commercial tools (ANSYS, STAR-CCM+, nTop) already own manual GUI-driven workflows.
- Meanwhile, pure code-first engineering (`PicoGK`, `ShapeKernel`, `OpenFOAM`, `CalculiX`, multi-stage `workflow.json`) is extraordinarily powerful, but hard for a human to configure manually from scratch — and opaque ("black box") when an AI coding agent authors the project code.

FluidForge solves this with a strict, engineer-credible separation of responsibilities (the **"Design Author + Independent Test Rig"** model):

```text
  Human Engineer (problem statement, tested presets, allowed overrides, sign-off)
       |
       |  [1] Defines brief & presets in Control Room -> writes AGENT_BRIEF.md + constraints_lock.json
       |  [2] 1-Click "Copy Agent Prompt" -> pastes into Claude Code / Antigravity / Codex in workspace
       v
  External Workspace AI Agent (Subscription or API — lives OUTSIDE FluidForge)
       |  • Edits ONLY src/projects/<Name>/ (geometry generator, parameters, configs, design_summary.md)
       |  • Runs FluidForge deterministic CLI gates (--check, --smoke-test --render, --explain-workflow)
       v
  FluidForge Core Engine (100% Deterministic, 0% LLM — src/FluidForge/)
       |  • Meshing, OpenFOAM, SU2, CalculiX, Voxel-SIMP, BoTorch/ParEGO
       |  • Hard physics gates (checkMesh, mass balance, y+, layer cov, GCI, Bouncer, FEM Jacobian)
       |  • Emits workflow-graph.json, effective-config.json, diagnose.json, inspection PNGs, CSV/journal
       v
  Independent Engineering Control Room (studio/ — Separate TypeScript App & Trust Boundary)
          • Independently verifies git status / Core SHA-256 (cannot be disabled by C# edits!)
          • Highlights every Preset Override Diff (Preset Default vs. Active Value)
          • Shows Read-Only Visual Pipeline Diagram + Pre-Flight Engineering Inspection Sheet
          • Monitors Run Progress (Manual "Sync from Server" or Local Live Polling):
            Fitness/Pareto plots, complete Variant & Abort-Rate table, Stop/Restart/Approve controls
```

### Why This Strengthens Engineering Credibility
- **Zero probabilistic physics:** FluidForge never asks an LLM to estimate pressure drop, stress, or convergence. Every number comes from deterministic solvers and verified presets.
- **No silent reward hacking:** Every preset deviation, every specification change (objectives, constraints, load cases, evaluator code — see §2a), and every file touched outside `src/projects/<Name>/` is detected by FluidForge / the Control Room itself — regardless of which AI agent is used and whether the agent reports it.
- **Transparent human review without reading 1,000 lines of C#:** Before spending hours of server compute, the engineer visually verifies the generated geometry, boundary zones, parameter extremes, pipeline graph, and plain-language design summary in one structured Pre-Flight screen.

---

## 2. Independent Trust Boundary (Preventing Core Tampering & Gate Weakening)

A critical security/reliability question: *"If core integrity checks live inside the C# FluidForge engine, couldn't an AI agent with repo access edit `Core/` and simultaneously disable the check?"*

**Yes — if checks only live inside `src/FluidForge/`.** Phase 6 therefore uses a **3-Layer Defense-in-Depth Architecture**:

1. **Layer 1 — Independent Verifier in `studio/` (Separate Process & Codebase):**
   - The Control Room backend (`studio/server/`, TypeScript/Node) runs completely outside `src/FluidForge/` and **never trusts self-reported C# integrity flags**.
   - Directly invokes system `git status --porcelain` and `git diff --name-only` against protected paths (`src/FluidForge/**`, `schemas/**`, `scripts/**`, `studio/**`) plus computes SHA-256 checksums of `constraints_lock.json` vs. `effective-config.json`.
   - Displays an unavoidable top-bar **Core Integrity Badge**:
     - **Green (`Core Verified @ <short-sha>`):** zero tracked/untracked modifications outside `src/projects/<Name>/`. (Specification changes *inside* the project are not a core-integrity issue; they are versioned and shown as change cards, see §2a.)
     - **Red (`Core Modified — Review Required`):** lists the exact modified file paths outside the project folder and blocks the UI's "Launch Run" button unless explicitly acknowledged/reverted by the human engineer.
2. **Layer 2 — Transparent Preset-Override Diff & Gate Audit:**
   - Whenever a project references a tested preset (e.g., `Internal3D:Turbulent:Medium`, `Fem:StaticLinear:Medium`), FluidForge emits both the resolved `effective-config.json` and the preset baseline values (`preset-diff.json`).
   - The Control Room renders a dedicated **Preset & Overrides** panel showing every parameter, with any override from the preset highlighted in amber/red — especially quality gates (`MinLayerCoverage`, `MaxMassBalanceError`, `EndTime`, `ClampExclusionRadiusMm`, `MinUnsteadyIterations`).
3. **Layer 3 — Workspace Write-Boundary Hygiene (Optional OS Lock + Agent Guidelines):**
   - Provide an optional helper script (`scripts/core-lock.ps1` / `scripts/core-lock.sh`) that toggles read-only permissions on `src/FluidForge/` and `studio/` during agent sessions (`chmod -R a-w` / `attrib +R`), plus concise machine-friendly workspace rules (`docs/agent-playbook.md`) explicitly instructing agents to operate strictly inside `src/projects/<Name>/`.

---

## 2a. Specification Changes, Agent Logbook & Honest Outcomes

**Design goal:** The agent *may* change anything inside the project — objectives, constraints, load cases, workflow — because problem classes nobody anticipated will need such adjustments. What must be impossible is an **unnoticed** change. Balance constraint and control: no write bans, no review loops, only deterministic visibility. All mechanisms below live inside FluidForge / `studio/`, are model-agnostic (they work identically for any agent, or for a human editing files by hand), and never rely on the agent reporting its own changes.

### 2a.1 Automatic Specification Versioning
- The **specification** is everything that defines *what is measured and what counts as good*: objectives (metric, direction, weight), constraints / acceptance limits, load cases & boundary conditions, material, preset tier & gate thresholds, workflow structure, and a hash of the project's evaluator code.
- FluidForge fingerprints the specification at every evaluation and writes a `SpecVersion` column into `results.csv` / `run-journal.jsonl`. Any change creates the next version (`v2`, `v3`, …) with a deterministic diff in `spec-history.json`.
- Objectives and constraints should preferably be **declared as data** in `project.json`, so diffs read as plain language ("Weight `MassKg` 0.5 → 0.3", "Max. von Mises 180 → 220 MPa"). Code-based evaluators stay allowed for unusual problems; their changes appear as "Evaluator code changed" + git diff.
- **Display classes** (labels, not write bans):
  - 🔴 **Requirement relaxed** — constraint limit moved in the permissive direction; load case / BC changed (whether a load change relaxes the problem is not generically decidable → always red); preset tier lowered; gate threshold changed.
  - 🟠 **Objective changed** — weights, objective set, normalization, evaluator code.
  - ⚪ **Not flagged, only logged** — design space: geometry generator, parameters, bounds.
- **Reference specification** = the last version a human acknowledged; initially the brief at sign-off (`constraints_lock.json`).

### 2a.2 Change Cards (No Variant-Wide Re-Comparison)
For each new spec version the Control Room shows **one compact card** — never a re-ranking of hundreds of variants under several objective versions:
- **What** — the deterministic diff from §2a.1 (generated by FluidForge, never by the agent).
- **Why** — the agent's justification, taken from the logbook entry referencing this `SpecVersion` (§2a.4). If none exists: **"No justification given"** (deterministic check).
- **Effect** — champions only: one small table of key physical metrics of the champion before vs. after the change, plus two yes/no flags:
  1. *Does the new champion meet the reference requirements?*
  2. *Is the new champion Pareto-dominated by the old one under the reference objectives?*

  Both fine → the change at most steered the search (benign by construction). Otherwise the card states plainly that requirements were relaxed / the result is worse under the original goal — possibly legitimate (original spec was wrong, problem infeasible), but never invisible.
  For objective/constraint changes both flags come directly from stored metrics. For setup changes (loads, BCs, presets) flag 1 needs a simulation: it shows as *pending* and is settled by extending the existing `ChampionVerification` — if the spec changed, the final champion is additionally verified against the reference spec (one extra evaluation per run).
- **"Acknowledge as reference"** button — makes this version the new reference specification. Never required to continue a run (see §2a.3).

### 2a.3 Configurable Human-in-the-Loop (`SpecChangePolicy`)
Chosen in the project brief:
- **`Autonomous`** (default, for long unattended runs) — changes take effect immediately; change cards and flags are created; nothing blocks.
- **`ApprovalRequired`** — the runner pauses at the next evaluation when it detects an unapproved spec version (reuses the `PauseForApproval` mechanism). Approve → resume; Reject → stays paused until the project is back on an approved fingerprint.

Detection and change cards are identical in both modes; only blocking differs. Approvals are recorded by `studio/` with timestamp; a forged approval stays visible in git history (tamper-evident, not tamper-proof — sufficient for the goal "no unnoticed changes").

### 2a.4 Agent Logbook (Live Report Panel)
A Control Room panel maintained by the agent for the user. File-only contract, so any agent that can write files can use it — `src/projects/<Name>/.control-room/logbook/`:
- `status.md` — the **situation summary**, overwritten by the agent, max ~150 words, fixed headings: *Current goal · What is being tested and why · Last result · Next step · Questions for you*. This is what a user reads after 10 h of absence.
- `entries.jsonl` — append-only timeline: `timestamp`, `type` (`Idea` | `Experiment` | `Result` | `SpecChange` | `Question`), `title` (≤ 80 chars), `text` (≤ 600 chars), optional `specVersion`, `runId` / `variantIds`, `attachments` (PNG/SVG generated by the agent, stored in `logbook/media/`).
- Validated against `schemas/logbook.schema.json`; invalid or oversized entries are shown collapsed with a hint.
- **Layout:** `status.md` on top, next to a deterministic **"Since your last visit"** strip computed from FluidForge data (evaluations, valid %, spec changes by class, best significant improvement vs. baseline, failures) — the agent's narrative always stands next to hard facts it can be checked against. Below: the timeline, collapsed and filterable by type, with change cards inlined at their spec version.
- Agent images are rendered as `<img>` (no SVG script execution).
- Writing style (plain language, abstract, no detail dumps, no spam) is defined in `docs/agent-playbook.md` and `AGENT_BRIEF.md` — the model-agnostic "system prompt".

### 2a.5 Honest Outcomes: Baseline, Significance, Negative Results
- **Run 0 evaluates a baseline** (reference design from the brief, or the nominal parameter set).
- **Improvement** = better than the baseline by more than the numerical uncertainty band from Phase 5.1 verification (GCI / `verification-report.json`). Anything smaller is noise — this also catches the optimizer itself exploiting mesh artifacts.
- FluidForge classifies every run deterministically against the reference specification: `Improved` | `NoSignificantImprovement` | `Infeasible` (no variant met the reference requirements). The playbook states explicitly that a well-documented negative result is a valid, complete deliverable; open specification questions go to the logbook as `Question` entries.

---

## 3. Core Capabilities of the Engineering Control Room (`studio/`)

### 3.1 Project Brief & 1-Click Agent Handover (Zero Built-In LLM)
- Structured **Project Setup Form** where the engineer specifies:
  - Project name & plain-language engineering problem statement (geometry goals, interfaces, keep-outs, manufacturing method),
  - Target physics & workflow intent (e.g., Internal CFD, Vascular 3D, Structural FEM, Coupled CFD+FEM, CFD → Solid → AM-SIMP → Validation FEM),
  - **Tested Preset Selection** (3×3 CFD presets, FEM presets `FastAndDirty` / `Medium` / `StandardFine`, Material preset, Optimizer backend),
  - **Explicit Allowed Deviations / Notes from Preset** (documented in the brief so the Control Room distinguishes *approved* overrides from *unapproved* ones!),
  - Target objectives, hard constraints, and compute budget (`MaxIterations`, `VariantsPerIteration`, server target),
  - Baseline design and **Specification Change Policy** (`Autonomous` / `ApprovalRequired`, see §2a.3).
- Saving the form writes three deterministic files into `src/projects/<Name>/.control-room/`:
  1. `project_brief.json` — structured machine-readable spec,
  2. `constraints_lock.json` — the **reference specification**: SHA-256 fingerprint of presets, objectives, constraints, load cases, and allowed override list. Baseline for change detection (§2a), not a write lock,
  3. `AGENT_BRIEF.md` — crisp markdown assignment summarizing the problem, allowed edit directory (`src/projects/<Name>/`), forbidden directories, required verification CLI commands (`--check`, `--smoke-test --render`, `--explain-workflow --format json`), required `design_summary.md` format, and the logbook contract (§2a.4).
- **1-Click Prompt Buttons:**
  - **"Copy Initial Build Prompt"** → copies a short, crystal-clear prompt referencing `src/projects/<Name>/.control-room/AGENT_BRIEF.md` and `docs/agent-playbook.md` for immediate paste into Claude Code, Antigravity, Codex, or Cursor.
  - **"Copy Refinement / Debug Prompt"** (during/after a run) → copies a focused prompt referencing `diagnose.json`, current failure/abort statistics, and optional user notes typed into a simple quick-note box.

### 3.2 Pre-Flight Visual Verification ("Engineering Inspection Sheet")
Before launching an expensive server optimization, the engineer reviews the **Pre-Flight Inspection Tab**, backed by deterministic headless rendering (`scripts/visualization/render_inspection_sheet.py` using `pyvista`/`vtk` inside `opt-py`):
- **Multi-View Engineering Sheet (Auto-Generated PNG):**
  - 3-view orthographic projections (Top / Front / Side) + Isometric view + mid-plane Cross-Section (fluid cavity vs. solid wall),
  - Color-coded `BoundaryZones` overlay (Inlets blue, Outlets green, Keep-Outs orange, Fixed Supports red, Force/Pressure Loads purple),
  - Annotated bounding-box dimensions (mm), watertightness check, volume, surface area, and minimum wall thickness,
  - **Parameter-Sensitivity Strip:** automated renders of Nominal plus Min/Max extremes of the top design parameters so the engineer sees *visually* what the optimizer is allowed to morph!
- **Agent Design Summary (`design_summary.md`):** Short structured explanation authored by the agent covering geometry logic, parameter table (name, unit, min/max, physical effect), and modeling assumptions.
- **Read-Only Visual Pipeline Graph (`@xyflow/react`):** Automatically laid out from `workflow-graph.json`, visualizing all Level-2 steps (`Optimize`, `Select`, `Transform`, `TopologyOptimize`, `Evaluate`), nested Level-1 stages, mesh factors, active presets, stage gates, and artifact arrows. (Clicking any node inspects its exact solver config, preset diffs, and gate thresholds.)

### 3.3 Run Monitoring, Diagnostics & Controls (Manual Server Sync + Local Live)
- **Server Sync ("Sync from Server" Button):**
  - One click runs a fast, lightweight sync (wrapping `scripts/sim.ps1 pull-meta` / `rsync`/`scp`) pulling **only** lightweight telemetry & thumbnails (`results.csv`, `run-journal.jsonl`, `effective-config.json`, `preset-diff.json`, `workflow-state.json`, `workflow-graph.json`, `diagnose.json`, `*.png` thumbnails) — never pulling multi-GB `processor*` / VTK dumps.
  - For local runs, supports optional lightweight file-watcher / polling refresh.
- **Live / Synced Pipeline Overlay:** Colors each node in the React Flow pipeline diagram by real state from `workflow-state.json` (`Pending`, `Running`, `PausedForApproval`, `Completed`, `Failed`).
- **Interactive Engineering Plots (Plotly.js):**
  - Fitness / objective convergence across iterations (best-so-far + all variants colored by status),
  - Interactive 2D/3D **Pareto Front** (hover shows variant ID, key metrics, and STL thumbnail; click selects variant in the detail drawer),
  - Constraint margin & failure breakdown chart (pass rate, pre-constraint rejects, mesh/layer failures, solver drift/abort rate).
- **Complete Evaluation Table (TanStack Table):**
  - Every evaluated variant (`Gen/Var`, status, failure stage & reason, runtime, mesh cells, all metrics & design parameters),
  - Summary KPI strip: Total Evaluated, Valid %, Gate-Aborted %, Meshing-Failed %, Solver-Failed %, Best Feasible Champion,
  - Clicking a row opens its rendered thumbnail + full metrics + optional interactive 3D STL orbit preview (`Three.js`).
- **Full Preset & Effective Config Inspector:** Complete read-only view of all resolved settings (`effective-config.json`) with clear preset-override badges.
- **Safe Operational Controls:**
  - Start / Resume run (local or via `sim.ps1` on server),
  - Stop / Abort active run cleanly,
  - Approve / edit candidate selection at a `PauseForApproval` HITL checkpoint,
  - Edit simple, safe operational overrides directly in UI (e.g., `MaxIterations`, `VariantsPerIteration`, preset tier, server target) with immediate `effective-config.json` preview.

### 3.4 Visual Design Language — "Engineering Control Room", Not AI Software
The UI must look like a sober, modern instrument panel that an engineer trusts — not like typical AI-generated software.

- **Character:** calm, dense, information-first. Every screen answers within ~5 seconds: *What is running? Is it valid? What changed? What needs me?* Every warning is clickable and leads to its source (file, variant, spec version, gate).
- **Shape:** square everything — `border-radius: 0` for windows, panels, buttons, inputs, badges, checkboxes, and status markers (Tailwind theme: all radii `0`). Panels are **tiled windows** separated by 1 px borders, not floating cards. Shadows only where something truly overlaps (menus, the confirm dialog).
- **Dark mode** only for the MVP, built entirely on design tokens (CSS custom properties) so a light theme can be added later without touching components.
- **Color — starting tokens (tune for contrast, keep the roles):**
  - Neutral graphite, not pure black: background `#0F1114`, panel `#161A1E`, raised `#1D2227`, border `#2A3038`; text primary `#D8DDE3`, secondary `#8B949E`, disabled `#5A626C`.
  - **One** accent for interaction, focus, and selection: a desaturated steel cyan (e.g. `#4FA8BF`).
  - **Status colors carry meaning only, never decoration:** green = verified/passed, amber = override/objective changed/warning, red = failure/requirement relaxed/core modified, gray-blue = running/pending. Shown as small square markers + text label (never color alone).
  - Data plots use a separate colorblind-safe categorical palette (e.g. Okabe–Ito) and a perceptually uniform sequential map (viridis/cividis). Plotly gets a custom theme matching the tokens (thin gridlines, minimal mode bar, no default Plotly colors).
  - Text contrast at least WCAG AA (4.5 : 1).
- **Typography:** **IBM Plex Sans** for UI text, **IBM Plex Mono** for numbers, IDs, file paths, config keys, and values; tabular figures everywhere numbers line up. Fonts self-hosted via `@fontsource` (offline, no CDN). Compact base size (13–14 px). Units always shown (mm, MPa, Pa, N, K) in secondary color; numbers right-aligned in tables with consistent significant digits.
- **Layout:** persistent top bar (project, run state, `ResultGrade`, current `SpecVersion`, Core Integrity badge); a narrow left navigation with few fixed views (Brief · Pre-Flight · Pipeline · Run · Config); the Agent Logbook (§2a.4) docked on the right, collapsible. Keyboard-navigable. No modal dialogs except confirmations for destructive actions (Stop/Abort run).
- **Icons & motion:** one restrained line-icon set (e.g. Lucide), always paired with or replaceable by text labels. No decorative animation; state transitions ≤ 120 ms; a plain progress bar instead of spinners where progress is known.
- **Explicit don'ts (anti-"AI slop"):** no gradients, glassmorphism, blur, or glow; no rounded/pill buttons or cards; no purple-blue "AI" palette; no sparkle/magic/robot icons; no emoji in the UI (the 🔴🟠⚪ in §2a are document shorthand — the UI uses square color markers); no hero sections, marketing copy, or illustrations; no generic icon-card grids; no chat-bubble styling for the Agent Logbook (it is a technical log, not a chat).
- **Acceptance:** screenshots of every view (Playwright, 1920×1080 and 1366×768) are produced by the test suite and checked against this list before 6B is called done.

---

## 4. Recommended Tech Stack (`studio/`)

Keeping the entire Control Room in **TypeScript** inside a dedicated top-level `studio/` folder ensures zero coupling to `src/FluidForge/`, enforces the independent trust boundary, and stays fast and easy to maintain:

| Layer | Technology | Rationale |
| :--- | :--- | :--- |
| **Frontend Framework** | **TypeScript + React + Vite + Tailwind CSS** | Industry standard, ultra-fast local dev/build, minimal boilerplate, clean component architecture. |
| **Pipeline Visualization** | **`@xyflow/react` (React Flow) + `dagre`** (read-only mode) | Renders `workflow-graph.json` as an interactive, zoomable engineering flow diagram with custom stage/status cards — no drag-and-drop complexity needed. |
| **Scientific Plots** | **`plotly.js` (`react-plotly.js`)** | Native engineering scatter/line/3D Pareto plots with zoom, hover tooltips, and PNG/SVG export. |
| **Variant & Config Tables** | **`@tanstack/react-table`** | Fast sorting, filtering, column pinning, and CSV export across hundreds of evaluated variants. |
| **Headless Geometry Renders** | **Python `pyvista` / `vtk`** (`scripts/visualization/render_inspection_sheet.py`) | Deterministic 3-view + isometric + cross-section + color-coded `BoundaryZones` PNG generation inside existing `opt-py` Conda env (works headless on Linux & Windows!). |
| **Optional Interactive 3D Preview** | **`three` / `@react-three/fiber`** (lazy-loaded modal) | Lets engineers orbit a champion `.stl` right in the browser when desired, without loading heavy meshes on the main dashboard. |
| **Local Bridge Backend** | **TypeScript + Node (`Hono` or `Fastify`)** (`studio/server/`) | Single language across `studio/`, strictly outside `src/FluidForge/`; handles independent `git` / SHA-256 core verification, file reading, CLI/server sync (`sim.ps1`), and process stop/start. |

---

## 5. Structured Diagnostics (`diagnose.json`) & Optional MCP Facade

1. **Machine-Readable Run Diagnostics (`diagnose.json`):**
   - Emitted automatically at the end of every iteration / run (and via `--diagnose <Project>`) containing:
     - Pass/fail/abort counts & breakdown by `EvaluationFailureStage` (`PreConstraint`, `Geometry`, `Meshing`, `StageGate`, `Solver`),
     - Physical loss / constraint bottleneck summary (e.g., pressure vs. viscous loss, tightest constraints, boundary-hit parameters pinned at bounds),
     - ARD parameter importance (flagging dead parameters),
     - Champion & Pareto front summary + hypervolume delta.
   - Serves **both** the Control Room's diagnostic cards AND the engineer's 1-click "Copy Refinement Prompt" for external agents!
2. **Optional Local FluidForge MCP Server (Phase 6c — Still Zero LLM!):**
   - A thin, optional MCP tool wrapper around FluidForge's deterministic CLI (`check_project`, `smoke_test_and_render`, `explain_workflow`, `get_diagnose_json`, `get_preset_diff`) so MCP-capable workspace agents (Claude Code, Antigravity, Cursor) can invoke FluidForge's verification gates as structured tools without shell guesswork.

---

## 6. Work Packages & Execution Order

### Phase 6a — Agent Contract, Inspection Renderer & Diagnostics Backend (CLI / Python)
- [x] **6A.1 — `docs/agent-playbook.md` & `.control-room/` Contract:** Document exact workspace boundaries (`src/projects/<Name>/` only), `AGENT_BRIEF.md` template, `design_summary.md` schema, and `constraints_lock.json` format.
- [x] **6A.2 — Preset-Override Diff & `diagnose.json` Exporter:** Emit `preset-diff.json` alongside `effective-config.json` and add `--diagnose <Project>` / per-iteration `diagnose.json` generation in `src/FluidForge/Core/Logging/` & `Cli/`.
- [x] **6A.3 — Deterministic Headless Inspection Renderer (`scripts/visualization/render_inspection_sheet.py`):** Implement `pyvista`/`vtk` 3-view + isometric + cross-section + `BoundaryZones` color overlay + bounding-box dimensions + Min/Nominal/Max parameter-extreme thumbnail strip; wire into `--inspect <Project>` and `--smoke-test --render` (plus lightweight per-variant thumbnail generation during runs).
- [x] **6A.4 — Lightweight Server Metadata Pull (`scripts/sim.ps1 pull-meta`):** Add a fast sync command pulling only CSV, JSON manifests, `diagnose.json`, `workflow-graph.json`, `workflow-state.json`, and PNG thumbnails from remote Linux servers.
- [x] **6A.5 — Specification Versioning & Honest Outcomes (Core):** Spec fingerprint + `SpecVersion` column, `spec-history.json` with plain-language diff and display class, declarative objectives/constraints in `project.json` (code evaluators still allowed and hashed), `SpecChangePolicy` pause in the runner, baseline run 0, significance against the Phase 5.1 uncertainty band, outcome classification, `ChampionVerification` against the reference spec (§2a.1–2a.3, 2a.5).
- [x] **6A.6 — Logbook Contract:** `schemas/logbook.schema.json`, `status.md` template, writing-style rules in `docs/agent-playbook.md` and the `AGENT_BRIEF.md` template (§2a.4).

### Phase 6b — Engineering Control Room MVP (`studio/`)
- [x] **6B.1 — Local Bridge Server & Independent Trust Verifier (`studio/server/`):** Implement Hono/Fastify TypeScript server with independent `git status` / `git diff` Core-Integrity verification, `constraints_lock.json` vs. `effective-config.json` SHA-256 verification, project/run artifact endpoints, `sim.ps1 pull-meta` sync trigger, and run Start/Stop/Resume endpoints.
- [x] **6B.2 — Project Brief, Presets & 1-Click Agent Handover UI:** Build the setup form, preset picker, allowed-deviation notes, `.control-room/` file writer, and 1-Click "Copy Initial / Refinement Agent Prompt" actions.
- [x] **6B.3 — Pre-Flight Inspection & Read-Only Pipeline View:** Integrate `@xyflow/react` + `dagre` rendering `workflow-graph.json` with clickable stage/preset/gate detail panels, alongside the `render_inspection_sheet.py` viewer, `design_summary.md` reader, Core Integrity Badge, and Preset-Override Diff table.
- [x] **6B.4 — Run Monitoring Dashboard:** Build the "Sync from Server" button, Plotly.js Fitness/Pareto/Constraint charts, TanStack Table of all variants with abort/failure KPIs, full resolved Preset/Config viewer, and Stop/Restart/HITL-Approval controls.
- [x] **6B.5 — Agent Logbook Panel & Change Cards:** Status summary + deterministic "Since your last visit" strip, filterable timeline with inlined change cards, Acknowledge/Approve/Reject actions, `SpecChangePolicy` selector in the brief form (§2a.2–2a.4).

### Phase 6c — Optional Extensions (Post-MVP)
- [x] **6C.1 — Optional Interactive 3D STL Modal:** Lazy-loaded Three.js STL viewer inside the variant detail drawer.
- [x] **6C.2 — Optional Local MCP Tool Facade (`tools/FluidForge.Mcp/`):** Pure deterministic MCP wrapper exposing `--check`, `--smoke-test --render`, `--explain-workflow`, and `--diagnose` to workspace agents (still zero LLM inside FluidForge).
- [x] **6C.3 — Optional Read-Only Core Lock Scripts:** `scripts/core-lock.ps1` / `.sh` helper for strict OS-level read-only protection of `src/FluidForge/` during agent editing sessions.

---

## 7. Verification Checklist
- [x] **Zero LLM Dependency Check:** `src/FluidForge/` and `studio/` have zero LLM SDK dependencies and zero external AI API calls; all physics, rendering, and verification run 100% deterministically offline.
- [x] **Independent Integrity Test:** Modifying a single line in `src/FluidForge/Core/` triggers a Red Core-Integrity warning in `studio/` even if C# code is not rebuilt or if C# checks were bypassed.
- [x] **Preset Override Visibility Test:** Overriding any CFD or FEM preset gate (e.g., `MinLayerCoverage` or `ClampExclusionRadiusMm`) surfaces immediately in `preset-diff.json` and the Control Room's amber/red override table.
- [x] **Pre-Flight Inspection Test:** `--smoke-test --render` produces a clear multi-view Engineering Inspection Sheet with color-coded `BoundaryZones` and parameter-extreme renders on `TwoTierRing` and a Phase 5 FEM project.
- [ ] **End-to-End Agent Handover Dry Run:** Engineer defines brief + presets in Control Room → 1-click prompt handover to external workspace agent → agent creates project inside `src/projects/<Test>/` → Control Room verifies clean core, displays visual pipeline graph + inspection sheet → launches run & syncs plots/table from server.
- [x] **Silent Spec Change Test:** Raising a constraint limit or changing a load case by hand (no logbook entry) creates a new `SpecVersion` in `results.csv` and a red change card marked "No justification given".
- [x] **Policy Test:** The same change lets an `Autonomous` run continue and pauses an `ApprovalRequired` run at the next evaluation.
- [ ] **Reference Verification Test:** A champion found under a relaxed spec is verified against the reference spec; the change card shows the flag result.
- [x] **Negative Result Test:** A project where no variant beats the baseline beyond the uncertainty band ends as `NoSignificantImprovement`, not `Improved`.
- [x] **Visual Design Test:** Playwright screenshots of every view meet §3.4 (square shapes, token colors, status colors only with meaning, no "AI slop" elements).

---

## 8. Autonomous Implementation Protocol (Unattended Run)

This section makes Phase 6 implementable by one AI coding agent in a single unattended run, without asking questions. Any agent can use it.

### 8.1 Fixed Decisions (2026-12-18)
- **Scope:** all of Phase 6 — 6a, 6b **and** 6c.
- **Git:** create branch `phase6-control-room` from `main`; one commit per work package (`feat(phase6): 6A.1 - <summary>`); **never push, never commit to `main`**. Commits contain no AI co-author/attribution trailers. Never commit `results/`, `node_modules/`, build output, or Playwright artifacts (extend `.gitignore`).
- **UI language:** English.
- **Default `SpecChangePolicy`:** `Autonomous`.
- **Package manager:** `npm` (bundled with Node). **MCP facade (6C.2):** .NET console project `tools/FluidForge.Mcp/` using the official `ModelContextProtocol` NuGet SDK over stdio; it calls the FluidForge CLI as a subprocess and does not reference core internals.
- Do **not** create agent configuration files in the repository (`CLAUDE.md`, `AGENTS.md`, `.cursorrules`, …). `docs/agent-playbook.md` is a product document and is explicitly in scope.

### 8.2 Environment (prepared by the user before the run)
- WSL Ubuntu 24.04; repo at `~/Documents/FluidForge`. `node`, `npm`, and `dotnet` are on the PATH of `bash -lc` (configured in `~/.profile`).
- Python for rendering: `~/miniconda/envs/opt-py/bin/python` with `pyvista` installed. Headless rendering: `pyvista` off-screen (WSLg display, `xvfb`, or OSMesa are available).
- System libraries for Playwright Chromium are installed. The agent itself installs only **project-local** packages (`npm install` inside `studio/`, `npx playwright install chromium`) — no `sudo`, no global installs. If something needs `sudo`, record it in §9 and continue.
- `ccx` and `gmsh` are installed in WSL; the .NET suite must stay green with and without external solvers (Phase 5.1 §0.3).

### 8.3 Execution Order
`6A.1 → 6A.2 → 6A.5 → 6A.6 → 6A.3 → 6A.4 → 6B.1 → 6B.2 → 6B.3 → 6B.4 → 6B.5 → 6C.3 → 6C.2 → 6C.1`
Contracts and schemas first, then the core data the UI consumes (spec versioning, diagnostics), then the renderer and sync, then the UI, then the extras. If a work package is blocked, record it in §9 and continue with the next one that does not depend on it.

### 8.4 Binding Rules
1. **Phase 5.1 §0 applies unchanged** ([`plan_phase5_1_physics_hardening.md`](plan_phase5_1_physics_hardening.md)): preset policy, gate philosophy, deterministic environment-independent tests, honest verification claims.
2. **Phase 6 adds transparency, not physics.** Do not change solver settings, presets, gate thresholds, meshing, or material data. If a core physics bug is found, document it in §9 instead of changing behavior in passing.
3. **Zero LLM** in `src/FluidForge/`, `studio/`, and `tools/` — no LLM SDKs, no AI API calls.
4. **Backward compatibility:** new columns/files (e.g. `SpecVersion`) must not break reading older run outputs, `--resume`, or `scripts/plot_*.py`. The full existing .NET test suite stays green.
5. **Declarative objectives migration (6A.5):** migrate an existing project's objectives/constraints to `project.json` only if a unit test proves that the declarative definition yields identical objective values to the old evaluator on recorded metric records. Otherwise keep the code evaluator (still hashed) and note it in §9.
6. **Compute budget:** no long simulations. Develop the UI against the existing local run outputs in `results/` (e.g. `results/WindTower/workflow/opt/results.csv`, `resume/journal.jsonl`, `workflow-graph.json`, STLs; gitignored) and against small, trimmed fixtures committed under `studio/test-fixtures/`. The end-to-end dry run (§7) uses the smallest template project with `FastAndDirty` — an integration test, not an engineering result. Never run two simulations at the same time.
7. **Artifact names in this plan are indicative.** Use the names the code actually emits (e.g. `resume/journal.jsonl` rather than `run-journal.jsonl`) and update this plan accordingly.
8. **Server sync (6A.4):** no server is reachable during the run. Implement the transport so it can be swapped, and test the file selection (what is pulled, what is excluded: `processor*`, VTK dumps) against a local directory. The real-server test is left to the user and listed in §9.
9. **Tests:** .NET (`dotnet test`), `studio/` with Vitest (unit) and Playwright (end-to-end + screenshots of every view at 1920×1080 and 1366×768), and a renderer test that produces the inspection PNG from a test geometry. The agent inspects its own screenshots against §3.4 and fixes deviations.
10. **Never weaken a test or gate to get green.** Fix the cause, or record the failure in §9.

### 8.5 Done Criteria and Handover
- Each work package gets one status in §9: `Done — verified: <command + observed result>`, `Done — not verified: <reason>`, or `Blocked: <reason>`. "Verified" means the agent ran it and saw the output — never self-certify without evidence.
- At the end, §9 contains: status per work package, test results (counts), deviations from this plan and why, open issues, what the user must do (real server sync test, visual sign-off), how to start the Control Room (`cd studio && npm install && npm run dev`), and where the screenshots are.
- Tick the §6/§7 checkboxes only for verified items. Update the Phase 6 status in [`ROADMAP.md`](ROADMAP.md) only if everything is done and verified.

---

## 9. Implementation Log & Handover

> Unattended run started 2026-12-18 01:47 on branch `phase6-control-room` (from `main` @ `f88fc6c`). One commit per work package, no pushes, no AI attribution. This section is updated after every work package so an interrupted run can resume from here.

### 9.1 Baseline before any change
- `dotnet test FluidForge.sln` on `main` @ `f88fc6c` in the repo (WSL, all solvers installed): **1694 passed, 7 failed, 1701 total, 25 min.**
- Re-run of the failures on an untouched export of `f88fc6c` (with the PicoGK runtime, isolated): **8 pre-existing failures**, none related to Phase 6 — `ScenarioBWindTowerTests.Live_B1_SingleLoop_Coupled_CfdWind_Then_FemStatic_Gate`, `ScenarioBWindTowerTests.Live_B2_Optimize_Coupled_Then_Select_Via_WorkflowOrchestrator`, `Symmetry3DIntegrationTests.DoubleWedge3D_Full_Vs_Y0_HalfModel_Matches_CD_Within_One_Percent_And_Halves_Cells`, `FemAnalyticalVerificationTests.Benchmark_Passes_At_Preset_Without_Overrides` (KirschSmallHole and PlateWithHole at `Fem:StaticLinear:StandardFine`), `ScenarioATwoTierRingLiveTests.TwoTierRing_ScenarioA_Full_6Step_MultiPhysics_Pipeline_Live_EndToEnd`, `TopologyOptimizationLiveBenchmarkTests.CantileverBridge_5B3_EndToEnd_SimpOffVsOn_PicoGkReconstruct_And_CalculixC3D10` (live solver/integration tests) and the timing test `VascularRuntimeTests.VariationalSplineOptimizer_StatorReference_EndToEnd_Runtime_Under_100ms` (153 ms > 150 ms under load; passes when the machine is idle, hence 7 vs. 8). These are not investigated in Phase 6 (rule 8.4.2) and are listed under open issues.

### 9.2 Work package status

| WP | Commit | Status |
| :--- | :--- | :--- |
| 6A.1 | `926006d` | Done — verified: `dotnet test --filter ControlRoomContractTests\|HandbookCoverageTests\|PresetAndSchemaTests` → 79/79 passed on the isolated commit tree. |
| 6A.2 | `d36da99` | Done — verified: `PresetDiffAndDiagnoseTests` 6/6 (+ controller/resume suites) on the isolated commit tree. |
| 6A.5 | `7da3411` | Done — verified: `SpecificationVersioningTests` 18/18 incl. silent relaxation, policy, rejection, acknowledgement, negative result, controller baseline integration; 130 related tests green on the isolated commit tree. |
| 6A.6 | `dc9211d` | Done — verified: `LogbookContractTests` 4/4; `--check` reports logbook problems as `CR_LOGBOOK` warnings. |
| 6A.3 | `8bc0765` | Done — verified: `scripts/visualization/test_render_inspection_sheet.py` PASSED (tube 60×20×20 mm: bbox exact, volume −0.08 %, thickness 1.999 mm vs. 2.0 mm); `FluidForge WindTower --smoke-test --render` and `TwoTierRing --smoke-test --render` produced sheets + strips (inspected visually); `InspectionCommandTests` 5/5. |
| 6A.4 | `dcd4953` | Done — verified locally: fixture directory → exactly the expected 8 files (processor*/, case folders, VTK, VTU, STL, smoke-test excluded; 60 MB JSON skipped); `sim-runner.sh pack WindTower meta` → 14 files / 314 KB archive; real results TwoTierRing 6.2 GB → 276 KB. **Not verified against a real server** (none reachable, rule 8.4.8). |
| 6B.1 | `18d2a51` | Done — verified: `npx vitest run` 24/24 (integrity on a temporary git repo incl. a one-line core change and an agent-committed core change, metadata selection identical to `select-meta.sh`, transports, lock tamper detection, logbook, API incl. launch refusal). |
| 6B.2 | `0d3ae57` | Done — verified: typecheck + `vite build` of the isolated commit tree; Playwright brief flow (validation, save, AGENT_BRIEF.md, sign-off writes a lock with SHA-256 and baseline commit). |
| 6B.3 | `4576b70` | Done — verified: Playwright pre-flight and pipeline screenshots; HITL approval writes `approved_candidates.json`. |
| 6B.4 | `6995b49` | Done — verified: Playwright run/config flows (KPIs, table filter, drawer, sync from a local stand-in server, launch blocked while integrity is red, operational preview warning). Real-server sync and a real server launch not verified (no server). |
| 6B.5 | `6819238` | Done — verified: Playwright logbook flow (red card "No justification given", justified orange card, invalid lines collapsed, acknowledgement appended to `approvals.json`); 11 screenshot tests with automatic design checks pass at 1920×1080 and 1366×768. |
| 6C.1 | `f0b34d6` | Done — verified: Playwright opens/closes the lazy-loaded 3D preview of a fixture STL (bbox and triangle count shown). |
| 6C.3 | `ac74f30` | Done — verified: `coreLock.test.ts` on a throw-away git repo (lock blocks edits and new core files; project and `bin/` stay writable; unlock restores); `core-lock.ps1 status` on the real repository (308/308 writable). |
| 6C.2 | `47b3204` | Done — verified: real stdio MCP session against the fresh build (initialize, `tools/list` = 5 tools, `check_project` and `explain_workflow` on WindTower, `get_preset_diff`, invalid name rejected); `McpFacadeTests` 2/2 with a fake CLI. |
| Docs | `f730a33` | `docs/control-room.md`, README links, `tools/FluidForge.Mcp/README.md`, `scripts/README.md` sections. |
| Dry-run fixes | `5327274`, `dac780d`, `3b4b604`, `56d3e77` | Bugs found by the end-to-end dry run (§9.5) and fixed: `--explain-workflow` needs `--out` to write the graph file; `diagnose.json` had a UTF-8 BOM; change-card flag 1 said "yes" for a version without a valid evaluation and ignored setup changes against a brief-based reference; KPI named an invalid champion; single-loop run state read from `run-info.json`; e2e test isolation. |

**Execution order:** as planned (6A.1 → 6A.2 → 6A.5 → 6A.6 → 6A.3 → 6A.4 → 6B.1 → … → 6B.5), except 6C.1 before 6C.3 and 6C.2 (no dependency between them).

### 9.3 Deviations from the plan
- **Artifact names:** the journal is `resume/journal.jsonl` (not `run-journal.jsonl`); `SpecVersion` is stamped there via `ModelRecord.SpecVersion` and appended as the **last** `results.csv` column only when known, so older readers keep working.
- **`spec-history.json` location:** in the run's working directory (`results/<Name>/` or `results/<Name>/workflow/<step>/`), not in the project folder; it survives new runs (only the journal is archived).
- **Specification changes take effect at run start.** `--resume` already refuses any configuration change (F27), so a changed spec always means a new run; "pauses at the next evaluation" therefore means: the `ApprovalRequired` runner pauses before the first evaluation of a run whose spec version is unapproved, and a rejection written while a run is going stops it at its next evaluation. The first version is approved implicitly when it matches the signed-off brief (`MatchesBrief`) or when there is no `.control-room/` at all.
- **Code evaluators stay code.** No existing project was migrated to declarative objectives (rule 8.4.5): `WindTowerEvaluator` makes the drag objective optional depending on the step and `TwoTierRingFitnessCalculator` uses a non-weighted scalar fitness formula, so a data declaration would not reproduce identical values. Their objectives/constraints are versioned through the evaluator code hash and the observed objective/constraint definitions (names, directions, weights, limits) read from evaluated records, which still yields plain-language diffs such as "Constraint MaxVonMisesMPa: limit 160 → 220 (relaxed)".
- **Significance band:** `2·√(u_base² + u_cand²) + max(documented preset accuracy, MinSignificantImprovement)`. Phase 5.1 documents an accuracy only for FEM presets (`FemBenchmarkSuite.ToleranceFor`: 2 % / 5 % / 15 %); for CFD presets no single number exists, so the band uses the solver-reported iterative uncertainty (`Uncertainty_*`) plus the brief's optional `MinSignificantImprovement`, and the outcome notes say so.
- **`ChampionVerification` against the reference spec** is implemented as a *flag*, not yet as an automatic extra evaluation: when setup, preset or gates differ from the reference, change-card flag 1 is `null` ("pending — needs a re-evaluation under the reference setup"). See open issues.
- **Thumbnails** are rendered by a batch command (`FluidForge <Name> --thumbnails`, `sim.ps1 pull-meta -Thumbnails`) rather than inside the evaluation loop, so a missing Python/pyvista can never affect a run.
- **`--explain-workflow` writes `workflow-graph.json` only with `--out`** (workflow runs write it themselves). The playbook, `AGENT_BRIEF.md` template, prompts, pipeline hint and MCP tool therefore use `--out results/<Name>/workflow-graph.json`; core behaviour unchanged.
- **`diagnose.json` objectives/Pareto** come from what the run stores; for single-objective projects the Pareto panel says so instead of plotting.
- **UI commits are split by work package** with compilable intermediate `App.tsx` / `RunView.tsx` variants (placeholders for views of later packages); every intermediate tree was typechecked and built in isolation.
- **Operational overrides** edit `src/projects/<Name>/simulation.json` by a surgical, comment-preserving text change of `MaxIterations`, `VariantsPerIteration` and the preset tier only (preview first). The hand-authored JSON is never rewritten as a whole.
- **Gate keys for display:** `WorkflowValidator.IsQualityGateKey` lists generic names (`MaxMassBalanceError`, `MinBoundaryLayerCoverage`) that do not match the OpenFOAM option names (`MaxMassBalanceErrorPercent`, `MinLayerCoveragePercent`). Phase 6 artifacts (`preset-diff.json`, spec fingerprint) use an extended display list; the core list (and therefore `ResultGrade`) was **not** changed (rule 8.4.2). See open issues.

### 9.4 Open issues found during the run
> **Follow-up 2026-12-18 (implemented on this branch, see [`plan_small_improvements.md`](plan_small_improvements.md) SI-1..SI-9):** preset tiers renamed to `FastAndDirty` / `Medium` / `StandardFine` (former names still load; this plan's text uses the new names), gate-key names fixed, native keyword + written value for every OpenFOAM / CalculiX / Gmsh / SU2 setting, champion only under the current specification, brief attachments, projects local by default. Original routing of the points below: gate-key names → SI-2 (proposed: fix the names in the core, grade `Exploration` on override), naming/expert readability → SI-3–SI-5, champion only under the current spec version and no automatic re-evaluation → SI-6, FastAndDirty layer-gate failure expected (no fix; preset renaming later → SI-1).

- **(core, not changed)** `QualityGateKeys` does not contain the actual OpenFOAM gate option names (see above), so a project overriding `MaxMassBalanceErrorPercent` is not reported as a quality-gate override by `--check`/`effective-config.json` (Phase 6's `preset-diff.json` does show it). Needs a decision whether these keys should also affect `ResultGrade`.
- **Reference re-evaluation not automated (6A.5 / §7 Reference Verification only partly done).** Flag 1 of a change card is decided from stored constraint values against the reference limits; when setup, preset or gates differ it stays *pending* with the note "needs a re-evaluation under the reference setup". The extra `ChampionVerification` run under the reference configuration (one evaluation per run) is not implemented: it needs a stored copy of the reference spec files to load a second `ProjectContext`. Proposed next step.
- **(template, not changed)** `_TemplateInternal3D` at `Internal3D:Turbulent:FastAndDirty` fails the layer-coverage gate for every evaluation (53 % < 85 %, see §9.5). Either the template's FastAndDirty meshing or the gate's applicability to FastAndDirty needs a decision (rule 8.4.10: the gate was not lowered).
- **(pre-existing tests)** the 8 live/integration and timing failures of §9.1 remain; they are unrelated to Phase 6 and were not investigated.
- `npm install` reports that `esbuild`'s postinstall script is not covered by npm's `allowScripts`; builds and tests work without it.

### 9.5 End-to-end dry run (plan §7)
Done in an independent local clone (`git clone` of this branch into `/tmp/ffdry`; the repository itself was not touched), with the Control Room API on port 5190 against that clone:
1. **Engineer:** brief for a new project `DryRunPart` saved and signed off through the API (`project_brief.json`, `AGENT_BRIEF.md`, `constraints_lock.json` with SHA-256 and baseline commit); initial build prompt generated.
2. **Agent (played by this run, following only the prompt/brief):** project created from `_TemplateInternal3D` inside `src/projects/DryRunPart/` with the brief's FastAndDirty preset and 1×2 budget, `design_summary.md`, logbook `status.md` + `Idea` entry; `--check` VALID (2 warnings), `--explain-workflow --format json --out …` written, `--smoke-test --render` PASS (6/6 probes) with inspection sheet.
3. **Control Room:** Core Integrity *verified* (new project folder is the allowed area), lock intact, brief preset = preset in effect, pre-flight sheet and pipeline graph served.
4. **Run 1 launched from the Control Room** (real launcher, local): baseline Gen0_Var0 + 2 variants; **all three stopped at the layer-coverage gate** (open issue above). Results: `SpecVersion v1` (*MatchesBrief*), outcome **Infeasible** ("No variant of 2 met the reference requirements"), `diagnose.json`, `preset-diff.json`, `spec-history.json` written. The agent logged a `Result` and a `Question` instead of lowering the gate.
5. **Silent spec change:** `InletVelocity` 1.0 → 0.5 m/s by hand in `solvers/openfoam.json`, no logbook entry → run 2 → **`SpecVersion v2`, class RequirementRelaxed, change card "No justification given"** (verified on real data).
6. **Sync:** "Sync from server" with the local stand-in transport → 12 files / 284 KB into `server-results/drybox/DryRunPart/`; run data, table and plots served from source `server:drybox`.
7. After pulling later commits into the clone, Core Integrity turned **red** (12 committed changes since the sign-off commit) and the launch API refused to start until acknowledged (409 → 200 with acknowledgement); run 3 confirmed the corrected change-card flags (*pending*, no valid evaluation).
8. Screenshots of the dry run: `studio/screenshots/dry-run/` (gitignored).

Not covered: a real remote server (sync and launch over SSH) and a successful (non-failing) optimization of the dry-run project.

### 9.6 Final test results (2026-12-18, branch head `56d3e77` + this log)
| Suite | Command | Result |
| :--- | :--- | :--- |
| .NET (all, incl. live solver integration) | `dotnet build FluidForge.sln && dotnet test FluidForge.sln --no-build` (WSL, repo) | **1743 passed, 7 failed, 1750 total** (23 min). The 7 failures are all in the pre-existing set of §9.1 (WindTower Live_B1/B2, DoubleWedge3D symmetry, FEM PlateWithHole benchmark, TwoTierRing 6-step live pipeline, CantileverBridge, the 150 ms timing test); no new failure. Baseline was 1694 passed / 7 failed / 1701 → 49 new tests, all passing. |
| Control Room unit | `cd studio && npm test` | **28 passed** (7 files) |
| Control Room e2e | `cd studio && npm run test:e2e` | **21 passed** (11 screenshot/design tests at 1920×1080 and 1366×768, 10 functional flows) |
| Typecheck / build | `npm run build` | clean (`tsc --noEmit`, `vite build`) |
| Renderer | `~/miniconda/envs/opt-py/bin/python scripts/visualization/test_render_inspection_sheet.py` | **PASSED** |
| MCP facade | `McpFacadeTests` (in the .NET suite) + manual stdio session | passed |

Screenshots: `studio/screenshots/1920x1080/`, `studio/screenshots/1366x768/` (every view + confirmation dialog) and `studio/screenshots/dry-run/` — gitignored, regenerated by `npm run test:e2e`. Start the Control Room with `cd studio && npm install && npm run dev`.

### 9.7 What the user has to do
1. **Visual sign-off** of the Control Room: in WSL `cd studio && npm install && npm run dev`, open http://localhost:5173 (or look at `studio/screenshots/` after `npm run test:e2e`). New since the review: *New project* panel, amber/red findings in the integrity panel with *Adopt into register…*, code origin in the top bar for server sources, evaluator code diff in change cards.
2. **Real-server test** (after K1, see §9.8): `.\scripts\sim.ps1 deploy` once (the deploy hash changed: ordinal sort), then *Sync from server* and *Launch on server* in the Control Room (WSL `~/.ssh/config`); optionally install the agent's read-only key (`scripts/README.md`).
3. **Decisions still open:** the PlateWithHole check quantity (test audit, `docs/known-issues.md`) and the separate fixture for the specification tests (K11 criterion 7, deferred).
4. Then: move `.plans/` to `.old/plans/` (review §3.3), merge and push (review §3.5). The agent does neither.

### 9.8 Review corrections (2026-12-18, autonomous run after the review)

Order K1 → K3 → K2 → K5 → K4 → K6 → K11 stage 1 / K8 → §3.1 → §3.2, one commit each, tests green after each:

| Item | Commit | Result |
|---|---|---|
| K1 launch runs the checked code | `33fda45` | local launch builds first and starts a private copy of the build; server launch only when `.deploy_hash` equals the local tree (shared `scripts/sync/deploy-files.rules`, parity test against the real `sim.ps1` functions: identical hash `e0aab0f7b01a25a5` on the real repo); code origin in the top bar. Verified: real `dotnet build` + copy + start of `--list-projects` from the copy. |
| K3 new project | `e4767e8` | `FluidForge --new-project` (all four templates created, built and `--check` VALID, then removed); `new-project.ps1` wraps it; *New project* panel; templates read-only (409). |
| K2 / E4 | `f2eab1d` | evaluator diff in `spec-history.json`; register outside the repository (`~/.fluidforge-studio/<repo-id>/`), red for unrecorded lock/approvals. |
| K5 | `95da799` | completed runs read-only; Control Room result watch (rows, columns, journal; local and server copies); `scripts/sim-readonly.sh` forced command (22 allowed/refused cases tested). |
| K4 | `07e9203` | `*.local.json` amber, gate overrides red (`schemas/gate-keys.json`); other gitignored projects fingerprinted. |
| K6 / E5 / E6 | `8573750` | FastAndDirty OpenFOAM presets `LayerCoverageGate: Warn` (hard minimum stays), two-sided test; E5 documented; checklist 6A.4/6A.5/6B.4 ticked. |
| K11 stage 1 / K8 / E7 | `ad908df` | 11 early-return tests now skip honestly; four known failures diagnosed (`docs/known-issues.md`, category `KnownIssue`); CantileverBridge stale metric name fixed; timing test → `Performance`; playbook test → CLI contract test. |
| §3.1 / E2 | `777f911` | WindTower, BiDirPipe and their results moved to `.old/` (local). |
| §3.4 clean clone | `0a5827c` | the Linux PicoGK runtime is copied into the build output from `$PICOGK_BUILD_DIR`; voxel tests skip honestly without it. Clean clone WSL 1725/1 skipped/0 failed, studio 78/78; Windows without solvers 1724/2 skipped/0 failed. |
| §3.2 / K7 / K9 / E3 | `51e8e5c` | README usage A/B, roadmap, WSL operation, CONTRIBUTING rules, third-party notices. |

**Deviation:** K11 criterion 7 (own fixture instead of TwoTierRing for three specification test files) is deferred: it needs a separate test project definition, not only frozen files; reason and proposal in `.plans/test_audit.md`. TwoTierRing stays unchanged (E1), so nothing breaks now.
