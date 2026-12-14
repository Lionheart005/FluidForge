# Phase 6 (Vision & Architecture Concept): LLM-Driven Topology & Code Evolution

> **Status:** High-level architectural concept — scheduled as **Phase 6** (after Phase 4.7 Modular Workflow Pipeline and Phase 5 Structural FEM & Overhang-Free Topology Optimization so the full multi-physics foundation is complete before attaching the outer LLM frame; filename preserved for stable links).  
> **Architectural readiness:** The core verification primitives (CLI commands, `--smoke-test`, `--check`, Ask/Tell optimizer protocol, structured diagnostics, `CandidateCollection` workflow manifests, and configuration fingerprinting) allow Phase 6 to attach cleanly as an outer harness without rewriting the core engine.

---

## 1. Vision & Core Principle

FluidForge brings together two complementary ideas: deterministic *Computational Engineering Models* (C# geometry generators built on `PicoGK` + `ShapeKernel`, inspired by LEAP 71 / Noyron) and evolutionary code generation (inspired by AlphaEvolve / OpenEvolve).

- **Why standalone LLM-CFD agents struggle:** Existing LLM-CFD agents frequently hit a *reliability gap* — they produce runnable simulations that are physically invalid or exploit loopholes in the objective function (*reward hacking*).
- **FluidForge's advantage:** FluidForge provides a **strict, deterministic, physically verified evaluation and optimization harness**. Phase 5 places a tightly constrained **outer LLM code-evolution loop** on top of that harness:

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

## 2. Foundations Already in Place

1. **Machine-Friendly CLI Surface (ready to wrap as an MCP server):**
   - `--smoke-test <Project>` (Gate 2: verifies geometry watertightness, boundary patches, and parameter sensitivity in seconds)
   - `--eval-once <Project>` (evaluates a single specified parameter vector)
   - `--run <Project>` / `--print-config <Project>` (reproducible execution and resolved configuration export)
2. **Structured Physics Diagnostics ("Physics-Informed Feedback"):**
   - Rather than returning a single opaque scalar fitness, FluidForge can export compact machine-readable diagnostics (`diagnose.json`) containing:
     - pressure vs. viscous loss breakdown (`CD_p` vs. `CD_v`, or per-zone pressure drop),
     - constraint margins and failure causes (where volume, wall thickness, layer coverage, or mass balance fails),
     - ARD parameter importance (identifying dead parameters that can be removed),
     - boundary hits (parameters pinned against design-space bounds),
     - Pareto hypervolume progress relative to the previous generation (`<Project>_E01` vs. `<Project>_E02`).
3. **Isolated Generation Project Folders (`<Project>_E01`, `_E02`, ...):**
   - Each evolved design generation is materialized as a standalone, `dotnet build`-verified project directory (avoiding unsafe runtime Roslyn compilation), complete with a source snapshot and an immutable hash over the evaluation and constraint files.

---

## 3. High-Level Work Packages

- [ ] **5.1 — Machine-Readable Diagnostics & MCP/CLI Facade:** Expose a standardized `diagnose.json` summary per run and an optional lightweight MCP server wrapper around the FluidForge CLI.
- [ ] **5.2 — Hash-Verification Gate & Human-in-the-Loop Evolution Orchestrator:** Clone the best project generation to `<Name>_E{k+1}`, restrict LLM edits to the `ShapeKernel`/`PicoGK` geometry generator and parameter definitions, enforce Gates 1–3, present a diff for human approval, and launch a budgeted inner optimization run.
- [ ] **5.3 — Optional Evolutionary Archive Integration (`OpenEvolve` / MAP-Elites):** If the semi-automated loop produces strong topological leaps, connect an island/archive evolutionary search across multiple design families.
- [ ] **5.4 — Controlled Benchmark Study:** Fair equal-budget comparison across:
  1. Hand-designed baseline geometry,
  2. Parametric optimization (fixed topology),
  3. LLM code evolution + parametric optimization (free topology) — ideally validated with 3D printing and physical flow measurements.
- [ ] **5.5 — Optional Containerized Toolchain (Docker / Apptainer):** Reproducible toolchain images (`base` / `full`) complementing `setup_server.sh` — see [`phase5_docker_container.md`](phase5_docker_container.md).

---

## 4. Open Research Questions

- Which engineering component classes show the largest measurable performance gap between fixed parametric optimization and open-ended topology code evolution?
- Which LLM backends (cloud APIs vs. local open-weights coding models vs. agentic IDE workflows) produce the most reliable `ShapeKernel` / `PicoGK` C# generators?
- How much does multimodal visual feedback (automated ParaView cross-sections and pressure-loss heatmaps passed to a vision-capable LLM) improve topology proposals?

---

## 5. Contributor Entry Points (Where to Start)

If you want to prototype diagnostics export, MCP integration, or the outer evolution loop, start here:

- [`src/FluidForge/Cli/`](../src/FluidForge/Cli/) — CLI command handlers (`--run`, `--smoke-test`, `--eval-once`, `--print-config`) where `--diagnose` or machine-readable JSON output can be added.
- [`src/FluidForge/Core/Pipeline/WorkflowController.cs`](../src/FluidForge/Core/Pipeline/WorkflowController.cs) — Main optimization orchestration loop (inner loop) that produces `ModelRecord` histories, Pareto fronts, and run summaries.
- [`src/FluidForge/Core/Configuration/ConfigFingerprint.cs`](../src/FluidForge/Core/Configuration/ConfigFingerprint.cs) — SHA-256 configuration fingerprinting mechanism that can be extended to enforce Gate 3 (immutable objectives & constraints).
- [`src/FluidForge/Core/Logging/OutputConventions.cs`](../src/FluidForge/Core/Logging/OutputConventions.cs) — Standardized output directory layout, CSV/JSON artifact naming, and run-summary locations.
