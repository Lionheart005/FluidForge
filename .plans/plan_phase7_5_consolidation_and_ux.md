# Phase 7.5 Implementation Plan: Consolidation, Agent Guardrails, Resource Boundaries & Control Room UX

> **Scope:** Post-Phase-7 core consolidation, agent guardrails, resource boundaries, and Control Room UX milestone — integrating Phase 7 and `SealNoseHeatExchanger` core fixes, fixing agent anti-patterns (pseudo-pipelines & shadow solvers), adding user-defined time/RAM/disk boundaries with hard guards, and overhauling the Control Room UX (individual zoomable inspection sheets, Brief `i` info popovers, collapsible/resizable workspace, guided workflow, `_TemplateFem`).  
> **Milestone Position:** **Phase 7.5** — executed right after Phase 7 (`feat/phase7-heat-exchanger` + `feat/seal-nose-heat-exchanger` completion), followed by **Phase 7.6** (building & running the FEM / C# topology-optimizer showcase project), **Phase 7.7** (clean `main` release combining all three showcases, README/docs repositioning & `.plans/` cleanup), and **Phase 8** ([`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md), which also absorbs the optional Docker/DevContainer setup).  
> **FEM Improvements (Separate Document):** Detailed FEM & topology optimization work packages (binary outputs/cleanup, native C# AM grower replacing the Python worker, preset/local-sizing overhaul, and standalone FEM-AMR) are tracked in [`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md).

---

## 1. Motivation & Release Goal

Real-world project testing (including starting new projects with external AI coding agents through the Control Room) revealed high-leverage gaps that must be closed before moving on to Phase 8:

1. **Core Branch Integration:** Phase 7 (`feat/phase7-heat-exchanger`) and `feat/seal-nose-heat-exchanger` (which also carries core OpenFOAM/CHT, kernel, export, and workflow fixes) must be cleanly reconciled into a single verified core codebase so Phase 7.5 and Phase 7.6 build on one unified foundation (final 3-showcase assembly on `main`, README repositioning, and `.plans/` cleanup follow in **Phase 7.7**).
2. **Preventing Agent "Pseudo-Pipelines":** Without explicit design-freedom rules and an anti-shadow-solver ban in a root-level `AGENTS.md`, strong coding agents tend to design a single favored shape themselves and write ad-hoc Python mini-solvers to test it, reducing FluidForge to a rubber-stamp loop with almost zero geometric variation.
3. **Hard User-Controlled Resource Boundaries (Time, RAM, Disk):** Users need simple top-level controls in the Brief for total optimization time, available RAM, and maximum disk space — letting the agent allocate stage/solver budgets within those limits while the deterministic core enforces hard stops on capacity breaches.
4. **Control Room Clarity & Onboarding:** Inspection sheets must be individually viewable and zoomable (readable text), every Brief setting/preset needs an inline `i` info popover, structural users need a clean `_TemplateFem` project template, and the Studio layout needs consistent drag-resizing, collapsible panels, and clearer step-by-step workflow guidance.
5. **Follow-On Milestones (7.6, 7.7 & 8):** Immediately after Phase 7.5 (including the new native C# grower), **Phase 7.6** builds and computes a structural FEM + topology-optimizer showcase project, **Phase 7.7** cleanly merges all three showcases (`TwoTierRing` flagship + `SealNoseHeatExchanger` + FEM Grower) onto `main` with repositioned READMEs and cleaned `.plans/`, and **Phase 8** delivers optional Docker/DevContainer setup alongside modern-solver Core foundations.

---

## 2. Work Packages & Detailed Specifications

### WP 7.5.1 — Core Branch Consolidation (`phase7` + `seal-nose` Core Fixes)

**Goal:** Produce a clean, unified core codebase containing all validated Phase 7 and `SealNoseHeatExchanger` core improvements before implementing Phase 7.5 features and the Phase 7.6 FEM/grower showcase.

- **Core Integration:**
  - Merge `origin/feat/phase7-heat-exchanger` into an integration branch off `main`.
  - Audit and cherry-pick/merge the general core, kernel, exporter, and workflow commits currently living on `origin/feat/seal-nose-heat-exchanger` (e.g., OpenFOAM/CHT micro-pocket pruning & numerics fixes, hi-res slabbed STL exporter & pinch-edge clamping, streaming watertightness check, O1–O12 open two-fluid field kernel & workflow enhancements), strictly separating problem-independent core code from project-specific code.
  - Keep all `_Template*` folders clean, minimal, and read-only.
- **Verification:**
  - `dotnet build FluidForge.sln` and full non-integration test suite (`ArchitectureBoundaryTests`, `PresetAndSchemaTests`, `HandbookCoverageTests`, `studio` Vitest + Playwright e2e) pass cleanly.
- *(Note: Final public assembly of all three showcase projects — `TwoTierRing`, `SealNoseHeatExchanger`, and the Phase 7.6 FEM/Grower showcase — plus README polish and `.plans/` cleanup happen in **Phase 7.7**.)*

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
  - Add `DesignFreedom` (integer `1..5`, **default `4`**) to `ProjectBrief` (`studio/shared/types.ts`), `schemas/project-brief.schema.json`, `BriefView.tsx`, `renderAgentBrief()` (`studio/server/src/brief.ts`), and `docs/templates/AGENT_BRIEF.template.md`:
    - **1 — Sizing only:** Fixed baseline topology/concept; FluidForge only optimizes dimensions and member thicknesses.
    - **2 — Parametric shaping:** Fixed core concept; angles, curves, cross-sections, and relative positions vary freely.
    - **3 — Multi-concept parametric:** Generator exposes multiple structural/shape variants or families so FluidForge can compare distinct concepts.
    - **4 — Open exploration *(Default)*:** Broad geometric and topological freedom across any technically or organically suitable form family (or combination of families); **only hard constraints, interfaces, keep-outs, and manufacturing limits** may restrict FluidForge. Strongly reinforced in `AGENT_BRIEF.md` so the agent designs code logic that lets FluidForge explore broadly while keeping extreme parameter combinations geometrically valid/watertight (avoiding blind, unmeshable parameter spam).
    - **5 — Wild exploration:** Radical, maximally open search space pushing beyond safe conventional bounds (unconventional or combined form families, higher degrees of freedom, aggressive parameter ranges) where **many variants may fail** (non-watertight, self-intersecting, unmeshable, or infeasible) and are filtered out by FluidForge's untouched deterministic gates — only nominal must pass the smoke test.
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

### WP 7.5.4 — Brief Terminology Clarity, Inline `i` Info Popovers, Optional Printer Section & FEM Project Template (`_TemplateFem`)

**Goal:** Remove code jargon from the Brief form, explain every knob and preset directly where the user needs it, let users pick printer settings when they want to print a concrete part, and give structural projects a clean starting template.

- **Clear Engineering Labels in `BriefView.tsx`:**
  - Replace raw enum/internal identifiers in the UI with clear, plain-language engineering labels (e.g. human-readable `Workflow intent` labels instead of `InternalCfd` / `CfdSolidSimpFem`, `Upper limit (≤)` / `Lower limit (≥)` instead of `AtMost` / `AtLeast`, clear descriptions for `Specification change policy`, guided `Target machine` selector for `local` vs. configured SSH alias).
  - Keep all persisted JSON keys in `project_brief.json` and `constraints_lock.json` 100% backward-compatible.
- **Clickable `i` Info Popovers on Every Brief Setting & Preset:**
  - Implement a lightweight reusable `<InfoTip>` component (`studio/src/ui.tsx`): a subtle clickable `i` icon placed directly next to **every setting, input group, and preset selector/option** in `BriefView.tsx` (and `NewProjectPanel.tsx`).
  - Clicking `i` opens a compact anchored popover box with a **short, plain-language explanation** (2–4 concise sentences: what it controls, practical effect/trade-off, and how FluidForge or the agent uses it). Supports click-outside and `Escape` dismissal, keyboard focus, and zero clutter when closed.
  - Maintain all popover texts centrally in a typed dictionary (e.g. `studio/shared/briefHelp.ts`) covering every field and every curated Simulation / FEM / Material / Optimizer preset.
- **Optional "Printer" Section (default: printer-independent):**
  - Add a collapsible, optional section to `BriefView.tsx` so that users who want to print a concrete part can pick their printer settings instead of describing them in the problem statement. Parts can still be designed without any printer; then the section stays closed.

    | Field | Effect |
    |---|---|
    | Printing process (FDM, metal LPBF) | Sets bridge length and minimum-thickness rule of the grower |
    | Nozzle diameter and line width | Determines the minimum member size |
    | Minimum thickness *(optional)* | Overrides the derived value, also without a printer |
    | Print bed / build volume X × Y × Z | Information for the agent plus a notice in Pre-Flight, never a limit |
    | Build direction | Passed on to grower and FEM; default Z |
    | Material | The existing `Presets.Material` field; not duplicated, only checked for a plausible process |

  - **Presets:** a small typed catalog of common printers plus "Own printer", which the user can save locally and reuse. Selecting a preset **copies the values into the brief**, so later preset changes never alter an existing project. Do not commit personal printer entries to the repository.
  - **Data model:** optional `Printer` object in `ProjectBrief` (`studio/shared/types.ts`), `schemas/project-brief.schema.json`, `renderAgentBrief()` and `docs/templates/AGENT_BRIEF.template.md`. Briefs without it stay valid. `ManufacturingMethod` remains as free text for everything else.
  - **How values reach FluidForge:** the agent writes process, line width, minimum thickness and build direction into the topology step of `workflow.json`. Pre-Flight shows a notice if they differ from the brief. The rules derived from them are defined in [`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md), WP 7.5-FEM.2 section E.
  - **Not in the Brief:** voxel resolutions (grower and PicoGK) are general FluidForge settings that the agent decides from the requirements in the Brief. Do not add them to the Brief form or the printer section.
  - **Build volume is never a hard limit in FluidForge.** If the bounding box (`BoundingBoxMm` in `inspection-summary.json`) exceeds it, `PreFlightView.tsx` shows a yellow notice and nothing else.
  - **Parts larger than the printer:** splitting is a design decision of the user and the agent. FluidForge handles every piece as an independent part with its own run. Add two rules to `AGENT_BRIEF.md` and `AGENTS.md`:
    - Decide early whether and where to split, and treat the joint faces as fixed interfaces of each piece.
    - Apply the forces acting at the joint as loads to **each** piece. Otherwise every piece passes on its own while the assembly fails. FluidForge does not verify the joint itself (glue, screws, plug connections); the print sheet states this.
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

### WP 7.5.7 — FEM & Topology Optimization Track (Tracked Separately)

- FEM & topology optimization improvements are specified in **[`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md)** (compressed binary outputs & cleanup, native C# AM grower replacing the Python worker, preset & local-sizing overhaul, and standalone FEM-AMR).

---

### Deferred / Follow-On Milestones (Out of Phase 7.5 Scope)

- **Phase 7.6 — Structural FEM & C# Topology-Optimizer Showcase Project:** Build and compute a third public example demonstrating FluidForge's structural FEM and native C# AM grower capabilities (lean, inspirational showcase alongside `SealNoseHeatExchanger`; see [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md#26-structural-fem--c-topology-optimizer-showcase-phase-76)).
- **Phase 7.7 — Clean `main` Release, Three Showcases, README Repositioning & `.plans/` Cleanup:** Combine all three showcases (`TwoTierRing` flagship + `SealNoseHeatExchanger` + FEM Grower) cleanly on `main`, reposition `README.md` (100% deterministic zero-LLM engine, Control Room + agent primary workflow, PicoGK viewer-window note, dated model capability recommendation ≥ 50 Artificial Analysis Intelligence Index as of late 2026), polish all project/docs READMEs, and clean obsolete plans out of `.plans/` (see [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md#27-clean-main-release-three-showcases-readmes--plans-cleanup-phase-77)).
- **Phase 8 — Optional Docker / DevContainer Setup:** Deferred from Phase 7.5 back to **Phase 8 (`WP 8.4`)** in [`LONG_TERM_OUTLOOK.md`](LONG_TERM_OUTLOOK.md) alongside worker-specific Docker/Apptainer container isolation.

---

## 3. Recommended Execution Order

1. **WP 7.5.1** — Core branch consolidation (`phase7` + `seal-nose` core fixes).
2. **WP 7.5.2** — Root `AGENTS.md` / `CLAUDE.md`, anti-self-design & anti-shadow-solver rules, `DesignFreedom` (`1–5`), `--preflight` command & variation check.
3. **WP 7.5.5** — Total time budget (`MaxWallTimeHours`), solver timeouts, RAM & disk limits (`MaxRamGb`, `MaxDiskUsageGb`) with hard stop guards.
4. **WP 7.5.3 + WP 7.5.4 + WP 7.5.6** — Control Room UX overhaul (individual zoomable inspection sheets, Brief terminology + `i` popovers, optional printer section, `_TemplateFem`, drag-resize, collapsible panels, guided workflow).
5. **WP 7.5.7** — Execute FEM & topology optimization plan ([`plan_phase7_5_fem_improvements.md`](plan_phase7_5_fem_improvements.md): binary outputs/cleanup, native C# grower, preset/local-sizing overhaul, and independent FEM-AMR).
6. **Then proceed to Phase 7.6** (FEM/Grower showcase project) and **Phase 7.7** (clean `main` release, README repositioning & `.plans/` cleanup).

---

## 4. Verification Checklist

- [x] Unified core (`phase7` + `seal-nose` core fixes) builds cleanly and passes all unit, architecture, schema, handbook, and Studio (Vitest + Playwright) tests. *(Verified on `feat/phase7-5-consolidation`: `dotnet test` 2129/2129 non-integration + PicoGK, `Vitest` 124/124, `Playwright` 33/33.)*
- [x] `AGENTS.md` and `CLAUDE.md` exist in the repository root; `AGENT_BRIEF.md` and handover prompts reflect `DesignFreedom` (`1–5`), anti-self-design/anti-shadow-solver rules, and user-defined time/RAM/disk budgets. *(`c3ae44b`, `062cb1e`)*
- [x] `--preflight` / `--smoke-test --render` exports individual high-res views and variation metrics; `PreFlightView` renders crisp HTML metadata + zoom/pan lightbox. *(`c3ae44b`, `7d50c0b`, `7b7bd7d` — Live-PyVista verified 1200×900 / 1650×500)*
- [x] Every Brief setting and preset in `BriefView` has a working, accessible clickable `i` info popover; `_TemplateFem` creates and passes `--check` cleanly. *(`5575422`)*
- [x] The optional Brief printer section works with presets and saved own printers; briefs without it stay valid and printer-independent; a part larger than the build volume only triggers a Pre-Flight notice. *(`5575422`, `7b7bd7d`)*
- [x] OpenFOAM, SU2, and CFD-Gmsh process runners obey configured `TimeoutSeconds`; `MaxWallTimeHours`, `MaxDiskUsageGb`, and `MaxRamGb` trigger clean hard stops when breached without forcing a hardcoded janitor mode. *(`062cb1e`, `30e2ee6` — Linux `Pss` via `smaps_rollup` + `VmRSS` fallback, resume-safe `ConfigFingerprint`)*
- [x] All Studio split views support drag-resizing and collapsible `Panel`s; navigation reflects clear workflow status and defaults new projects to `Brief`. *(`95ae6cd`, `b8366c5` — 1200px breakpoint across all 5 split views)*
- [x] All schemas + `docs/config-reference.md` pass `HandbookCoverageTests` and `PresetAndSchemaTests`. *(Verified in full 2,260/2,260 `.NET` suite)*
- [x] **WP 7.5.7 — FEM & Topology Optimization Track** (`WP 7.5-FEM.1–FEM.4` Stage A `GmshPos` complete & Peer-Reviewer `APPROVE`; `TwoTierRing` excluded from re-run and Stage B `Mmg3d` deferred per user decision; see [`plan_phase7_5_fem_execution.md`](plan_phase7_5_fem_execution.md)).
