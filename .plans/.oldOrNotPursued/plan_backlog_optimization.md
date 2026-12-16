# Detailed Implementation Plan: Optimization & Surrogate Modeling Improvements

> **Scope:** Implements [`FUTURE_IMPROVEMENTS.md`](FUTURE_IMPROVEMENTS.md) Items **2.1**, **2.2**, and **2.3**: configurable BoTorch initialization & budget warnings, failure-aware BoTorch surrogate modeling, and native multi-objective acquisition (**ParEGO** with randomized augmented Chebyshev scalarization, plus clean extension hook for exact 2D-EHVI) in the built-in zero-dependency C# Bayesian optimizer.  
> **Milestone Position:** Wave 1 (Post-Release Hardening) — purely C# and Python (`opt-py`), verifiable via unit tests and `Category=PythonOpt` tests without requiring Linux CFD solvers.  
> **Implementation Status:** **Implemented & C#-verified** (`5886750`, `28f85fa`; `py_compile` OK, `BayesMultiObjectiveTests` & `BoTorchHardeningTests` C# unit tests green). **Real `opt-py` / BoTorch (`Category=PythonOpt`) tests are UNTESTED / pending** — local Windows lacks `botorch` and `BIC_12` was shut down in the university lab; postponed until evening when a free Linux PC with `opt-py` is available (see [`wave1_execution_status.md`](wave1_execution_status.md)).

---

## 1. Item 2.1 — Configurable BoTorch Initialization Phase & Budget Warning

### 1.1 Problem Diagnosis
- In [`scripts/optimizers/botorch_worker.py`](../scripts/optimizers/botorch_worker.py) (line 340), `min_init = max(2 * d, 4)` is hardcoded and counts only feasible evaluations with valid objective rows (`len(obj_X_list)`).
- In [`src/FluidForge/Core/Pipeline/WorkflowController.cs`](../src/FluidForge/Core/Pipeline/WorkflowController.cs) (lines 807–822), `ResolveDefaultMinInitialValidVariants()` duplicates the same formula independently.
- `ExternalOptimizerRequest` (in [`ExternalProcessOptimizer.cs`](../src/FluidForge/Core/Algorithms/ExternalProcessOptimizer.cs)) does not pass any user-configured initialization count to `botorch_worker.py`.
- Consequently, on high-dimensional projects (e.g., $d = 12 \Rightarrow \text{min\_init} = 24$) with modest budgets (e.g., `MaxIterations = 4`, `VariantsPerIteration = 6`, total budget = 24), a run spends 100% of its budget in Sobol initialization — especially when early variants fail — without warning the user or announcing when surrogate-guided optimization begins.

### 1.2 Target Design
1. **Configuration (`SimulationConfig.cs` -> `ExternalOptimizerConfig`):**
   - Add `public int InitialSamples { get; set; } = 0;` to `ExternalOptimizerConfig` (`0` = automatic `max(2 * d, 4)`, positive integer = explicit override, minimum clamped to `max(d + 1, 2)` or respected with a warning if `< d + 1` where GP fitting is ill-conditioned).
   - Mirror the naming convention already used by `BayesConfig.InitialSamples` (line 223 of [`SimulationConfig.cs`](../src/FluidForge/Core/Models/SimulationConfig.cs)) for complete consistency across built-in and external optimizers.
2. **Protocol Extension (v1.0 backward-compatible):**
   - Add optional `public int? MinInitialSamples { get; set; }` to `ExternalOptimizerRequest` (omitted or `<= 0` means worker falls back to `max(2 * d, 4)`).
   - In `botorch_worker.py` (`solve_request`): read `req_min_init = _get(req, "minInitialSamples", "MinInitialSamples", None)`. Use `int(req_min_init)` when `>= 1`, else `max(2 * d, 4)`. Return `"min_init": str(min_init)` and `"phase": "init" | "surrogate"` in `diagnostics`.
3. **Startup Budget Warning & AutoStop Alignment:**
   - In `ExternalProcessOptimizer.Preflight(SimulationContext)` (and `WorkflowController.RunOptimization()`):
     - Resolve effective `minInit = cfg.InitialSamples > 0 ? cfg.InitialSamples : Math.Max(2 * d, 4)`.
     - Compute `totalBudget = config.MaxIterations * config.VariantsPerIteration`.
     - Emit a clear `[WARNING]` if:
       - `totalBudget <= minInit`: *"Total budget ({totalBudget}) is <= required Sobol initialization ({minInit} valid evaluations for {d} free parameters); the optimizer will never reach surrogate-guided search. Increase MaxIterations/VariantsPerIteration or lower ExternalOptimizer.InitialSamples."*
       - `totalBudget < (int)Math.Ceiling(minInit * 1.5)`: *"Total budget ({totalBudget}) leaves only {totalBudget - minInit} evaluation(s) after Sobol initialization ({minInit}); consider increasing budget or reducing ExternalOptimizer.InitialSamples."*
   - Unify `WorkflowController.ResolveDefaultMinInitialValidVariants()` so `AutoStop` uses the exact configured `InitialSamples` from `ExternalOptimizer` (or `Bayes`) instead of duplicating `max(2 * d, 4)`.
4. **Explicit Phase Transition Logging:**
   - Track `_wasInInitPhase` in `ExternalProcessOptimizer`. On the first iteration where the worker reports `phase == "surrogate"` (or `strategy != "Sobol_ColdStart"`), log prominently:
     `[EXTERNAL-OPT] Phase transition: Sobol initialization complete (N valid evaluations) -> switching to surrogate-guided search (<strategy>).`
   - While in init phase, log concise progress: `[EXTERNAL-OPT] Initialization phase: valid=k/minInit (total history=h, failed=f).`

### 1.3 Work Packages & Files
- [x] **2.1.A — C# Config & Protocol:** Added `ExternalOptimizerConfig.InitialSamples`, wired into `ExternalOptimizerRequest`, `ExternalProcessOptimizer.Preflight`, `WorkflowController.ResolveDefaultMinInitialValidVariants`, and phase-transition logging. *(Commit `5886750`)*
- [x] **2.1.B — Python Worker:** Updated [`scripts/optimizers/botorch_worker.py`](../scripts/optimizers/botorch_worker.py) to honor `minInitialSamples` and emit `phase` / `min_init` diagnostics. *(Commit `5886750`; `py_compile` OK, live `opt-py` run pending)*
- [x] **2.1.C — Schema, Docs & C# Unit Tests:** Regenerated `schemas/simulation.schema.json`, updated [`docs/config-reference.md`](../docs/config-reference.md), and added C# + `[PythonOptFact]` tests in `tests/FluidForge.Tests/BoTorchHardeningTests.cs`. *(Commit `5886750`; `Category=PythonOpt` execution on Linux server pending)*

---

## 2. Item 2.2 — Failure-Aware BoTorch Surrogate Modeling

### 2.1 Problem Diagnosis
- In [`scripts/optimizers/botorch_worker.py`](../scripts/optimizers/botorch_worker.py) (lines 275–278):
  ```python
  status = str(_get(obs, "status", "Status", "Feasible"))
  if status in ("Failed", "Disqualified"):
      continue
  ```
- Every failed mesh (`MeshGenerationException`, `LayerCoverage`, `CellLimitExceeded`) and every failed solver run (`Diverged`, `MassBalance`, `Drift`) is completely discarded before fitting GPs.
- Meanwhile, `ExternalObservation` in [`ExternalProcessOptimizer.cs`](../src/FluidForge/Core/Algorithms/ExternalProcessOptimizer.cs) (lines 640–651) sends only a coarse `Status` string (`"Feasible"`, `"InfeasiblePreSolve"`, `"InfeasiblePostSolve"`, `"Failed"`, `"Disqualified"`) — it does **not** transmit `FailedStage` or a structured failure reason code.
- Because the GP never sees failures, the acquisition optimizer repeatedly revisits failure-prone regions (e.g., acute branching angles causing persistent `snappyHexMesh` layer-coverage failures or extreme geometries causing FEM mesh inversions).

### 2.2 Target Design: Two-Class Failure Modeling (Structural vs. Noisy)
The core challenge is **avoiding permanent blacklisting of promising regions after a single transient solver-drift glitch**, while **strongly steering away from repeatable geometric/meshing crash zones**:

1. **Structured Failure Metadata in Protocol (`ExternalObservation`):**
   - Extend `ModelRecord` (optional non-breaking property `public string FailureReason { get; set; } = "";` populated from `MeshGenerationException.ReasonCode` or solver failure summary, e.g., `"LayerCoverage"`, `"CellLimitExceeded"`, `"MeshQuality"`, `"Diverged"`, `"MassBalance"`, `"Unconverged"`, `"BouncerDisqualified"`).
   - Extend `ExternalObservation` with two optional fields:
     - `FailedStage`: `"None" | "Geometry" | "PreConstraint" | "Mesh" | "Solver" | "PostConstraint"`
     - `FailureClass`: `"None" | "Structural" | "Transient"`:
       - **`Structural` (high confidence, deterministic):** Geometry/meshing failures (`FailedStage == Mesh`, e.g., `LayerCoverage`, `CellLimitExceeded`, `MeshFailed`), hard solver blow-ups (`Diverged` / NaN), and `Disqualified` unstable spikes.
       - **`Transient` (noisy, softer penalty):** Mild non-convergence / trailing-window drift (`Unconverged`, `MassBalance` near threshold) where a nearby point might still converge cleanly.
2. **Configuration (`ExternalOptimizerConfig`):**
   - Add `public bool FailureAwareSurrogate { get; set; } = true;` (opt-out toggle; default `true` once verified).
   - Add `public float FailureNoiseTransient { get; set; } = 0.25f;` (observation noise variance on transient failures vs. `0.02` on structural failures, kept minimal or internal default with JSON override).
3. **Failure GP Architecture in `botorch_worker.py`:**
   - Maintain a binary viability dataset $(X_{\text{fail}}, y_{\text{fail}}, \sigma^2_{\text{fail}})$ across **all** evaluated points that reached meshing/solving (excluding `InfeasiblePreSolve`, which is already learned via smooth continuous pre-constraint GPs!):
     - Successful evaluation (`Feasible` or `InfeasiblePostSolve`): $y = -1.0$ (feasible convention $g \le 0$ so it plugs natively into BoTorch's `constraints=[lambda Z: Z[..., idx]]`!).
     - `Structural` failure (`Mesh`, `Diverged`, `Disqualified`): $y = +1.0$, low observation noise $\sigma^2 = 0.02$.
     - `Transient` failure (`Unconverged` / drift): $y = +0.5$, elevated observation noise $\sigma^2 = 0.25$ (via `FixedNoiseGP` / `SingleTaskGP(..., train_Yvar=...)` — a single transient crash only gently reduces $P(\text{success})$ to ~60–70%, whereas repeated failures in the same basin drive $P(\text{success}) \to 0$!).
   - **Activation Guard:** Fit the Failure GP **only** when:
     - `failure_aware` is enabled, AND
     - there are at least `2` failure observations AND at least `2` non-failure observations (avoiding degenerate all-0 or all-1 GPs!), AND
     - `len(X_fail) >= max(d + 1, 4)`.
   - **Seamless Acquisition Integration:**
     - Append the Failure GP as an additional constraint model inside `ModelListGP(obj_gps..., con_gps..., fail_gp)`!
     - Because BoTorch's `qLogNoisyExpectedImprovement` and `qLogNoisyExpectedHypervolumeImprovement` natively support smooth probability-of-feasibility weighting $\alpha_{\text{PoF}}(x) = \alpha(x) \cdot \prod_k P(g_k(x) \le 0)$ via `constraints=[...]`, **both single-objective and multi-objective Pareto acquisition become failure-aware automatically with zero custom MC hacks**!
     - When `has_feasible == False`, include `fail_gp` in `FeasibilityProbabilityACQ` so pure feasibility search also steers away from crash basins.
   - **Diagnostics:** Report `"failure_gp": "active (n_struct=..., n_trans=...)"` and predicted success probability `predictedViability` per candidate in `ExternalCandidate` / response diagnostics.

### 2.3 Work Packages & Files
- [x] **2.2.A — Failure Classification in C#:** Added `FailureReason` on `ModelRecord`, populated it in `WorkflowController`, `ChampionValidator`, `OpenFoamSimpleSolver`, and `Su2Solver`; classified `Structural` vs. `Transient` in `ExternalProcessOptimizer`. *(Commit `5886750`)*
- [x] **2.2.B — Failure GP in `botorch_worker.py`:** Implemented heteroscedastic (`train_Yvar`, no `Standardize`) failure constraint GP (including `d+1` multi-fidelity path and `qLogEI` guard), activation guard, `ModelListGP` integration, and `predictedViability` reporting. *(Commit `5886750`; `py_compile` OK, live `opt-py` run pending)*
- [ ] **2.2.C — Live `PythonOpt` Verification (UNTESTED on Linux server — postponed until evening):** C# unit tests pass (`5886750`), `[PythonOptFact]` synthetic 2D crash-corner vs. transient-failure test is written in `BoTorchHardeningTests.cs` and awaits execution on a lab Linux host with `opt-py`.

---

## 3. Item 2.3 — Multi-Objective Acquisition in Built-In C# Bayesian Optimizer (`ParEGO`)

### 3.1 Strategic Scope Decision (Confirmed)
Rather than re-implementing high-dimensional Monte-Carlo `qNEHVI` in pure C#, we implement **ParEGO** (Knowles 2006 — randomized augmented Chebyshev scalarization across per-objective Gaussian Processes) directly inside FluidForge's existing zero-dependency C# GP stack, with a clean internal acquisition-strategy abstraction so exact 2D-EHVI can optionally be plugged in later if ever needed.

Why **ParEGO** fits FluidForge's built-in C# Bayes perfectly:
- Works identically for $M = 2, 3, \dots, k$ objectives without combinatorial box-decomposition complexity.
- Naturally handles batch proposals (`VariantsPerIteration > 1`): drawing a **stratified / Sobol-spaced weight vector $\mathbf{w}_b \in \Delta^{M-1}$ per batch slot** ($b = 1 \dots q$) automatically spreads each iteration's batch cleanly across the entire Pareto front (from extreme trade-off ends to knee region)!
- Reuses FluidForge's existing `GaussianProcess`, `SurrogateModelEnsemble`, `ConstraintSlots` (probability of feasibility), crash repulsion, trust region, and deterministic `Random` stream — zero external dependencies, deterministic resume!

### 3.2 Mathematical & Architectural Design
1. **Detection of Multi-Objective Mode (`BayesOptimizationAlgorithm.cs` & `SurrogateModelEnsemble.cs`):**
   - Multi-objective acquisition activates automatically when:
     - The project's fitness calculator implements `IObjectiveEvaluator`, AND
     - Valid training records contain `record.Objectives.Count >= 2` (consistent objective names & directions across records).
   - Single-objective projects (`Objectives.Count <= 1` or legacy `IFitnessCalculator`) execute the exact existing code path unchanged (zero regression risk).
   - Add `BayesConfig.MultiObjectiveAcquisition` (`"Auto"` default → `"ParEGO"` when $M \ge 2$, `"Scalar"` to force legacy scalarized `Fitness` behavior for A/B benchmarking).
2. **Per-Objective GP Fitting (`SurrogateModelEnsemble.cs`):**
   - Fit one independent `GaussianProcess` per objective $m \in \{1 \dots M\}$ directly on the sign-normalized physical objective values ($y_m = -v_m$ for `Minimize`, $+v_m$ for `Maximize`), standardized to $[0, 1]$ using the observed range $[y_{m,\min}, y_{m,\max}]$ of valid points (so objectives with wildly different units like `PressureDrop` in Pa vs. `FlowDistributionCv` in % are commensurable!).
   - Keep existing `ConstraintSlots` (pre-solve & post-solve constraint GPs) intact — multiplying expected improvement by $\prod_k P(g_k(x) \le 0)$ makes ParEGO **constraint-aware** out of the box!
3. **Batch-Stratified Augmented Chebyshev Scalarization (`AcquisitionOptimizer.cs`):**
   - For each batch slot $b \in \{1 \dots q\}$ in an iteration:
     - Draw a weight vector $\mathbf{w}^{(b)} \in \Delta^{M-1}$ (for $M = 2$: evenly stratified across $[0, 1]$ with small deterministic jitter per iteration so every batch spans the full 2D Pareto curve; for $M \ge 3$: Dirichlet / simplex-lattice sampling from `_random`).
     - Define the augmented Chebyshev utility in maximization space (higher is better, $\rho = 0.05$):
       $$f_{\mathbf{w}}(x) = \min_{m=1 \dots M} \!\left(w_m \cdot \tilde{y}_m(x)\right) + \rho \sum_{m=1}^M w_m \cdot \tilde{y}_m(x)$$
       where $\tilde{y}_m \in [0, 1]$ is the normalized objective value.
     - Compute the best observed feasible scalarized incumbent $f^*_{\mathbf{w}} = \max_{i \in \text{Feasible}} f_{\mathbf{w}}(x_i)$.
     - Evaluate Monte-Carlo Expected Improvement over the $M$ independent objective GP posteriors $\mathcal{N}(\mu_m(x), \sigma_m^2(x))$ using the existing fast 16-sample screening + 128-sample refinement + local coordinate search already implemented in `AcquisitionOptimizer`!
     - Apply existing batch repulsion (`MinSeparation`) and Kriging-Believer fantasy updates (updating each objective GP with its predicted posterior mean at the newly selected batch point) so batch slots never collapse onto the same point.
   - Reserve the optional explorer slot (when active) to maximize Pareto uncertainty / max-min distance from evaluated points.
4. **Pareto Reporting & Diagnostics (`BayesDiagnosticsReporter.cs` & `WorkflowController.cs`):**
   - Log Pareto front size and 2D/ND hypervolume progress at each iteration (reusing FluidForge's existing hypervolume helper from `AutoStop`).
   - Ensure `ExternalProcessOptimizer.ActivateFallback(...)` seamlessly hands off multi-objective history to C# `Bayes` in ParEGO mode when Python/`BoTorch` is unavailable or times out!

### 3.3 Work Packages & Files
- [x] **2.3.A — Multi-Objective Ensemble Support:** Extended `SurrogateModelEnsemble.cs` with `ObjectiveSlots`, Nadir-Utopia normalization, and Pareto-preserving `SelectTrainingIndices`. *(Commit `28f85fa`)*
- [x] **2.3.B — ParEGO Acquisition & Batch Weight Stratification:** Implemented `ScoreParEgo`, batch weight stratification, MORBO-lite per-slot trust region, and `BelieveParEgo` in `AcquisitionOptimizer.cs`. *(Commit `28f85fa`)*
- [x] **2.3.C — Wiring, Config & Fallback Parity:** Added `BayesConfig.MultiObjectiveAcquisition`, updated `BayesOptimizationAlgorithm.cs` & `BayesDiagnosticsReporter.cs`, verified `ExternalProcessOptimizer` fallback parity. *(Commit `28f85fa`)*
- [x] **2.3.D — Synthetic Pareto Benchmarks & Unit Tests:** Added `tests/FluidForge.Tests/BayesMultiObjectiveTests.cs` (ZDT1 HV `1.2201` vs. Scalar `1.1168`, 3-Obj, constrained, determinism, fallback), regenerated `schemas/simulation.schema.json`, updated `docs/config-reference.md`. *(Commit `28f85fa`)*

---

## 4. Verification Checklist
- [x] `dotnet build FluidForge.sln` & local unit tests (`1374/1374`) pass.
- [ ] `dotnet test FluidForge.sln --filter "Category=PythonOpt"` — **UNTESTED** (requires `opt-py` on Linux server; postponed until evening).
- [x] `PresetAndSchemaTests` and `HandbookCoverageTests` pass after updating JSON schemas and `docs/config-reference.md`.
