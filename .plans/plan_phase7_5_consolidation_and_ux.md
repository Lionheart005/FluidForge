# Phase 7.5 Implementation Plan: Consolidation, Agent Guardrails, Resource Boundaries & Control Room UX

> **Scope:** Post-Phase-7 stabilization and usability milestone preparing `main` as a clean, reliable, externally usable release — consolidating Phase 7 and `SealNoseHeatExchanger` core fixes onto `main`, fixing agent anti-patterns (pseudo-pipelines & shadow solvers), adding user-defined time/RAM/disk boundaries with hard guards, overhauling the Control Room UX (individual zoomable inspection sheets, Brief `i` info popovers, collapsible/resizable workspace, guided workflow, FEM project template), repositioning `README.md`, and adding an optional Docker/DevContainer setup.  
> **Milestone Position:** **Phase 7.5** — executed right after Phase 7 (`feat/phase7-heat-exchanger` + `feat/seal-nose-heat-exchanger` completion) and before Phase 8 ([`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md)).  
> **FEM Improvements (Separate Document):** Detailed FEM & topology optimization work packages (binary outputs/cleanup, native C# AM grower replacing the Python worker, preset/local-sizing overhaul, and standalone FEM-AMR) are tracked in [`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md).

---

## 1. Motivation & Release Goal

Real-world project testing (including starting new projects with external AI coding agents through the Control Room) revealed high-leverage gaps that must be closed before moving on to Phase 8:

1. **Branch & Showcase Consolidation:** Phase 7 (`feat/phase7-heat-exchanger`) and `feat/seal-nose-heat-exchanger` (which also carries core OpenFOAM/CHT, kernel, export, and workflow fixes) must be cleanly reconciled onto `main`, leaving `TwoTierRing` and `SealNoseHeatExchanger` as the two curated public showcase projects and cleaning up obsolete `.plans/` clutter.
2. **Preventing Agent "Pseudo-Pipelines":** Without explicit design-freedom rules and an anti-shadow-solver ban in a root-level `AGENTS.md`, strong coding agents tend to design a single favored shape themselves and write ad-hoc Python mini-solvers to test it, reducing FluidForge to a rubber-stamp loop with almost zero geometric variation.
3. **Hard User-Controlled Resource Boundaries (Time, RAM, Disk):** Users need simple top-level controls in the Brief for total optimization time, available RAM, and maximum disk space — letting the agent allocate stage/solver budgets within those limits while the deterministic core enforces hard stops on capacity breaches.
4. **Control Room Clarity & Onboarding:** Inspection sheets must be individually viewable and zoomable (readable text), every Brief setting/preset needs an inline `i` info popover, structural users need a clean `_TemplateFem` project template, and the Studio layout needs consistent drag-resizing, collapsible panels, and clearer step-by-step workflow guidance.
5. **Clear External Positioning & Frictionless Setup:** `README.md` must establish FluidForge unambiguously as a **100% deterministic, zero-LLM engineering engine** optimally operated via the Control Room and an external coding agent (never "AI slop"), paired with an optional Docker/DevContainer setup.

---

## 2. Work Packages & Detailed Specifications

### WP 7.5.1 — Branch Consolidation, Showcases & `.plans/` Cleanup

**Goal:** Produce a clean, green `main` branch containing all validated Phase 7 and `SealNoseHeatExchanger` core improvements plus the two public showcase projects.

- **Core Integration:**
  - Merge `origin/feat/phase7-heat-exchanger` into an integration branch off `main`.
  - Audit and cherry-pick/merge the general core, kernel, exporter, and workflow commits currently living on `origin/feat/seal-nose-heat-exchanger` (e.g., OpenFOAM/CHT micro-pocket pruning & numerics fixes, hi-res slabbed STL exporter & pinch-edge clamping, streaming watertightness check, O1–O12 open two-fluid field kernel & workflow enhancements), strictly separating problem-independent core code from project-specific code.
- **Public Showcases (`src/projects/`):**
  - Keep `TwoTierRing` and `SealNoseHeatExchanger` as the two public example projects on `main` (explicitly whitelisted in `.gitignore`; remove superseded temporary Phase 7 test showcases once `SealNoseHeatExchanger` covers the heat-exchanger domain).
  - Keep all `_Template*` folders clean, minimal, and read-only.
- **Repository Hygiene (`.plans/`):**
  - After `main` is green and consolidated, remove obsolete/historical plan files and loose scratch notes from Git tracking in `.plans/` so the public repository retains only active roadmaps and current plans.
- **Verification:**
  - `dotnet build FluidForge.sln` and full non-integration test suite (`ArchitectureBoundaryTests`, `PresetAndSchemaTests`, `HandbookCoverageTests`, `studio` Vitest + Playwright e2e) pass cleanly on `main`.

---

### WP 7.5.2 — Root `AGENTS.md` / `CLAUDE.md`, Anti-Self-Design Guardrails & Design Freedom (`1–5`)

**Goal:** Ensure every external coding agent immediately discovers FluidForge's Control Room workflow, builds an expressive design space for FluidForge to explore instead of pre-designing the part itself, and reliably produces all Studio artifacts.

- **Root Agent Discovery (`AGENTS.md` + `CLAUDE.md`):**
  - Create a concise (~60–100 lines), high-signal **`AGENTS.md`** in the repository root (auto-loaded by Codex, Cursor, Antigravity, and other workspace agents) plus a short **`CLAUDE.md`** pointing directly to `AGENTS.md` (single source of truth).
  - Cover in `AGENTS.md`:
    1. Core philosophy: FluidForge finds the design; the agent builds the parametric/generative search space and deterministic physics setup.
    2. Exact paths: `docs/agent-playbook.md`, `src/projects/<Name>/.control-room/AGENT_BRIEF.md`, `attachments/`, `logbook/status.md`, `logbook/entries.jsonl`, and `design_summary.md`.
    3. Strict edit boundaries (`src/projects/<Name>/` only) and mandatory Studio visibility commands (`--check`, `--explain-workflow --format json`, `--smoke-test --render`).
- **Explicit Anti-Self-Design & Anti-Shadow-Solver Policy:**
  - Embed clear, binding rules into `AGENTS.md`, `docs/agent-playbook.md`, `docs/templates/AGENT_BRIEF.template.md`, and `studio/server/src/prompts.ts`:
    - **Role Separation:** The agent is the *search-space & physics-model architect*, **not** the manual part designer. Do not hand-craft a single "optimal" geometry and bolt on cosmetic parameters.
    - **No Shadow Solvers:** Never write custom Python/C# physics solvers or ad-hoc surrogate scripts to pre-screen, evaluate, or select designs outside FluidForge's deterministic solver pipeline (pure geometric sanity checks such as collision/clearance checks are allowed; analytical sizing only when explicitly permitted in the brief).
- **Design Freedom Level (`1–5`) in Brief, Schema & Prompt Handover:**
  - Add `DesignFreedom` (integer `1..5`, **default `5`**) to `ProjectBrief` (`studio/shared/types.ts`), `schemas/project-brief.schema.json`, `BriefView.tsx`, `renderAgentBrief()` (`studio/server/src/brief.ts`), and `docs/templates/AGENT_BRIEF.template.md`:
    - **1 — Sizing only:** Fixed baseline topology/concept; FluidForge only optimizes dimensions and member thicknesses.
    - **2 — Parametric shaping:** Fixed core concept; angles, curves, cross-sections, and relative positions vary freely.
    - **3 — Multi-concept parametric:** Generator exposes multiple structural/shape variants or families so FluidForge can compare distinct concepts.
    - **4 — Generative / topology-open:** Expressive generative kernels (field operators, vascular routing, organic splines, etc.); only interfaces, keep-outs, and manufacturing constraints are fixed.
    - **5 — Maximum exploration *(Default)*:** Maximum geometric and topological freedom across unconventional/combined form families; **only hard constraints, interfaces, keep-outs, and manufacturing limits** may restrict FluidForge. Strongly reinforced in `AGENT_BRIEF.md` so the agent designs code logic that lets FluidForge explore broadly while keeping extreme parameter combinations geometrically valid/watertight (avoiding blind, unmeshable parameter spam).
- **Mechanical Studio Compliance & Pre-Flight Variation Check:**
  - Add a single composite pre-flight CLI command (e.g. `dotnet run --project src/FluidForge -- <Project> --preflight`) that executes `--check`, writes `results/<Project>/workflow-graph.json`, runs `--smoke-test --render`, and checks/reports whether `design_summary.md` and `.control-room/logbook/status.md` exist and are populated.
  - Extend `render_inspection_sheet.py` / `inspection-summary.json` with quantitative **design-space variation metrics** across the Min/Nominal/Max parameter-strip samples (relative spread in volume, surface area, and bounding box, plus watertightness status at parameter extremes) and display a warning badge in `PreFlightView.tsx` if geometric variation is suspiciously small relative to the selected `DesignFreedom` level.

---

### WP 7.5.3 — Individual High-Resolution Inspection Sheets & Zoom/Pan Lightbox

**Goal:** Make Pre-Flight geometry inspection crisp, readable, and effortless to zoom into without squinting at tiny bitmap text.

- **Individual High-Res View Exports (`scripts/visualization/render_inspection_sheet.py`):**
  - Export each orthographic/isometric/cross-section view as its own dedicated high-resolution PNG inside `results/<Project>/inspection/` (e.g. `view_top.png`, `view_front.png`, `view_side.png`, `view_iso.png`, `view_section.png` at ~`1200×900` px) with larger, legible annotations.
  - Export individual per-parameter images (or higher-resolution per-row strips) alongside `parameter-strip.png`.
  - Keep generating the combined `inspection-sheet.png` as a compact single-image summary for export and agent inspection, and record all generated individual view paths in `inspection-summary.json` (backward-compatible).
- **Crisp HTML Info Panel & Interactive Lightbox (`studio/src/views/PreFlightView.tsx`):**
  - Render the geometry summary, boundary-zone color legend, and nominal parameters as native HTML directly from `inspection-summary.json` instead of relying on tiny rendered VTK bitmap text.
  - Add a view switcher / gallery grid for all individual inspection views (plus an "Overview sheet" option) and an interactive **Zoom & Pan Lightbox** (mouse-wheel zoom, click-drag pan, 1:1 / Fit reset, `Escape` / arrow-key navigation between views) for both inspection views and parameter extremes.

---

### WP 7.5.4 — Brief Terminology Clarity, Inline `i` Info Popovers & FEM Project Template (`_TemplateFem`)

**Goal:** Remove code jargon from the Brief form, explain every knob and preset directly where the user needs it, and give structural projects a clean starting template.

- **Clear Engineering Labels in `BriefView.tsx`:**
  - Replace raw enum/internal identifiers in the UI with clear, plain-language engineering labels (e.g. human-readable `Workflow intent` labels instead of `InternalCfd` / `CfdSolidSimpFem`, `Upper limit (≤)` / `Lower limit (≥)` instead of `AtMost` / `AtLeast`, clear descriptions for `Specification change policy`, guided `Target machine` selector for `local` vs. configured SSH alias).
  - Keep all persisted JSON keys in `project_brief.json` and `constraints_lock.json` 100% backward-compatible.
- **Clickable `i` Info Popovers on Every Brief Setting & Preset:**
  - Implement a lightweight reusable `<InfoTip>` component (`studio/src/ui.tsx`): a subtle clickable `i` icon placed directly next to **every setting, input group, and preset selector/option** in `BriefView.tsx` (and `NewProjectPanel.tsx`).
  - Clicking `i` opens a compact anchored popover box with a **short, plain-language explanation** (2–4 concise sentences: what it controls, practical effect/trade-off, and how FluidForge or the agent uses it). Supports click-outside and `Escape` dismissal, keyboard focus, and zero clutter when closed.
  - Maintain all popover texts centrally in a typed dictionary (e.g. `studio/shared/briefHelp.ts`) covering every field and every curated Simulation / FEM / Material / Optimizer preset.
- **Structural FEM Project Template (`_TemplateFem`):**
  - Add `src/projects/_TemplateFem/` as a clean, minimal project scaffolding template using existing FluidForge structural configuration (simple parametric PicoGK solid part with named support/load `BoundaryZoneSpec`s, `project.json`, `simulation.json`, `solvers/fem.json` targeting `Fem:StaticLinear:StandardFine`, and `workflow.json` — zero CFD boilerplate).
  - Register `"Fem"` in `NewProjectCommand.cs`, `scripts/new-project.ps1`, and `studio/shared/templates.ts`, and map `PhysicsIntent: "StructuralFem"` to `"Fem"` (leaving the CFD simulation preset empty by default and pre-selecting `Fem:StaticLinear:StandardFine`). *(Pure project scaffolding; no FEM solver changes.)*

---

### WP 7.5.5 — User-Defined Total Time Budget, RAM & Disk Boundaries + Hard Guards

**Goal:** Let the user declare their available **total time**, **RAM**, and **disk space** directly in the Brief, make the agent responsible for planning within those boundaries, and enforce hard runtime stops if boundaries are exceeded.

- **Total Optimization Time Budget (User-Selected → Agent-Allocated):**
  - Add a user-facing Brief setting: **"Total time available for optimization"** (`Budget.MaxWallTimeHours` in `project_brief.json`, `schemas/project-brief.schema.json`, `AGENT_BRIEF.md`, and `SimulationConfig.MaxWallTimeHours`).
  - **Agent Allocation:** `AGENT_BRIEF.md` and `AGENTS.md` clearly instruct the agent that, based on `MaxWallTimeHours`, **the agent decides how to split the budget across pipeline stages, iteration counts, and per-solver timeouts** (e.g. setting appropriate stage/solver `TimeoutSeconds`).
  - **Consistent Per-Solver Timeouts in Core:** Add configurable `TimeoutSeconds` enforcement to `OpenFoamProcessRunner`, `Su2ProcessRunner`, and `GmshProcessRunner` (closing the existing infinite `WaitForExit()` gap so every solver respects configured timeouts, consistent with existing timeout fields in `FemOptions` and `ExternalOptimizerConfig`).
  - **Hard Wall-Time Guard:** `WorkflowController` tracks elapsed wall time against `MaxWallTimeHours` and stops cleanly (resumable, status clearly recorded in `run-info.json` / `workflow-state.json` / journal) before exceeding the user's total time limit.
- **User-Defined RAM & Disk Limits (`Budget.MaxRamGb`, `Budget.MaxDiskUsageGb`):**
  - Add `MaxRamGb` and `MaxDiskUsageGb` to `ProjectBrief.Budget`, `schemas/project-brief.schema.json`, `AGENT_BRIEF.md`, `SimulationConfig`, and `StorageConfig` (`docs/config-reference.md` + `schemas/simulation.schema.json`).
  - **Agent Responsibility (No Rigid Auto-Janitor Mandate):**
    - `AGENT_BRIEF.md` and `AGENTS.md` state explicitly that **the agent is responsible for staying inside the declared RAM and disk boundaries** (by choosing mesh budgets, parallel core/thread counts, `StorageConfig` compaction/pruning policies, etc.).
    - Whether `ArtifactJanitor` runs automatically or not is **not hardcoded/forced** by this feature — the user or agent remains free to choose whether to enable `ArtifactJanitor` / compaction or keep all artifacts within the budget.
  - **Hard Stop Guards on Capacity Breach:**
    - **Hard Disk Guard (`DiskLimitExceeded`):** Before each new evaluation/stage (and after heavy writes), FluidForge measures the project's run output directory size against `MaxDiskUsageGb` (and checks minimum OS free-space headroom). Exceeding `MaxDiskUsageGb` triggers an immediate **hard stop** (clean, resumable abort before writing further heavy artifacts, clearly surfaced in the journal, `diagnose.json`, and Control Room).
    - **Hard RAM Guard (`RamLimitExceeded`):** Enforce `MaxRamGb` for spawned external solver/optimizer processes:
      - Apply OS-level memory ceilings where supported (Linux cgroups / `systemd-run --scope -p MemoryMax=...` or `RLIMIT` where compatible; Windows Job Object memory limits), **and**
      - Run a lightweight cross-platform process-tree RSS watchdog in Core that polls total memory usage of the active FluidForge + child solver process tree and cleanly terminates the offending solver + stops the run with `RamLimitExceeded` if `MaxRamGb` is exceeded — protecting the user's workstation or server from freezing or abrupt OS OOM kills.
- **Unit Tests:** Deterministic tests covering wall-time cutoff, solver timeout cancellation, disk-limit hard stop (without mutating/forcing janitor settings), and RAM-watchdog breach handling.

---

### WP 7.5.6 — Studio Control Room UI Polish (Drag-Resize, Collapsible Panels & Guided Workflow)

**Goal:** Make the Control Room feel calm, structured, customizable, and immediately understandable from project creation to final results.

- **Consistent Drag-Resizing Across All Split Views:**
  - Extend existing `ResizeHandle` (`studio/src/components/ResizeHandle.tsx`) to all remaining multi-column views (`BriefView.tsx`, `PipelineView.tsx`, `ResultsView.tsx`, and multi-column sections of `ConfigView.tsx`) with `localStorage` persistence and double-click reset.
  - Lower the two-column responsive breakpoint in `PreFlightView.tsx` and `BriefView.tsx` from `1600 px` to `~1200 px` so split resizing works smoothly on standard laptop screens.
- **Collapsible Panels (`studio/src/ui.tsx`):**
  - Extend the shared `Panel` component with optional `collapsible?: boolean`, `defaultOpen?: boolean`, and `storageKey?: string` props (compact chevron toggle in the panel header).
  - Enable collapsing on verbose/secondary sections across views (`AGENT_BRIEF.md` live preview, Attachments, Allowed Deviations, Trust/Integrity details, Preset tables, Parameter Strip, Plot panels) so the workspace stays clean and scannable.
- **Clearer, Guided Workflow Navigation (`studio/src/App.tsx`):**
  - Present the primary steps `1 Brief → 2 Pre-Flight → 3 Pipeline → 4 Run → 5 Results` as a clear sequential workflow in the sidebar with compact per-step status indicators (complete / ready / needs attention / blocked), visually separating `Config` below as reference/diagnostics.
  - Land new or unrun projects on `Brief` (or `Pre-Flight` once signed off) instead of an empty `Run` view, and show a concise contextual *"Next step"* bar/hint guiding the user smoothly through the workflow.

---

### WP 7.5.7 — README Repositioning, Documentation Polish & PicoGK Window Note

**Goal:** Present FluidForge accurately to external engineers and contributors: strictly deterministic physics core, cleanly driven via the Control Room + external AI coding agent — never looking like "AI slop".

- **Reposition Root `README.md`:**
  - State clearly up front that FluidForge is a **100% deterministic, zero-LLM computational engineering engine** (deterministic geometry, meshing, CFD/FEM, optimization, and literature-verified gates), designed to be operated cleanly via the **Engineering Control Room (`studio/`) and an external AI coding agent** (1-click system prompt handover + independent verification).
  - Reorder **Usage** so the **Control Room + External Agent** workflow is presented first as the primary workflow (matching how FluidForge is actually used today), with **Manual CLI Usage** immediately following as the expert/CI path.
  - Update the Showcase section to present both **`TwoTierRing`** and **`SealNoseHeatExchanger`** once WP 7.5.1 lands.
- **PicoGK Viewer Window Note:**
  - Document clearly in `README.md`, `docs/creating-a-project.md`, and the Control Room run-launch hint that **PicoGK briefly opening and closing a 3D viewer window during geometry generation is normal desktop behavior** (`PicoGkKernel` invokes `Library.Go(..., bEndAppWithTask: true)`; headless Linux servers use `xvfb-run`).
- **Dated AI Model Capability Recommendation:**
  - Document recommended external agent capabilities in `README.md` and `docs/control-room.md`: explain the required profile (frontier coding model with strong 3D/mathematical reasoning and strict tool/instruction discipline) and include a clearly dated benchmark orientation (e.g., *Artificial Analysis Intelligence Index ≥ 50, as of late 2026*).

---

### WP 7.5.8 — Optional Docker / DevContainer Setup

**Goal:** Provide a one-command reproducible local/workstation setup without compromising FluidForge's native rootless server deployment.

- **Reproducible Container Setup (`docker/` + `.devcontainer/`):**
  - Add a modular `Dockerfile` + `docker-compose.yml` + `.devcontainer/devcontainer.json` packaging the deterministic toolchain (.NET 9 SDK, PicoGK native runtime + Mesa/Xvfb, OpenFOAM, Gmsh, CalculiX, `opt-py` Python environment; optional SU2 build profile) and an optional `studio` service.
  - Keep container entrypoints non-root and **Apptainer/Singularity-compatible** for university HPC clusters.
  - Preserve native `src/FluidForge/setup_server.sh` permanently as a first-class option (Docker remains strictly optional).
- **Hardened Agent Trust Boundary (Optional Mode):**
  - Document a compose/container profile that mounts `src/FluidForge/`, `schemas/`, `scripts/`, `studio/`, and `results/` **read-only** inside the agent workspace container, turning the Control Room's tamper-evident checks into a hard filesystem boundary when desired.

---

### WP 7.5.9 — FEM Improvements (Tracked Separately)

- FEM & topology optimization improvements are specified in **[`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md)** (compressed binary outputs & cleanup, native C# AM grower replacing the Python worker, preset & local-sizing overhaul, and standalone FEM-AMR).

---

## 3. Recommended Execution Order

1. **WP 7.5.1** — Branch consolidation (`phase7` + `seal-nose` core fixes → `main`), showcase cleanup (`TwoTierRing`, `SealNoseHeatExchanger`).
2. **WP 7.5.2** — Root `AGENTS.md` / `CLAUDE.md`, anti-self-design & anti-shadow-solver rules, `DesignFreedom` (`1–5`), `--preflight` command & variation check.
3. **WP 7.5.5** — Total time budget (`MaxWallTimeHours`), solver timeouts, RAM & disk limits (`MaxRamGb`, `MaxDiskUsageGb`) with hard stop guards.
4. **WP 7.5.3 + WP 7.5.4 + WP 7.5.6** — Control Room UX overhaul (individual zoomable inspection sheets, Brief terminology + `i` popovers, `_TemplateFem`, drag-resize, collapsible panels, guided workflow).
5. **WP 7.5.7 + WP 7.5.8** — `README.md` repositioning, PicoGK note, dated model recommendation, `.plans/` cleanup, optional Docker/DevContainer setup.
6. **WP 7.5.9** — Execute FEM & topology optimization plan ([`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md): binary outputs/cleanup, native C# grower, preset/local-sizing overhaul, and independent FEM-AMR).

---

## 4. Verification Checklist

- [ ] `main` builds cleanly and passes all unit, architecture, schema, handbook, and Studio (Vitest + Playwright) tests with `TwoTierRing` and `SealNoseHeatExchanger` present as public showcases.
- [ ] `AGENTS.md` and `CLAUDE.md` exist in the repository root; `AGENT_BRIEF.md` and handover prompts reflect `DesignFreedom` (`1–5`), anti-self-design/anti-shadow-solver rules, and user-defined time/RAM/disk budgets.
- [ ] `--preflight` / `--smoke-test --render` exports individual high-res views and variation metrics; `PreFlightView` renders crisp HTML metadata + zoom/pan lightbox.
- [ ] Every Brief setting and preset in `BriefView` has a working, accessible clickable `i` info popover; `_TemplateFem` creates and passes `--check` cleanly.
- [ ] OpenFOAM, SU2, and CFD-Gmsh process runners obey configured `TimeoutSeconds`; `MaxWallTimeHours`, `MaxDiskUsageGb`, and `MaxRamGb` trigger clean hard stops when breached without forcing a hardcoded janitor mode.
- [ ] All Studio split views support drag-resizing and collapsible `Panel`s; navigation reflects clear workflow status and defaults new projects to `Brief`.
- [ ] `README.md` presents FluidForge as a strictly deterministic engine with Control Room + external agent as the primary workflow, documents the PicoGK window behavior and dated model recommendation, and includes Docker/DevContainer quickstart instructions.
- [ ] Obsolete plans are cleaned out of `.plans/` in Git, and all schemas + `docs/config-reference.md` pass `HandbookCoverageTests` and `PresetAndSchemaTests`.
