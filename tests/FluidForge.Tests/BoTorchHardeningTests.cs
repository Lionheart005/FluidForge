using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluidForge.Core;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class BoTorchHardeningTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public BoTorchHardeningTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class ScalarFitness : IFitnessCalculator
        {
            public void CalculateFitness(ModelRecord record, SimulationConfig config)
            {
                if (record.SimulationFailed)
                {
                    record.Fitness = -1e6f;
                    return;
                }
                float x1 = record.ActiveParameters.GetValueOrDefault("X1", 0.5f);
                float x2 = record.ActiveParameters.GetValueOrDefault("X2", 0.5f);
                record.Fitness = -((x1 - 0.3f) * (x1 - 0.3f) + (x2 - 0.3f) * (x2 - 0.3f));
            }
        }

        private sealed class CapturingTransport : IExternalOptimizerTransport
        {
            public List<ExternalOptimizerRequest> Requests { get; } = new();
            public Func<ExternalOptimizerRequest, ExternalOptimizerResponse>? Handler { get; set; }

            public bool CheckAvailable(SimulationContext context, out string details)
            {
                details = "mock-worker OK";
                return true;
            }

            public ExternalOptimizerResponse Ask(
                ExternalOptimizerRequest request,
                SimulationContext context,
                string requestFilePath,
                string responseFilePath)
            {
                Requests.Add(request);
                if (Handler != null)
                    return Handler(request);

                int validCount = request.History.Count(h => h.Status is "Feasible" or "InfeasiblePostSolve");
                int minInit = request.MinInitialSamples ?? Math.Max(2 * request.Parameters.Count, 4);
                bool inInit = validCount < minInit;

                var cands = new List<ExternalCandidate>();
                for (int i = 0; i < request.BatchSize; i++)
                {
                    cands.Add(new ExternalCandidate
                    {
                        Parameters = request.Parameters.ToDictionary(p => p.Name, p => 0.5 * (p.Min + p.Max)),
                        Fidelity = 1.0,
                        PredictedViability = inInit ? null : 0.92
                    });
                }

                return new ExternalOptimizerResponse
                {
                    Worker = "mock_botorch",
                    Candidates = cands,
                    Diagnostics = new Dictionary<string, string>
                    {
                        ["phase"] = inInit ? "init" : "surrogate",
                        ["strategy"] = inInit ? "Sobol_ColdStart" : "qLogNEI",
                        ["min_init"] = minInit.ToString(),
                        ["valid_objective_points"] = validCount.ToString()
                    }
                };
            }
        }

        private SimulationContext CreateContext(
            int dimensions,
            int maxIterations,
            int variantsPerIteration,
            ExternalOptimizerConfig? extCfg = null,
            BayesConfig? bayesCfg = null)
        {
            var baseParams = new Dictionary<string, float>();
            var bounds = new Dictionary<string, (float Min, float Max)>();
            for (int i = 1; i <= dimensions; i++)
            {
                string key = $"X{i}";
                baseParams[key] = 0.5f;
                bounds[key] = (0f, 1f);
            }

            var project = new ProjectConfig
            {
                ProjectName = "BoTorchHardeningTest",
                BaseParameters = baseParams,
                ParameterBounds = bounds
            };

            var config = new SimulationConfig
            {
                MaxIterations = maxIterations,
                VariantsPerIteration = variantsPerIteration,
                OptimizationAlgorithm = "BoTorch",
                UseRubberBandScaler = false,
                ExternalOptimizer = extCfg ?? new ExternalOptimizerConfig(),
                Bayes = bayesCfg ?? new BayesConfig()
            };

            return new SimulationContext(config, project, Sub($"run_{Guid.NewGuid():N}"));
        }

        [Fact]
        public void Preflight_Emits_BudgetWarnings_When_Budget_TooSmall_Or_Tight_And_None_When_Sufficient()
        {
            // 4D -> default minInit = max(2*4, 4) = 8
            string CapturePreflightStdout(int iters, int vars, int initSamples = 0)
            {
                var ctx = CreateContext(4, iters, vars, new ExternalOptimizerConfig { InitialSamples = initSamples });
                var opt = new ExternalProcessOptimizer(new ScalarFitness(), "BoTorch", new CapturingTransport(), new Random(1));
                using var sw = new StringWriter();
                TextWriter orig = Console.Out;
                Console.SetOut(sw);
                try { opt.Preflight(ctx); }
                finally { Console.SetOut(orig); }
                return sw.ToString();
            }

            // totalBudget = 2*4 = 8 <= minInit(8) -> never reaches surrogate warning
            string warnNever = CapturePreflightStdout(iters: 2, vars: 4);
            Assert.Contains("never reach surrogate-guided search", warnNever, StringComparison.OrdinalIgnoreCase);

            // totalBudget = 3*3 = 9, minInit = 8, ceil(8*1.5) = 12 -> tight budget warning
            string warnTight = CapturePreflightStdout(iters: 3, vars: 3);
            Assert.Contains("Tight optimization budget", warnTight, StringComparison.OrdinalIgnoreCase);

            // totalBudget = 5*4 = 20 >= 12 -> no budget warning
            string noWarn = CapturePreflightStdout(iters: 5, vars: 4);
            Assert.DoesNotContain("never reach surrogate", noWarn, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Tight optimization budget", noWarn, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ConfigValidation_Rejects_Negative_InitialSamples_And_NonPositive_FailureNoise()
        {
            var ctxNegInit = CreateContext(2, 5, 2, new ExternalOptimizerConfig { InitialSamples = -1 });
            var opt1 = new ExternalProcessOptimizer(new ScalarFitness(), "BoTorch", new CapturingTransport(), new Random(1));
            Assert.Throws<InvalidOperationException>(() => opt1.Preflight(ctxNegInit));

            var ctxZeroNoise = CreateContext(2, 5, 2, new ExternalOptimizerConfig { FailureNoiseTransient = 0f });
            var opt2 = new ExternalProcessOptimizer(new ScalarFitness(), "BoTorch", new CapturingTransport(), new Random(1));
            Assert.Throws<InvalidOperationException>(() => opt2.Preflight(ctxZeroNoise));
        }

        [Fact]
        public void Request_Forwards_MinInitialSamples_FailureAwareFlag_And_Logs_PhaseTransition()
        {
            var transport = new CapturingTransport();
            var ctx = CreateContext(3, 6, 2, new ExternalOptimizerConfig
            {
                InitialSamples = 4,
                FailureAwareSurrogate = false,
                FailureNoiseTransient = 0.35f
            });
            var opt = new ExternalProcessOptimizer(new ScalarFitness(), "BoTorch", transport, new Random(42));

            // Iteration 1: 0 valid points -> init phase
            string logInit;
            using (var sw = new StringWriter())
            {
                TextWriter orig = Console.Out;
                Console.SetOut(sw);
                try { opt.GenerateParameters(ctx, iteration: 1, variant: 1, maxVariants: 2); }
                finally { Console.SetOut(orig); }
                logInit = sw.ToString();
            }

            Assert.Single(transport.Requests);
            ExternalOptimizerRequest req1 = transport.Requests[0];
            Assert.Equal(4, req1.MinInitialSamples);
            Assert.False(req1.FailureAwareSurrogate);
            Assert.Equal(0.35, req1.FailureNoiseTransient, 4);
            Assert.Contains("Initialization phase: valid=0/4", logInit);

            // Add 4 valid evaluations -> next Ask transitions to surrogate phase
            for (int i = 0; i < 4; i++)
            {
                ctx.History.Add(new ModelRecord
                {
                    Iteration = 1,
                    Variant = i + 1,
                    ActiveParameters = new Dictionary<string, float> { ["X1"] = 0.1f * i, ["X2"] = 0.2f, ["X3"] = 0.3f },
                    Fitness = -0.1f * i,
                    Feasible = true
                });
            }

            opt.PrepareNextIteration(ctx, new List<ModelRecord>(), ctx.History[0]);
            string logTransition;
            using (var sw = new StringWriter())
            {
                TextWriter orig = Console.Out;
                Console.SetOut(sw);
                try { opt.GenerateParameters(ctx, iteration: 2, variant: 1, maxVariants: 2); }
                finally { Console.SetOut(orig); }
                logTransition = sw.ToString();
            }

            Assert.Contains("Phase transition: Sobol initialization complete (4 valid evaluations)", logTransition);
            Assert.Contains("switching to surrogate-guided search (qLogNEI)", logTransition);
        }

        [Fact]
        public void WorkflowController_AutoStop_MinInitialVariants_Aligns_With_ExternalOptimizer_InitialSamples()
        {
            var ctx = CreateContext(5, 10, 2, new ExternalOptimizerConfig { InitialSamples = 6 });
            var opt = new ExternalProcessOptimizer(new ScalarFitness(), "BoTorch", new CapturingTransport(), new Random(1));
            var geo = new Mock<IGeometryGenerator>();
            var validator = new Mock<IModelValidator>();

            var controller = new WorkflowController(geo.Object, Array.Empty<SolverStage>(), validator.Object, opt, ctx);
            Assert.Equal(6, controller.ResolveDefaultMinInitialValidVariants());

            // When InitialSamples == 0 -> falls back to max(2*5, 4) = 10
            var ctxAuto = CreateContext(5, 10, 2, new ExternalOptimizerConfig { InitialSamples = 0 });
            var controllerAuto = new WorkflowController(geo.Object, Array.Empty<SolverStage>(), validator.Object, opt, ctxAuto);
            Assert.Equal(10, controllerAuto.ResolveDefaultMinInitialValidVariants());
        }

        [Fact]
        public void ClassifyFailure_Maps_Structural_Transient_And_PreConstraint_Correctly()
        {
            var ok = new ModelRecord { Feasible = true };
            Assert.Equal(("None", "None"), ExternalProcessOptimizer.ClassifyFailure(ok));

            var preCon = new ModelRecord { Feasible = false, FailedStage = EvaluationFailureStage.PreConstraint };
            Assert.Equal(("PreConstraint", "None"), ExternalProcessOptimizer.ClassifyFailure(preCon));

            var meshLayer = new ModelRecord { SimulationFailed = true, FailedStage = EvaluationFailureStage.Mesh, FailureReason = "LayerCoverage" };
            Assert.Equal(("Mesh", "Structural"), ExternalProcessOptimizer.ClassifyFailure(meshLayer));

            var meshKey = new ModelRecord { SimulationFailed = true, PassiveParameters = { [ModelRecord.MeshFailedKey] = 1f } };
            Assert.Equal(("Mesh", "Structural"), ExternalProcessOptimizer.ClassifyFailure(meshKey));

            var diverged = new ModelRecord { SimulationFailed = true, FailedStage = EvaluationFailureStage.Solver, FailureReason = "Diverged" };
            Assert.Equal(("Solver", "Structural"), ExternalProcessOptimizer.ClassifyFailure(diverged));

            var bouncer = new ModelRecord { Disqualified = true, FailureReason = "BouncerDisqualified" };
            Assert.Equal(("Solver", "Structural"), ExternalProcessOptimizer.ClassifyFailure(bouncer));

            var unconverged = new ModelRecord { SimulationFailed = true, FailedStage = EvaluationFailureStage.Solver, FailureReason = "Unconverged" };
            Assert.Equal(("Solver", "Transient"), ExternalProcessOptimizer.ClassifyFailure(unconverged));

            var massBal = new ModelRecord { SimulationFailed = true, FailedStage = EvaluationFailureStage.Solver, FailureReason = "MassBalance" };
            Assert.Equal(("Solver", "Transient"), ExternalProcessOptimizer.ClassifyFailure(massBal));

            var unknownFail = new ModelRecord { SimulationFailed = true };
            Assert.Equal(("Solver", "Structural"), ExternalProcessOptimizer.ClassifyFailure(unknownFail));
        }

        [PythonOptFact]
        [Trait("Category", "PythonOpt")]
        public void BoTorchWorker_Respects_MinInitialSamples_And_Avoids_StructuralCrashCorner()
        {
            var transport = new ProcessExternalOptimizerTransport("BoTorch");

            // (a) Custom minInitialSamples = 4 on 4D problem (default would be 8)
            var ctx4D = CreateContext(4, 5, 2, new ExternalOptimizerConfig { InitialSamples = 4 });
            var req3 = new ExternalOptimizerRequest
            {
                Algorithm = "BoTorch",
                Acquisition = "Auto",
                Iteration = 1,
                BatchSize = 2,
                Seed = 7,
                MinInitialSamples = 4,
                Parameters = Enumerable.Range(1, 4).Select(i => new ExternalParameterSpec { Name = $"X{i}", Min = 0, Max = 1, BaseValue = 0.5 }).ToList(),
                Objectives = new List<ExternalObjectiveSpec> { new() { Name = "Fitness", Direction = "Maximize" } },
                History = Enumerable.Range(0, 3).Select(i => new ExternalObservation
                {
                    Iteration = 1,
                    Variant = i + 1,
                    Status = "Feasible",
                    Fitness = -0.1 * i,
                    Parameters = Enumerable.Range(1, 4).ToDictionary(k => $"X{k}", k => 0.2 * (i + 1)),
                    Objectives = new Dictionary<string, double> { ["Fitness"] = -0.1 * i }
                }).ToList()
            };

            string dir = Sub("py_hardening");
            ExternalOptimizerResponse resp3 = transport.Ask(req3, ctx4D, Path.Combine(dir, "req3.json"), Path.Combine(dir, "resp3.json"));
            Assert.Equal("init", resp3.Diagnostics["phase"]);
            Assert.Equal("4", resp3.Diagnostics["min_init"]);

            req3.History.Add(new ExternalObservation
            {
                Iteration = 1,
                Variant = 4,
                Status = "Feasible",
                Fitness = -0.05,
                Parameters = Enumerable.Range(1, 4).ToDictionary(k => $"X{k}", _ => 0.8),
                Objectives = new Dictionary<string, double> { ["Fitness"] = -0.05 }
            });
            ExternalOptimizerResponse resp4 = transport.Ask(req3, ctx4D, Path.Combine(dir, "req4.json"), Path.Combine(dir, "resp4.json"));
            Assert.Equal("surrogate", resp4.Diagnostics["phase"]);

            // (b) 2D Failure-Aware test: objective rises toward (1, 1), but (x1 > 0.75, x2 > 0.75) crashes structurally
            var ctx2D = CreateContext(2, 5, 2, new ExternalOptimizerConfig { InitialSamples = 4, FailureAwareSurrogate = true, FailureNoiseTransient = 0.25f });
            var history2D = new List<ExternalObservation>
            {
                // Valid evaluations across safe region (higher fitness near (0.7, 0.7))
                MakeObs2D(0.1, 0.1, "Feasible", "None", "None", 0.2),
                MakeObs2D(0.2, 0.6, "Feasible", "None", "None", 0.8),
                MakeObs2D(0.6, 0.2, "Feasible", "None", "None", 0.8),
                MakeObs2D(0.5, 0.5, "Feasible", "None", "None", 1.0),
                MakeObs2D(0.68, 0.68, "Feasible", "None", "None", 1.36),
                MakeObs2D(0.3, 0.7, "Feasible", "None", "None", 1.0),
                // Structural crash cluster in upper-right corner (x1 > 0.75, x2 > 0.75)
                MakeObs2D(0.85, 0.85, "Failed", "Mesh", "Structural", null),
                MakeObs2D(0.92, 0.88, "Failed", "Mesh", "Structural", null),
                MakeObs2D(0.82, 0.95, "Failed", "Solver", "Structural", null),
                MakeObs2D(0.95, 0.80, "Failed", "Solver", "Structural", null),
                // Isolated transient failure near good safe region
                MakeObs2D(0.65, 0.65, "Failed", "Solver", "Transient", null)
            };

            var reqFail = new ExternalOptimizerRequest
            {
                Algorithm = "BoTorch",
                Acquisition = "Auto",
                Iteration = 2,
                BatchSize = 3,
                Seed = 11,
                MinInitialSamples = 4,
                FailureAwareSurrogate = true,
                FailureNoiseTransient = 0.25,
                Parameters = new List<ExternalParameterSpec>
                {
                    new() { Name = "X1", Min = 0, Max = 1, BaseValue = 0.5 },
                    new() { Name = "X2", Min = 0, Max = 1, BaseValue = 0.5 }
                },
                Objectives = new List<ExternalObjectiveSpec> { new() { Name = "Fitness", Direction = "Maximize" } },
                History = history2D
            };

            ExternalOptimizerResponse respFail = transport.Ask(reqFail, ctx2D, Path.Combine(dir, "req_fail.json"), Path.Combine(dir, "resp_fail.json"));
            Assert.StartsWith("active", respFail.Diagnostics["failure_gp"]);
            Assert.All(respFail.Candidates, c =>
            {
                Assert.True(c.PredictedViability.HasValue && c.PredictedViability.Value >= 0.0 && c.PredictedViability.Value <= 1.0);
                bool inCrashCorner = c.Parameters["X1"] > 0.80 && c.Parameters["X2"] > 0.80;
                Assert.False(inCrashCorner, $"Candidate ({c.Parameters["X1"]:F3}, {c.Parameters["X2"]:F3}) landed in structural crash corner.");
            });

            _output.WriteLine($"[PythonOpt] failure_gp={respFail.Diagnostics["failure_gp"]}, cands=" +
                string.Join(", ", respFail.Candidates.Select(c => $"({c.Parameters["X1"]:F2},{c.Parameters["X2"]:F2},viab={c.PredictedViability:F2})")));
        }

        private static ExternalObservation MakeObs2D(double x1, double x2, string status, string stage, string fClass, double? fitness)
            => new()
            {
                Iteration = 1,
                Variant = 1,
                Status = status,
                FailedStage = stage,
                FailureClass = fClass,
                Fitness = fitness,
                Parameters = new Dictionary<string, double> { ["X1"] = x1, ["X2"] = x2 },
                Objectives = fitness.HasValue ? new Dictionary<string, double> { ["Fitness"] = fitness.Value } : new Dictionary<string, double>()
            };
    }
}
