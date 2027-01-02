# Configuration Key Reference

> **See also:**
> - [Modular Workflows (Level 1 & Level 2)](modular-workflows.md)
> - [Physics Presets & Layer Precedence](physics-presets.md)
> - [Creating a New Project](creating-a-project.md)
> - JSON Schemas in [`schemas/`](../schemas/)

Every JSON configuration key is validated at startup by `ConfigSchema`. Any typo aborts immediately with Levenshtein-distance suggestions. Top-level `"$schema"` is allowed in all files for VS Code validation and autocomplete.

---

## 1. `simulation.json` (`SimulationConfig`)

### Preset & Tool Paths
| Key | Type | Default | Description |
|---|---|---|---|
| `Preset` | `string` | `""` | Curated Layer 1.5 preset (e.g. `"External3D:Turbulent:Medium"`, `"External2D:Turbulent:Medium"`, or `"Custom"` / `""` for none). The former two-part names (`"External3D:Medium"`) still work as aliases. Structural FEM: `"Fem:Structural:FastAndDirty|Medium|StandardFine"` (shorthand `"Fem"`); the former `"Fem:StaticLinear:*"` names stay aliases with identical fingerprints. `TopoOpt:*` presets are rejected here (they belong on a `TopologyOptimize` step). |
| `MpiRunPath` | `string` | `"mpirun"` | MPI launcher path or executable name (on server, bare `mpirun`/`mpiexec` auto-prefers MPICH). |
| `Su2Path` | `string` | `"SU2_CFD"` | SU2 solver executable path or name. |
| `GmshPath` | `string` | `"gmsh"` | Gmsh mesher executable path or name. |

### Budget & Early Stopping
| Key | Type | Default | Description |
|---|---|---|---|
| `MaxIterations` | `int` | `10` | Maximum optimization rounds (`MaxIterations * VariantsPerIteration` = max evaluations). On `--resume`, increasing `MaxIterations` (when no other setting changed) is allowed to extend a run; decreasing it or changing any other key is rejected. |
| `VariantsPerIteration` | `int` | `10` | Candidate geometries evaluated per optimization round. |
| `AutoStop` | `AutoStopConfig` | `{}` | Automatic early stopping settings (see section 1.1). |
| `MaxWallTimeHours` | `float?` | `null` | Hard wall-time budget of the whole run (Level-1 loop or whole Level-2 workflow) in hours, **cumulative across `--resume`**. Checked before every iteration, step and real evaluation and, while a solver runs, by the watchdog (the solver process tree is terminated). Stops cleanly and resumably with `WallTimeLimitExceeded`. `null` = fallback to the brief (see *Resource budgets* below), else unlimited. |
| `MaxRamGb` | `float?` | `null` | Hard RAM ceiling in GB for the resident memory of the FluidForge process tree (host + solver/mesher children incl. MPI ranks; Linux `/proc` `VmRSS`, elsewhere `WorkingSet64`). Checked before every evaluation and every ~0.75 s while a child process runs. On a breach only the child process tree is terminated, never FluidForge itself; the run stops resumably with `RamLimitExceeded`. `null` = fallback to the brief, else unlimited. |

> **Resource budgets (WP 7.5.5) — precedence, resume and guards.**
> - **Precedence per field:** `simulation.json` (`MaxWallTimeHours`, `MaxRamGb`, `Storage.MaxDiskUsageGb`, `Storage.MinFreeDiskSpaceGb`) **wins** when set (`> 0`). When a field is unset (`null`), the value from `.control-room/project_brief.json` → `Budget` (`MaxWallTimeHours`, `MaxRamGb`, `MaxDiskUsageGb`) is used. Without either the limit is unlimited. `MinFreeDiskSpaceGb` exists only in `simulation.json`.
> - **Cumulative wall time:** the elapsed time is persisted as `ElapsedWallTimeSeconds` in `run-info.json` (Level 1) or `workflow-state.json` (Level 2); on `--resume` the larger of that value and the sum of the journal `DurationSeconds` is carried over. If the budget is already used up, the resume stops immediately and asks you to raise `MaxWallTimeHours`.
> - **Clean, resumable stop:** on `WallTimeLimitExceeded`, `DiskLimitExceeded` or `RamLimitExceeded` the journal is **not** marked completed, `results.csv` is saved, an evaluation cut short by a guard is not journaled (it is re-run on resume), and `StopReason` / `StopMessage` / `ElapsedWallTimeSeconds` are written to `run-info.json`, `diagnose.json` and (workflows) `workflow-state.json`; the Control Room shows the stop reason in the Run view.
> - **Fingerprint:** `MaxWallTimeHours`, `MaxRamGb`, `Storage.MaxDiskUsageGb`, `Storage.MinFreeDiskSpaceGb` and every solver `TimeoutSeconds` are excluded from the configuration fingerprint (like `RandomSeed`), so raising or setting them after a guard stop or a timeout never blocks `--resume`. Unset values are not serialized, so existing fingerprints are unchanged.
> - **Scope of `MaxDiskUsageGb`:** it measures the run's output directory: for a Level-1 run the project's results directory, for a multi-step Level-2 workflow the whole `results/<Project>/` directory (all steps together, including `workflow/<Step>/`).
> - **Per-call timeout vs. run-wide guards:** a solver `TimeoutSeconds` (OpenFOAM, SU2, Gmsh, FEM) only ends that one call; the variant is recorded as failed in the journal and the run continues. `WallTimeLimitExceeded`, `DiskLimitExceeded` and `RamLimitExceeded` are run-wide hard guards: they stop the whole run resumably, and an evaluation they cut short is not journaled.
> - **RAM measurement:** on Linux each process counts with its `Pss` from `/proc/<pid>/smaps_rollup` (shared MPI memory is not double counted), falling back to `VmRSS`.
> - **Agent responsibility:** the agent plans stage/solver budgets, iteration counts, core counts, `TimeoutSeconds` and optional `Storage` compaction within these limits. The guards never enable or change `JanitorSchedule` / `CompactionMode`.

#### 1.1 `AutoStop` (`AutoStopConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Mode` | `string` | `"Off"` | `"On"` or `"Off"`. |
| `MinImprovement` | `float` | `0.01` | Minimum relative improvement of best fitness over the trailing window (`0.01` = 1%). |
| `WindowVariants` | `int` | `20` | Number of trailing valid feasible variants over which improvement is evaluated. |
| `MinInitialVariants` | `int` | `0` | Minimum valid feasible variants required before the measurement window begins (`0` = automatic `max(2 * activeParams, 4)` for `Bayes`/`BoTorch`, `0` otherwise). |

> **Multi-Objective Hypervolume & Noise Floor:** For 2-objective runs (`Objectives.Count == 2`), `AutoStop` tracks relative **2D Pareto hypervolume** improvement over valid feasible variants using a deterministic reference point (safe across `--resume`); runs with 3+ objectives fall back to scalar `Fitness` with a log notice. Choose `MinImprovement` above the CFD/mesh noise floor measured during calibration so noisy fluctuations do not keep an already-converged run going indefinitely.

### Geometry & Voxel Kernel (3D PicoGK)
| Key | Type | Default | Description |
|---|---|---|---|
| `BaseVoxelResolution` | `float` | `0.5` | PicoGK voxel size in scaled working units (mm). |
| `AutoVoxelResolution` | `bool` | `false` | Auto-refines effective voxel size at startup (down to 0.1 mm) if real-space voxels exceed 80% of target surface cell size. |
| `TargetPicoGkSize` | `float` | `50.0` | Target working size (mm) when `UseRubberBandScaler` is enabled. |
| `VoxelSmoothingIterations` | `int` | `40` | Number of Taubin/Laplace STL smoothing iterations. |
| `VoxelSmoothingPremeltingSteps` | `int` | `2` | Premelting steps before STL smoothing. |
| `UseRubberBandScaler` | `bool` | `false` | Opt-in scaler that normalizes `DimensionalParameters` to `TargetPicoGkSize` and scales reported geometry metrics back. When `false` (default), PicoGK operates directly in real millimeters with fixed reference dimensions and relative/dimensionless parameters. |
| `UseStlSmoothing` | `bool` | `false` | Opt-in STL smoother for coarse organic voxel hulls (3D only; never use on planar `Internal3D` multi-patch flanges). |
| `UseProjectedFrontalArea` | `bool` | `true` | Computes `FrontalArea` as the true projected silhouette in YZ instead of `Size.Y * Size.Z`. |

### CFD, Convergence & Parallelism
| Key | Type | Default | Description |
|---|---|---|---|
| `MachNumber` | `float` | `0.1` | Legacy Mach number used only when `FreestreamVelocity = 0` in `solvers/su2.json`. |
| `MeshRefinementFactor` | `float` | `1.0` | Global mesh size multiplier (`< 1` finer, `> 1` coarser). Forbidden in project JSON when `MeshCalibration.Mode = "Auto"`. |
| `Su2MaxIterations` | `int` | `3000` | Maximum SU2 iterations per normal variant. |
| `CauchyElements` | `int` | `300` | Trailing history window length for SU2 Cauchy convergence and drift analysis. |
| `CauchyTolerance` | `string` | `"1e-5"` | SU2 `CONV_CAUCHY_EPS` threshold. |
| `CauchyToleranceFloor` | `string` | `"1e-7"` | Lower bound for automatic `CauchyTolerance` tightening during steady SU2 drift restarts. |
| `IterativeToleranceFraction` | `float` | `0.25` | Max allowed tail-window drift as a fraction of `MeshCalibration.Tolerance`. |
| `ControlRuns` | `ControlRunConfig` | `{}` | Strict solver profile for calibration, verification, and recheck (see section 1.2). |
| `MpiCores` | `int` | `12` | MPI ranks passed to `MpiRunPath` for `SU2_CFD`. |
| `GmshCores` | `int` | `12` | OpenMP threads passed to `gmsh`. |

#### 1.2 `ControlRuns` (`ControlRunConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Su2MaxIterations` | `int` | `20000` | Maximum SU2 iterations for high-accuracy control runs. |
| `CauchyElements` | `int` | `500` | Convergence window length for control runs. |
| `CauchyTolerance` | `string` | `"1e-5"` | SU2 `CONV_CAUCHY_EPS` threshold for control runs. |
| `IterativeToleranceFraction` | `float` | `0.1` | Allowed iterative drift as a fraction of mesh tolerance (Celik et al. 2008). |

### Optimization Algorithms & Validation
| Key | Type | Default | Description |
|---|---|---|---|
| `OptimizationAlgorithm` | `string` | `"Bayes"` | Optimizer selection: `"Bayes"` (default), `"IdwBaseline"` (legacy alias `"Rsm"`), `"BoTorch"`, `"Pymoo"`, or `"ExternalPython"`. |
| `RandomSeed` | `int` | `0` | `0` draws a new seed at startup (recorded in `run-info.json`); non-zero makes proposals reproducible. |
| `IdwVirtualSimulations` | `int` | `50000` | Number of virtual candidate samples evaluated by `IdwBaseline`. |
| `IdwPower` | `float` | `3.0` | Inverse-distance weighting exponent in `IdwBaseline`. |
| `IdwExploitationRatio` | `float` | `0.7` | Fraction of local exploitation candidates in `IdwBaseline`. |
| `IdwExploitationSigma` | `float` | `0.1` | Local perturbation scale relative to `MaxDeviations` in `IdwBaseline`. |
| `Bayes` | `BayesConfig` | `{}` | Bayesian optimization settings (see section 1.3). |
| `ExternalOptimizer` | `ExternalOptimizerConfig` | `{}` | External Python optimizer bridge settings for `BoTorch`, `Pymoo`, and `ExternalPython` (see section 1.3a). |
| `MultiFidelity` | `MultiFidelityConfig` | `{}` | Two-stage multi-fidelity screening settings (see section 1.3b). |
| `Storage` | `StorageConfig` | `{}` | Built-in lossless artifact compaction and lifecycle-aware workflow janitor settings (see section 1.3c). |
| `BouncerEnabled` | `bool` | `true` | Enables champion stability re-simulation (the bouncer) after each iteration; `false` skips validation. |
| `BouncerTolerance` | `float` | `0.20` | Max allowed relative fitness deviation during champion re-simulation. |
| `BouncerJitter` | `float` | `0.01` | Relative parameter perturbation applied during champion validation (`<= 0` skips validation). |

#### 1.3 `Bayes` (`BayesConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `SurrogateTarget` | `string` | `"Auto"` | `"Auto"`, `"Fitness"`, or `"Metrics"`. `"Auto"` uses `"Metrics"` when `RequiredMetrics` is non-empty. |
| `InitialSamples` | `int` | `0` | Initial DoE sample count (`0` = automatic `max(VariantsPerIteration, 2 * d + 2)`). |
| `MultiObjectiveAcquisition` | `string` | `"Auto"` | Multi-objective acquisition strategy: `"Auto"` (uses native `ParEGO` when `>= 2` objectives are declared), `"ParEGO"`, or `"Scalar"` (legacy scalarized fitness EI). |

#### 1.3a `ExternalOptimizer` (`ExternalOptimizerConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `PythonExecutable` | `string` | `""` | Python executable path (`""` auto-detects `~/miniconda/envs/opt-py/bin/python` on Linux or `python3`/`python`). |
| `WorkerScript` | `string` | `""` | Worker script path (`""` auto-selects `scripts/optimizers/botorch_worker.py` or `pymoo_worker.py`). |
| `Acquisition` | `string` | `"Auto"` | Acquisition or operator preset (`"Auto"`, `"qLogEI"`, `"qNEHVI"`, `"qMFKG"`, `"NSGA2"`, `"NSGA3"`). |
| `TimeoutSeconds` | `int` | `600` | Subprocess timeout in seconds per Ask call. |
| `FallbackToBuiltInBayes` | `bool` | `true` | Falls back to built-in C# `Bayes` with a warning if Python/`opt-py` is unavailable or fails. |
| `KeepExchangeFiles` | `bool` | `true` | Retains JSON request/response files under `analysis/external_opt/`. |
| `InitialSamples` | `int` | `0` | Initial Sobol sample count before surrogate modeling starts (`0` = automatic `max(2 * d, 4)`). |
| `FailureAwareSurrogate` | `bool` | `true` | Fits an auxiliary heteroscedastic GP classifier on failed vs. succeeded evaluations so BoTorch steers away from structural crash zones. |
| `FailureNoiseTransient` | `float` | `0.25` | Observation noise variance assigned to transient solver failures (`Unconverged`, `MassBalance`, `Drift`) in the failure-aware GP (`> 0`). |

#### 1.3b `MultiFidelity` (`MultiFidelityConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Mode` | `string` | `"Off"` | `"Off"` (standard single-fidelity) or `"TwoStageFilter"` (coarse Stage 1 screening followed by full-fidelity promotion of top candidates). |
| `CoarseMeshFactor` | `float` | `1.5` | Multiplier (`> 1.0`) applied to `EffectiveMeshRefinementFactor` in Stage 1 to coarsen the mesh. |

#### 1.3c `Storage` (`StorageConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `CompactionMode` | `string` | `"Off"` | Post-variant lossless compaction mode: `"Off"`, `"DeleteProcessors"` (removes `processor*` and intermediate time directories after verifying reconstructed fields), or `"CompactVtkArchive"` (creates verified `.archive.zip` before removing raw solver data). |
| `KeepHeavyArtifacts` | `string` | `"All"` | Retention policy for heavy solver directories: `"All"`, `"ParetoAndTopK"`, `"ChampionOnly"`, or `"None"`. Control runs, pinned variants, CSVs, journals, configs, and error logs are always preserved. |
| `KeepTopK` | `int` | `5` | Number of top scalar-fitness variants always protected under `"ParetoAndTopK"`. |
| `KeepAllStls` | `bool` | `true` | Never deletes `.stl` geometry files during pruning when `true`. |
| `JanitorSchedule` | `string` | `"Off"` | Automatic lifecycle janitor trigger: `"Off"`, `"EachIteration"`, or `"PostWorkflow"`. Standalone CLI: `--compact [dir] [--dry-run]`, `--prune [dir] [--dry-run]`. |
| `VerifyArchiveBeforeDelete` | `bool` | `true` | Verifies `.archive.zip` readability and non-empty entry count before deleting raw solver data. |
| `ExportDatasetManifest` | `bool` | `false` | Opt-in: writes a verified ML-ready `dataset_manifest.jsonl` in the run root indexing only gate-passed `StandardFine` (`ResultGrade == Final`) variants with lightweight `geometry.*`, `field.*`, and `zones.*` artifacts. |
| `MaxDiskUsageGb` | `float?` | `null` | Hard disk ceiling in GB for the project's results directory (`results/<Project>/`). Measured before every evaluation (full directory walk throttled to once per 30 s) and unthrottled after every heavy evaluation. Exceeding it stops the run resumably with `DiskLimitExceeded`. Never enables or changes `JanitorSchedule` / `CompactionMode`. `null` = fallback to the brief's `Budget.MaxDiskUsageGb`, else unlimited. Excluded from the fingerprint. |
| `MinFreeDiskSpaceGb` | `float?` | `null` | Minimum free space in GB that must remain on the drive holding the results directory (`DriveInfo.AvailableFreeSpace`); falling below it stops the run resumably with `DiskLimitExceeded`. `null` = no check. Excluded from the fingerprint. |
| `CoarseMaxIterations` | `int` | `0` | Maximum solver iterations for Stage 1 coarse evaluations (`0` = uncapped). |
| `PromoteTopK` | `int` | `2` | Minimum number of top coarse candidates promoted to full fidelity per iteration. |
| `PromoteTopFraction` | `float` | `0.25` | Fraction of eligible coarse candidates promoted per iteration (combined via `max` with `PromoteTopK`). |

> **Multi-Fidelity Tracking, Safeguards & Caution:** Every evaluation records its `FidelityLevel` (`"Coarse"`, `"High"`, or `"Verification"`) in `results.csv`, `RunJournal` (`resume/journal.jsonl`), and the external optimizer Ask/Tell JSON payloads. Stage-2 promoted runs use the `"Stage2"` tag so they run under the regular `SimulationConfig` iteration budget rather than `ControlRuns`. At startup, `MultiFidelitySelector.GetStartupWarnings` warns if SU2 is paired with a tight `CoarseMaxIterations` (`<= 2 * CauchyElements` or `< 1000`) or if built-in C# `Bayes` is used (which trains its objective GP only on Stage-2 high-fidelity records while still tracking Stage-1 `PreConstraint` and failed locations; set `OptimizationAlgorithm = "BoTorch"` for multi-fidelity surrogate modeling). After each iteration, `[MULTI-FIDELITY] Stage-1 vs Stage-2 delta:` logs per-candidate deltas and warns on rank reversals, `> 25%` relative delta, or Stage-2 failures. Keep `Mode = "Off"` (default) for standard calibrated single-fidelity runs, 2D problems, and fine-tuning. See [Physics Presets §6](physics-presets.md#6-geometry-best-practices--multi-fidelity-caveats).

### Mesh Calibration & Fine Verification
| Key | Type | Default | Description |
|---|---|---|---|
| `MeshCalibration` | `MeshCalibrationConfig` | `{}` | Automated mesh independence study settings (see section 1.4). |
| `ChampionVerification` | `ChampionVerificationConfig` | `{}` | Post-run fine-mesh verification settings (see section 1.5). |

#### 1.4 `MeshCalibration` (`MeshCalibrationConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Mode` | `string` | `"Auto"` | `"Auto"` (calibrate at run start) or `"Manual"` (use `MeshRefinementFactor`). |
| `Criterion` | `string` | `"Ranking"` | `"Ranking"`: cheapest mesh that reproduces the differences between designs predicted by `<Domain>:<Flow>:StandardFine`. `"Absolute"`: grid convergence of the base design against the finest level (`Tolerance`); also used without a curated preset and with `Use2DPrecalibration`. |
| `Probes` | `string` | `"ThreeVariants"` | `"ThreeVariants"`: base design plus two designs inside `ParameterBounds`, so the ranking is checked. `"BaseOnly"`: base design only (a third of the cost, no ranking check; useful for expensive SU2 3D cases). |
| `MaxAbsoluteDeviation` | `float` | `0.10` | `Ranking`: largest allowed deviation of any monitored metric from the reference (`0.10` = 10 %). A constant offset within this limit is accepted. |
| `MaxRankingDeviation` | `float` | `0.25` | `Ranking`: largest allowed error of a design-to-design difference, relative to the largest difference between the probe designs (`0.25` = 25 %). |
| `MeshNoiseRuns` | `int` | `1` | `Ranking`: extra reference runs per design on a 5 % different mesh (`0` off, at most `2`). Measures how much the reference itself scatters; smaller design differences are not used to judge a candidate. Doubles the reference cost. |
| `Tolerance` | `float` | `0.05` | `Absolute`: max relative deviation vs. finest reference mesh (`0.05` = 5%). |
| `Use2DPrecalibration` | `bool` | `false` | Enables fast 2D precalibration for 3D projects implementing `IHasRepresentativeSection`. |
| `AbsoluteTolerances` | `Dictionary<string, float>` | `{}` | Per-metric minimum absolute tolerance overrides (`|Δ| <= Tolerance * |Ref| + Absolute`). |
| `MaxCells2D` | `long` | `2000000` | Maximum measured/extrapolated cell count allowed in 2D calibration. |
| `MaxCells3D` | `long` | `15000000` | Maximum 3D cell count allowed in optimization and calibration (protects against RAM overflow and multi-hour miscalculations from accidentally over-refined meshes; `0` disables the limit completely). Override per project in `simulation.json` or per machine in `config/simulation.local.json` (survives `sim.ps1 deploy`). |

#### 1.5 `ChampionVerification` (`ChampionVerificationConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Mode` | `string` | `"FinalTopN"` | `"Off"`, `"Final"`, `"FinalTopN"`, or `"EachIteration"`. |
| `TopN` | `int` | `3` | Number of top candidates verified when `Mode = "FinalTopN"`. |
| `Reference` | `string` | `"Auto"` | `"Auto"`: verify the best designs with `<Domain>:<Flow>:StandardFine`. `"Off"` (or no curated preset): refine the optimization mesh by `RefinementSteps`. |
| `RefinementSteps` | `int` | `1` | Number of $\div \sqrt{2}$ mesh refinement steps relative to the effective factor. |
| `Tolerance` | `float` | `0.05` | Relative deviation threshold above which a mesh-dependency warning is logged. |

### Multi-Stage Solver Pipeline (Level 1)
| Key | Type | Default | Description |
|---|---|---|---|
| `Stages` | `StageConfigDto[]?` | `null` | Optional declarative in-variant multi-stage solver pipeline (`StagePipeline`). When `null` or empty, the project uses its default single-stage wiring (see section 1.6). |

#### 1.6 `Stages` (`StageConfigDto[]`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Id` | `string` | `""` | Unique stage identifier within the pipeline (e.g. `"forward"`, `"reverse"`, `"fem"`). |
| `Solver` | `string` | `""` | Solver backend identifier for this stage (e.g. `"OpenFoam"`, `"Su2"`, `"CalculiX"`). |
| `SolverConfigFile` | `string?` | `null` | Optional relative path to a stage-specific solver config file (e.g. `"solvers/openfoam_rev.json"`). |
| `SolverOverrides` | `JsonObject?` | `null` | Optional inline JSON overrides merged on top of the loaded solver options for this stage. |
| `MetricPrefix` | `string?` | `null` | Optional prefix prepended to all metrics produced by this stage (e.g. `"Fwd_"` → `Fwd_PressureDrop`). |
| `ReuseMeshFromStageId` | `string?` | `null` | Optional ID of an earlier stage whose mesh is reused/cloned via `IMeshReuseAdapter` (e.g. OpenFOAM `polyMesh` cloning). |
| `RefinementFactorMultiplier` | `float?` | `null` | Optional multiplier applied to the run's effective `MeshRefinementFactor` for this stage. |
| `RefinementFactorOverride` | `float?` | `null` | Optional absolute `MeshRefinementFactor` override for this stage (takes precedence over `RefinementFactorMultiplier`). |
| `MaxSolverIterationsOverride` | `int?` | `null` | Optional maximum solver iteration cap for this stage. |
| `InputGeometry` | `string?` | `null` | Optional named geometry key from `GeometryResult.NamedGeometries` to feed into this stage. |
| `InputField` | `string?` | `null` | Optional upstream field artifact key passed into this stage (e.g. for sequential FSI/CHT coupling). |
| `Calibrate` | `bool` | `false` | Marks this stage as the calibration target for `MeshCalibration` when `Stages` has multiple entries. |
| `InheritCalibration` | `bool` | `false` | Phase 5.1 WP7: a stage inherits the calibrated mesh refinement factor only from a stage of the **same solver family** (calibrated stage = first with `Calibrate`, else the first stage). Set `true` to inherit across families. Default: e.g. an FEM stage in a CFD pipeline keeps its own preset sizing (factor 1.0 × `RefinementFactorMultiplier`). |
| `Gate` | `StageGateConfig?` | `null` | Optional fail-fast gate evaluated immediately after this stage completes (see section 1.6a). |

#### 1.6a `Gate` (`StageGateConfig`)
| Key | Type | Default | Description |
|---|---|---|---|
| `AbortOnStageFailure` | `bool` | `true` | Aborts remaining pipeline stages immediately if this stage fails. |
| `RequireConstraints` | `StageGateConstraintDto[]` | `[]` | List of metric constraints that must hold to proceed to subsequent stages (see section 1.6b). |

#### 1.6b `RequireConstraints` (`StageGateConstraintDto[]`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Metric` | `string` | `""` | Metric name (including any `MetricPrefix`) to evaluate against `Limit`. |
| `Op` | `string` | `"<="` | Comparison operator: `"<="`, `"<"`, `">="`, `">"`, or `"=="`. |
| `Limit` | `float` | `0.0` | Numeric threshold for the gate constraint. |

---

## 2. `project.json` (`ProjectConfigDto`)

| Key | Type | Default | Description |
|---|---|---|---|
| `ProjectName` | `string` | `""` | Do **not** set in `project.json`; the folder name is the sole source of the project name. |
| `BaseParameters` | `Dictionary<string, float>` | `{}` | Initial active design variables (contract with `*GeometryGenerator.cs`). |
| `MaxDeviations` | `Dictionary<string, float>` | `{}` | Initial step sizes for `IdwBaseline`. If omitted, auto-derived as `max((Max - Min) * 0.1, 1e-4)` from `ParameterBounds`. |
| `ParameterBounds` | `Dictionary<string, {Min, Max}>` | `{}` | Hard parameter bounds (`Min`, `Max`). Setting `Min == Max` fixes a parameter. |
| `OptimizationTargets` | `Dictionary<string, float>` | `{}` | Named constants read by `*FitnessCalculator.cs`. |
| `DimensionalParameters` | `string[]` | `[]` | Parameter names carrying physical length units (mm) scaled by `RubberBandScaler`. |
| `Objectives` | `ObjectiveDeclaration[]` | `[]` | Phase 6: objectives declared as data (`Name`, optional `Metric` and `FallbackMetrics`, `Direction` `Minimize`/`Maximize`, `Weight`, `Transform` `None`/`Abs`, `Unit`). Evaluated by `DeclarativeObjectiveEvaluator` when the project's `CreateFitness` returns it; always part of the specification fingerprint, so a change reads as a plain-language diff (e.g. "Weight MassKg 0.5 → 0.3"). Empty = objectives are defined in evaluator code (still versioned via the evaluator code hash). |
| `Constraints` | `ConstraintDeclaration[]` | `[]` | Phase 6: hard constraints declared as data (`Name`, optional `Metric`/`FallbackMetrics`, exactly one of `AtMost` / `AtLeast`, `Unit`). Moving a limit in the permissive direction is classified *requirement relaxed* in `spec-history.json`. |

### 2.1 Specification versioning (Phase 6)

Every run fingerprints its **specification** — declared `Objectives`/`Constraints`, active presets, quality-gate thresholds and stage gates, preset overrides, load cases/BCs/material (`solvers/*.json` without preset-owned and machine keys such as `*Path`, `*Cores`, `Threads`), `OptimizationTargets`, `workflow.json` (comment-insensitive) and the project's evaluator source files. The result is a `SpecVersion` (`v1`, `v2`, …) stamped into `results.csv` (last column) and `resume/journal.jsonl`, and a deterministic diff with display class in `results/<Name>/…/spec-history.json`. When the evaluator code changed, the new version's entry also carries the unified code diff (`EvaluatorDiff`); project folders are local and have no git history, so this is where the change card takes it from. To compute the next diff, `spec-history.json` keeps the evaluator sources of the version that ran last (`EvaluatorSources`), nothing older. Parameters, bounds and geometry code are the design space: logged, never versioned. Policy, baseline and reference specification come from `.control-room/` (see [Agent Playbook](agent-playbook.md) and [Control Room](control-room.md)); without that folder the behavior is unchanged (`Autonomous`, no baseline run).

---

## 3. `solvers/su2.json` (`Su2SolverOptions`)

> **Where does a setting end up in SU2?** Classified in [`schemas/native-keywords.json`](../schemas/native-keywords.json) like the OpenFOAM keys: the names already follow the SU2 config keys in PascalCase (`CflNumber` → `CFL_NUMBER`, `SlopeLimiterFlow` → `SLOPE_LIMITER_FLOW`, `FreestreamNuFactor` → `FREESTREAM_NU_FACTOR`, `HistoryOutput` → `HISTORY_OUTPUT`); inflow speed, angle of attack and reference area are **Derived** (`INC_VELOCITY_INIT`, `AOA`, `REF_AREA`); convergence-judge keys are **FluidForgeOnly**. Config lines FluidForge always writes (`SOLVER= INC_RANS`, `CONV_NUM_METHOD_FLOW= FDS`, `MUSCL_FLOW= YES`, …) are listed there too; `ITER` and `CONV_CAUCHY_*` come from `simulation.json`.

### Fluid, Freestream & Reference Values
| Key | Type | Default | Description |
|---|---|---|---|
| `Density` | `float` | `1025.0` | Fluid density in $\text{kg/m}^3$ (seawater `1025.0`, ISA air `1.225`). |
| `DynamicViscosity` | `float` | `0.001001` | Dynamic viscosity in $\text{Pa}\cdot\text{s}$ (seawater `0.001001`, air `1.81e-5`). |
| `TurbulenceModel` | `string` | `"SA"` | RANS turbulence model: `"SA"` (Spalart-Allmaras) or `"SST"` (Menter $k$-$\omega$ SST). Unknown values abort with `[CONFIG]`. |
| `FreestreamNuFactor` | `float?` | `null` | Optional Spalart-Allmaras freestream viscosity ratio $\tilde{\nu}_\infty / \nu_\infty$ (`FREESTREAM_NU_FACTOR`). `null` omits the key (SU2 default applies); ignored when `TurbulenceModel != "SA"`. |
| `SpeedOfSound` | `float` | `343.2` | Speed of sound in m/s (only used when `FreestreamVelocity = 0`). |
| `FreestreamVelocity` | `float` | `2.0` | Inflow velocity in m/s (`0` falls back to `MachNumber * SpeedOfSound`). |
| `Dimensions` | `int` | `3` | Spatial dimension (`2` or `3`; `Cfd2DProjectDefinition` forces `2`). |
| `AngleOfAttackDeg` | `float` | `0.0` | Angle of attack $\alpha$ in degrees (overridden automatically if `"AngleOfAttackDeg"` is an active parameter or `OperatingPoints` is set). |
| `SymmetryPlane` | `string` | `"None"` | 3D half-model symmetry plane: `"None"`, `"Y0"` ($Y \ge 0$), or `"Z0"` ($Z \ge 0$). Emits `MARKER_SYM= ( Symmetry )` and halves `REF_AREA` when clipped from a full body. |
| `OperatingPoints` | `OperatingPointOptions[]` | `[]` | Optional multi-point evaluation list evaluated on the same mesh (see section 3.2). |
| `ReferenceLength` | `float` | `0.01` | SU2 `REF_LENGTH` in meters. |
| `ReferenceAreaMetric` | `string` | `"FrontalArea"` | Geometry metric name (in $\text{mm}^2$ for 3D, or chord mm for 2D) used to compute SU2 `REF_AREA`. |

> **Low-$Re$ Regime Warning:** When $0 < Re_L < 5 \times 10^5$, `Su2RegimeAdvisor` emits an explicit `[WARNING]` noting that fully turbulent RANS (`SA`/`SST`) ignores laminar separation bubbles and absolute $C_D$ may deviate from free-transition wind-tunnel measurements.

### Result Extraction, Convergence & CFL
| Key | Type | Default | Description |
|---|---|---|---|
| `ResultMetrics` | `Dictionary<string, string>` | `{"Drag":"CD"}` | Maps `PassiveParameters` names to SU2 `history.csv` column names (`CD`, `CL`, `CSF`, `CMx`, `CMy`, `CMz`). A layer that sets it **replaces** the default entirely (no merge). |
| `ConvergenceField` | `string` | `"Auto"` | SU2 `CONV_FIELD` quantities monitored for Cauchy termination: one or more fields separated by comma/space (`"DRAG"`, `"DRAG, LIFT"`; SU2 7.5.1 stops only when **all** have converged). `"Auto"` (or empty) derives them from `ResultMetrics`: `DRAG` for column `CD`, `LIFT` for `CL`, otherwise `DRAG`. An explicit value (e.g. `"DRAG"`) is written verbatim. |
| `HistoryOutput` | `string[]` | `["ITER","RMS_RES","AERO_COEFF"]` | SU2 `HISTORY_OUTPUT` column groups. |
| `OscillationWarnLimit` | `float` | `0.05` | Relative oscillation `(max - min) / |mean|` above which an unsteady flow warning is logged. |
| `TreatUnconvergedAsFailed` | `bool` | `true` | Marks runs with monotonic tail-window drift as `SimulationFailed = true` (pure stationary oscillation stays valid). |
| `AutoRestartOnDrift` | `bool` | `true` | Continues via `RESTART_SOL= YES` with tighter Cauchy tolerance if SU2 stops early while still drifting. |
| `MaxConvergenceRestarts` | `int` | `3` | Maximum automatic steady restart blocks per variant (`0` disables). |
| `DriftWindowIterations` | `int` | `1000` | Long window (iterations) for the linear-slope drift check on `history.csv`; slow smooth drift that passes the short Cauchy-sized window is judged as not converged (`0` disables; shorter histories use the short-window check only). |
| `DriftSlopeRtolPer1000` | `float` | `2e-4` | Allowed linear drift per 1000 iterations relative to the long-window mean (`rtol * \|mean\| + atol`, `atol` from `MetricTolerance`). Only statistically significant slopes count, so limit cycles are not flagged. |
| `PlateauConsecutiveWindows` | `int` | `3` | Consecutive half-overlapping `DriftWindowIterations` windows that must be stationary for `Su2PlateauDetector.ShouldStopOnPlateau` (plateau stop and the "already on a plateau" log line for runs that reached `ITER`). |
| `PlateauChunkIterations` | `int` | `0` | Plateau stop for steady runs: `0` = off (one SU2 block up to `Su2MaxIterations`). A positive value runs SU2 in blocks of this many iterations (continued via `RESTART_SOL`, never shorter than `CauchyElements + 100`), judges the stitched history after each full block, and ends the run once all `ResultMetrics` are stationary; a Cauchy stop inside a block still ends the run as usual. Plateau-stop blocks do not count against `MaxConvergenceRestarts`. Ignored for time-accurate and control runs. Enabled (`1000`) by the `External2D:Turbulent:StandardFine` and `External3D:Turbulent:StandardFine` presets. |
| `ResultAveraging` | `string` | `"TailMean"` | Metric aggregation over `history.csv`: `"TailMean"`, `"Last"`, or `"CauchyWindowMean"`. |
| `SlopeLimiterFlow` | `string` | `"VENKATAKRISHNAN"` | Convective flow slope limiter (`SLOPE_LIMITER_FLOW`): `"VENKATAKRISHNAN"`, `"NONE"`, `"VENKATAKRISHNAN_WANG"`, `"BARTH_JESPERSEN"`, or `"VAN_ALBADA_EDGE"`. `VENKAT_LIMITER_COEFF` is emitted only for Venkatakrishnan limiters. |
| `VenkatLimiterCoeff` | `float` | `0.05` | Venkatakrishnan limiter coefficient (`VENKAT_LIMITER_COEFF`) emitted when `SlopeLimiterFlow` starts with `"VENKATAKRISHNAN"` (must be finite and $> 0$). Lower values (`0.05`, SU2 default) maximize stability on coarse/unstructured meshes but can over-damp subsonic pressure drag $C_{D,p}$ on slender bodies (e.g. $-15\%$ $C_D$ on NACA 0012 $\alpha=0^\circ$, reduced to $+0.45\%$ at `0.5`); `External2D:Turbulent:StandardFine` and `External3D:Turbulent:StandardFine` use `VAN_ALBADA_EDGE`, so the coefficient (`0.5` in the 2D preset) only matters if a project switches back to Venkatakrishnan. |
| `CflNumber` | `float` | `5.0` | Initial SU2 CFL number. |
| `CflAdapt` | `bool` | `true` | Enables adaptive CFL control (`CFL_ADAPT= YES`). |
| `CflAdaptFactorDown` | `float` | `0.5` | CFL reduction factor. |
| `CflAdaptFactorUp` | `float` | `1.2` | CFL growth factor. |
| `CflAdaptMin` | `float` | `1.0` | Minimum CFL bound. |
| `CflAdaptMax` | `float` | `50.0` | Maximum CFL bound. |
| `TargetYPlus` | `float` | `1.5` | Target $y^+$ (keep synchronized with `solvers/gmsh.json`). |
| `YPlusWarnFactor` | `float` | `3.0` | Hard calibration limit & warning multiplier: `YPlus_P95 <= TargetYPlus * YPlusWarnFactor`. |
| `TimeDomain` | `Su2TimeDomainOptions` | `{}` | Time-accurate URANS settings (see section 3.1). |
| `TimeoutSeconds` | `int` | `0` | Run time limit in seconds for one SU2 process call (one restart block); `0` = no timeout. A timed-out call is terminated with its whole process tree (incl. `mpirun` ranks) and fails the variant (exit code `124`). Excluded from the fingerprint; omitted when `0`. |

#### 3.1 `TimeDomain` (`Su2TimeDomainOptions`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Enables dual time-stepping URANS simulation. |
| `TimeStep` | `float` | `0.0` | Physical time step in seconds (`0` = automatic from `StrouhalEstimate` and `StepsPerPeriod`). |
| `StepsPerPeriod` | `int` | `50` | Time steps per vortex-shedding period when `TimeStep = 0`. |
| `StrouhalEstimate` | `float` | `0.2` | Estimated Strouhal number $St = f L / U$ for automatic time-step sizing. |
| `TimeIterations` | `int` | `1000` | Number of physical time steps to execute. |
| `InnerIterations` | `int` | `30` | Pseudo-time iterations per physical time step (`INNER_ITER`). |
| `AveragingStartFraction` | `float` | `0.5` | Fraction of `TimeIterations` after which `WINDOW_START_ITER` averaging begins. |
| `RestartIteration` | `int` | `0` | Restart time level (`0` = freestream, `2` = restart from `restart_00000.dat`/`restart_00001.dat`). |

#### 3.2 `OperatingPoints` (`OperatingPointOptions[]`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Name` | `string` | `""` | Optional display label for the operating point (e.g. `"CruiseNom"`). |
| `Velocity` | `float?` | `null` | Freestream velocity in m/s (`null` inherits `FreestreamVelocity`; boundary-layer $y^+$ uses max across all points). |
| `AngleOfAttackDeg` | `float` | `0.0` | Angle of attack $\alpha$ in degrees for this operating point. |
| `Weight` | `float` | `1.0` | Positive aggregation weight (must be $> 0$; normalized across all operating points). |

---

## 4. `solvers/gmsh.json` — 3D Mesher (`GmshMesherOptions`)

> **Where does a setting end up in Gmsh?** See [`schemas/native-keywords.json`](../schemas/native-keywords.json): almost every key is **Derived** — FluidForge scales sizes with the mesh factor and the geometry scale and writes them into size fields (`Field[2].SizeMin/SizeMax/DistMin/DistMax`, wake `Field[3]`, detail box `Field[5]`) or extruded layers; the wind-tunnel keys are **FluidForgeOnly** (FluidForge builds the tunnel surface). Note: with `MeshSizeFromCurvature = true` every mode (`Threshold`, `Prism`, `Hexa`) writes `Mesh.MeshSizeFromCurvature = CurvatureElements` (Gmsh: elements per 2π; values ≤ 0 fall back to 20).

| Key | Type | Default | Description |
|---|---|---|---|
| `TunnelShape` | `string` | `"Box"` | Domain shape: `"Box"` or `"Cylinder"`. |
| `TunnelSizeX` | `float` | `1000.0` | Box tunnel length along flow X (mm). |
| `TunnelSizeY` | `float` | `300.0` | Box tunnel width in Y (mm). |
| `TunnelSizeZ` | `float` | `300.0` | Box tunnel height in Z (mm). |
| `TunnelCenterX` | `float` | `200.0` | Tunnel center X (mm; positive shifts wake space downstream). |
| `TunnelCenterY` | `float` | `0.0` | Tunnel center Y (mm). |
| `TunnelCenterZ` | `float` | `0.0` | Tunnel center Z (mm). |
| `TunnelDiameter` | `float` | `300.0` | Cylinder tunnel diameter (mm, when `TunnelShape = "Cylinder"`). |
| `TunnelLength` | `float` | `1000.0` | Cylinder tunnel length along X (mm). |
| `TunnelSegments` | `int` | `64` | Circumferential segments for cylinder tunnel. |
| `TunnelMinUpstreamFactor` | `float` | `5.0` | Minimum upstream clearance as multiple of model length $L$. |
| `TunnelMinDownstreamFactor` | `float` | `15.0` | Minimum downstream wake clearance as multiple of $L$. |
| `TunnelMinLateralFactor` | `float` | `5.0` | Minimum lateral clearance as multiple of width/height. |
| `TunnelMaxBlockagePercent` | `float` | `0.3` | Maximum blockage ratio $A_{\text{frontal}} / A_{\text{tunnel}}$ (%) before auto-expansion (`<= 0` disables). |
| `BoundaryLayerSizeMin` | `float` | `1.2` | Minimum cell size at wall (mm) in distance field. |
| `BoundaryLayerSizeMax` | `float` | `120.0` | Maximum farfield cell size (mm). |
| `BoundaryLayerDistMin` | `float` | `3.0` | Distance from wall up to which `BoundaryLayerSizeMin` applies (mm). |
| `BoundaryLayerDistMax` | `float` | `40.0` | Distance beyond which `BoundaryLayerSizeMax` applies (mm). |
| `VolumeGrowthRate` | `float` | `0.0` | Growth of the volume cell size per unit wall distance outside the boundary layer; `0` = legacy (grow to `BoundaryLayerSizeMax` within `BoundaryLayerDistMax`), `0.15` typical. |
| `WakeRefinement` | `bool` | `true` | Enables downstream wake refinement box. |
| `WakeLengthFactor` | `float` | `2.0` | Wake box length behind model as multiple of `lenX`. |
| `WakeWidthFactor` | `float` | `0.5` | Wake box half-width padding as multiple of `lenY` / `lenZ`. |
| `WakeCellSize` | `float` | `0.0` | Cell size inside wake box (mm at factor 1.0; `0` = automatic `lenX / 6`). |
| `DetailBox` | `bool` | `true` | Enables fine near-wake detail box around and behind the model. |
| `DetailBoxLengthFactor` | `float` | `1.5` | Detail box length behind model as multiple of `lenX`. |
| `DetailBoxWidthFactor` | `float` | `0.25` | Detail box Y/Z padding as multiple of `lenY` / `lenZ`. |
| `DetailBoxMinHeightLengthFactor` | `float` | `0.15` | Minimum Z-padding as fraction of `lenX` (`<= 0` disables). |
| `DetailBoxCellSize` | `float` | `0.0` | Detail box cell size (mm at factor 1.0; `0` = `2.5 * surfaceSize`). |
| `MeshSizeFromCurvature` | `bool` | `true` | Enables curvature-based surface refinement in Gmsh. |
| `CurvatureElements` | `int` | `20` | Elements per $2\pi$ radians when `MeshSizeFromCurvature = true`. |
| `CurvatureMinSizeFactor` | `float` | `0.5` | Lower bound on curvature refinement as factor on `surfaceSize` (clamped to `[0.1, 1.0]`). |
| `BoundaryLayerMode` | `string` | `"Prism"` | `"Prism"` (structured prisms, $y^+ \approx 1$), `"Threshold"` (coarse unstructured), or `"Hexa"`. |
| `TargetYPlus` | `float` | `1.5` | Target $y^+$ for first wall-normal cell height $y_1$. |
| `BoundaryLayerMinLayers` | `int` | `4` | Minimum number of extruded boundary layers. |
| `BoundaryLayerGrowthRate` | `float` | `1.28` | Layer-to-layer growth ratio in the boundary layer. |
| `BoundaryLayerLayers` | `int` | `0` | Fixed layer count (`0` = computed automatically from boundary-layer thickness $\delta$). |
| `BoundaryLayerCoverage` | `float` | `1.0` | Multiplier on $\delta$ covered by structured layers when `BoundaryLayerLayers = 0`. |
| `SurfaceCellSize` | `float` | `0.0` | Wall surface cell size in mm at factor 1.0 (`0` uses `BoundaryLayerSizeMin`). |
| `ClassifyAngleDeg` | `float` | `40.0` | Angle threshold (degrees) for `ClassifySurfaces` when remeshing STL surfaces. |
| `SymmetryPlane` | `string` | `"None"` | Half-model symmetry plane: `"None"`, `"Y0"` ($Y \ge 0$), or `"Z0"` ($Z \ge 0$). Clips the STL, aligns prism extrusion onto the plane, emits `Symmetry` marker, and synchronizes with `solvers/su2.json`. |
| `TimeoutSeconds` | `int` | `0` | Run time limit in seconds for one Gmsh call (3D and 2D mesher); `0` = no timeout. A timed-out call is terminated and fails the mesh. Excluded from the fingerprint; omitted when `0`. |

---

## 5. `solvers/gmsh.json` — 2D Mesher (`Gmsh2DMesherOptions`)

> Classified in [`schemas/native-keywords.json`](../schemas/native-keywords.json) (section `solvers/gmsh.json (2D projects)`): `BoundaryLayerGrowthRate` → `Field[1].Ratio` is written 1:1; layer count, first height and the near/far-field sizes are **Derived** (`Field[1].NbLayers`, `Field[1].Size`, `Field[3].SizeMin/SizeMax`).

| Key | Type | Default | Description |
|---|---|---|---|
| `FarfieldRadiusFactor` | `float` | `500.0` | Circular farfield radius as a multiple of chord $c$ (500 matches NASA TMR grids). |
| `FarfieldCircleSegments` | `int` | `64` | Number of segments along the circular farfield boundary. |
| `TargetYPlus` | `float` | `1.0` | Target $y^+$ for first wall-normal cell height $y_1$. |
| `BoundaryLayerGrowthRate` | `float` | `1.2` | Layer-to-layer growth ratio in the 2D quad boundary layer. |
| `BoundaryLayerMinLayers` | `int` | `4` | Minimum number of boundary layers. |
| `BoundaryLayerLayers` | `int` | `0` | Fixed layer count (`0` = automatic from $\delta$). |
| `SurfaceCellSizeFactor` | `float` | `0.01` | Contour cell size as a fraction of chord $L$ at factor 1.0. |
| `SurfaceCellSizeMm` | `float` | `0.0` | Absolute contour cell size in mm at factor 1.0 (`> 0` overrides `SurfaceCellSizeFactor * L`). |
| `NearfieldCellSizeFactor` | `float` | `0.04` | Nearfield cell size as a fraction of $L$ at factor 1.0. |
| `FarfieldCellSizeFactor` | `float` | `25.0` | Farfield cell size as a multiple of $L$ at factor 1.0. |
| `NearfieldGrowthDistanceFactor` | `float` | `0.0` | Transition distance ($\times L$) from nearfield to farfield (`0` = `0.4 * FarfieldRadiusFactor`). |
| `WakeRefinement` | `bool` | `true` | Enables downstream wake refinement box. |
| `WakeLengthFactor` | `float` | `3.0` | Wake box length behind body as multiple of $L$. |
| `WakeWidthFactor` | `float` | `0.6` | Wake box half-width in Y as multiple of $L$. |
| `WakeCellSizeFactor` | `float` | `0.04` | Wake box cell size as fraction of $L$ at factor 1.0. |
| `DetailBox` | `bool` | `true` | Enables fine near-wake detail box. |
| `DetailBoxLengthFactor` | `float` | `1.0` | Detail box length behind trailing edge as multiple of $L$. |
| `DetailBoxWidthFactor` | `float` | `0.25` | Detail box Y-padding as multiple of $L$. |
| `DetailBoxCellSizeFactor` | `float` | `0.01` | Detail box cell size as fraction of $L$ at factor 1.0. |
| `EdgeRefinementFactor` | `float` | `0.25` | Factor on wall cell size at detected leading/trailing-edge corners (`1.0` = off). |
| `EdgeRefinementDistanceFactor` | `float` | `0.1` | Fade-out distance around detected corners as multiple of $L$. |
| `TimeoutSeconds` | `int` | `0` | Run time limit in seconds for one 2D Gmsh call; `0` = no timeout (same semantics as the 3D mesher). |

---

## 6. `solvers/openfoam.json` (`OpenFoamOptions`)

> **What was actually written?** For every generated case FluidForge records the values as written into the input files in `results/<Project>/<run>/native-values/<tool>_<case>.json` (read back from the generated dictionaries, `job.inp`, `.geo` and `.cfg`; small, included in `sim.ps1 pull-meta`). The Control Room shows them next to the native keyword and in the variant details.
>
> **Where does a setting end up in OpenFOAM?** Every key below is classified in [`schemas/native-keywords.json`](../schemas/native-keywords.json) (generated from the code by `--export-schemas`): **Native** = written 1:1 to the named keyword (e.g. `NRelaxIter` → `system/snappyHexMeshDict` → `addLayersControls.nRelaxIter`), **Derived** = FluidForge computes the written value (e.g. the layer planner sets `nSurfaceLayers`, `expansionRatio` and `minThickness` from `TargetYPlus` unless the layers are set manually), **FluidForgeOnly** = a FluidForge gate, convergence judge or orchestration switch without an OpenFOAM keyword. The same text appears as a hover tooltip in editors that use the schema and in the Control Room's Config view, which also lists the values FluidForge always writes (`snapControls`, fixed `meshQualityControls`, `fvSolution` solvers and relaxation). Keys that are passed 1:1 carry the OpenFOAM name (`Application`, `SlipFeatureAngle`, `MinMedialAxisAngle`, `NRelaxIter`, `NRelaxedIter`, `NMedialAxisIter`); their former names (`Solver`, `SlipFeatureAngleDeg`, `MinMedialAxisAngleDeg`, `LayerRelaxIterations`, `LayerRelaxedIterations`, `LayerMedialAxisIterations`) still load and print a rename hint.

### Domain, Backend & Turbulence
| Key | Type | Default | Description |
|---|---|---|---|
| `DomainMode` | `string` | `"Internal3D"` | Flow domain mode: `"Internal3D"` (multi-patch internal volume) or `"External3D"` (virtual wind/water tunnel). |
| `MesherBackend` | `string` | `"SnappyHexMesh"` | Meshing backend: `"SnappyHexMesh"` (default) or `"CfMesh"` (`cartesianMesh`). |
| `FallbackToCfMesh` | `bool` | `false` | Falls back to `cfMesh` if `snappyHexMesh` fails. |
| `Application` | `string` | `"simpleFoam"` | OpenFOAM solver application, written to `system/controlDict` → `application` (default `"simpleFoam"`). Former name `Solver` (still accepted). |
| `TurbulenceModel` | `string` | `"kOmegaSST"` | Turbulence model: `"kOmegaSST"`, `"kOmegaSSTLM"`, `"kEpsilon"`, `"SpalartAllmaras"`, or `"laminar"`. |
| `SecondOrderTurbulence` | `bool` | `false` | Uses second-order `bounded Gauss linearUpwind` schemes for turbulence transport (`true` in `*:StandardFine` presets, `false` in `FastAndDirty`/`Medium`). |
| `TurbulenceIntensity` | `float` | `0.05` | Inlet turbulence intensity as a fraction (`0.05` = 5%) (`Internal3D` only). |
| `FreestreamTurbulenceIntensity` | `float` | `0.002` | Freestream turbulence intensity for `External3D` (0.2%). |
| `FreestreamViscosityRatio` | `float` | `1.0` | Freestream eddy-to-laminar viscosity ratio `nu_t/nu` for `External3D`. |
| `HydraulicDiameter` | `float` | `0.0` | Hydraulic diameter in meters (`0` = auto-derived from inlet patch area). |

### Fluid, Boundary Conditions & Reference Quantities
| Key | Type | Default | Description |
|---|---|---|---|
| `Density` | `float` | `998.2` | Fluid density in $\text{kg/m}^3$ (`998.2` = water at 20 °C). |
| `DynamicViscosity` | `float` | `1.002e-3` | Dynamic viscosity in $\text{Pa}\cdot\text{s}$ (`1.002e-3` = water at 20 °C). |
| `InletCondition` | `string` | `"Velocity"` | Inlet boundary condition type: `"Velocity"`, `"VolumetricFlowRate"`, or `"MassFlowRate"`. |
| `InletVelocity` | `float` | `1.0` | Mean inlet flow speed in m/s when `InletCondition = "Velocity"`. `Internal3D` with a circular port: applied as flow rate `U` × nominal port area (the meshed patch is a few percent smaller because of the bevelled voxel rim). |
| `InletVolumetricFlowRate` | `float` | `0.0` | Inlet volumetric flow rate in $\text{m}^3/\text{s}$ when `InletCondition = "VolumetricFlowRate"`. |
| `InletMassFlowRate` | `float` | `0.0` | Inlet mass flow rate in kg/s when `InletCondition = "MassFlowRate"`. |
| `InletDirection` | `float[]` | `[]` | Explicit inlet velocity direction `[dx, dy, dz]` (`[]` = auto-derived from negated area-weighted inlet STL normal, or `AngleOfAttackDeg` for `External3D`). |
| `OutletPressure` | `float` | `0.0` | Fixed kinematic outlet pressure $p/\rho$ in $\text{m}^2/\text{s}^2$. |
| `AngleOfAttackDeg` | `float` | `0.0` | Angle of attack in degrees for `External3D` runs (rotated in the XZ plane). |
| `SymmetryPlane` | `string` | `"None"` | Half-model symmetry plane for `External3D`: `"None"`, `"Y0"`, or `"Z0"`. The reference area is halved only when the plane actually cuts the body (half model of a symmetric body); a body lying entirely on one side — e.g. a mast standing on a `Z0` slip ground plane — keeps its full reference area, so its coefficients refer to the real body. |
| `ReferenceLength` | `float` | `0.1` | Reference length in meters for Reynolds number and `forceCoeffs`. |
| `ReferenceArea` | `float` | `0.0` | Explicit reference area in $\text{m}^2$ for `forceCoeffs` (`0` = read from `ReferenceAreaMetric`). |
| `ReferenceAreaMetric` | `string` | `"FrontalArea"` | Geometry metric name (in $\text{mm}^2$) used as fallback $A_{\text{ref}}$ for `External3D`. |

### External3D Domain Clearances & Patch Names
| Key | Type | Default | Description |
|---|---|---|---|
| `TunnelUpstreamFactor` | `float` | `5.0` | Upstream wind-tunnel clearance as a multiple of body length $L$ (`External3D`). |
| `TunnelDownstreamFactor` | `float` | `15.0` | Downstream wind-tunnel clearance as a multiple of body length $L$ (`External3D`). |
| `TunnelLateralFactor` | `float` | `5.0` | Lateral wind-tunnel clearance as a multiple of body width/height (`External3D`). |
| `InletPatchName` | `string` | `"inlet"` | Inlet patch name in multi-solid STL and OpenFOAM dictionaries. |
| `OutletPatchPrefix` | `string` | `"outlet"` | Prefix matching outlet patches (e.g. `outlet`, `outlet1`, `outlet2`). If any outlet exhibits backflow (`FlowShare < 0`), FluidForge logs a non-blocking `[WARNING]` naming the outlet(s); to enforce a hard gate, add a `PostCfdConstraints` rule (`FlowShare_<outlet> >= 0`) in `project.json`. |
| `WallPatchName` | `string` | `"wall"` | Wall patch name in multi-solid STL and OpenFOAM dictionaries. |

### Meshing & Quality Gates
| Key | Type | Default | Description |
|---|---|---|---|
| `BaseCellSizeMm` | `float` | `2.0` | Base background cell size in mm at refinement factor `1.0` (all `Internal3D:*` and `External3D:*` presets set `0` for scale-invariant auto-meshing via $D_h$ for `Internal3D`, or body length $L$ + automatic `NearfieldBox`/`WakeBox` `refinementRegions` for `External3D`; explicit `> 0` values remain 100% backward-compatible). |
| `CellsPerCharacteristicLength` | `float` | `0.0` | Target cells per characteristic length when `BaseCellSizeMm <= 0` (`0` = domain default `20` for `Internal3D` / `120` for `External3D`; presets set `Internal3D`: `10`/`20`/`32`, `External3D`: `60`/`120`/`200`). |
| `CellsPerSmallestPort` | `float` | `0.0` | `Internal3D` with automatic sizing: minimum surface cells across the smallest port (inlet or outlet); the finer of this and `CellsPerCharacteristicLength` applies; it also caps the total layer thickness at 10 % of the smallest port diameter. `0` = off. |
| `SurfaceRefinementLevelMin` | `int` | `1` | Minimum surface refinement level in `snappyHexMesh`. |
| `SurfaceRefinementLevelMax` | `int` | `2` | Maximum surface refinement level in `snappyHexMesh`. |
| `FeatureAngleDeg` | `float` | `30.0` | Feature edge angle threshold in degrees for `snappyHexMesh`. |
| `AddLayers` | `bool` | `true` | Enables boundary-layer prism extrusion (`addLayers` / `cfMesh` `boundaryLayers`). |
| `RelativeLayerSizes` | `bool` | `true` | Uses relative layer sizing in `snappyHexMesh` (`true` = `FinalLayerThickness`, `false` = `FirstLayerThickness`; auto-layer mode sets `relativeSizes false`). |
| `BoundaryLayerLayers` | `int` | `5` | Number of extruded wall boundary layers (all `Internal3D:*` and `External3D:*` presets set `0` for auto layer count from `TargetYPlus` and local surface cell size with `firstLayerThickness = 2 * y_p` and `relativeSizes false`; `> 0` remains explicit). |
| `BoundaryLayerExpansionRatio` | `float` | `1.2` | Layer-to-layer expansion ratio. |
| `FirstLayerThickness` | `float` | `0.05` | First layer thickness (meters when `RelativeLayerSizes = false`). |
| `FinalLayerThickness` | `float` | `0.5` | Final layer thickness ratio (when `RelativeLayerSizes = true`). |
| `MinLayerThickness` | `float` | `0.1` | Minimum allowed layer thickness (relative or meters). |
| `MaxLocalCells` | `int` | `4000000` | Maximum cells per MPI rank during `snappyHexMesh` (automatically raised up to `MaxGlobalCells` in serial runs where `MpiCores == 1`). |
| `MaxGlobalCells` | `int` | `15000000` | Maximum global cells during `snappyHexMesh` (protects against RAM overflow and multi-hour miscalculations from accidentally over-refined 3D meshes; adjust per project in `solvers/openfoam.json`, or use `MeshCalibration.MaxCells3D` in `simulation.json` / `config/simulation.local.json`, or `"MaxCells3D": 0` to disable). At the cap `snappyHexMesh` stops refining and some regions stay coarser than requested: logged as `[MESH][WARN]` and reported as `Mesh_BudgetCapped = 1`. |
| `MaxNonOrthogonality` | `float` | `65.0` | Hard `checkMesh` quality gate on maximum non-orthogonality in degrees. |
| `MaxSkewness` | `float` | `4.0` | Hard `checkMesh` quality gate on maximum skewness. |
| `MinLayerCoveragePercent` | `float` | `50.0` | Hard gate on minimum wall boundary-layer coverage percentage when `AddLayers = true`. |
| `MinFirstLayerToSurfaceCellRatio` | `float` | `0.0333` (1/30) | Smallest allowed `firstLayerThickness / surfaceCellSize` for physics-sized layers (`TargetYPlus`, `BoundaryLayerLayers: 0`). A thinner first layer makes snappyHexMesh collapse the layers over large areas, so the **effective y+ is raised** until the ratio is met (log: `TargetYPlus raised from X to Y for snappy robustness`), and layer count and expansion are re-planned (total thickness ~ one surface cell, expansion <= 1.3, 3..12 layers). The effective value is published as `EffectiveTargetYPlus`. `0` disables the limit. |
| `LayerCoverageGate` | `string` | `"Fail"` | Gate on the wall layer coverage parsed from the snappyHexMesh layer table (`AddLayers = true`): `Off` (only `MinLayerCoveragePercent` applies), `Warn` (warn below 95 %), `Fail` (below 85 % the mesh stage fails with reason code `LayerCoverage`, below 95 % a warning is logged). |
| `LayerFeatureAngleDeg` | `float` | `60` | Feature angle in degrees written to `addLayersControls.featureAngle`. |
| `SlipFeatureAngle` | `float` | `0` | Optional `addLayersControls.slipFeatureAngle` in degrees (`<= 0` omits the keyword). |
| `MinMedialAxisAngle` | `float` | `90` | Minimum medial-axis angle in degrees written to `addLayersControls.minMedialAxisAngle`. |
| `MaxThicknessToMedialRatio` | `float` | `0.3` | Maximum layer-thickness-to-medial-axis ratio written to `addLayersControls.maxThicknessToMedialRatio`. |
| `NRelaxIter` | `int` | `5` | Number of mesh relaxation iterations written to `addLayersControls.nRelaxIter` (`snapControls.nRelaxIter` stays 5). |
| `NRelaxedIter` | `int` | `0` | Optional `addLayersControls.nRelaxedIter` count (`<= 0` omits the keyword). |
| `NMedialAxisIter` | `int` | `0` | Optional `addLayersControls.nMedialAxisIter` smoothing iterations (`<= 0` omits the keyword). |
| `DecompositionMethod` | `string` | `"scotch"` | Domain decomposition method written to `system/decomposeParDict` (`"scotch"`, `"hierarchical"`, `"simple"`, `"kahip"`). |
| `SerialSnappyMeshing` | `bool` | `false` | Runs `snappyHexMesh` serially on 1 core for deterministic meshing while keeping `simpleFoam` parallel across `MpiCores`. |

### Solver, Convergence & Execution
| Key | Type | Default | Description |
|---|---|---|---|
| `EndTime` | `int` | `1000` | Maximum steady-state iterations (`endTime` in `controlDict`). |
| `WriteInterval` | `int` | `200` | Field write interval (`writeInterval` in `controlDict`). |
| `ConvergenceCheckInterval` | `int` | `0` | Optional iteration block size for periodic convergence checks (`0` = disabled). When `> 0` and `< EndTime`, `simpleFoam` advances in blocks of this size via `latestTime` until converged or `EndTime` is reached. |
| `ResidualTarget` | `float` | `1e-4` | SIMPLE residual control target for pressure and velocity/turbulence fields. |
| `ResidualTargetFloor` | `float` | `1e-7` | Lower bound for automatic `residualControl` tightening during `AutoRestartOnDrift` restarts. |
| `AutoRestartOnDrift` | `bool` | `true` | Automatically continues via `startFrom latestTime` with 0.1× tighter `residualControl` (down to `ResidualTargetFloor`) if `simpleFoam` stops early with monotonic drift. |
| `MaxConvergenceRestarts` | `int` | `3` | Maximum automatic convergence restart blocks per variant (`0` disables). |
| `UsePotentialFoamInit` | `bool` | `false` | Runs `potentialFoam` prior to `simpleFoam` for velocity initialization. |
| `MaxMassBalanceErrorPercent` | `float` | `1.0` | Hard verification gate: maximum allowed mass-balance error in percent. |
| `TrailingWindowIterations` | `int` | `100` | Trailing window length (iterations/samples) for drift and metric averaging (used when `TrailingWindowFraction <= 0`). |
| `TrailingWindowFraction` | `float` | `0.0` | Optional relative trailing window length as a fraction of total samples (clamped to `[0.01, 0.33]`, min 50 samples, capped by the final third). `0.0` disables and uses `TrailingWindowIterations`. |
| `RelativeDriftTolerance` | `float` | `0.005` | Maximum allowed relative drift across the trailing window. |
| `MinUnsteadyIterations` | `int` | `2000` | Minimum solver iterations required before an `UnsteadyStationary` oscillation verdict is accepted (unless `EndTime` is reached). `0` disables this guard. |
| `MinUnsteadyPeriods` | `float` | `2.5` | Minimum number of complete dominant oscillation periods required inside the trailing window before accepting `UnsteadyStationary` (unless `EndTime` is reached). |
| `AbsoluteTolerances` | `Dictionary<string, float>` | `{}` | Per-metric minimum absolute tolerance overrides used with `MetricTolerance` (`|Δ| <= RelativeDriftTolerance * |mean| + Absolute`). |
| `TreatUnconvergedAsFailed` | `bool` | `true` | Marks unconverged runs as failed (`SimulationFailed = true`). |
| `TargetYPlus` | `float` | `5.0` | Target wall $y^+$ (`FastAndDirty = 50.0`, `Medium = 50.0`, `StandardFine = 30.0`; `nutUSpaldingWallFunction` + `omegaWallFunction` `binomial`). |
| `YPlusWarnFactor` | `float` | `3.0` | Warning multiplier on the **effective** `TargetYPlus` (the y+ the layer planning aimed for, `EffectiveTargetYPlus`); `YPlus_P95` above it logs `[YPlusP95]` and sets `YPlusP95Warning = 1` (no failure). |
| `ExportVtk` | `bool` | `false` | Runs `foamToVTK` after solving to export VTK post-processing files. |
| `OpenFoamBashrcPath` | `string` | `""` | Explicit path to OpenFOAM's `etc/bashrc` (`""` auto-detects `/usr/lib/openfoam/openfoam2506/etc/bashrc` or fallback paths). |
| `MixedPrecision` | `bool` | `false` | Runs OpenFOAM in mixed precision (`SPDP`: single-precision fields, double-precision linear-solver sums) when an `SPDP` build is installed, sourcing `etc/bashrc WM_PRECISION_OPTION=SPDP`; otherwise falls back cleanly to `DP` (logged once). Affects only the flow solvers (`simpleFoam`/`buoyantSimpleFoam`/`potentialFoam`/`chtMultiRegionSimpleFoam`/`foamRun`); meshing, `checkMesh`, `decomposePar`/`reconstructPar` and other utilities always run in `DP`. The result metric `OpenFoam_UsedSpdp` records the precision actually used (`1` = `SPDP`, `0` = `DP`, also after fallback). `StandardFine` fingerprints are unchanged. `true` in the `FastAndDirty`/`Medium` presets of `External3D:Turbulent`, `Internal3D:Turbulent`, `Thermal:Convection`; `StandardFine` and CHT stay `DP`. Omitted from `effective-config.json` when `false`. |
| `OpenFoamSpdpBashrcPath` | `string` | `""` | Optional path to an `SPDP`-compiled OpenFOAM `etc/bashrc` (used when `MixedPrecision` is `true`; must contain a `platforms/*SPDP*/bin` build and match the DP `WM_PROJECT_VERSION`). `""` auto-detects an `SPDP` platform under the `OpenFoamBashrcPath` root, then `~/software/openfoam-spdp/OpenFOAM-*/etc/bashrc`. |
| `MpiRunPath` | `string` | `"/usr/bin/mpirun"` | MPI launcher used for OpenFOAM parallel runs (isolated from Conda/MPICH). |
| `TimeoutSeconds` | `int` | `0` | Run time limit in seconds for one OpenFOAM command (mesher, utility or solver call); `0` = no timeout. A timed-out command is terminated with its whole process tree (incl. MPI ranks, orphan re-check via `/proc`) and fails the variant (exit code `124`). Excluded from the fingerprint; omitted when `0`. |
| `CustomTemplateDirectory` | `string` | `""` | Optional directory of custom OpenFOAM template files overriding generated dictionaries. |
| `CustomDictionaryOverrides` | `Dictionary<string, Dictionary<string, string>>` | `{}` | Per-dictionary key overrides (e.g. `{"system/fvSolution": {"nNonOrthogonalCorrectors": "2"}}`). |
| `ResultMetrics` | `Dictionary<string, string>` | `{"PressureDrop": "PressureDrop"}` | Maps output metric names in `PassiveParameters` to post-processed keys (e.g. `PressureDrop` or `Drag`/`Lift`). A layer that sets it **replaces** the default entirely (no merge). In `External3D`, `PressureDrop` never takes part in convergence/drift checks. |
| `Thermal` | `OpenFoamThermalOptions?` | `null` | Optional single-region convective heat transfer (`buoyantSimpleFoam`, Phase 7B). `null` or `Enabled = false` leaves the isothermal `simpleFoam` setup unchanged. See section 6.1. |
| `Cht` | `OpenFoamChtOptions?` | `null` | Optional multi-region conjugate heat transfer (`chtMultiRegionSimpleFoam`, Phase 7C). `null` or `Enabled = false` leaves single-region cases unchanged. See section 6.2. |

### 6.1 `Thermal` (`OpenFoamThermalOptions`)

| Key | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Switches the case to `buoyantSimpleFoam` with an energy equation, `thermophysicalProperties`, `g`, `T`, `p_rgh`, `alphat`, and thermal function objects (`p` becomes static pressure in Pa). |
| `FluidPreset` | `string` | `"Water_20C"` | Fluid preset from `ThermalMaterials` (`"Water_20C"`, `"Air_20C"`, `"WaterGlycol_50_50"`, `"Oil_ISO32"`, or `"Custom"`). Named presets also set density and viscosity for meshing and `Re`. |
| `EquationOfState` | `string` | `"Auto"` | `"Auto"` (`Boussinesq` for liquids with buoyancy, else preset default: `rhoConst` for liquids / `perfectGas` for gases), `"rhoConst"`, `"Boussinesq"`, or `"perfectGas"`. |
| `EnableBuoyancy` | `bool` | `false` | `false` writes `g = (0 0 0)` (pure forced convection); `true` writes `Gravity`. |
| `Gravity` | `float[]` | `[0, 0, -9.81]` | Gravity vector in m/s² used when `EnableBuoyancy` is `true`. |
| `ReferencePressurePa` | `float` | `101325` | Absolute reference/outlet pressure in Pa (`p_rgh` and `p` are in Pa, not `p/rho`). |
| `InletTemperatureK` | `float` | `293.15` | Inlet, initial, outlet backflow, and Boussinesq `T0` temperature in K. |
| `WallThermalMode` | `string` | `"Isothermal"` | `"Isothermal"` (`fixedValue` `WallTemperatureK`) or `"ConstantHeatFlux"` (`externalWallHeatFluxTemperature`, mode `flux`, `WallHeatFluxWm2`). |
| `WallTemperatureK` | `float` | `353.15` | Heated-wall temperature in K for `"Isothermal"`. |
| `WallHeatFluxWm2` | `float` | `10000` | Heat flux into the fluid in W/m² for `"ConstantHeatFlux"`. |
| `HeatedWallPatches` | `string[]` | `["heated_walls"]` | Heated wall patch names; if none exist in the mesh, every wall not listed in `AdiabaticWallPatches` is heated. |
| `AdiabaticWallPatches` | `string[]` | `["adiabatic_walls"]` | Adiabatic wall patch names (`zeroGradient` temperature). |
| `TurbulentPrandtl` | `float` | `0.85` | Turbulent Prandtl number `Prt` written to `turbulenceProperties` and `0/alphat`. |
| `CharacteristicLengthMm` | `float` | `0` | Characteristic length in mm for `Nu` and `Re` (`0` = `HydraulicDiameter`, else smallest port equivalent diameter). |
| `MaxEnergyBalanceErrorPercent` | `float` | `2.0` | Maximum allowed energy balance error `|Q_wall - Q_fluid| / max(|Q_wall|, |Q_fluid|) * 100` in %. |
| `EnergyBalanceGate` | `string` | `"Fail"` | Energy balance gate switch: `"Fail"` (hard gate in `Medium`/`StandardFine`), `"Warn"` (log only, used in `FastAndDirty`), or `"Off"`. |
| `ReferenceNusselt` | `float` | `0` | Baseline Nusselt number `Nu0` for `PEC = (Nu/Nu0) / (f/f0)^(1/3)` (`0` = omit `PEC`). |
| `ReferenceFrictionFactor` | `float` | `0` | Baseline Darcy friction factor `f0` for `PEC` (`0` = omit `PEC`). |
| `CustomThermalConductivityWmK` | `float` | `0.598` | Thermal conductivity in W/(m·K) for `FluidPreset = "Custom"`. |
| `CustomSpecificHeatJkgK` | `float` | `4182` | Specific heat capacity in J/(kg·K) for `FluidPreset = "Custom"`. |
| `CustomMolarMassKgKmol` | `float` | `18.015` | Molar mass in kg/kmol for `FluidPreset = "Custom"`. |
| `CustomThermalExpansion1PerK` | `float` | `2.07e-4` | Thermal expansion coefficient `beta` in 1/K for `FluidPreset = "Custom"` with `Boussinesq`. |

### 6.2 `Cht` (`OpenFoamChtOptions`)

Multi-region conjugate heat transfer with OpenFOAM v2506 `chtMultiRegionSimpleFoam`. Uses a single conformal domain split with `splitMeshRegions -cellZonesOnly -overwrite` (or `-cellZones` when `SplitCellZonesOnly = false`) and `compressible::turbulentTemperatureCoupledBaffleMixed` interfaces. `Cht.Enabled` and `Thermal.Enabled` are mutually exclusive (case generation, case writing and solving throw `InvalidOperationException` when both are `true`).

| Key | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Enables `chtMultiRegionSimpleFoam` multi-region CHT case generation and solving. |
| `MeshingMode` | `string` | `"SnappyHexMesh"` | Conformal meshing workflow: `"SnappyHexMesh"` (`cellZoneInside inside`) or `"BlockMeshTopoSet"`. |
| `SplitCellZonesOnly` | `bool` | `true` | `true`: after `snappyHexMesh`, `topoSet -dict system/topoSetDict.background` gives the background region (the region without `SurfaceFile`, else the first solid) an explicit `cellZone` (all cells minus the other region `cellZone`s), and `splitMeshRegions -cellZonesOnly -overwrite` splits strictly by `cellZone`. `false`: `splitMeshRegions -cellZones -overwrite` (no background `topoSet`). |
| `Regions` | `ChtRegionSpec[]` | `[]` | Fluid and solid regions (`Name`, `Kind`, `MaterialPreset` from `ThermalMaterials`, `SurfaceFile`, `InsidePoint`, `RefinementLevelMin`, `RefinementLevelMax`, `CustomThermalConductivityWmK`, `CustomSpecificHeatJkgK`, `CustomDensityKgM3`, `CustomDynamicViscosityPaS`, `CustomMolarMassKgKmol`, `InletPatches`, `OutletPatches`, `InletTemperatureK`, `InletVelocityMs`, `VolumetricFlowRate`, `InletDirection`, `TurbulenceModel`, `EquationOfState`, `BasePatches`, `AdiabaticPatches`, `BaseHeatFluxWm2`, `BaseTemperatureK`, `VolumetricHeatSourceWm3`, `HydraulicDiameterM`). `HydraulicDiameterM` (m, default `0`) sets the inlet turbulence mixing length `lMix = 0.07 * D_h` of a fluid region; `0` falls back to `HydraulicDiameter`, else `0.02 m`. `MaterialPreset = "Custom"` requires positive, finite `CustomDensityKgM3`, `CustomThermalConductivityWmK`, `CustomSpecificHeatJkgK` (fluids also `CustomDynamicViscosityPaS` and `CustomMolarMassKgKmol`), otherwise an `InvalidOperationException` is thrown. Region STLs are looked up in the `geometry.*` artifacts and the geometry directory and copied (scaled to meters) to `constant/triSurface/<SurfaceFile>`; an empty `InsidePoint` is filled from `<stem>.seed.json` next to the source STL. |
| `ReferencePressurePa` | `float` | `101325` | Absolute reference/outlet pressure in Pa. |
| `InitialTemperatureK` | `float` | `293.15` | Global initial uniform temperature in K. |
| `EnableBuoyancy` | `bool` | `false` | Enables gravity across fluid regions (`false` writes `g = (0 0 0)`). |
| `Gravity` | `float[]` | `[0, 0, -9.81]` | Gravity vector in m/s² when `EnableBuoyancy` is `true`. |
| `TurbulentPrandtl` | `float` | `0.85` | Turbulent Prandtl number `Prt` for turbulent fluid regions. |
| `MaxInterfaceOrphanFaces` | `int` | `0` | Hard gate: maximum allowed unmatched/orphan coupled interface faces (`0` = strictly conformal). |
| `MaxCoupledEnergyBalanceErrorPercent` | `float` | `2.0` | Maximum allowed coupled solid-fluid energy balance error in %. |
| `CoupledEnergyBalanceGate` | `string` | `"Fail"` | Coupled energy balance gate switch: `"Fail"`, `"Warn"`, or `"Off"`. |
| `OuterIterations` | `int` | `1500` | Outer SIMPLE iterations (`system/controlDict endTime`); a stage/run `MaxSolverIterations` > 0 overrides it. |
| `WriteInterval` | `int` | `100` | Output write interval (`system/controlDict writeInterval`). |
| `ResidualTarget` | `float` | `1e-5` | Per-region `SIMPLE.residualControl` target. After the run the last initial residual of every region/field is compared with it: above target only warns (`OpenFoam_Converged = 0`); above `1000 x ResidualTarget` **and** above `0.1` fails the run with `FailureReason = "Unconverged"` when `TreatUnconvergedAsFailed` is `true`. Converged cases stop early via `residualControl` and are unaffected. |
| `NonOrthogonalCorrectors` | `int` | `1` | `SIMPLE.nNonOrthogonalCorrectors` in fluid **and** solid `system/<region>/fvSolution` (clamped to `>= 0`). Raise to 2–3 for curved/non-orthogonal 3D walls. |
| `UseCellLimitedGrad` | `bool` | `false` | `true` writes `gradSchemes { default cellLimited Gauss linear 1; }` in fluid **and** solid `fvSchemes` (else `Gauss linear`); suppresses gradient overshoots that trigger `SIGFPE` on skewed cells. |
| `LaplacianLimiter` | `float` | `0.5` | Non-orthogonal limiter (clamped `[0, 1]`): `laplacianSchemes default Gauss linear limited <val>` and `snGradSchemes default limited <val>` in fluid **and** solid `fvSchemes`. Lower = more stable (`0` = uncorrected). |
| `UseFirstOrderConvection` | `bool` | `false` | `true` writes `bounded Gauss upwind` for `div(phi,U)`, `div(phi,h)`, `div(phi,K)` in fluid `fvSchemes` (else `bounded Gauss linearUpwind`). |
| `RelaxationP` | `float` | `0` | Fluid `relaxationFactors.fields.p_rgh`; `0` = automatic `0.3`, `> 0` clamped to `(0.05, 1]`. |
| `RelaxationU` | `float` | `0` | Fluid `relaxationFactors.equations.U`; `0` = automatic `0.7`, `> 0` clamped to `(0.05, 1]`. |
| `RelaxationH` | `float` | `0` | Fluid energy relaxation `"(h\|e)"` only; `0` = automatic (`0.9` with buoyancy / non-`rhoConst`, else `0.95`), `> 0` clamped to `(0.05, 1]`. Solid regions always keep `h 1` (linear PCG conduction is not slowed down). |
| `SnappyMaxNonOrtho` | `int` | `65` | `meshQualityControls.maxNonOrtho` in the CHT `snappyHexMeshDict`. |
| `SnappyMaxInternalSkewness` | `float` | `4` | `meshQualityControls.maxInternalSkewness` in the CHT `snappyHexMeshDict`. |
| `SnappyNSmoothPatch` | `int` | `3` | `snapControls.nSmoothPatch` in the CHT `snappyHexMeshDict`. |
| `PruneDisconnectedFluidPockets` | `bool` | `true` | K2b: after the background `topoSet` and before `splitMeshRegions`, a BFS over ASCII `constant/polyMesh/{owner, neighbour, boundary, cellZones}` moves fluid cells not reachable from the region's inlet AND outlet patches (disconnected snappyHexMesh micro-pockets → `SIGFPE`) into the background solid `cellZone`. No-op for binary/missing files or without outlet seeds. |
| `UseGamgPressureSolver` | `bool` | `false` | `true`: fluid `system/<fluid>/fvSolution` `solvers.p_rgh` uses `GAMG` (`smoother GaussSeidel; tolerance 1e-7; relTol 0.01; maxIter 100`) instead of `PCG/DIC`. |

> **CHT mesh safeguards:** after `splitMeshRegions`, `OpenFoamChtMesher.Run` reads the per-region cell counts (`ChtMeshResult.RegionCells`) from the `nCells:` note header of `constant/<region>/polyMesh/owner` (fallback without any owner file: the per-region `cells:` of `checkMesh -allRegions`). It fails when a configured region's `owner` is missing or reports 0 cells, or — with `MpiCores > 1` — when a region has fewer cells than MPI cores (empty `decomposePar` parts). When `0/` and at least one `constant/<region>/polyMesh/boundary` exist, it then rewrites the case (`OpenFoamChtCaseWriter.WriteCase`, keeping the existing `controlDict` `endTime`) so `0/<region>/*` covers every real post-split patch (e.g. `xmin`, `xmax`, `solid_to_fluid`); opt out with `refreshCaseFieldsAfterSplit: false`.

> **CHT metrics:** function objects sample every `max(1, min(10, endTime / 20))` iterations and the post-processor averages the last 20 % of the samples (trailing window). Per fluid region: `Cht_<region>_PressureDrop` (`|p_rgh_in - p_rgh_out|`, area means, Pa), `Cht_<region>_MassBalanceError` (`|m_in + m_out| / max(|m_in|, |m_out|) * 100`, %), `Cht_<region>_YPlus_Mean` / `Cht_<region>_YPlus_P95`. Primary metrics: `PressureDrop = max(Δp_region)` (bottleneck, never the sum), `MassBalanceError = max(...)`, `YPlus_P95 = max(...)`. Solid net balance includes `Q_vol = VolumetricHeatSourceWm3 * V_solid` (volume from `cht_metadata.json`); the two-fluid hot-vs-cold cross-check runs only when every solid is adiabatic to the outside (no base flux, no volumetric source). `FOAM FATAL ERROR`, floating point exceptions or `nan`/`inf` values in the solver log fail the run with `FailureReason = "Diverged"`. Presets: `Thermal:CHT:FastAndDirty`, `Thermal:CHT:Medium`, `Thermal:CHT:StandardFine` (all `AddLayers = false`; see [Physics Presets](physics-presets.md)).

> **OpenFOAM `PressureDrop` (Internal3D):** the metric is the **mass-flux weighted total pressure drop** `p0_in - sum(w_i * p0_out_i) / sum(w_i)` with `p0 = rho * (p + |U|^2 / 2)`, where `p` and `|U|^2` are `weightedAverage` (weight `phi`) patch averages written by the generated `totalPressure_<patch>` function objects (outlets weighted by their mean flux). It therefore does not depend on the velocity profile. The former area-mean definition (kinetic term from `|<U>|^2`) is still reported as `PressureDropAreaMean`; if the mass-flux data are missing (older cases), `PressureDrop` falls back to it with a warning. `ReynoldsNumber` uses `HydraulicDiameter` if set, otherwise the hydraulic diameter the auto-mesher derived from the inlet (`HydraulicDiameterM`), otherwise `ReferenceLength`.

> **OpenFOAM Convergence Judge & Unsteady Vortex Shedding:** Convergence checks filter strictly on the metrics requested in `ResultMetrics` (including `FlowDistributionCv`, the RMS coefficient of variation across outlet fluxes in %) and evaluate drift via `MetricTolerance` (`RelativeDriftTolerance` + `AbsoluteTolerances`). When a trailing window shows no significant monotonic trend (stationary vortex shedding), `MinUnsteadyIterations` and `MinUnsteadyPeriods` ensure a sufficiently long multi-period averaging window before accepting `OpenFoam_Unsteady = 1` with an integer-period-aligned mean.

---

## 7. `workflow.json` (`WorkflowConfig`)

Root configuration for declarative Level-2 cross-loop workflows (`--workflow <file>`). See [Modular Workflows](modular-workflows.md) for architecture and examples.

| Key | Type | Default | Description |
|---|---|---|---|
| `Schema` (`"$schema"`) | `string?` | `null` | Optional JSON Schema reference (`"$schema"` in JSON) for editor validation and autocomplete. |
| `WorkflowName` | `string` | `""` | Human-readable workflow name recorded in `workflow-graph.json` and logs. |
| `Steps` | `WorkflowStepConfig[]` | `[]` | Ordered or DAG-linked workflow steps (see section 7.1). |

### 7.1 `Steps` (`WorkflowStepConfig[]`)

#### Common Fields
| Key | Type | Default | Description |
|---|---|---|---|
| `Id` | `string` | `""` | Unique step identifier within the workflow DAG. |
| `Type` | `WorkflowStepType` | `"Optimize"` | Step primitive: `"Optimize"`, `"Select"`, `"Transform"`, `"TopologyOptimize"`, or `"Evaluate"`. |
| `InputStep` | `string?` | `null` | Optional ID of the upstream step whose output `CandidateCollection` feeds this step. |
| `InputSteps` | `string[]?` | `null` | O9: several upstream step IDs whose candidates are merged in the listed order (e.g. a `Select` over several form-family `Optimize` steps). Mutually exclusive with `InputStep` (`WF_CONFLICTING_INPUT_STEPS`). Merged candidates carry `OriginStepId`; a `CandidateId` produced by more than one upstream step becomes `"{stepId}:{candidateId}"`. The incoming artifacts are those every upstream step provides. |

#### `Optimize` & `Evaluate` Fields
| Key | Type | Default | Description |
|---|---|---|---|
| `SimulationConfig` | `string?` | `null` | Optional relative path to an alternative `simulation.json` for this step. |
| `SimulationOverrides` | `JsonObject?` | `null` | Optional inline JSON overrides applied on top of `SimulationConfig`. |
| `Stages` | `StageConfigDto[]?` | `null` | Optional Level-1 multi-stage solver pipeline overriding `SimulationConfig.Stages` for this step. |
| `EvaluatorName` | `string?` | `null` | Optional named evaluator resolved via `IWorkflowProjectDefinition.CreateEvaluator`. |
| `GeneratorName` | `string?` | `null` | Optional named geometry generator resolved via `IWorkflowProjectDefinition.CreateGenerator`. |
| `SeedFromStep` | `string?` | `null` | Optional upstream step ID whose top candidates warm-start this `Optimize` step. |
| `WarmStartTopK` | `int` | `0` | Number of top candidates from `SeedFromStep` used for warm-starting (`0` = disabled). |
| `ParameterBounds` | `Dictionary<string, {Min, Max}>?` | `null` | O9: per-step parameter bounds; replace `project.json` `ParameterBounds` for this step only (one form family per step). `MaxDeviations` are re-derived as in `project.json` (10 % of the range unless the project sets one). Each entry needs finite `Min <= Max` (`WF_INVALID_PARAMETER_BOUNDS`). |
| `BaseParameters` | `Dictionary<string, float>?` | `null` | O9: per-step base parameters, overlaid on `project.json` `BaseParameters` for this step only (must be finite). |

#### `Select` Fields
| Key | Type | Default | Description |
|---|---|---|---|
| `Strategy` | `string` | `"TopK"` | Selection strategy: `"TopK"`, `"ParetoFront"`, `"ParetoKnee"`, `"ParetoSpread"`, `"ExplicitIds"`, or `"DiverseTopK"` (O9: greedy pick of the fittest candidates that also differ clearly in shape; first pick = best fitness, then max `fitnessNorm + DiversityWeight * minDistToSelected`, ties by `CandidateId`). |
| `Count` | `int` | `3` | Target number of candidates to select (used by `TopK`, `ParetoKnee`, `ParetoSpread`, `DiverseTopK`). |
| `DiversityWeight` | `float` | `0.5` | `DiverseTopK`: weight of the shape-distance term (finite, `>= 0`; `0` = plain `TopK`). Fitness and distances are normalized to `[0, 1]`. |
| `DiversityFeaturePrefix` | `string` | `"Shape_"` | `DiverseTopK`: metric prefix of the shape-descriptor features (O5). If no candidate has such a metric, `Parameters` are used. Every feature column is min-max normalized to `[0, 1]` (constant column → 0), distances are divided by `sqrt(D)`. A feature missing on one side counts as distance 1, on both sides it is skipped; candidates with no comparable feature count as fully distinct. |
| `FeasibleOnly` | `bool` | `true` | Filters out infeasible candidates before applying `Strategy`. |
| `ExplicitIds` | `string[]?` | `null` | Explicit candidate IDs to select when `Strategy = "ExplicitIds"`. |
| `Filter` | `StageGateConstraintDto[]?` | `null` | Optional metric filter constraints evaluated before applying `Strategy`. |
| `PauseForApproval` | `bool` | `false` | Pauses workflow execution after selection until human approval (`approved_candidates.json`) is supplied and resumed via `--resume`. |

#### `Transform` Fields
| Key | Type | Default | Description |
|---|---|---|---|
| `Transformer` | `string?` | `null` | Name of the `IVariantTransformer` to invoke for `Transform` steps. |
| `Options` | `JsonObject?` | `null` | Optional free-form JSON options passed to the transformer or topology optimizer. |
| `Parallel` | `bool` | `false` | Enables parallel execution over incoming candidates when supported. |

#### `TopologyOptimize` Fields
| Key | Type | Default | Description |
|---|---|---|---|
| `Backend` | `string?` | `null` | Topology optimizer backend name resolved via `ITopologyOptimizerRegistry` (`"VoxelSimpLangelaar"` or alias `"NativeAmGrower"`). |
| `Preset` | `string?` | `null` | WP 7.5-FEM.3C: native grower accuracy preset `"TopoOpt:FastAndDirty"`, `"TopoOpt:Medium"` or `"TopoOpt:StandardFine"` (canonical `"TopoOpt:Native:*"`, shorthand `"TopoOpt"`; also accepted as `Options.Preset`). Supplies `VoxelsPerMinMember`, `SolverTolerance`, `FinalSolverTolerance`, `MaxIterations` as base values; explicit `Options` win. Simulation presets are rejected (`WF_INVALID_TOPOPT_PRESET`). |
| `TargetVolumeFraction` | `float?` | `null` | Optional legacy target material volume fraction in `(0, 1]` for fixed-volume compliance minimization. When omitted (`null`, default), the native grower minimizes material subject to the structural requirements. |
| `MaxOverhangDeg` | `float` | `45.0` | Maximum self-supporting overhang angle in degrees for additive manufacturing constraints. |
| `BuildDirection` | `float[]?` | `null` | Optional build direction vector `[x, y, z]` for overhang constraints. |
| `LoadCaseRef` | `string?` | `null` | Optional load-case reference identifier or artifact key. |
| `NonDesignArtifact` | `string?` | `null` | Optional artifact key for the non-design (preserved) solid region. |
| `FluidVoidArtifact` | `string?` | `null` | Optional artifact key for the fluid void (keep-out) region. |

`MaxOverhangDeg` must be 45 for the `VoxelSimpLangelaar` backend: on cubic voxels only 45° is exact, other angles are rejected instead of being silently quantized (anisotropic voxels are a later work package).

##### `VoxelSimpLangelaar` / `NativeAmGrower` `Options` (Native C# Grower, WP 7.5-FEM.2)
| Key | Type | Default | Description |
|---|---|---|---|
| `Process` | `string?` | `null` | Optional printing process (`"FDM"` or `"MetalLPBF"`) deriving default minimum member size and bridge length (WP 7.5.4 / §E). |
| `LineWidthMm` | `double` | `0.42` | FDM extrusion line width in mm (used to derive `MinThicknessMm = 5 * LineWidthMm` when `Process = "FDM"`). |
| `MinThicknessMm` | `double?` | derived | Explicit minimum member size $d_{\min}$ in mm (wins over printer/part-scale defaults). |
| `BridgeLengthMm` | `double?` | derived | Maximum self-supporting horizontal bridge span in mm (`5.0` for `FDM`, `0.0` for `MetalLPBF` / printer-independent). |
| `VoxelSizeMm` | `double?` | derived | Cubic voxel edge length (proposal `min(d_min/3, t_min/2)`). Must be ≤ t_min(non-design) / 2 unless `VoxelSizeGuard = "Warn"`. |
| `VoxelsPerMinMember` | `double` | `3.0` | Voxels across $d_{\min}$ for the derived voxel size $h = \min(d_{\min}/n,\ t_{\min}/2)$ (`TopoOpt:FastAndDirty` = 2). Ignored when `VoxelSizeMm` is set. |
| `SolverTolerance` | `double` | `1e-4` | Relative FCG tolerance of the multigrid solver inside the grower loop. |
| `FinalSolverTolerance` | `double` | `1e-6` | Relative FCG tolerance of the final 0/1 evaluation. |
| `VoxelSizeGuard` | `string` | `"Error"` | `Error`: a too-coarse voxel grid aborts the step. `Warn`: warning + metric `TopoOpt_VoxelSizeGuardViolated = 1` (exploration only). |
| `FilterRadiusMm` | `double?` | `d_min` | Physical density-filter radius in mm (independent of voxel size; paired with robust eroded minimum thickness). |
| `FilterRadiusVoxels` | `double?` | — | **Deprecated** alias (design depends on the voxel size); converted to mm with a warning. |
| `AllowedDisplacementMm` | `double?` | `null` | Optional displacement limit at loaded zones in load direction (mm); when omitted, internal compliance limits (`ComplianceLimitFactor * c_solid`) govern. |
| `ComplianceLimitFactor` | `double` | `2.5` | Multiplier on solid-domain compliance when no explicit displacement limit is given. |
| `PenaltyExponent` | `double` | `3.0` | Final SIMP penalty p (continued from 1 → p in steps of 0.5). |
| `MaxIterations` / `ConvergenceTol` | `int` / `double` | `150` / `0.02` | Iteration limit and design-change convergence tolerance at the final continuation stage. |
| `EnableOverhangFilter`, `SupportNonDesignOverhangs`, `RobustMinimumThickness`, `SelfWeight` | `bool` | `true` | 45° Langelaar printability filter, NonDesign overhang support, robust eroded-field minimum thickness, and design-dependent self-weight. |
| `MaxDegreeOfParallelism` | `int` | `-1` | Thread count for the native multi-core matrix-free multigrid solver (`-1` = all logical cores; bit-identical results across thread counts). |

The native C# grower runs purely on .NET 9 with zero Python dependencies, uses a deterministic winding-number STL voxelizer, 8-node incompatible-mode voxel elements with build-frame orthotropic FDM elasticity, matrix-free geometric multigrid + FCG, and MMA. It writes the neutral ZLib-compressed binary density field (`field.topopt.field`), a ZLib-compressed binary VTK `ImageData` `.vti` (`field.topopt.density`), and `print_sheet.json` (`report.print_sheet`).

Reported metrics: `TopoOpt_Iterations`, `TopoOpt_ComplianceNmm` (fᵀu, N·mm), `TopoOpt_StrainEnergyJ` (½fᵀu, J), `TopoOpt_VolumeFraction`, `TopoOpt_MaterialVolumeMm3`, `TopoOpt_GraynessPercent`, `TopoOpt_OverhangViolationPercent`, `TopoOpt_FilterRadiusMm`, `TopoOpt_MinMemberSizeMm`, `TopoOpt_Converged`, `TopoOpt_ActiveVoxels`, `TopoOpt_FreeDesignVoxels`, `TopoOpt_EquilibriumError`, `TopoOpt_WallTimeSeconds`, `TopoOpt_ConnectedComponents`, `TopoOpt_DroppedPivots`, `TopoOpt_MinimumThicknessGoverns`, `TopoOpt_FormulationMode` (`0` = LeastMaterial, `1` = FixedVolume), `TopoOpt_Utilization_<Requirement>`, and per-load-case `TopoOpt_AppliedForce{X,Y,Z}N` / `TopoOpt_Reaction{X,Y,Z}N`.

`PicoGkSimpReconstruct` evaluates `field.topopt.field` directly on PicoGK's finer voxel grid via `IImplicit` (smooth trilinear hand-over with `SmoothMm` default `0`, legacy `geometry.topopt` STL supported as fallback), adds exact `NonDesign`, subtracts exact `FluidVoid` and `KeepOut`, exports `geometry.solid` (and `geometry.topopt`), and reports `Reconstructed_FloatingStartsBeforeRepair`, `Reconstructed_FloatingStartsFixed`, `Reconstructed_FloatingStarts`, and `Reconstructed_OverhangAreaViolationPercent` / `…Mm2`.

#### `Evaluate` Output Fields
| Key | Type | Default | Description |
|---|---|---|---|
| `PreserveArtifacts` | `bool` | `true` | Preserves upstream artifacts on evaluated candidates. |
| `ComputeFinalRanking` | `bool` | `false` | Computes Pareto optimality and ranks output candidates after evaluation. |

---

## 8. `solvers/fem.json` (`FemOptions`)

> **Where does a setting end up in CalculiX / Gmsh?** See [`schemas/native-keywords.json`](../schemas/native-keywords.json) (same classification as for OpenFOAM): e.g. `EquationSolver` → `job.inp` `*STATIC, SOLVER=`, `Material` → `*MATERIAL` / `*ELASTIC` / `*DENSITY`, `ElementOrder` → `Mesh.ElementOrder` and `C3D10`/`C3D4`; the relative sizing keys are **Derived** (FluidForge computes `Mesh.CharacteristicLengthMax`/`Min`). Gmsh options FluidForge always writes (`Mesh.Algorithm`, `Mesh.Algorithm3D`, `Mesh.RandomSeed`, `Mesh.MeshSizeFromCurvature = 0`, `Mesh.Optimize`) are listed there as well.

Structural FEM solver settings for **CalculiX (`ccx`) + Gmsh** (`Solvers/Fem`). See [Structural FEM Guide](fem-guide.md) for unit conventions, boundary zones, and verification benchmarks.

### General, Meshing & Execution (`FemOptions`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Schema` (`"$schema"`) | `string?` | `null` | Optional JSON Schema reference (`"$schema"` in JSON) for editor validation (`schemas/fem.schema.json`). |
| `AnalysisType` | `FemAnalysisType` | `"StaticLinear"` | Analysis type: `"StaticLinear"`, `"Buckling"` (`*STATIC` preload + `*BUCKLE`), or `"Frequency"` (standalone `*FREQUENCY` modal analysis). `"Thermal"` and `"ThermoMechanical"` are not supported yet. |
| `EigenModesCount` | `int` | `6` | Number of eigenmodes requested for standalone `AnalysisType: "Buckling"` or `"Frequency"` (`1..50`). |
| `ComputeBucklingModes` | `int` | `0` | Companion linear buckling modes (`*BUCKLE`) appended after each `*STATIC` step when `AnalysisType: "StaticLinear"` (`0` = disabled, `1..50`). With multiple `LoadCases`, `Fem_BucklingLoadFactor` reports the conservative minimum positive λ across all load cases. |
| `ComputeModalModes` | `int` | `0` | Companion natural frequency modes (`*FREQUENCY`) appended after static steps when `AnalysisType: "StaticLinear"` (`0` = disabled, `1..50`). Clears prior loads (`OP=NEW`) so gravity/body loads never conflict with ARPACK. |
| `CalculixPath` | `string` | `"ccx"` | CalculiX executable name or path. |
| `GmshPath` | `string` | `"gmsh"` | Gmsh executable name or path used for 3D tetrahedral meshing. |
| `ElementOrder` | `int` | `2` | `2` = quadratic `C3D10` (every preset). `1` = linear `C3D4` is an expert option only and prints a warning: C3D4 locks in bending (−33 % / −69 % deflection on stocky / thin cantilevers). |
| `ElementsPerCharacteristicLength` | `double` | `25.0` | $N_L$ of the relative sizing $h = \min(L_{ref}/N_L,\ t_{min}/n_t)$ (preset-owned: 12 / 25 / 50 for FastAndDirty/Medium / StandardFine). |
| `ElementsThroughThickness` | `double` | `2.0` | $n_t$: quadratic elements through the minimum wall thickness $t_{min}$ (preset-owned: 1 / 2 / 3). |
| `CharacteristicLengthMm` | `double?` | `null` | Optional explicit $L_{ref}$ in mm (default: bounding-box diagonal of the FEM input geometry). |
| `MinWallThicknessMm` | `double?` | `null` | Optional explicit $t_{min}$ in mm (default: area-weighted 5th percentile of inward ray-cast wall thickness of the STL). |
| `TargetElementSizeMm` | `double?` | `null` | Expert override: absolute element size in mm instead of the relative sizing. Prints a warning; results are graded `Exploration` unless the mesh-convergence check passes. |
| `MinElementSizeMm` | `double?` | `null` | Expert override: absolute minimum element size for curvature refinement (default $h/4$). |
| `MaxElementSizeMm` | `double?` | `null` | **Deprecated, ignored** (prints a warning): the target size already is the largest element size Gmsh produces. |
| `CurvatureElementsPerCircle` | `int` | `16` | FluidForge's own curvature size field — **not** Gmsh's `Mesh.MeshSizeFromCurvature`, which FluidForge always writes as `0`. Former name `MeshSizeFromCurvature` (still accepted). Curvature refinement in elements per full circle (12 / 24 / 48 per preset; 48 in StandardFine resolves a hole stress concentration to ~0.1 r, measured on the Kirsch plate: 24 gave +2...3 % on K_t): local size $2\pi r/N$ from the principal curvature of the STL's vertex positions (quadric tangent plane + exact osculating-circle normal curvatures + Euler fit, per smooth sheet; facet normals are not used because marching-cubes slivers make them noisy), clamped to $[h/4, h]$, passed to Gmsh as a background field. Gmsh's own discrete-curvature sizing is disabled (it refined flat faces of faceted STLs to $h_{min}$). `0` disables refinement. Never lowered silently for the element budget (WP 7.5-FEM.3B); budget limits go through `ElementBudgetPolicy`. |
| `LocalThicknessSizing` | `bool` | `true` | WP 7.5-FEM.3B local wall-thickness size field. Per-vertex wall thickness $t(\mathbf{x})$ (inward rays along smooth normals, sliver rays $< 0.5\,t_{min}$ rejected, lower quartile of the incident facets) gives $h(\mathbf{x}) = \mathrm{clamp}(\min(h_{global}, t(\mathbf{x})/n_t, 2\pi r(\mathbf{x})/N_c), h_{min}, h_{global})$ with $h_{global} = L_{ref}/N_L$ and $h_{min} = \min(h_{global}, t_{min}/n_t)/4$. Written as Gmsh background field (`size_field_*.pos` surface view + `size_grid_*.dat` `Structured` volume grid that keeps $t/n_t$ through thin walls), used for the adaptive surface remesh (target edge $0.8\,h(\mathbf{x})$) and for the element estimate. Thin ribs keep $n_t$ elements through their thickness; massive blocks stay at $h_{global}$. `false` = legacy uniform $h = \min(L_{ref}/N_L, t_{min}/n_t)$; also uniform with `TargetElementSizeMm` or an explicit `MinWallThicknessMm`. |
| `SizeFieldGradation` | `double` | `0.35` | Lipschitz gradation $g$ of the local size field: $h_v \le h_u + g\,\lVert p_v - p_u\rVert$ (surface: exact Dijkstra envelope; volume grid: chamfer sweeps). Range `(0, 2]`. |
| `MaxElements` | `int?` | `null` | **Deprecated hardware override** (no longer set by physics presets; legacy configs stay valid with a deprecation warning and never cause a preset-override downgrade). When omitted, derived deterministically from `Simulation.MaxRamGb` (~125k C3D10 elements/GB, clamped `[100k, 20M]`, default `2M` when unset). Checked from $V/h^3$ before Gmsh runs and on the actual mesh, for the primary and the $h/1.5$ mesh separately; `ElementBudgetPolicy` decides what happens above it. |
| `ElementBudgetPolicy` | `enum` | `ScaleToFit` | What happens above `MaxElements`. `ScaleToFit`: coarsens to $h_{fit} = h\,(N / 0.9 N_{max})^{1/3}$, first so that the $h/1.5$ convergence mesh fits too, otherwise without the convergence check; re-meshes at most twice if the real mesh is still too large. Reports `Fem_BudgetCapped` and `Fem_BudgetScaleFactor` ($h_{used}/h_{preset}$); the result is `Exploration` unless `Fem_MeshConverged = 1`. `Fail`: rejects the variant. Both fail with `FemTooManyElements` when $h_{fit} > t_{min}$ (thin-walled shells need shell elements, not supported yet). See [FEM guide §2](fem-guide.md#2-curated-fem-presets-relative-thickness-aware-sizing). |
| `OptimizeNetgen` | `bool` | `true` | Enables Gmsh Netgen 3D tetrahedral quality optimization (`-optimize_netgen`). |
| `SecondOrderLinear` | `bool` | `true` | Keeps `C3D10` mid-edge nodes at straight edge midpoints (`Mesh.SecondOrderLinear = 1`); STL input is planar-faceted, so curved mid-nodes add no accuracy but can invert Gauss-point Jacobians. When `false`, `Mesh.HighOrderOptimize = 2` is used. |
| `MeshConvergenceCheck` | `bool` | `false` | WP2.5 / WP 7.5-FEM.3A: solves a second mesh at $h/1.5$ (on in `StandardFine`), reports `Fem_MeshDeltaCompliance`, `Fem_MeshDeltaDisplacement`, `Fem_MeshDeltaPeakStress`, `Fem_MeshConverged`, reports the finer mesh, and enables stress-singularity detection. Inside `StandardFine` optimization loops with `ChampionVerification` active, deferred to Top-K Champions (`Fem_MeshConvergenceDeferred = 1`) while standalone runs always execute $h$ vs. $h/1.5$ immediately. |
| `MeshConvergenceTolerance` | `double` | `0.02` | Maximum relative change of compliance and max displacement between $h$ and $h/1.5$ for `Fem_MeshConverged = 1`. |
| `SingularityGrowthThreshold` | `double` | `0.10` | Relative growth of the local von Mises stress between $h$ and $h/1.5$ (with converged compliance) above which a node is flagged as a non-converging stress singularity (re-entrant 90° corner ≈ +20 %, clamped free edge ≈ +12 %, resolved concentrations a few %). |
| `Adaptation` | `FemAdaptationOptions` | `{ "Enabled": false }` | WP 7.5-FEM.4 error-driven FEM-AMR (opt-in; see section 8.5). |
| `StressPNormExponent` | `double` | `8.0` | Exponent $p$ of the volume-normalised p-mean aggregate `Fem_VonMisesPNormMPa`. |
| `Material` | `FemMaterialOptions` | `{}` | Material specification (see section 8.1). |
| `BoundaryConditions` | `FemBoundaryConditionSpec[]` | `[]` | List of structural boundary conditions bound to named `BoundaryZoneSpec` zones (see section 8.2). |
| `GravityMmS2` | `double[]?` | `null` | Optional gravity acceleration vector `[gx, gy, gz]` in mm/s² (e.g. `[0, 0, -9810]`); `null` disables gravity. |
| `Centrifugal` | `FemCentrifugalSpec?` | `null` | Optional centrifugal body load for a part rotating at constant speed (`*DLOAD, CENTRIF`; see section 8.3). `null` disables it. |
| `LoadCases` | `FemLoadCaseSpec[]?` | `null` | Optional list of independent load cases solved on one mesh (one CalculiX `*STEP` each with `OP=NEW`; see section 8.4). When non-empty, replaces top-level `BoundaryConditions`, `GravityMmS2` and `Centrifugal`. Reported peaks are the worst-case envelope; per-case metrics are published as `Fem_LC_<Name>_*`. |
| `ClampExclusionRadiusMm` | `double` | `0.0` | Optional explicit radius in **mm** around `Fixed`/`Pinned` support nodes excluded from `Fem_MaxVonMisesEvalMPa` only (e.g. a bolt seat modelled as rigid; document the physical reason in the project). Never affects the conservative `Fem_MaxVonMisesMPa` used by gates and the safety factor. Reported as `Fem_ExcludedStressVolumeFraction` and in the `.vtu` field `StressExcluded`. |
| `ClampExclusionMultiplier` | `double?` | `null` | **Deprecated, ignored** (prints a warning): stresses are no longer excluded in proportion to the element size. |
| `MinJacobianThreshold` | `double` | `0.01` | Element **validity** bound on the corner scaled Jacobian (dihedral angles below ~1°: ill-conditioned element stiffness, Shewchuk 2002). Invalid elements trigger the mesher retry ladder (algorithm swap + optimization → 0.7 h refinement → `FemInvertedElement`). Projects may not lower it (`[CONFIG]` error); raising it is allowed. Quality is reported as `Fem_MinJacobian`, `Fem_JacobianP01`, `Fem_SliverFraction` (warning above 0.1 % slivers with scaled Jacobian < 0.05). |
| `RigidBodyDisplacementMultiplier` | `double` | `10.0` | Last-resort sanity bound only (`FemRigidBody`). Mechanisms, solver failures and lost loads are caught by the physics gates: equilibrium of support reactions vs. all applied loads (`Fem_EquilibriumError` < 1e-3, `FemEquilibrium`), Clapeyron energy balance ½fᵀu = U (`Fem_EnergyError` < 1 %, `FemEnergy`), and the CalculiX log scan (`*ERROR`, singular/zero pivot, non-positive Jacobian → `FemSolverError`). |
| `ExportVtu` | `bool` | `true` | Exports native VTK XML `job.vtu` (`Displacement_mm`, `VonMises_MPa`, `MaxPrincipal_MPa`, `BuildDirStress_MPa`, `StressExcluded`: 0 evaluated / 1 explicit exclusion / 2 detected singularity). |
| `Threads` | `int` | `4` | OpenMP thread count for Gmsh and CalculiX assembly/stress recovery (`OMP_NUM_THREADS`, `CCX_NPROC_STIFFNESS`). The CalculiX SPOOLES equation solver always runs single-threaded: multithreaded SPOOLES (ccx 2.21) returned wrong displacement fields in 2–3 of 16 identical runs. |
| `TimeoutSeconds` | `int` | `600` | Process timeout in seconds for each Gmsh / CalculiX invocation (the run's RAM / wall-time watchdog applies as well). Excluded from the config fingerprint (WP 7.5.5), so raising it never blocks `--resume`. |
| `EquationSolver` | `enum` | `Auto` | CalculiX linear solver: `Auto` (priority: PaStiX if the ccx binary is linked against it or `ccx_pastix` is in `PATH` with default `CalculixPath`, then PARDISO, then iterative Cholesky above `IterativeSolverMinEquations`, else SPOOLES; an unconverged iterative solve is rejected by the convergence flag / energy / equilibrium gate and retried with SPOOLES), `Spooles` (direct, single solver thread because multithreaded SPOOLES in ccx 2.21 is non-deterministic), `IterativeCholesky` (PCG, low memory), `Pastix` / `Pardiso` (parallel direct, all configured threads, double precision; fail fast with `FemSolverUnavailable` if the binary lacks support; the solver used is reported as `EquationSolverUsed` in `fem_summary.json`). Measured on the Lamé cylinder: 803k equations SPOOLES > 600 s / > 12 GB vs. iterative 59 s / 1 GB; nodal von Mises within 0.16 % of SPOOLES. |
| `IterativeSolverMinEquations` | `int` | `300000` | Equation count (3 × nodes) above which `EquationSolver: Auto` uses the iterative solver. |
| `KeepRawFrd` | `bool` | `false` | When `false` (default) and `ExportVtu = true`, deletes `job.frd` after parsing and VTU export (with `KeepMeshIntermediates = false`, `.cvg`/`.sta`/`.12d` are removed as well). |
| `KeepMeshIntermediates` | `bool` | `false` | Debug flag (WP 7.5-FEM.1). When `false` (default), a **successful** solve (results parsed, `fem_summary.json` written) deletes `mesh.msh`, `size_field_*.pos`, the Gmsh `*.geo` scripts and the raw CalculiX files `.cvg`/`.sta`/`.12d` (and `.frd` per `KeepRawFrd`) in the case folder and its `refined/` convergence sub-folder. `fem_summary.json`, `mesh_meta.json`, `mesh.inp`, `job.inp`, `input_mm.stl` and the compressed `job.vtu` are always kept. A failed solve never cleans up, so `.sta`/`.cvg`/`mesh.msh` remain for debugging. `true` keeps all intermediates. Omitted from serialized configs when `false` and excluded from the config fingerprint, so toggling it never blocks `--resume`. |
| `OutputIntegrationPointStress` | `bool` | `false` | Opt-in: emits `*EL PRINT, ELSET=EALL` (`S`) into `job.dat` and parses unextrapolated Gauss integration-point stresses as `Fem_MaxVonMisesIpMPa` (multi-load envelope: max). Disabled by default to avoid large `.dat` files on big meshes. `Fem_MaxVonMisesMPa` (nodal) remains the conservative default for safety factors and gates. |

### 8.1 `Material` (`FemMaterialOptions`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Preset` | `string?` | `null` | `MaterialLibrary` entry with process condition (`"PLA_FDM_XY"`, `"PLA_FDM_Z"`, `"CPE_FDM_XY"`, `"CPE_FDM_Z"`, `"PA12_SLS"`, `"AlSi10Mg_LPBF_AsBuilt"`, `"AlSi10Mg_LPBF_StressRelieved"`, `"Steel_316L_Wrought"`, `"Steel_316L_LPBF"`, `"Ti6Al4V_Wrought"`, `"Ti6Al4V_LPBF"`; sources and conditions in `docs/fem-guide.md` §3). Former names (`"PLA"`, `"AlSi10Mg"`, ...) map to the conservative entry with a warning. Explicit numeric properties override preset values. **Without a preset, all four numeric properties are required** (`[CONFIG]` error otherwise). |
| `Name` | `string?` | `null` | Optional display name for the CalculiX deck and reports; effective name = `Name ?? Preset ?? "CustomMaterial"`. Not used for library lookup. |
| `Model` | `FemMaterialModel` | `"Auto"` | Constitutive model: `"Auto"` (default: activates `"OrthotropicFdm"` automatically for FDM materials carrying build-direction layer properties such as `PLA_FDM_*` / `CPE_FDM_*`, and `"IsotropicLinear"` otherwise), `"IsotropicLinear"`, `"OrthotropicFdm"` (transversely isotropic in the build plane with `*ORIENTATION, NAME=ORI_BUILD` and `*ELASTIC, TYPE=ENGINEERING CONSTANTS`; `Fem_MinInterlayerSafetyFactor` counts towards `Fem_MinSafetyFactor`), or `"Plasticity"`. |
| `YoungsModulusMPa` | `double?` | `null` | Optional Young's modulus override in MPa (in-plane $E_1 = E_2 = E_{xy}$ for `OrthotropicFdm`). |
| `PoissonsRatio` | `double?` | `null` | Optional Poisson's ratio override: in `[0, 0.5)` for `IsotropicLinear`; in-plane $\nu_{12} = \nu_{xy}$ with $|\nu_{12}| < 1$ for `OrthotropicFdm`. |
| `DensityKgM3` | `double?` | `null` | Optional material density override in kg/m³ (converted internally to `tonne/mm³`). |
| `YieldStrengthMPa` | `double?` | `null` | Design strength override in MPa (used for `Fem_MinSafetyFactor`): 0.2 % proof stress for metals; in-plane or conservative design tensile strength for polymers. |
| `YoungsModulusZMPa` | `double?` | `null` | Build-direction (local 3-axis) Young's modulus $E_3 = E_z$ in MPa (required when `Model = "OrthotropicFdm"` and not provided by `Preset`). |
| `ShearModulusXZMPa` | `double?` | `null` | Out-of-plane interlayer shear modulus $G_{13} = G_{23} = G_{xz}$ in MPa (required when `Model = "OrthotropicFdm"` and not provided by `Preset`). |
| `PoissonsRatioXZ` | `double?` | `null` | Out-of-plane Poisson's ratio $\nu_{13} = \nu_{23} = \nu_{xz}$ (required when `Model = "OrthotropicFdm"` and not provided by `Preset`; validated against $1 - \nu_{12} - 2\nu_{13}\nu_{31} > 0$ with $\nu_{31} = \nu_{13} E_3 / E_1$). |
| `BuildDirection` | `double[]?` | `[0, 0, 1]` | Optional build-direction vector `[bx, by, bz]` (normalized internally; defaults to `[0, 0, 1]`). Defines the local 3-axis for `OrthotropicFdm` (`*ORIENTATION, NAME=ORI_BUILD`) and the normal direction $b$ for `Fem_MaxBuildDirStressMPa` ($b^T \sigma b$). |
| `YieldStrengthZMPa` | `double?` | `null` | Optional build-direction (interlayer) tensile design strength in MPa; when set ($> 0$), publishes `Fem_MinInterlayerSafetyFactor` = `YieldStrengthZMPa / max(Fem_MaxBuildDirStressMPa, 1e-6)`. |

### 8.2 `BoundaryConditions` (`FemBoundaryConditionSpec[]`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Zone` | `string` | `""` | Name of the `BoundaryZoneSpec` exported by geometry generation (or rehydrated from `zones.manifest`). |
| `Type` | `FemBoundaryConditionType` | `"Fixed"` | Boundary condition type: `"Fixed"`, `"Pinned"`, `"Sliding"`, `"TotalForce"`, `"Pressure"`, `"Moment"`, or `"RemoteForce"`. |
| `LoadSource` | `FemLoadSource` | `"Fixed"` | Load source mode: `"Fixed"` (constant `ForceN`/`PressureMPa`, optionally scaled via `LoadFromMetrics`) or `"CfdSurfacePressureField"` (1-way spatial CFD → FEM surface gauge pressure mapping; requires `Type = "Pressure"`). |
| `ForceN` | `double[]?` | `null` | Force vector `[Fx, Fy, Fz]` in Newtons for `Type = "TotalForce"` (distributed via consistent T6/T3 surface weights) or `Type = "RemoteForce"` (applied at `ReferencePointMm` via distributing coupling). |
| `PressureMPa` | `double` | `0.0` | Uniform surface pressure in MPa for `Type = "Pressure"` (`*DSLOAD`, positive acts inward into the solid). |
| `SlideNormal` | `double[]?` | `null` | Normal vector `[nx, ny, nz]` constrained to zero normal displacement for `Type = "Sliding"`. |
| `MomentNm` | `double[]?` | `null` | Free moment vector `[Mx, My, Mz]` in N·m for `Type = "Moment"` (converted internally to N·mm and applied on DOFs 4–6 of a distributing coupling). |
| `ReferencePointMm` | `double[]?` | `null` | Reference point `[x, y, z]` in mm for `Type = "RemoteForce"` (point of application) or `Type = "Moment"`. `null` uses the area centroid of the coupled zone faces. |
| `LoadFromMetrics` | `string[]?` | `null` | Load from metrics of the **same candidate** produced by an earlier stage (e.g. `["CfdWind_Drag", "FrontalArea"]`). `TotalForce`: `ForceN = ForceDirection × LoadMetricScale × Π metrics`. `Pressure`: `PressureMPa + LoadMetricScale × Π metrics`. A missing metric fails the candidate (`FemLoadMetricMissing`); the resolved load is logged. Also honoured by the Voxel-SIMP step. |
| `LoadMetricScale` | `double` | `1.0` | Constant factor of `LoadFromMetrics` (physics and unit conversion, document it in the project file; e.g. ½ρv²γ·10⁻⁶ for a drag coefficient × area in mm²). |
| `ForceDirection` | `double[]?` | `null` | Direction of a metric-derived `TotalForce` (normalized internally). |
| `PressureFieldPath` | `string?` | `null` | Optional explicit path to a `SurfacePressureField` CSV file when `LoadSource = "CfdSurfacePressureField"`. When `null`/empty, resolved from `ModelRecord.Artifacts[PressureFieldArtifactKey]`. |
| `PressureFieldArtifactKey` | `string` | `"field.cfd.wall_pressure"` | Artifact key in `ModelRecord.Artifacts` used to locate the upstream CFD wall gauge pressure CSV when `LoadSource = "CfdSurfacePressureField"` and `PressureFieldPath` is unset. |
| `PressureFieldScale` | `double` | `1.0` | Dimensionless load multiplier applied to mapped CFD gauge pressures (`p_MPa = p_Pa * PressureFieldScale * 1e-6`). |
| `PressureFieldMaxForceError` | `double` | `0.01` | Maximum allowed relative resultant force and moment conservation error for CFD → FEM pressure mapping (`> 0` and `<= 0.1`, default `0.01` = 1 %). Violations abort with `FemPressureMappingMismatch`. |

### 8.3 `Centrifugal` (`FemCentrifugalSpec`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Rpm` | `double` | `0.0` | Rotational speed in revolutions per minute ($\ge 0$; `0` disables the centrifugal load). Converted internally to $\omega^2 = (2\pi \cdot \text{Rpm}/60)^2$ in $(\text{rad/s})^2$. |
| `AxisOriginMm` | `double[]` | `[0, 0, 0]` | A point `[x, y, z]` in mm lying on the rotation axis. |
| `AxisDirection` | `double[]` | `[0, 0, 1]` | Direction vector `[dx, dy, dz]` of the rotation axis (normalized internally to a unit vector for CalculiX `*DLOAD, CENTRIF`). |

### 8.4 `LoadCases` (`FemLoadCaseSpec[]`)
| Key | Type | Default | Description |
|---|---|---|---|
| `Name` | `string` | `"Default"` | Unique load-case name (case-insensitive after sanitizing non-alphanumeric characters to `_`). Used in per-case metrics `Fem_LC_<Name>_*` and `fem_summary.json`. |
| `Weight` | `double` | `1.0` | Positive weight ($> 0$) of this load case in the multi-load SIMP compliance objective $\sum w_k c_k$. No effect in CalculiX. |
| `BoundaryConditions` | `FemBoundaryConditionSpec[]` | `[]` | Complete list of supports and loads for this load case (supports are not inherited across load cases). |
| `GravityMmS2` | `double[]?` | `null` | Optional gravity acceleration vector `[gx, gy, gz]` in mm/s² for this load case. |
| `Centrifugal` | `FemCentrifugalSpec?` | `null` | Optional centrifugal body load (`FemCentrifugalSpec`) for this load case. |

### 8.5 `Adaptation` (`FemAdaptationOptions`)
WP 7.5-FEM.4 Stage A: error-driven adaptive mesh refinement (Zienkiewicz–Zhu energy-norm estimator, Gmsh `.pos` background field). Opt-in; requires `ElementOrder = 2` (`C3D10`) and a static stress field (`StaticLinear` / `Buckling`). Optimization-loop evaluations with a deferred convergence check keep the single production mesh $h$; standalone runs and `ChampionVerification` run the adaptive passes. See [FEM guide §5.1](fem-guide.md#51-error-driven-adaptive-refinement-stage-a-gmshpos).

| Key | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `false` | Turns FEM-AMR on. Pass 1 is meshed at $h_{coarse}$ = `CoarseScaleFactor` $\cdot h$; the adapted mesh replaces the uniform $h/1.5$ convergence mesh. Publishes `Fem_AmrPasses`, `Fem_AmrEstimatedError`, `Fem_AmrElementReductionRatio` (adapted / uniform reference element count) and `Fem_AmrSingularityCappedElements`. |
| `MaxPasses` | `int` | `1` | Adaptation cycles (estimate → remesh `amr<n>/` → solve) after Pass 1, `1..3`. Stops early once $\eta \le$ `TargetRelativeError`. |
| `TargetRelativeError` | `double` | `0.02` | Target relative energy-norm error $\eta_{target}$ in $(0, 1)$; sets the element error level $\bar e = \eta_{target}\sqrt{\sum_K(\lVert u\rVert_K^2+\lVert e\rVert_K^2)/N}$. |
| `MinElementSizeMm` | `double?` | `null` | Hard lower bound $h_{min}$ (mm, $> 0$). `null` = $\min(h_{min,preset}, h_{coarse}/8)$. |
| `MaxRefinementRatioPerPass` | `double` | `2.5` | Largest refinement $h_K / h_{adapt,K}$ per pass, `[1.2, 4.0]` (coarsening is limited to 1.5). |
| `Backend` | `string` | `"GmshPos"` | Remeshing backend. Only `"GmshPos"` (3D `SS(...)` background view `adapt_size_field_*.pos` over the Pass-1 tetrahedra) is implemented; `"Mmg3d"` (Stage B) is rejected with a `[CONFIG]` error. |
| `CoarseScaleFactor` | `double` | `1.5` | Pass 1 size factor $h_{coarse}/h$, `[1.0, 3.0]`. |
