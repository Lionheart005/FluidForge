# [Archived / Superseded] Autonomous Outer-Loop LLM Code Evolution

> **Archived (2026-12-19) — Superseded by Phase 6 Control Room & Agent Harness:**  
> This concept plan is **no longer pursued as a separate Phase 8**. FluidForge's real-world workflow is already built around working directly with external workspace AI coding agents (Claude Code, Codex, Cursor, Antigravity, …) via the **Phase 6 Engineering Control Room & Agent Harness** (merged to `main` in PR #6, `5c428f1`): `AGENT_BRIEF.md`, `constraints_lock.json`, `SpecVersion` + Change Cards, `diagnose.json`, deterministic Engineering Inspection Sheets (`render_inspection_sheet.py`), `docs/agent-playbook.md`, and the optional MCP facade (`tools/FluidForge.Mcp/`).  
> External agents already steer, diagnose, and iteratively evolve project geometry, topology, and simulation configs directly inside `src/projects/<Name>/` under FluidForge's deterministic verification gates. Building a separate autonomous LLM outer-loop evolution engine is therefore obsolete.  
> **New long-term direction:** See [`../LONG_TERM_OUTLOOK.md`](../LONG_TERM_OUTLOOK.md) and [`../ROADMAP.md`](../ROADMAP.md).

---

## Original Concept (Preserved for Historical Reference)

> *(Original header from before retirement:)*  
> **Status:** High-level architectural concept — previously scheduled as Phase 8 (Optional Evolution Layer).
> **Core Principle Preserved:** Even when optional outer-loop code evolution is enabled, **FluidForge's core engine (`src/FluidForge/`) remains 100% LLM-free and deterministic**. The evolutionary orchestrator lives strictly as an **external outer wrapper** that proposes candidate C# generators inside isolated `src/projects/<Name>_E{k}/` folders and submits them to FluidForge's independent verification harness and Control Room for human-visible auditing.

---

## 1. Vision & Core Principle

FluidForge brings together two complementary ideas: deterministic *Computational Engineering Models* (C# geometry generators built on `PicoGK` + `ShapeKernel`, inspired by LEAP 71 / Noyron) and evolutionary code generation (inspired by AlphaEvolve / OpenEvolve).

- **Why standalone LLM-CFD agents struggle:** Existing LLM-CFD agents frequently hit a *reliability gap* — they produce runnable simulations that are physically invalid or exploit loopholes in the objective function (*reward hacking*).
- **FluidForge's advantage:** FluidForge provides a **strict, deterministic, physically verified evaluation and optimization harness** plus Phase 6's **independent Engineering Control Room**. Phase 8 optionally automates the outer topology-mutation loop on top of that exact same harness (going from human-prompted workspace agents in Phase 6 to multi-generation evolutionary archives):

```text
  Human Engineer (design brief, immutable objectives & constraints, approval)
       │
       ▼
  ┌─────────────────────────────────────────────────────────────────────┐
  │ Outer Loop (LLM Agent / OpenEvolve-style Code Evolution)            │
  │ • Reads current generator code + structured physics diagnostics     │
  │ • Modifies STRUCTURE / TOPOLOGY in the ShapeKernel/PicoGK generator │
  │   (e.g., new channel branching, guide vanes, cross-section laws)    │
  └──────────────────────────────┬──────────────────────────────────────┘
                                 ▼
  ┌─────────────────────────────────────────────────────────────────────┐
  │ Hard Deterministic Verification Gates (FluidForge Core)             │
  │  Gate 1: dotnet build & unit tests                                  │
  │  Gate 2: --smoke-test (watertightness, patches, wall thickness,     │
  │          every parameter has measurable geometric effect)           │
  │  Gate 3: SHA-256 fingerprint check (objectives & constraints        │
  │          unchanged -> prevents reward hacking)                      │
  └──────────────────────────────┬──────────────────────────────────────┘
                                 ▼
  ┌─────────────────────────────────────────────────────────────────────┐
  │ Inner Loop (FluidForge: Bayes / BoTorch / OpenFOAM / SU2)           │
  │ • Optimizes NUMERICAL parameters of the candidate topology          │
  │ • Verifies with checkMesh / mass balance / y+ / GCI / Bouncer       │
  │ • Exports structured physics diagnostics back to the outer LLM      │
  └─────────────────────────────────────────────────────────────────────┘
```

### Clear Division of Labor

| Responsibility | Owner | Rationale |
| :--- | :--- | :--- |
| **Invent & refactor topology / generator code** | **LLM Agent** | Expressing new geometric concepts (ribs, branching rules, cross-section laws) — where fixed parameterizations hit their ceiling. |
| **Tune continuous/discrete numerical parameters** | **Bayes / BoTorch / pymoo** | Faster, reproducible, uncertainty-aware, and Pareto-capable — far more sample-efficient than asking an LLM to tweak numbers. |
| **Compute & verify physics** | **OpenFOAM / SU2 + Verification Harness** | The LLM never *guesses* physics; it reacts to measured physical bottlenecks and constraint margins. |
| **Define objectives, constraints & final approval** | **Human Engineer** | Fingerprint-locked objectives and constraints prevent reward hacking. |

---

## 2. Foundations Built in Phases 4.7–6

By the time Phase 8 begins, the heavy lifting is already in place from earlier phases:
1. **Deterministic CLI & Optional MCP Tool Surface (Phases 4.7 & 6):**
   - `--check <Project>`, `--explain-workflow <Project> --format json`, `--smoke-test --render <Project>`, `--eval-once <Project>`, `--run <Project>`, `--diagnose <Project>`, `--print-config <Project>`.
2. **Structured Physics Diagnostics & Pre-Flight Visual Inspection (Phase 6):**
   - `diagnose.json` (loss breakdowns, constraint margins, failure-stage/abort breakdown, ARD parameter importance, boundary hits, Pareto hypervolume delta),
   - `render_inspection_sheet.py` (deterministic 3-view + cross-section + `BoundaryZones` PNGs — enabling multimodal vision feedback as well as human review!).
3. **Independent Trust-Boundary Integrity & Preset-Diff Verification (Phase 6):**
   - `studio/` independently checks `git status` on `src/FluidForge/**` and verifies `constraints_lock.json` vs. `effective-config.json` SHA-256 hashes — closing the reward-hacking loophole even against autonomous outer loops!
4. **Isolated Generation Project Folders (`<Project>_E01`, `_E02`, ...):**
   - Each evolved design generation is materialized as a standalone, `dotnet build`-verified project directory inside `src/projects/` (avoiding unsafe runtime Roslyn compilation).

---

## 3. High-Level Work Packages (Phase 8 — Optional)

- [ ] **8.1 — Human-in-the-Loop Multi-Generation Orchestrator (External Wrapper):** Clone the best project generation to `<Name>_E{k+1}`, restrict edits strictly to `src/projects/<Name>_E{k+1}/`, enforce Gates 1–3 + Phase 6's independent Core-Integrity & Preset-Diff check, display the Control Room Inspection Sheet + diff for human sign-off, and launch a budgeted inner optimization run.
- [ ] **8.2 — Optional Evolutionary Archive Integration (`OpenEvolve` / MAP-Elites):** Connect an island/archive evolutionary search across multiple competing design families (e.g., vascular trees vs. organic fin topologies), tracked live in the Control Room.
- [ ] **8.3 — Multimodal Visual Feedback Experiment:** Pass Phase 6's deterministic Engineering Inspection Sheets and ParaView pressure/stress/temperature cross-sections to vision-capable outer LLMs and measure topology proposal quality vs. text-only `diagnose.json`.
- [ ] **8.4 — Controlled Benchmark Study:** Fair equal-budget comparison across:
  1. Hand-designed baseline geometry,
  2. Parametric optimization (fixed topology),
  3. Agent-assisted / LLM-evolved topology + parametric optimization — ideally validated with 3D printing and physical flow/thermal/structural measurements.

---

## 4. Open Research Questions

- Which engineering component classes show the largest measurable performance gap between fixed parametric optimization and open-ended topology code evolution?
- Which LLM backends (cloud APIs vs. local open-weights coding models vs. agentic IDE workflows) produce the most reliable `ShapeKernel` / `PicoGK` C# generators?
- How much does multimodal visual feedback (automated ParaView cross-sections and pressure-loss heatmaps passed to a vision-capable LLM) improve topology proposals?

---

## 5. Contributor Entry Points (Where to Start)

If you want to prototype diagnostics export, MCP integration, or the outer evolution loop, start here:

- [`src/FluidForge/Cli/`](../../src/FluidForge/Cli) — CLI command handlers (`--run`, `--smoke-test`, `--eval-once`, `--print-config`) where `--diagnose` or machine-readable JSON output can be added.
- [`src/FluidForge/Core/Pipeline/WorkflowController.cs`](../../src/FluidForge/Core/Pipeline/WorkflowController.cs) — Main optimization orchestration loop (inner loop) that produces `ModelRecord` histories, Pareto fronts, and run summaries.
- [`src/FluidForge/Core/Configuration/ConfigFingerprint.cs`](../../src/FluidForge/Core/Configuration/ConfigFingerprint.cs) — SHA-256 configuration fingerprinting mechanism that can be extended to enforce Gate 3 (immutable objectives & constraints).
- [`src/FluidForge/Core/Logging/OutputConventions.cs`](../../src/FluidForge/Core/Logging/OutputConventions.cs) — Standardized output directory layout, CSV/JSON artifact naming, and run-summary locations.
