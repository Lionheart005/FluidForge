using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>O9: several form families competing in one workflow (InputSteps, per-step parameters, DiverseTopK).</summary>
    public class MultiFamilyWorkflowTests
    {
        private static CandidateRecord Cand(string id, float fitness, params (string Key, float Value)[] metrics)
        {
            var c = new CandidateRecord { CandidateId = id, Fitness = fitness, Feasible = true };
            foreach (var (k, v) in metrics) c.Metrics[k] = v;
            return c;
        }

        private static WorkflowStepConfig SelectStep(string strategy, int count, float weight = 0.5f)
            => new() { Id = "sel", Type = WorkflowStepType.Select, Strategy = strategy, Count = count, DiversityWeight = weight };

        /// <summary>Five near-identical top candidates, one slightly worse but very different one, one clearly bad one.</summary>
        private static List<CandidateRecord> ClusterWithOutlier() => new()
        {
            Cand("A1", 1.00f, ("Shape_00", 0.000f), ("Shape_01", 0.000f)),
            Cand("A2", 0.99f, ("Shape_00", 0.001f), ("Shape_01", 0.000f)),
            Cand("A3", 0.98f, ("Shape_00", 0.000f), ("Shape_01", 0.001f)),
            Cand("A4", 0.97f, ("Shape_00", 0.001f), ("Shape_01", 0.001f)),
            Cand("A5", 0.96f, ("Shape_00", 0.002f), ("Shape_01", 0.000f)),
            Cand("B", 0.95f, ("Shape_00", 10.0f), ("Shape_01", 10.0f)),
            Cand("C", 0.50f, ("Shape_00", 0.002f), ("Shape_01", 0.002f)),
        };

        [Fact]
        public void DiverseTopK_PicksTheDistinctSlightlyWorseCandidate()
        {
            List<CandidateRecord> pool = ClusterWithOutlier();

            var topK = CandidateSelector.Select(pool, SelectStep("TopK", 3)).Select(c => c.CandidateId).ToList();
            var diverse = CandidateSelector.Select(pool, SelectStep("DiverseTopK", 3)).Select(c => c.CandidateId).ToList();

            Assert.DoesNotContain("B", topK);
            Assert.Equal(3, diverse.Count);
            Assert.Equal("A1", diverse[0]);
            Assert.Equal("B", diverse[1]);
        }

        [Fact]
        public void DiverseTopK_IsDeterministic_AndIndependentOfInputOrder()
        {
            List<CandidateRecord> pool = ClusterWithOutlier();
            var first = CandidateSelector.Select(pool, SelectStep("DiverseTopK", 4)).Select(c => c.CandidateId).ToList();
            var second = CandidateSelector.Select(ClusterWithOutlier(), SelectStep("DiverseTopK", 4)).Select(c => c.CandidateId).ToList();
            var reversed = Enumerable.Reverse(ClusterWithOutlier()).ToList();
            var third = CandidateSelector.Select(reversed, SelectStep("DiverseTopK", 4)).Select(c => c.CandidateId).ToList();

            Assert.Equal(first, second);
            Assert.Equal(first, third);
        }

        [Fact]
        public void DiverseTopK_WithZeroWeight_EqualsTopK()
        {
            List<CandidateRecord> pool = ClusterWithOutlier();
            var topK = CandidateSelector.Select(pool, SelectStep("TopK", 4)).Select(c => c.CandidateId).ToList();
            var diverse = CandidateSelector.Select(pool, SelectStep("DiverseTopK", 4, weight: 0f)).Select(c => c.CandidateId).ToList();
            Assert.Equal(topK, diverse);
        }

        [Fact]
        public void DiversityDistance_FullyIncomparable_IsNaN_NotZero()
        {
            double d = CandidateSelector.DiversityDistance(new[] { double.NaN, double.NaN }, new[] { double.NaN, double.NaN });
            Assert.True(double.IsNaN(d));

            // One-sided NaN is a penalty of 1, two-sided NaN is skipped.
            double e = CandidateSelector.DiversityDistance(new[] { double.NaN, 0.0, double.NaN }, new[] { 0.0, 0.0, double.NaN });
            Assert.Equal(1.0, e, 12);
        }

        [Fact]
        public void DiverseTopK_NaNFeatures_DoNotCrash_AndUnmeasurablePairCountsAsDistinct()
        {
            // U1/U2 have no measurable shape feature at all; W/Floor are measurable (W-U1 is one-sided NaN → distance 1).
            var pool = new List<CandidateRecord>
            {
                Cand("U1", 1.0f, ("Shape_00", float.NaN), ("Shape_01", float.NaN)),
                Cand("U2", 0.8f, ("Shape_00", float.NaN), ("Shape_01", float.NaN)),
                Cand("W", 0.7f, ("Shape_00", 0f), ("Shape_01", 0f)),
                Cand("Floor", 0.0f, ("Shape_00", 10f), ("Shape_01", 10f)),
            };

            var picked = CandidateSelector.Select(pool, SelectStep("DiverseTopK", 2, weight: 1f)).Select(c => c.CandidateId).ToList();

            // If U1-U2 collapsed to distance 0, W (0.7 + 1) would win over U2 (0.8 + 0); treated as 1.0, U2 wins (1.8).
            Assert.Equal(new[] { "U1", "U2" }, picked);

            var all = CandidateSelector.Select(pool, SelectStep("DiverseTopK", 10, weight: 1f));
            Assert.Equal(4, all.Select(c => c.CandidateId).Distinct().Count());
        }

        [Fact]
        public void DiverseTopK_MinMaxNormalizesShapeMetrics_SoDifferentScalesCountEqually()
        {
            // Shape_F00 spans [0, 1], Shape_F01 spans [0, 10000]. P differs from T across the full F00 range; Q differs
            // by 100 in F01 (only 1 % of its range). Raw distances would favour Q (100 >> 1); normalized, P is the distinct one.
            var pool = new List<CandidateRecord>
            {
                Cand("T", 1.0f, ("Shape_F00", 0f), ("Shape_F01", 0f)),
                Cand("P", 0.9f, ("Shape_F00", 1f), ("Shape_F01", 0f)),
                Cand("Q", 0.9f, ("Shape_F00", 0f), ("Shape_F01", 100f)),
                Cand("R", 0.0f, ("Shape_F00", 0.5f), ("Shape_F01", 10000f)),
            };

            var picked = CandidateSelector.Select(pool, SelectStep("DiverseTopK", 2)).Select(c => c.CandidateId).ToList();
            Assert.Equal(new[] { "T", "P" }, picked);

            double[][] f = CandidateSelector.ExtractDiversityFeatures(pool, "Shape_");
            foreach (double[] row in f)
                foreach (double v in row)
                    Assert.InRange(v, 0.0, 1.0);
        }

        [Fact]
        public void ShapeDescriptor_ToMetrics_ExportsAllFeaturesWithPrefix()
        {
            var descriptor = new FluidForge.Kernels.PicoGk.HeatExchanger.TwoFluidShapeDescriptor { SolidVolumeFraction = 0.4f };
            Dictionary<string, float> metrics = descriptor.ToMetrics();

            Assert.Equal(FluidForge.Kernels.PicoGk.HeatExchanger.TwoFluidShapeDescriptor.FeatureCount, metrics.Count);
            Assert.True(float.IsNaN(metrics["Shape_F00"]));   // no fluids → unmeasurable
            Assert.Equal(0.4f, metrics["Shape_F16"]);
            Assert.True(descriptor.ToMetrics("X_").ContainsKey("X_F17"));
        }

        [Fact]
        public void DiverseTopK_FallsBackToParameters_WhenNoShapeMetrics()
        {
            CandidateRecord P(string id, float fit, float x)
            {
                var c = Cand(id, fit);
                c.Parameters["X"] = x;
                return c;
            }

            var pool = new List<CandidateRecord> { P("a", 1.0f, 0f), P("b", 0.99f, 0.01f), P("c", 0.95f, 1f), P("z", 0.0f, 0.02f) };
            var picked = CandidateSelector.Select(pool, SelectStep("DiverseTopK", 2)).Select(c => c.CandidateId).ToList();
            Assert.Equal(new[] { "a", "c" }, picked);
        }

        private static ProjectContext Context()
            => new("MultiFamily", null, null, new SimulationConfig(), new ProjectConfig());

        private static WorkflowConfig TwoFamilies(WorkflowStepConfig select) => new()
        {
            WorkflowName = "families",
            Steps = new List<WorkflowStepConfig>
            {
                new() { Id = "famA", Type = WorkflowStepType.Optimize, GeneratorName = "A" },
                new() { Id = "famB", Type = WorkflowStepType.Optimize, GeneratorName = "B" },
                select
            }
        };

        [Fact]
        public void Validator_AcceptsSelectWithInputSteps()
        {
            var select = new WorkflowStepConfig
            {
                Id = "pick",
                Type = WorkflowStepType.Select,
                Strategy = "DiverseTopK",
                InputSteps = new List<string> { "famA", "famB" }
            };
            WorkflowValidationResult result = WorkflowValidator.Validate(TwoFamilies(select), Context());

            Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.Code + ": " + e.Message)));
            Assert.Equal(new[] { "famA", "famB", "pick" }, result.TopologicalOrder.Select(s => s.Id).ToArray());
        }

        [Fact]
        public void Validator_DetectsCycleThroughInputSteps()
        {
            var workflow = new WorkflowConfig
            {
                Steps = new List<WorkflowStepConfig>
                {
                    new() { Id = "famA", Type = WorkflowStepType.Optimize },
                    new() { Id = "s1", Type = WorkflowStepType.Select, InputSteps = new List<string> { "famA", "s2" } },
                    new() { Id = "s2", Type = WorkflowStepType.Select, InputStep = "s1" }
                }
            };
            WorkflowValidationResult result = WorkflowValidator.Validate(workflow, Context());
            Assert.Contains(result.Errors, e => e.Code == "WF_CYCLE_DETECTED");
        }

        [Fact]
        public void Validator_RejectsInputStepAndInputStepsTogether()
        {
            var select = new WorkflowStepConfig
            {
                Id = "pick",
                Type = WorkflowStepType.Select,
                InputStep = "famA",
                InputSteps = new List<string> { "famA", "famB" }
            };
            WorkflowValidationResult result = WorkflowValidator.Validate(TwoFamilies(select), Context());
            Assert.Contains(result.Errors, e => e.Code == "WF_CONFLICTING_INPUT_STEPS");
        }

        [Fact]
        public void Validator_RejectsInvalidStepParameterBounds_AndNegativeDiversityWeight()
        {
            var workflow = new WorkflowConfig
            {
                Steps = new List<WorkflowStepConfig>
                {
                    new()
                    {
                        Id = "famA",
                        Type = WorkflowStepType.Optimize,
                        ParameterBounds = new Dictionary<string, ParameterBoundsDto>
                        {
                            ["Width"] = new() { Min = 5f, Max = 1f },
                            ["Height"] = new() { Min = float.NaN, Max = 1f }
                        }
                    },
                    new() { Id = "pick", Type = WorkflowStepType.Select, InputStep = "famA", Strategy = "DiverseTopK", DiversityWeight = -1f }
                }
            };
            WorkflowValidationResult result = WorkflowValidator.Validate(workflow, Context());
            Assert.Equal(2, result.Errors.Count(e => e.Code == "WF_INVALID_PARAMETER_BOUNDS"));
            Assert.Contains(result.Errors, e => e.Code == "WF_INVALID_DIVERSITY_WEIGHT");
        }

        [Fact]
        public void MergeInputCandidates_KeepsOrigin_AndDisambiguatesCollidingIds()
        {
            var outputs = new Dictionary<string, CandidateCollection>(StringComparer.OrdinalIgnoreCase)
            {
                ["famA"] = new() { StepId = "famA", Candidates = { Cand("Gen1_Var1", 1f), Cand("Gen1_Var2", 0.9f) } },
                ["famB"] = new() { StepId = "famB", Candidates = { Cand("Gen1_Var1", 0.8f), Cand("Gen2_Var1", 0.7f) } }
            };
            var step = new WorkflowStepConfig { Id = "pick", Type = WorkflowStepType.Select, InputSteps = new List<string> { "famA", "famB" } };

            List<CandidateRecord> merged = WorkflowOrchestrator.GetInputCandidates(step, outputs);

            Assert.Equal(new[] { "famA:Gen1_Var1", "Gen1_Var2", "famB:Gen1_Var1", "Gen2_Var1" }, merged.Select(c => c.CandidateId).ToArray());
            Assert.Equal(new[] { "famA", "famA", "famB", "famB" }, merged.Select(c => c.OriginStepId).ToArray());
            Assert.Equal(merged.Count, merged.Select(c => c.CandidateId).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            // Upstream records are not mutated; origin survives a downstream clone (Select output).
            Assert.Equal("Gen1_Var1", outputs["famA"].Candidates[0].CandidateId);
            Assert.Null(outputs["famA"].Candidates[0].OriginStepId);
            Assert.Equal("famB", merged[2].Clone().OriginStepId);
        }

        [Fact]
        public void SingleInputStep_IsUnchanged_NoOriginTag()
        {
            var outputs = new Dictionary<string, CandidateCollection>(StringComparer.OrdinalIgnoreCase)
            {
                ["famA"] = new() { StepId = "famA", Candidates = { Cand("Gen1_Var1", 1f) } }
            };
            var step = new WorkflowStepConfig { Id = "pick", Type = WorkflowStepType.Select, InputStep = "famA" };
            List<CandidateRecord> input = WorkflowOrchestrator.GetInputCandidates(step, outputs);
            Assert.Same(outputs["famA"].Candidates, input);
            Assert.Null(input[0].OriginStepId);
        }

        [Fact]
        public void ResolveStepContext_OverridesBoundsAndBase_WithoutMutatingGlobalProject()
        {
            var project = new ProjectConfig
            {
                BaseParameters = new Dictionary<string, float> { ["Width"] = 10f, ["Shared"] = 1f },
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["Width"] = (5f, 15f) },
                MaxDeviations = new Dictionary<string, float> { ["Width"] = 1f }
            };
            var ctx = new ProjectContext("P", null, null, new SimulationConfig(), project);

            var plain = new WorkflowStepConfig { Id = "famA", Type = WorkflowStepType.Optimize };
            Assert.Same(ctx, WorkflowOrchestrator.ResolveStepContext(plain, ctx));

            var step = new WorkflowStepConfig
            {
                Id = "famB",
                Type = WorkflowStepType.Optimize,
                ParameterBounds = new Dictionary<string, ParameterBoundsDto> { ["Radius"] = new() { Min = 2f, Max = 12f } },
                BaseParameters = new Dictionary<string, float> { ["Radius"] = 4f }
            };
            ProjectContext stepCtx = WorkflowOrchestrator.ResolveStepContext(step, ctx);

            Assert.NotSame(ctx, stepCtx);
            Assert.Equal(new[] { "Radius" }, stepCtx.Project.ParameterBounds.Keys.ToArray());
            Assert.Equal((2f, 12f), stepCtx.Project.ParameterBounds["Radius"]);
            Assert.Equal(1f, stepCtx.Project.MaxDeviations["Radius"], 5);
            Assert.False(stepCtx.Project.MaxDeviations.ContainsKey("Width"));
            Assert.Equal(4f, stepCtx.Project.BaseParameters["Radius"]);
            Assert.Equal(1f, stepCtx.Project.BaseParameters["Shared"]);

            Assert.Equal(new[] { "Width" }, project.ParameterBounds.Keys.ToArray());
            Assert.False(project.BaseParameters.ContainsKey("Radius"));
            Assert.Equal(1f, project.MaxDeviations["Width"]);
        }

        [Fact]
        public void StepConfigHash_IsUnchangedForDefaultO9Fields()
        {
            var step = new WorkflowStepConfig { Id = "pick", Type = WorkflowStepType.Select, InputStep = "famA" };
            string baseline = WorkflowOrchestrator.ComputeStepConfigHash(step);

            step.InputSteps = new List<string>();
            step.ParameterBounds = new Dictionary<string, ParameterBoundsDto>();
            Assert.Equal(baseline, WorkflowOrchestrator.ComputeStepConfigHash(step));

            step.DiversityWeight = 1f;
            Assert.NotEqual(baseline, WorkflowOrchestrator.ComputeStepConfigHash(step));
        }

        [Fact]
        public void WorkflowConfig_JsonRoundTrip_KeepsO9Fields()
        {
            var workflow = new WorkflowConfig
            {
                WorkflowName = "families",
                Steps = new List<WorkflowStepConfig>
                {
                    new()
                    {
                        Id = "famA",
                        Type = WorkflowStepType.Optimize,
                        GeneratorName = "A",
                        ParameterBounds = new Dictionary<string, ParameterBoundsDto> { ["Width"] = new() { Min = 1f, Max = 3f } },
                        BaseParameters = new Dictionary<string, float> { ["Width"] = 2f }
                    },
                    new()
                    {
                        Id = "pick",
                        Type = WorkflowStepType.Select,
                        Strategy = "DiverseTopK",
                        Count = 4,
                        DiversityWeight = 0.75f,
                        DiversityFeaturePrefix = "Shape_",
                        InputSteps = new List<string> { "famA", "famB" }
                    }
                }
            };

            string json = JsonSerializer.Serialize(workflow);
            WorkflowConfig? back = JsonSerializer.Deserialize<WorkflowConfig>(json);

            Assert.NotNull(back);
            WorkflowStepConfig fam = back!.Steps[0];
            Assert.Equal(1f, fam.ParameterBounds!["Width"].Min);
            Assert.Equal(3f, fam.ParameterBounds["Width"].Max);
            Assert.Equal(2f, fam.BaseParameters!["Width"]);

            WorkflowStepConfig pick = back.Steps[1];
            Assert.Equal(WorkflowStepType.Select, pick.Type);
            Assert.Equal("DiverseTopK", pick.Strategy);
            Assert.Equal(4, pick.Count);
            Assert.Equal(0.75f, pick.DiversityWeight);
            Assert.Equal("Shape_", pick.DiversityFeaturePrefix);
            Assert.Equal(new[] { "famA", "famB" }, pick.InputSteps);
            Assert.Null(pick.InputStep);

            // Old workflow JSON without the new fields keeps the defaults.
            WorkflowConfig? legacy = JsonSerializer.Deserialize<WorkflowConfig>(
                "{\"Steps\":[{\"Id\":\"s\",\"Type\":\"Select\",\"InputStep\":\"o\"}]}");
            Assert.Null(legacy!.Steps[0].InputSteps);
            Assert.Null(legacy.Steps[0].ParameterBounds);
            Assert.Equal(0.5f, legacy.Steps[0].DiversityWeight);
        }
    }
}
