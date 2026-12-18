# Contributing to FluidForge

Thank you for your interest in contributing to FluidForge!

## Core Integrity Rule (for Humans & AI Agents)

> **Core Integrity Rule:** Project-specific modifications, workarounds, or hacks inside `src/FluidForge/` are **strictly forbidden**. All project-specific geometry, constraints, fitness formulas, and settings belong exclusively inside `src/projects/<Name>/`. If a genuinely problem-independent improvement or bugfix to `src/FluidForge/` core is needed, implement it on a dedicated feature branch with unit tests and merge it cleanly as a framework update — never silently patch core code to tune a single project.

## Local Build & Test

No CFD solvers or Linux server are required for local development and unit testing on Windows/Linux/macOS (only **.NET 9 SDK**):

```bash
dotnet build FluidForge.sln
dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5&Category!=FemIntegration&Category!=PythonOpt&Category!=KnownIssue&Category!=Performance"
dotnet run --project src/FluidForge --no-build -- --list-projects
dotnet run --project src/FluidForge --no-build -- TwoTierRing --check
```

The **Control Room** (`studio/`, TypeScript) needs **Node.js ≥ 20** and `git`; its end-to-end tests also need the Playwright browser (`npx playwright install chromium` once):

```bash
cd studio
npm ci
npm test                 # server unit tests (Vitest)
npm run test:e2e         # builds the web app; Playwright flows and screenshots
npm run build            # type check + production build
```

**Test categories.** The filter above is the deterministic unit suite. On a machine with the solvers (OpenFOAM, SU2, Gmsh, CalculiX, MPI, `opt-py`) the integration categories run as well (`Integration`, `FemIntegration`, `PythonOpt`; full run: `--filter "Category!=KnownIssue&Category!=Performance"`, about 25 minutes). `AtlasV5` and the `Run*` measurements are opt-in (environment variable, reported as *skipped* otherwise). `Performance` holds wall-clock benchmarks (run alone on an idle machine). `KnownIssue` holds tests that fail for a documented reason ([`docs/known-issues.md`](docs/known-issues.md)); they stay red until the cause is fixed.

## Binding Project Rules

These four rules apply to every change, by humans and by AI agents:

1. **`StandardFine` is the production default.** `FastAndDirty` and `Medium` are for trying things out and testing only; a component is a valid engineering result only when it was computed at `StandardFine` (results of the lower tiers are graded `Exploration`).
2. **Gates protect physical plausibility — they must never prevent valid physics.** Every gate has a documented reason and a two-sided test (one case rejected, one accepted; see [Physics Presets §2.4](docs/physics-presets.md#24-gate-audit-phase-51)). Never lower a gate threshold or raise a test tolerance to get something through; an exception needs an explicit, documented decision.
3. **Tests are deterministic and environment-independent** (details below).
4. **"Verified" needs reproducible evidence:** the command and its observed output, across the claimed range (thin and stocky geometry, small and large scale, every preset called "tested"). One work package per commit.

## Coding Conventions
## Coding Conventions

- **Language:** Write all code, comments, tests, commit messages, and documentation in **English**.
- **Architecture boundaries:** `src/FluidForge/Core/` must remain free of references to `Projects`, `Solvers`, or `Kernels` (enforced by `ArchitectureBoundaryTests`).
- **Configuration & JSON Schemas:** Whenever you add or change a property in `SimulationConfig`, `ProjectConfig`, or `solvers/*.json` option classes:
  1. Regenerate schemas: `dotnet run --project src/FluidForge -- --export-schemas schemas` (also writes `schemas/native-keywords.json` and `schemas/gate-keys.json`, read by the Control Room)
  2. Document the key in [`docs/config-reference.md`](docs/config-reference.md) (verified by `HandbookCoverageTests`).
- **Tests:** Add or update xUnit tests in `tests/FluidForge.Tests/` for every bugfix or feature.
- **Deterministic, environment-independent unit tests (CI rule):** the unit-test suite (filter above) must be green **both** on a machine without any solvers (e.g. Windows laptop) **and** on the WSL/Linux solver machine with OpenFOAM, SU2, Gmsh, CalculiX, and MPI installed.
  - Never assert that a tool is *not* installed — that tests the machine, not FluidForge.
  - Need a failing or fake tool? Use `FakeExecutable.CreateExiting(...)` (a temp script with a fixed exit code) or the `IFemCommandRunner` / `homeOverride` seams instead of relying on a binary being absent.
  - Anything that needs a real external tool belongs to an integration category (`Integration`, `FemIntegration`, `PythonOpt`) and must skip with a clear message when the tool is missing.
  - A test must exercise the shipped behavior: do not override the very setting the test claims to verify, and do not check a metric with the same code path that produced it.
- **What makes a test worth keeping.** Every test must:
  1. check behavior somebody needs — not implementation details, not the machine;
  2. be able to fail: a plausible bug in the code under test must turn it red, and its name must say what it asserts;
  3. skip honestly: use `Skip` (e.g. `[OptInFact]`, `[RequiresRepositoryFilesFact]` in `tests/FluidForge.Tests/SkipConditions.cs`), never an early `return` — xUnit reports that as *passed*;
  4. have a source for every tolerance (literature, or the documented accuracy of a preset);
  5. check documentation text only where it protects a contract (e.g. template placeholders ↔ brief fields, CLI switches named in the playbook exist), not wording;
  6. sit in the right category (long live tests in an integration category, timing tests in `Performance`);
  7. not depend on the contents of an example project that may grow;
  8. not duplicate another test.
  Never delete a test only because it is red: fix the cause or move it to `KnownIssue` with a diagnosis in [`docs/known-issues.md`](docs/known-issues.md).

## Where to Find Open Tasks

The roadmap is summarized in the [README](README.md#roadmap--contributing); open issues and known limitations are in [`docs/known-issues.md`](docs/known-issues.md). Bug reports and proposals are welcome as GitHub issues.

## Pull Request Checklist

- [ ] `dotnet build FluidForge.sln` succeeds with 0 errors.
- [ ] `dotnet test FluidForge.sln --filter "Category!=Integration&Category!=AtlasV5&Category!=FemIntegration&Category!=PythonOpt&Category!=KnownIssue&Category!=Performance"` passes 100% on a machine without solvers **and** on the solver machine.
- [ ] For changes in `studio/`: `npm test`, `npm run test:e2e` and `npm run build` pass.
- [ ] No project-specific logic leaked into `src/FluidForge/` (Core Integrity Rule respected).
- [ ] JSON schemas (`schemas/`) and [`docs/config-reference.md`](docs/config-reference.md) updated if config models changed.
- [ ] No absolute local machine paths, secrets, or generated `results/` artifacts committed.
