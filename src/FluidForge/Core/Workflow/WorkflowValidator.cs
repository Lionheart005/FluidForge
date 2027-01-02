using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FluidForge.Core.Workflow
{
    /// <summary>
    /// Diagnostic severity emitted by <see cref="WorkflowValidator"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum WorkflowDiagnosticSeverity
    {
        Info,
        Warning,
        Error
    }

    /// <summary>
    /// Single validation finding from <see cref="WorkflowValidator"/>.
    /// </summary>
    public sealed record WorkflowDiagnostic(
        WorkflowDiagnosticSeverity Severity,
        string Code,
        string? StepId,
        string Message);

    /// <summary>
    /// Summary of a preset key overridden by a project, machine, or stage-override layer.
    /// </summary>
    public sealed record PresetOverrideSummary(
        string Section,
        string Key,
        string PresetSource,
        string OverriddenBy,
        string PresetValue,
        string EffectiveValue,
        bool IsQualityGateOverride);

    /// <summary>
    /// Result of validating a <see cref="WorkflowConfig"/> against project configuration and registries.
    /// </summary>
    public sealed class WorkflowValidationResult
    {
        public List<WorkflowDiagnostic> Diagnostics { get; } = new();
        public List<PresetOverrideSummary> PresetOverrides { get; } = new();
        public List<WorkflowStepConfig> TopologicalOrder { get; } = new();

        public bool IsValid => !Diagnostics.Any(d => d.Severity == WorkflowDiagnosticSeverity.Error);
        public IEnumerable<WorkflowDiagnostic> Errors => Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Error);
        public IEnumerable<WorkflowDiagnostic> Warnings => Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Warning);
    }

    /// <summary>
    /// Static dry-run validator for Level-2 <see cref="WorkflowConfig"/> DAGs and Level-1 <see cref="StageConfigDto"/> chains.
    /// Performs zero solver I/O and lives strictly in Core.
    /// </summary>
    public static class WorkflowValidator
    {
        /// <summary>
        /// Leaf names of keys that set a plausibility gate threshold or switch. Every entry must name an existing option
        /// property (checked by <c>GateKeyNamesTests</c>): a misspelled entry silently never matches (until 2026-12-18
        /// this list held <c>MaxMassBalanceError</c> / <c>MinBoundaryLayerCoverage</c>, which exist nowhere).
        /// </summary>
        private static readonly HashSet<string> QualityGateKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            // OpenFOAM (OpenFoamOptions)
            "MaxMassBalanceErrorPercent",
            "MinLayerCoveragePercent",
            "LayerCoverageGate",
            "ResidualTarget",
            "MaxNonOrthogonality",
            "MaxSkewness",
            "TreatUnconvergedAsFailed",
            "MinUnsteadyIterations",
            "MinUnsteadyPeriods",
            // SU2 / calibration (SimulationConfig)
            "CauchyTolerance",
            "IterativeToleranceFraction",
            // FEM (FemOptions)
            "MinJacobianThreshold",
            "MeshConvergenceTolerance",
            "SingularityGrowthThreshold",
            "RigidBodyDisplacementMultiplier",
            "ClampExclusionRadiusMm",
            "ClampExclusionMultiplier"
        };

        /// <summary>The quality-gate leaf names (read-only view for tests and documentation).</summary>
        internal static IReadOnlyCollection<string> QualityGateKeyNames => QualityGateKeys;

        /// <summary>
        /// Phase 5.1 WP7: numerical keys owned by the presets, per configuration file. A project file that sets one of
        /// them overrides the preset's numerics (even when the preset relies on the code default for that key); this is
        /// reported as [PRESET-OVERRIDE] / WF_PRESET_OVERRIDDEN and makes the result grade Exploration. Load-case keys
        /// (material, boundary conditions, gravity, inlet velocity, ...) are never preset-owned.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, HashSet<string>> PresetOwnedKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["solvers/fem.json"] = new(StringComparer.OrdinalIgnoreCase)
            {
                "ElementOrder", "ElementsPerCharacteristicLength", "ElementsThroughThickness", "CharacteristicLengthMm",
                "MinWallThicknessMm", "TargetElementSizeMm", "MinElementSizeMm", "MaxElementSizeMm", "CurvatureElementsPerCircle",
                // MaxElements is a hardware limit (WP 7.5-FEM.3A), never preset-owned
                "OptimizeNetgen", "SecondOrderLinear", "MeshConvergenceCheck", "MeshConvergenceTolerance",
                "SingularityGrowthThreshold", "MinJacobianThreshold", "RigidBodyDisplacementMultiplier", "ClampExclusionMultiplier"
            },
            ["solvers/openfoam.json"] = new(StringComparer.OrdinalIgnoreCase)
            {
                "CellsPerCharacteristicLength", "BaseCellSizeMm", "EndTime", "ResidualTarget", "MaxNonOrthogonality", "MaxSkewness",
                "AddLayers", "BoundaryLayerLayers", "TargetYPlus", "MaxMassBalanceErrorPercent", "ConvergenceCheckInterval",
                "TrailingWindowFraction", "SecondOrderTurbulence",
                // plausibility gates the presets leave at the code default: a project may not loosen them
                "MinLayerCoveragePercent", "LayerCoverageGate", "TreatUnconvergedAsFailed", "MinUnsteadyIterations", "MinUnsteadyPeriods"
            },
            ["simulation.json"] = new(StringComparer.OrdinalIgnoreCase)
            {
                "MeshRefinementFactor", "Su2MaxIterations", "CauchyTolerance", "CauchyElements", "CauchyToleranceFloor"
            }
        };

        /// <summary>
        /// Keys that define the physical problem (geometry/symmetry or ground plane, domain, fluid, inflow, reference
        /// quantities, reported metrics) rather than its numerics. A project sets them even where a preset overlay
        /// contains a value (e.g. <c>SymmetryPlane: "None"</c>); they are never reported as preset overrides.
        /// </summary>
        private static readonly HashSet<string> ProblemDefinitionKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "SymmetryPlane", "DomainMode", "Density", "DynamicViscosity", "KinematicViscosity", "InletVelocity",
            "InletCondition", "InletVolumetricFlowRate", "InletMassFlowRate", "InletPatchName", "OutletPatchPrefix",
            "ReferenceLength", "ReferenceArea", "ReferenceAreaMetric", "AngleOfAttackDeg", "MachNumber", "ExportVtk",
            "ResultMetrics"
        };

        /// <summary>True for a problem-definition key (see <see cref="ProblemDefinitionKeys"/>), including nested paths such as <c>ResultMetrics.Drag</c>.</summary>
        public static bool IsProblemDefinitionKey(string keyPath)
        {
            if (string.IsNullOrWhiteSpace(keyPath)) return false;
            int dot = keyPath.IndexOf('.');
            return ProblemDefinitionKeys.Contains(dot >= 0 ? keyPath.Substring(0, dot) : keyPath);
        }

        public static bool IsPresetOwnedKey(string sectionName, string keyPath)
        {
            if (string.IsNullOrWhiteSpace(sectionName) || string.IsNullOrWhiteSpace(keyPath)) return false;
            string file = sectionName.Replace('\\', '/');
            int idx = file.IndexOf("solvers/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) file = file.Substring(idx);
            return PresetOwnedKeys.TryGetValue(file, out HashSet<string>? keys) && keys.Contains(keyPath);
        }

        public static WorkflowValidationResult Validate(
            WorkflowConfig workflow,
            ProjectContext projectContext,
            IProjectDefinition? projectDefinition = null,
            ISolverStageFactory? solverStageFactory = null,
            IVariantTransformerRegistry? transformerRegistry = null,
            ITopologyOptimizerRegistry? topologyOptimizerRegistry = null)
        {
            ArgumentNullException.ThrowIfNull(workflow);
            ArgumentNullException.ThrowIfNull(projectContext);

            var result = new WorkflowValidationResult();

            // 1. Collect preset override diffs from loaded configuration provenance.
            result.PresetOverrides.AddRange(CollectPresetOverrides(projectContext));

            if (workflow.Steps == null || workflow.Steps.Count == 0)
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_EMPTY_STEPS",
                    null,
                    "Workflow must define at least one step in 'Steps'."));
                return result;
            }

            // 2. Check unique non-empty step IDs.
            var stepById = new Dictionary<string, WorkflowStepConfig>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < workflow.Steps.Count; i++)
            {
                WorkflowStepConfig step = workflow.Steps[i];
                if (step == null)
                {
                    result.Diagnostics.Add(new WorkflowDiagnostic(
                        WorkflowDiagnosticSeverity.Error,
                        "WF_NULL_STEP",
                        null,
                        $"Steps[{i}] is null."));
                    continue;
                }

                string id = (step.Id ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(id))
                {
                    result.Diagnostics.Add(new WorkflowDiagnostic(
                        WorkflowDiagnosticSeverity.Error,
                        "WF_EMPTY_STEP_ID",
                        null,
                        $"Steps[{i}] is missing a non-empty 'Id'."));
                    continue;
                }

                if (!stepById.TryAdd(id, step))
                {
                    result.Diagnostics.Add(new WorkflowDiagnostic(
                        WorkflowDiagnosticSeverity.Error,
                        "WF_DUPLICATE_STEP_ID",
                        id,
                        $"Duplicate step Id '{id}' in workflow."));
                }
            }

            // 3. Validate InputStep and SeedFromStep references & run Kahn's topological sort for acyclicity.
            var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var adjacency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in stepById.Keys)
            {
                inDegree[id] = 0;
                adjacency[id] = new List<string>();
            }

            foreach (WorkflowStepConfig step in stepById.Values)
            {
                string id = step.Id.Trim();
                ValidateStepReference(step.InputStep, "InputStep", id, stepById, inDegree, adjacency, result);
                if (step.InputSteps is { Count: > 0 })
                {
                    if (!string.IsNullOrWhiteSpace(step.InputStep))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Error,
                            "WF_CONFLICTING_INPUT_STEPS",
                            id,
                            $"Step '{id}' sets both 'InputStep' and 'InputSteps'; use only one."));
                    }

                    var seenInputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string? input in step.InputSteps)
                    {
                        if (string.IsNullOrWhiteSpace(input))
                        {
                            result.Diagnostics.Add(new WorkflowDiagnostic(
                                WorkflowDiagnosticSeverity.Error,
                                "WF_MISSING_INPUT_STEP",
                                id,
                                $"Step '{id}' has an empty entry in 'InputSteps'."));
                            continue;
                        }
                        if (!seenInputs.Add(input.Trim()))
                        {
                            result.Diagnostics.Add(new WorkflowDiagnostic(
                                WorkflowDiagnosticSeverity.Error,
                                "WF_DUPLICATE_INPUT_STEP",
                                id,
                                $"Step '{id}' lists '{input.Trim()}' more than once in 'InputSteps'."));
                            continue;
                        }
                        ValidateStepReference(input, "InputStep", id, stepById, inDegree, adjacency, result);
                    }
                }
                ValidateStepReference(step.SeedFromStep, "SeedFromStep", id, stepById, inDegree, adjacency, result);
                ValidateStepParameterOverrides(step, id, result);
            }

            List<WorkflowStepConfig> topoOrder = RunKahnTopologicalSort(workflow.Steps, stepById, inDegree, adjacency);
            if (topoOrder.Count < stepById.Count)
            {
                var remaining = stepById.Keys
                    .Where(id => !topoOrder.Any(s => string.Equals(s.Id.Trim(), id, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase);
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_CYCLE_DETECTED",
                    null,
                    $"Cycle detected in workflow DAG involving step(s): {string.Join(", ", remaining)}."));
            }
            else
            {
                result.TopologicalOrder.AddRange(topoOrder);
            }

            // 4. Per-step validation and artifact producer/consumer flow tracking.
            var availableArtifactsByStep = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var workflowProject = projectDefinition as IWorkflowProjectDefinition;
            IEnumerable<WorkflowStepConfig> stepsToInspect = topoOrder.Count == stepById.Count
                ? topoOrder
                : stepById.Values;

            foreach (WorkflowStepConfig step in stepsToInspect)
            {
                string stepId = step.Id.Trim();
                var incomingArtifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Multiple inputs (O9): only artifacts every upstream step guarantees reach the merged candidates.
                bool firstInput = true;
                foreach (string inputId in GetInputStepIds(step))
                {
                    if (!availableArtifactsByStep.TryGetValue(inputId, out HashSet<string>? upstream))
                        continue;
                    if (firstInput) incomingArtifacts.UnionWith(upstream);
                    else incomingArtifacts.IntersectWith(upstream);
                    firstInput = false;
                }

                var outgoingArtifacts = new HashSet<string>(incomingArtifacts, StringComparer.OrdinalIgnoreCase);

                switch (step.Type)
                {
                    case WorkflowStepType.Optimize:
                        outgoingArtifacts.Add(OutputConventions.PrimaryGeometryArtifactKey);
                        ValidateStagesAndBudget(
                            step,
                            projectContext,
                            solverStageFactory,
                            incomingArtifacts,
                            outgoingArtifacts,
                            isOptimize: true,
                            result);
                        break;

                    case WorkflowStepType.Evaluate:
                        if (GetInputStepIds(step).Count == 0)
                        {
                            result.Diagnostics.Add(new WorkflowDiagnostic(
                                WorkflowDiagnosticSeverity.Error,
                                "WF_MISSING_INPUT_STEP",
                                stepId,
                                $"Evaluate step '{stepId}' requires an 'InputStep' (or 'InputSteps')."));
                        }

                        ValidateStagesAndBudget(
                            step,
                            projectContext,
                            solverStageFactory,
                            incomingArtifacts,
                            outgoingArtifacts,
                            isOptimize: false,
                            result);
                        break;

                    case WorkflowStepType.Select:
                        if (GetInputStepIds(step).Count == 0)
                        {
                            result.Diagnostics.Add(new WorkflowDiagnostic(
                                WorkflowDiagnosticSeverity.Error,
                                "WF_MISSING_INPUT_STEP",
                                stepId,
                                $"Select step '{stepId}' requires an 'InputStep' (or 'InputSteps')."));
                        }

                        ValidateSelectStep(step, result);
                        break;

                    case WorkflowStepType.Transform:
                        if (GetInputStepIds(step).Count == 0)
                        {
                            result.Diagnostics.Add(new WorkflowDiagnostic(
                                WorkflowDiagnosticSeverity.Error,
                                "WF_MISSING_INPUT_STEP",
                                stepId,
                                $"Transform step '{stepId}' requires an 'InputStep' (or 'InputSteps')."));
                        }

                        ValidateTransformStep(
                            step,
                            projectContext,
                            workflowProject,
                            transformerRegistry,
                            incomingArtifacts,
                            outgoingArtifacts,
                            result);
                        break;

                    case WorkflowStepType.TopologyOptimize:
                        if (GetInputStepIds(step).Count == 0)
                        {
                            result.Diagnostics.Add(new WorkflowDiagnostic(
                                WorkflowDiagnosticSeverity.Error,
                                "WF_MISSING_INPUT_STEP",
                                stepId,
                                $"TopologyOptimize step '{stepId}' requires an 'InputStep' (or 'InputSteps')."));
                        }

                        ValidateTopologyStep(
                            step,
                            projectContext,
                            topologyOptimizerRegistry,
                            incomingArtifacts,
                            outgoingArtifacts,
                            result);
                        break;
                }

                availableArtifactsByStep[stepId] = outgoingArtifacts;
            }

            // WP 7.5-FEM.2B: CalculiX → grower feedback loop (Evaluate steps only, resolvable topology / reconstruction steps).
            foreach (WorkflowStepConfig step in stepsToInspect)
            {
                if (step.FeedbackLoop != null)
                    ValidateFeedbackLoop(step, stepById, result);
            }

            // Phase 5.1 WP7: every preset-owned override is visible as a warning.
            foreach (PresetOverrideSummary ov in result.PresetOverrides)
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Warning,
                    "WF_PRESET_OVERRIDDEN",
                    null,
                    $"[PRESET-OVERRIDE] [{ov.Section}] {ov.Key}: preset {ov.PresetValue} -> {ov.EffectiveValue} ({ov.OverriddenBy}). "
                    + "Numerics belong to the preset; results are graded 'Exploration' (FEM: unless the mesh-convergence check passes)."));
            }

            // Phase 5.1 WP10: the step that produces the reported metrics / exported part must run StandardFine.
            WorkflowStepConfig? finalStep = result.TopologicalOrder
                .LastOrDefault(st => st.Type is WorkflowStepType.Evaluate or WorkflowStepType.Optimize);
            if (finalStep != null)
            {
                List<StageConfigDto>? stages = finalStep.Stages ?? projectContext.Simulation.Stages;
                foreach (var (stageId, preset) in ResultGrading.ActivePresets(projectContext.Simulation, stages))
                {
                    if (!SimulationPresets.IsProduction(preset))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Warning,
                            "WF_NON_FINAL_PRESET",
                            finalStep.Id,
                            $"Step '{finalStep.Id}' produces the reported results, but stage '{stageId}' runs '{preset ?? "Custom"}' instead of *:StandardFine. "
                            + "Results will be graded 'Exploration' and must not be used as a final design."));
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// WP 7.5-FEM.2B: <see cref="WorkflowStepConfig.FeedbackLoop"/> is only valid on an <c>Evaluate</c> step; when enabled,
        /// its topology step must be an upstream <c>TopologyOptimize</c> step and its reconstruction step a <c>Transform</c>
        /// step between the two; every number must lie in its range.
        /// </summary>
        private static void ValidateFeedbackLoop(
            WorkflowStepConfig step, IReadOnlyDictionary<string, WorkflowStepConfig> stepById, WorkflowValidationResult result)
        {
            string stepId = step.Id.Trim();
            TopologyFeedbackConfig fb = step.FeedbackLoop!;
            void Error(string message) => result.Diagnostics.Add(new WorkflowDiagnostic(
                WorkflowDiagnosticSeverity.Error, "WF_FEEDBACK_LOOP_INVALID", stepId, $"FeedbackLoop of step '{stepId}': {message}"));

            if (step.Type != WorkflowStepType.Evaluate)
            {
                Error($"only an Evaluate step (the structural check) can drive the topology feedback loop, not a {step.Type} step.");
                return;
            }
            if (!(fb.RequiredSafetyFactor > 0.0) || !double.IsFinite(fb.RequiredSafetyFactor))
                Error("RequiredSafetyFactor must be finite and > 0.");
            if (fb.AllowedDisplacementMm is double u && !(u > 0.0 && double.IsFinite(u)))
                Error("AllowedDisplacementMm must be finite and > 0 when set.");
            if (fb.MaxCorrections < 0 || fb.MaxCorrections > 20)
                Error("MaxCorrections must lie in [0, 20].");
            if (fb.MaxRepulsionForms < 0 || fb.MaxRepulsionForms > 5)
                Error("MaxRepulsionForms must lie in [0, 5].");
            if (!(fb.OversizedSafetyFactorMultiplier > 1.0) || !double.IsFinite(fb.OversizedSafetyFactorMultiplier))
                Error("OversizedSafetyFactorMultiplier must be finite and > 1.");
            if (!(fb.HotSpotConcentrationRatio > 1.0) || !double.IsFinite(fb.HotSpotConcentrationRatio))
                Error("HotSpotConcentrationRatio must be finite and > 1.");
            if (fb.ReinforcementRadiusMm is double r && !(r > 0.0 && double.IsFinite(r)))
                Error("ReinforcementRadiusMm must be finite and > 0 when set.");
            if (fb.TimeoutSeconds is double t && !(t > 0.0 && double.IsFinite(t)))
                Error("TimeoutSeconds must be finite and > 0 when set.");
            if (!fb.Enabled) return;

            if (!TopologyFeedbackOrchestrator.TryResolveSteps(step, stepById, out _, out _, out string? problem))
                Error(problem ?? "the topology step could not be resolved.");
        }

        private static void ValidateStepReference(
            string? targetStepId,
            string fieldName,
            string currentStepId,
            Dictionary<string, WorkflowStepConfig> stepById,
            Dictionary<string, int> inDegree,
            Dictionary<string, List<string>> adjacency,
            WorkflowValidationResult result)
        {
            if (string.IsNullOrWhiteSpace(targetStepId)) return;

            string trimmed = targetStepId.Trim();
            if (!stepById.ContainsKey(trimmed))
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    fieldName == "InputStep" ? "WF_MISSING_INPUT_STEP" : "WF_MISSING_SEED_STEP",
                    currentStepId,
                    $"Step '{currentStepId}' references {fieldName} '{trimmed}', which does not exist."));
                return;
            }

            adjacency[trimmed].Add(currentStepId);
            inDegree[currentStepId]++;
        }

        /// <summary>
        /// O9: upstream step IDs feeding <paramref name="step"/> (trimmed, in declared order, duplicates/blanks removed):
        /// <see cref="WorkflowStepConfig.InputSteps"/> when non-empty, otherwise <see cref="WorkflowStepConfig.InputStep"/>.
        /// </summary>
        public static IReadOnlyList<string> GetInputStepIds(WorkflowStepConfig step)
        {
            ArgumentNullException.ThrowIfNull(step);
            if (step.InputSteps is { Count: > 0 })
            {
                var ids = new List<string>(step.InputSteps.Count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string? raw in step.InputSteps)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string id = raw.Trim();
                    if (seen.Add(id)) ids.Add(id);
                }
                if (ids.Count > 0) return ids;
            }

            return string.IsNullOrWhiteSpace(step.InputStep)
                ? Array.Empty<string>()
                : new[] { step.InputStep.Trim() };
        }

        private static void ValidateStepParameterOverrides(WorkflowStepConfig step, string stepId, WorkflowValidationResult result)
        {
            if (step.ParameterBounds != null)
            {
                foreach (KeyValuePair<string, ParameterBoundsDto> kv in step.ParameterBounds.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    ParameterBoundsDto? b = kv.Value;
                    if (b == null || !float.IsFinite(b.Min) || !float.IsFinite(b.Max) || b.Min > b.Max)
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Error,
                            "WF_INVALID_PARAMETER_BOUNDS",
                            stepId,
                            $"Step '{stepId}' ParameterBounds['{kv.Key}'] must have finite Min <= Max "
                            + $"(got Min={b?.Min.ToString() ?? "null"}, Max={b?.Max.ToString() ?? "null"})."));
                    }
                }
            }

            if (step.BaseParameters != null)
            {
                foreach (KeyValuePair<string, float> kv in step.BaseParameters.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!float.IsFinite(kv.Value))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Error,
                            "WF_INVALID_BASE_PARAMETER",
                            stepId,
                            $"Step '{stepId}' BaseParameters['{kv.Key}'] must be finite (got {kv.Value})."));
                    }
                }
            }
        }

        private static List<WorkflowStepConfig> RunKahnTopologicalSort(
            IReadOnlyList<WorkflowStepConfig> declaredOrder,
            Dictionary<string, WorkflowStepConfig> stepById,
            Dictionary<string, int> inDegree,
            Dictionary<string, List<string>> adjacency)
        {
            var degree = new Dictionary<string, int>(inDegree, StringComparer.OrdinalIgnoreCase);
            var orderIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < declaredOrder.Count; i++)
            {
                string? id = declaredOrder[i]?.Id?.Trim();
                if (!string.IsNullOrEmpty(id) && !orderIndex.ContainsKey(id))
                    orderIndex[id] = i;
            }

            var ready = new List<string>(degree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
            ready.Sort((a, b) => orderIndex[a].CompareTo(orderIndex[b]));

            var sorted = new List<WorkflowStepConfig>(stepById.Count);
            while (ready.Count > 0)
            {
                string current = ready[0];
                ready.RemoveAt(0);
                sorted.Add(stepById[current]);

                foreach (string next in adjacency[current])
                {
                    degree[next]--;
                    if (degree[next] == 0)
                    {
                        ready.Add(next);
                        ready.Sort((a, b) => orderIndex[a].CompareTo(orderIndex[b]));
                    }
                }
            }

            return sorted;
        }

        private static void ValidateSelectStep(WorkflowStepConfig step, WorkflowValidationResult result)
        {
            string stepId = step.Id.Trim();
            string strategy = string.IsNullOrWhiteSpace(step.Strategy) ? "TopK" : step.Strategy.Trim();

            if (!CandidateSelector.SupportedStrategies.Contains(strategy, StringComparer.OrdinalIgnoreCase))
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_UNKNOWN_STRATEGY",
                    stepId,
                    $"Unknown selection strategy '{step.Strategy}' in step '{stepId}'. "
                    + $"Supported: {string.Join(", ", CandidateSelector.SupportedStrategies)}."));
                return;
            }

            if (!float.IsFinite(step.DiversityWeight) || step.DiversityWeight < 0f)
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_INVALID_DIVERSITY_WEIGHT",
                    stepId,
                    $"Select step '{stepId}' DiversityWeight must be finite and >= 0 (got {step.DiversityWeight})."));
            }

            if (strategy.Equals("ExplicitIds", StringComparison.OrdinalIgnoreCase))
            {
                if (step.ExplicitIds == null || step.ExplicitIds.Count == 0)
                {
                    result.Diagnostics.Add(new WorkflowDiagnostic(
                        WorkflowDiagnosticSeverity.Warning,
                        "WF_EMPTY_EXPLICIT_IDS",
                        stepId,
                        $"Select step '{stepId}' uses strategy 'ExplicitIds' but 'ExplicitIds' is empty."));
                }
            }
            else if (!strategy.Equals("ParetoFront", StringComparison.OrdinalIgnoreCase) && step.Count <= 0)
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_INVALID_COUNT",
                    stepId,
                    $"Select step '{stepId}' with strategy '{strategy}' must specify Count >= 1 (got {step.Count})."));
            }
        }

        private static void ValidateTransformStep(
            WorkflowStepConfig step,
            ProjectContext projectContext,
            IWorkflowProjectDefinition? workflowProject,
            IVariantTransformerRegistry? registry,
            HashSet<string> incomingArtifacts,
            HashSet<string> outgoingArtifacts,
            WorkflowValidationResult result)
        {
            string stepId = step.Id.Trim();
            string name = (step.Transformer ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name))
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_MISSING_TRANSFORMER",
                    stepId,
                    $"Transform step '{stepId}' must specify a 'Transformer' name."));
                return;
            }

            IVariantTransformer? resolved = registry?.Resolve(name, projectContext);
            if (resolved == null && workflowProject != null)
            {
                bool declaredByProject = workflowProject.RegisteredTransformers.Contains(name, StringComparer.OrdinalIgnoreCase);
                resolved = workflowProject.CreateTransformer(name, projectContext);
                if (resolved == null && declaredByProject)
                    return;
            }

            bool hasAnyResolver = registry != null || workflowProject != null;
            if (resolved == null && hasAnyResolver)
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_UNKNOWN_TRANSFORMER",
                    stepId,
                    $"Transform step '{stepId}' references unknown transformer '{name}'."));
                return;
            }

            if (resolved != null)
            {
                foreach (string req in resolved.RequiredInputArtifacts)
                {
                    if (!incomingArtifacts.Contains(req))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Warning,
                            "WF_UNPRODUCED_ARTIFACT",
                            stepId,
                            $"Transform step '{stepId}' ('{name}') expects artifact '{req}', which is not declared by upstream steps."));
                    }
                }

                foreach (string prod in resolved.ProducedArtifacts)
                    outgoingArtifacts.Add(prod);
            }
        }

        private static void ValidateTopologyStep(
            WorkflowStepConfig step,
            ProjectContext projectContext,
            ITopologyOptimizerRegistry? registry,
            HashSet<string> incomingArtifacts,
            HashSet<string> outgoingArtifacts,
            WorkflowValidationResult result)
        {
            string stepId = step.Id.Trim();
            string backend = (step.Backend ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(backend))
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_MISSING_TOPOPT_BACKEND",
                    stepId,
                    $"TopologyOptimize step '{stepId}' must specify a 'Backend' name."));
                return;
            }

            if (step.TargetVolumeFraction is float tvf && (tvf <= 0f || tvf > 1f))
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_INVALID_VOLUME_FRACTION",
                    stepId,
                    $"TopologyOptimize step '{stepId}' TargetVolumeFraction must be in (0, 1] (got {tvf})."));
            }

            // WP 7.5-FEM.3C: optional grower accuracy preset (step "Preset" or Options.Preset), TopoOpt:* only
            string? stepPreset = SimulationPresets.StepPresetName(step.Preset, step.Options);
            if (!string.IsNullOrWhiteSpace(stepPreset))
            {
                try
                {
                    SimulationPresets.ResolveStepPreset(stepPreset);
                }
                catch (InvalidOperationException ex)
                {
                    result.Diagnostics.Add(new WorkflowDiagnostic(
                        WorkflowDiagnosticSeverity.Error,
                        "WF_INVALID_TOPOPT_PRESET",
                        stepId,
                        $"TopologyOptimize step '{stepId}': {ex.Message}"));
                }
            }

            ITopologyOptimizer? resolved = registry?.Resolve(backend, projectContext);
            if (resolved == null && registry != null)
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Error,
                    "WF_UNKNOWN_TOPOPT_BACKEND",
                    stepId,
                    $"TopologyOptimize step '{stepId}' references unknown backend '{backend}'. "
                    + $"Registered backends: {string.Join(", ", registry.RegisteredBackends)}."));
                return;
            }

            if (!string.IsNullOrWhiteSpace(step.NonDesignArtifact) && !incomingArtifacts.Contains(step.NonDesignArtifact.Trim()))
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Warning,
                    "WF_UNPRODUCED_ARTIFACT",
                    stepId,
                    $"TopologyOptimize step '{stepId}' references NonDesignArtifact '{step.NonDesignArtifact}' not produced by upstream steps."));
            }

            if (!string.IsNullOrWhiteSpace(step.FluidVoidArtifact) && !incomingArtifacts.Contains(step.FluidVoidArtifact.Trim()))
            {
                result.Diagnostics.Add(new WorkflowDiagnostic(
                    WorkflowDiagnosticSeverity.Warning,
                    "WF_UNPRODUCED_ARTIFACT",
                    stepId,
                    $"TopologyOptimize step '{stepId}' references FluidVoidArtifact '{step.FluidVoidArtifact}' not produced by upstream steps."));
            }

            if (resolved != null)
            {
                foreach (string req in resolved.RequiredInputArtifacts)
                {
                    if (!incomingArtifacts.Contains(req))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Warning,
                            "WF_UNPRODUCED_ARTIFACT",
                            stepId,
                            $"TopologyOptimize step '{stepId}' ('{backend}') expects artifact '{req}', which is not declared by upstream steps."));
                    }
                }

                foreach (string prod in resolved.ProducedArtifacts)
                    outgoingArtifacts.Add(prod);
            }
            else
            {
                outgoingArtifacts.Add(VoxelDensityField.ArtifactKey);
                outgoingArtifacts.Add("field.topopt.density");
                outgoingArtifacts.Add(PrintSheet.ArtifactKey);
                outgoingArtifacts.Add("geometry.topopt");
                outgoingArtifacts.Add("geometry.solid");
            }
        }

        private static void ValidateStagesAndBudget(
            WorkflowStepConfig step,
            ProjectContext projectContext,
            ISolverStageFactory? solverStageFactory,
            HashSet<string> incomingArtifacts,
            HashSet<string> outgoingArtifacts,
            bool isOptimize,
            WorkflowValidationResult result)
        {
            string stepId = step.Id.Trim();
            SimulationConfig effectiveSim = ResolveEffectiveSimulationConfig(projectContext.Simulation, step);

            // Budget vs InitialSamples warning for Bayesian optimizers.
            if (isOptimize)
            {
                string algo = (effectiveSim.OptimizationAlgorithm ?? "").Trim();
                if (algo.Equals("Bayes", StringComparison.OrdinalIgnoreCase)
                    || algo.Equals("BoTorch", StringComparison.OrdinalIgnoreCase))
                {
                    int totalBudget = effectiveSim.MaxIterations * effectiveSim.VariantsPerIteration;
                    int activeParams = step.ParameterBounds is { Count: > 0 } stepBounds
                        ? stepBounds.Count(kv => kv.Value != null && kv.Value.Max > kv.Value.Min)
                        : projectContext.Project.ParameterBounds.Count(kv => kv.Value.Max > kv.Value.Min);
                    int configuredInitial = effectiveSim.Bayes?.InitialSamples ?? 0;
                    int effectiveInitial = configuredInitial > 0
                        ? configuredInitial
                        : Math.Max(effectiveSim.VariantsPerIteration, 2 * activeParams + 2);

                    if (totalBudget <= effectiveInitial)
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Warning,
                            "WF_BUDGET_LEQ_INITIAL_SAMPLES",
                            stepId,
                            $"Step '{stepId}' uses optimizer '{algo}' with total budget {totalBudget} "
                            + $"({effectiveSim.MaxIterations}x{effectiveSim.VariantsPerIteration}) <= InitialSamples ({effectiveInitial}); "
                            + "surrogate exploitation will not run."));
                    }
                }
            }

            List<StageConfigDto>? stages = step.Stages ?? effectiveSim.Stages;
            if (stages == null || stages.Count == 0)
                return;

            var seenStageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stageArtifacts = new HashSet<string>(incomingArtifacts, StringComparer.OrdinalIgnoreCase)
            {
                OutputConventions.PrimaryGeometryArtifactKey
            };

            for (int i = 0; i < stages.Count; i++)
            {
                StageConfigDto stage = stages[i];
                if (stage == null) continue;

                string stageId = (stage.Id ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(stageId) && !seenStageIds.Add(stageId))
                {
                    result.Diagnostics.Add(new WorkflowDiagnostic(
                        WorkflowDiagnosticSeverity.Error,
                        "WF_DUPLICATE_STAGE_ID",
                        stepId,
                        $"Duplicate stage Id '{stageId}' in step '{stepId}'."));
                }

                if (!string.IsNullOrWhiteSpace(stage.ReuseMeshFromStageId))
                {
                    string reuseId = stage.ReuseMeshFromStageId.Trim();
                    if (!seenStageIds.Contains(reuseId) || string.Equals(reuseId, stageId, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Error,
                            "WF_INVALID_MESH_REUSE",
                            stepId,
                            $"Stage '{stageId}' in step '{stepId}' references ReuseMeshFromStageId '{reuseId}', "
                            + "which must exist strictly before this stage."));
                    }
                }

                if (!string.IsNullOrWhiteSpace(stage.InputField))
                {
                    string fieldRef = stage.InputField.Trim();
                    bool hasUpstreamField = seenStageIds.Count > (string.IsNullOrEmpty(stageId) ? 0 : 1)
                                            || incomingArtifacts.Any(a => a.StartsWith(OutputConventions.FieldArtifactPrefix, StringComparison.OrdinalIgnoreCase));

                    bool referencesStageIdDirectly = !fieldRef.StartsWith(OutputConventions.FieldArtifactPrefix, StringComparison.OrdinalIgnoreCase);
                    if (referencesStageIdDirectly)
                    {
                        if (!seenStageIds.Contains(fieldRef) || string.Equals(fieldRef, stageId, StringComparison.OrdinalIgnoreCase))
                        {
                            result.Diagnostics.Add(new WorkflowDiagnostic(
                                WorkflowDiagnosticSeverity.Error,
                                "WF_INVALID_INPUT_FIELD",
                                stepId,
                                $"Stage '{stageId}' in step '{stepId}' references InputField '{fieldRef}', "
                                + "which does not match an earlier stage."));
                        }
                    }
                    else if (!hasUpstreamField)
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Error,
                            "WF_INVALID_INPUT_FIELD",
                            stepId,
                            $"Stage '{stageId}' in step '{stepId}' requests InputField '{fieldRef}', "
                            + "but no earlier stage or upstream workflow step produces a field."));
                    }
                }

                if (!string.IsNullOrWhiteSpace(stage.InputGeometry))
                {
                    string geoKey = stage.InputGeometry.Trim();
                    if (!stageArtifacts.Contains(geoKey))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Warning,
                            "WF_UNPRODUCED_ARTIFACT",
                            stepId,
                            $"Stage '{stageId}' in step '{stepId}' requests InputGeometry '{geoKey}', "
                            + "which is not explicitly produced by an earlier workflow step."));
                    }
                }

                if (solverStageFactory != null)
                {
                    string solverName = (stage.Solver ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(solverName) || !solverStageFactory.CanResolve(solverName))
                    {
                        result.Diagnostics.Add(new WorkflowDiagnostic(
                            WorkflowDiagnosticSeverity.Error,
                            "WF_UNKNOWN_SOLVER",
                            stepId,
                            $"Stage '{stageId}' in step '{stepId}' references unknown solver '{stage.Solver}'. "
                            + $"Registered solvers: {string.Join(", ", solverStageFactory.RegisteredSolvers)}."));
                    }
                }

                if (!string.IsNullOrEmpty(stageId))
                {
                    string meshKey = $"{OutputConventions.MeshArtifactPrefix}{stageId}";
                    string caseKey = $"{OutputConventions.CaseArtifactPrefix}{stageId}";
                    stageArtifacts.Add(meshKey);
                    stageArtifacts.Add(caseKey);
                    outgoingArtifacts.Add(meshKey);
                    outgoingArtifacts.Add(caseKey);
                }
            }
        }

        private static SimulationConfig ResolveEffectiveSimulationConfig(SimulationConfig baseConfig, WorkflowStepConfig step)
        {
            if (step.SimulationOverrides == null || step.SimulationOverrides.Count == 0)
                return baseConfig;

            try
            {
                return JsonConfigLoader.LoadWithPresetCore(
                    baseConfig,
                    presetName: null,
                    presetOverlay: null,
                    printOrigins: false,
                    inlineOverlay: step.SimulationOverrides,
                    inlineOverlaySourceLabel: $"step:{step.Id}").Value;
            }
            catch
            {
                return baseConfig;
            }
        }

        public static List<PresetOverrideSummary> CollectPresetOverrides(ProjectContext context)
        {
            List<PresetOverrideSummary> summaries = CollectPresetOverlayOverrides(context);

            // Preset-owned keys that the preset leaves at the code default but a project/machine/inline layer sets.
            bool anyPreset = !string.IsNullOrWhiteSpace(context.Simulation.Preset)
                             || (context.Simulation.Stages?.Any(st => !string.IsNullOrWhiteSpace(st.Preset)) ?? false)
                             || context.Loaded.Any(l => l.Report.Origins.Values.Any(o => o.StartsWith("preset:", StringComparison.Ordinal)));
            if (!anyPreset) return summaries;

            foreach (LoadedConfiguration loaded in context.Loaded)
            {
                foreach (KeyValuePair<string, string> origin in loaded.Report.Origins)
                {
                    if (origin.Value.StartsWith("preset:", StringComparison.Ordinal)) continue;
                    if (!IsPresetOwnedKey(loaded.Name, origin.Key)) continue;
                    if (summaries.Any(x => x.Section == loaded.Name && string.Equals(x.Key, origin.Key, StringComparison.OrdinalIgnoreCase))) continue;
                    summaries.Add(new PresetOverrideSummary(
                        loaded.Name,
                        origin.Key,
                        "preset (code default)",
                        origin.Value,
                        "(preset default)",
                        ReadValue(loaded.Value, origin.Key),
                        IsQualityGateKey(origin.Key)));
                }
            }
            return summaries;
        }

        internal static string ReadValue(object value, string keyPath)
        {
            try
            {
                JsonNode? node = JsonSerializer.SerializeToNode(value, value.GetType());
                foreach (string part in keyPath.Split('.'))
                    node = node?[part];
                return node?.ToJsonString() ?? "(null)";
            }
            catch
            {
                return "(set)";
            }
        }

        private static List<PresetOverrideSummary> CollectPresetOverlayOverrides(ProjectContext context)
        {
            var summaries = new List<PresetOverrideSummary>();
            PresetDefinition? preset = SimulationPresets.Resolve(context.Simulation.Preset);

            foreach (LoadedConfiguration loaded in context.Loaded)
            {
                if (loaded.Report.PresetOverrides.Count > 0)
                {
                    foreach (PresetOverride ov in loaded.Report.PresetOverrides)
                    {
                        if (IsProblemDefinitionKey(ov.Key)) continue;
                        summaries.Add(new PresetOverrideSummary(
                            loaded.Name,
                            ov.Key,
                            ov.PresetSource,
                            ov.OverriddenBy,
                            ov.PresetValue,
                            ov.EffectiveValue,
                            IsQualityGateKey(ov.Key)));
                    }
                    continue;
                }

                // Fallback for manually constructed ProjectContext instances without Merge-populated PresetOverrides.
                if (preset == null) continue;
                JsonObject? presetOverlay = ResolvePresetOverlayForSection(preset, loaded.Name);
                if (presetOverlay == null) continue;

                // This path also runs when the merge found no override at all (Report.PresetOverrides is empty then),
                // so a project that repeats the preset's value (e.g. UseStlSmoothing: false) must not be reported:
                // only a differing effective value is an override.
                foreach (var (key, presetVal) in FlattenLeafKeys(presetOverlay, string.Empty))
                {
                    if (!IsProblemDefinitionKey(key)
                        && loaded.Report.Origins.TryGetValue(key, out string? origin)
                        && !origin.StartsWith("preset:", StringComparison.Ordinal))
                    {
                        string effective = ReadValue(loaded.Value, key);
                        if (JsonLeafValuesEqual(presetVal, effective)) continue;
                        summaries.Add(new PresetOverrideSummary(
                            loaded.Name,
                            key,
                            $"preset:{preset.Name}",
                            origin,
                            presetVal,
                            effective,
                            IsQualityGateKey(key)));
                    }
                }
            }

            return summaries;
        }

        internal static JsonObject? ResolvePresetOverlayForSection(PresetDefinition preset, string sectionName)
        {
            if (string.Equals(sectionName, "simulation.json", StringComparison.OrdinalIgnoreCase))
                return preset.SimulationOverrides;

            int solversIdx = sectionName.IndexOf("solvers/", StringComparison.OrdinalIgnoreCase);
            if (solversIdx >= 0)
                return preset.GetSolverOverrides(sectionName.Substring(solversIdx));

            return null;
        }

        /// <summary>
        /// Compares two JSON leaf values as written by <see cref="FlattenLeafKeys"/> / <see cref="ReadValue"/>:
        /// numbers numerically (relative 1e-6, so 0.8f and 0.800000011920929 match), strings case-insensitively
        /// (enum names), everything else structurally. Unreadable values never compare equal.
        /// </summary>
        internal static bool JsonLeafValuesEqual(string a, string b)
        {
            // A JSON null leaf is flattened to the literal "(null)", which is not parseable JSON: null equals null.
            if (string.Equals(a, "(null)", StringComparison.Ordinal) && string.Equals(b, "(null)", StringComparison.Ordinal))
                return true;

            JsonNode? na, nb;
            try
            {
                na = JsonNode.Parse(a);
                nb = JsonNode.Parse(b);
            }
            catch (JsonException)
            {
                return false;
            }
            if (na is null || nb is null) return na is null && nb is null;
            if (na is JsonValue va && nb is JsonValue vb)
            {
                if (va.GetValueKind() == JsonValueKind.Number && vb.GetValueKind() == JsonValueKind.Number)
                {
                    double x = va.GetValue<double>(), y = vb.GetValue<double>();
                    return Math.Abs(x - y) <= 1e-6 * Math.Max(1.0, Math.Max(Math.Abs(x), Math.Abs(y)));
                }
                if (va.GetValueKind() == JsonValueKind.String && vb.GetValueKind() == JsonValueKind.String)
                    return string.Equals(va.GetValue<string>(), vb.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            }
            return JsonNode.DeepEquals(na, nb);
        }

        internal static IEnumerable<(string Key, string Value)> FlattenLeafKeys(JsonObject obj, string prefix)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                string keyPath = prefix + kvp.Key;
                if (kvp.Value is JsonObject nested)
                {
                    foreach (var child in FlattenLeafKeys(nested, keyPath + "."))
                        yield return child;
                }
                else
                {
                    yield return (keyPath, kvp.Value?.ToJsonString() ?? "(null)");
                }
            }
        }

        public static bool IsQualityGateKey(string keyPath)
        {
            if (string.IsNullOrWhiteSpace(keyPath)) return false;
            int lastDot = keyPath.LastIndexOf('.');
            string leaf = lastDot >= 0 ? keyPath.Substring(lastDot + 1) : keyPath;
            return QualityGateKeys.Contains(leaf);
        }
    }
}
