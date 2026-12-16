# Phase 6 Implementation Plan: Engineering Control Room UI & Agent-Ready Verification Harness

> **Scope:** Transforms FluidForge into an **agent-ready, transparently verifiable engineering workbench** while keeping **FluidForge itself 100% LLM-free**. Engineers define problems, select tested presets, inspect visually verified pre-flight geometry sheets, view their active simulation pipeline graphically, monitor live/synced optimization runs, and collaborate seamlessly with their own workspace AI coding agent (Claude Code, Antigravity, Codex, Cursor) via a **1-click context handover prompt** and an **independent trust-boundary verifier**.  
> **Milestone Position:** **Phase 6** — after Phase 4.7 ([`plan_modular_workflow_pipeline.md`](plan_modular_workflow_pipeline.md)), Phase 5 ([`plan_fem_and_topology_optimization.md`](plan_fem_and_topology_optimization.md)), and **Phase 5.1 Physics & Verification Hardening** ([`plan_phase5_1_physics_hardening.md`](plan_phase5_1_physics_hardening.md)), once the full CFD + FEM + AM-Topology foundation is verified. The Control Room must display the Phase 5.1 `ResultGrade` (`Final` only for `VerificationFine` runs) and the `verification-report.json` benchmark results.  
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
- **No silent reward hacking:** Every preset deviation and every file touched outside `src/projects/<Name>/` is exposed independently by the Control Room.
- **Transparent human review without reading 1,000 lines of C#:** Before spending hours of server compute, the engineer visually verifies the generated geometry, boundary zones, parameter extremes, pipeline graph, and plain-language design summary in one structured Pre-Flight screen.

---

## 2. Independent Trust Boundary (Preventing Core Tampering & Gate Weakening)

A critical security/reliability question: *"If core integrity checks live inside the C# FluidForge engine, couldn't an AI agent with repo access edit `Core/` and simultaneously disable the check?"*

**Yes — if checks only live inside `src/FluidForge/`.** Phase 6 therefore uses a **3-Layer Defense-in-Depth Architecture**:

1. **Layer 1 — Independent Verifier in `studio/` (Separate Process & Codebase):**
   - The Control Room backend (`studio/server/`, TypeScript/Node) runs completely outside `src/FluidForge/` and **never trusts self-reported C# integrity flags**.
   - Directly invokes system `git status --porcelain` and `git diff --name-only` against protected paths (`src/FluidForge/**`, `schemas/**`, `scripts/**`, `studio/**`) plus computes SHA-256 checksums of `constraints_lock.json` vs. `effective-config.json`.
   - Displays an unavoidable top-bar **Core Integrity Badge**:
     - **Green (`Core Verified @ <short-sha>`):** zero tracked/untracked modifications outside `src/projects/<Name>/` and all locked preset/constraint hashes match.
     - **Red (`Core Modified — Review Required`):** lists the exact modified file paths outside the project folder and blocks the UI's "Launch Run" button unless explicitly acknowledged/reverted by the human engineer.
2. **Layer 2 — Transparent Preset-Override Diff & Gate Audit:**
   - Whenever a project references a tested preset (e.g., `Internal3D:Turbulent:StandardRans`, `Fem:StaticLinear:Standard`), FluidForge emits both the resolved `effective-config.json` and the preset baseline values (`preset-diff.json`).
   - The Control Room renders a dedicated **Preset & Overrides** panel showing every parameter, with any override from the preset highlighted in amber/red — especially quality gates (`MinLayerCoverage`, `MaxMassBalanceError`, `EndTime`, `ClampExclusionRadiusMm`, `MinUnsteadyIterations`).
3. **Layer 3 — Workspace Write-Boundary Hygiene (Optional OS Lock + Agent Guidelines):**
   - Provide an optional helper script (`scripts/core-lock.ps1` / `scripts/core-lock.sh`) that toggles read-only permissions on `src/FluidForge/` and `studio/` during agent sessions (`chmod -R a-w` / `attrib +R`), plus concise machine-friendly workspace rules (`docs/agent-playbook.md`) explicitly instructing agents to operate strictly inside `src/projects/<Name>/`.

---

## 3. Core Capabilities of the Engineering Control Room (`studio/`)

### 3.1 Project Brief & 1-Click Agent Handover (Zero Built-In LLM)
- Structured **Project Setup Form** where the engineer specifies:
  - Project name & plain-language engineering problem statement (geometry goals, interfaces, keep-outs, manufacturing method),
  - Target physics & workflow intent (e.g., Internal CFD, Vascular 3D, Structural FEM, Coupled CFD+FEM, CFD → Solid → AM-SIMP → Validation FEM),
  - **Tested Preset Selection** (3×3 CFD presets, FEM presets `FastConcept` / `Standard` / `VerificationFine`, Material preset, Optimizer backend),
  - **Explicit Allowed Deviations / Notes from Preset** (documented in the brief so the Control Room distinguishes *approved* overrides from *unapproved* ones!),
  - Target objectives, hard constraints, and compute budget (`MaxIterations`, `VariantsPerIteration`, server target).
- Saving the form writes three deterministic files into `src/projects/<Name>/.control-room/`:
  1. `project_brief.json` — structured machine-readable spec,
  2. `constraints_lock.json` — SHA-256-locked presets, objectives, constraints, and allowed override list,
  3. `AGENT_BRIEF.md` — crisp markdown assignment summarizing the problem, allowed edit directory (`src/projects/<Name>/`), forbidden directories, required verification CLI commands (`--check`, `--smoke-test --render`, `--explain-workflow --format json`), and required `design_summary.md` format.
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
- [ ] **6A.1 — `docs/agent-playbook.md` & `.control-room/` Contract:** Document exact workspace boundaries (`src/projects/<Name>/` only), `AGENT_BRIEF.md` template, `design_summary.md` schema, and `constraints_lock.json` format.
- [ ] **6A.2 — Preset-Override Diff & `diagnose.json` Exporter:** Emit `preset-diff.json` alongside `effective-config.json` and add `--diagnose <Project>` / per-iteration `diagnose.json` generation in `src/FluidForge/Core/Logging/` & `Cli/`.
- [ ] **6A.3 — Deterministic Headless Inspection Renderer (`scripts/visualization/render_inspection_sheet.py`):** Implement `pyvista`/`vtk` 3-view + isometric + cross-section + `BoundaryZones` color overlay + bounding-box dimensions + Min/Nominal/Max parameter-extreme thumbnail strip; wire into `--inspect <Project>` and `--smoke-test --render` (plus lightweight per-variant thumbnail generation during runs).
- [ ] **6A.4 — Lightweight Server Metadata Pull (`scripts/sim.ps1 pull-meta`):** Add a fast sync command pulling only CSV, JSON manifests, `diagnose.json`, `workflow-graph.json`, `workflow-state.json`, and PNG thumbnails from remote Linux servers.

### Phase 6b — Engineering Control Room MVP (`studio/`)
- [ ] **6B.1 — Local Bridge Server & Independent Trust Verifier (`studio/server/`):** Implement Hono/Fastify TypeScript server with independent `git status` / `git diff` Core-Integrity verification, `constraints_lock.json` vs. `effective-config.json` SHA-256 verification, project/run artifact endpoints, `sim.ps1 pull-meta` sync trigger, and run Start/Stop/Resume endpoints.
- [ ] **6B.2 — Project Brief, Presets & 1-Click Agent Handover UI:** Build the setup form, preset picker, allowed-deviation notes, `.control-room/` file writer, and 1-Click "Copy Initial / Refinement Agent Prompt" actions.
- [ ] **6B.3 — Pre-Flight Inspection & Read-Only Pipeline View:** Integrate `@xyflow/react` + `dagre` rendering `workflow-graph.json` with clickable stage/preset/gate detail panels, alongside the `render_inspection_sheet.py` viewer, `design_summary.md` reader, Core Integrity Badge, and Preset-Override Diff table.
- [ ] **6B.4 — Run Monitoring Dashboard:** Build the "Sync from Server" button, Plotly.js Fitness/Pareto/Constraint charts, TanStack Table of all variants with abort/failure KPIs, full resolved Preset/Config viewer, and Stop/Restart/HITL-Approval controls.

### Phase 6c — Optional Extensions (Post-MVP)
- [ ] **6C.1 — Optional Interactive 3D STL Modal:** Lazy-loaded Three.js STL viewer inside the variant detail drawer.
- [ ] **6C.2 — Optional Local MCP Tool Facade (`tools/FluidForge.Mcp/`):** Pure deterministic MCP wrapper exposing `--check`, `--smoke-test --render`, `--explain-workflow`, and `--diagnose` to workspace agents (still zero LLM inside FluidForge).
- [ ] **6C.3 — Optional Read-Only Core Lock Scripts:** `scripts/core-lock.ps1` / `.sh` helper for strict OS-level read-only protection of `src/FluidForge/` during agent editing sessions.

---

## 7. Verification Checklist
- [ ] **Zero LLM Dependency Check:** `src/FluidForge/` and `studio/` have zero LLM SDK dependencies and zero external AI API calls; all physics, rendering, and verification run 100% deterministically offline.
- [ ] **Independent Integrity Test:** Modifying a single line in `src/FluidForge/Core/` triggers a Red Core-Integrity warning in `studio/` even if C# code is not rebuilt or if C# checks were bypassed.
- [ ] **Preset Override Visibility Test:** Overriding any CFD or FEM preset gate (e.g., `MinLayerCoverage` or `ClampExclusionRadiusMm`) surfaces immediately in `preset-diff.json` and the Control Room's amber/red override table.
- [ ] **Pre-Flight Inspection Test:** `--smoke-test --render` produces a clear multi-view Engineering Inspection Sheet with color-coded `BoundaryZones` and parameter-extreme renders on `TwoTierRing` and a Phase 5 FEM project.
- [ ] **End-to-End Agent Handover Dry Run:** Engineer defines brief + presets in Control Room → 1-click prompt handover to external workspace agent → agent creates project inside `src/projects/<Test>/` → Control Room verifies clean core, displays visual pipeline graph + inspection sheet → launches run & syncs plots/table from server.
