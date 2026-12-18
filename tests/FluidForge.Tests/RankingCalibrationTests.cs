using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Solvers.Su2;
using FluidForge.Solvers.OpenFoam;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Ranking calibration: cheapest mesh that reproduces the differences between designs of the fine preset.
    /// </summary>
    public class RankingCalibrationTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "rankcal_" + Guid.NewGuid().ToString("N"));

        public RankingCalibrationTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        private static readonly string[] Metrics = { "PressureDrop" };

        private static CalibrationProbeResult Probe(float value, float yPlus = 30f, float uncertainty = 0f, bool valid = true)
            => new(valid, valid ? null : "Solver failure",
                new Dictionary<string, float> { ["PressureDrop"] = value },
                new Dictionary<string, float> { ["PressureDrop"] = uncertainty },
                RankingCalibrationEvaluator.ClassifyRegime(yPlus), yPlus, 1000, 10);

        private static RankingVerdict Evaluate(
            float[] reference, float[] candidate, float maxAbs = 0.10f, float maxRank = 0.25f, float candidateYPlus = 30f, float uncertainty = 0f)
            => RankingCalibrationEvaluator.Evaluate(
                reference.Select(v => Probe(v, uncertainty: uncertainty)).ToList(),
                candidate.Select(v => Probe(v, candidateYPlus, uncertainty)).ToList(),
                Metrics, maxAbs, maxRank);

        // ---------------------------------------------------------------- evaluator

        [Fact]
        public void Constant_Offset_Within_The_Plausibility_Limit_Is_Accepted()
        {
            RankingVerdict v = Evaluate(new[] { 100f, 120f, 80f }, new[] { 107f, 127f, 87f });

            Assert.True(v.Accepted, string.Join("; ", v.Reasons));
            Assert.True(v.RankingChecked);
            Assert.Equal(0f, v.MaxRankingDeviation, 4);
        }

        [Fact]
        public void Design_Dependent_Error_Is_Rejected_Although_Every_Value_Is_Plausible()
        {
            // Every value is within 10 %, but the difference base -> probe 2 almost vanishes.
            RankingVerdict v = Evaluate(new[] { 100f, 108f, 92f }, new[] { 100f, 108f, 99.5f });

            Assert.False(v.Accepted);
            Assert.True(v.MaxAbsoluteDeviation < 0.10f);
            Assert.Contains(v.Reasons, r => r.Contains("difference", StringComparison.Ordinal));
        }

        [Fact]
        public void Reversed_Order_Is_Rejected()
        {
            RankingVerdict v = Evaluate(new[] { 100f, 108f, 92f }, new[] { 100f, 97f, 92f }, maxAbs: 0.2f);

            Assert.False(v.Accepted);
            Assert.Contains(v.Reasons, r => r.Contains("reversed", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(0.10f, false)]
        [InlineData(0.20f, true)]  // the limit is user-configurable
        public void Plausibility_Limit_Is_Configurable(float limit, bool accepted)
        {
            Assert.Equal(accepted, Evaluate(new[] { 100f, 120f, 80f }, new[] { 115f, 138f, 92f }, maxAbs: limit).Accepted);
        }

        [Theory]
        [InlineData(0.25f, false)]
        [InlineData(0.60f, true)]
        public void Ranking_Limit_Is_Configurable(float limit, bool accepted)
        {
            Assert.Equal(accepted, Evaluate(new[] { 100f, 105f, 95f }, new[] { 100f, 108f, 95f }, maxRank: limit).Accepted);
        }

        [Fact]
        public void Different_Wall_Regime_Is_Rejected()
        {
            RankingVerdict v = Evaluate(new[] { 100f, 120f, 80f }, new[] { 100f, 120f, 80f }, candidateYPlus: 8f);

            Assert.False(v.Accepted);
            Assert.Contains(v.Reasons, r => r.Contains("wall regime", StringComparison.Ordinal));
        }

        [Fact]
        public void Differences_Below_The_Noise_Are_Not_Ranked()
        {
            RankingVerdict v = Evaluate(new[] { 100f, 100.2f, 99.9f }, new[] { 100f, 99.8f, 100.1f }, uncertainty: 0.01f);

            Assert.True(v.Accepted, string.Join("; ", v.Reasons));
            Assert.False(v.RankingChecked);
        }

        [Fact]
        public void Failed_Probe_Rejects_The_Candidate()
        {
            RankingVerdict v = RankingCalibrationEvaluator.Evaluate(
                new[] { Probe(100f), Probe(120f) }, new[] { Probe(100f), Probe(0f, valid: false) }, Metrics, 0.1f, 0.25f);

            Assert.False(v.Accepted);
            Assert.Contains("Solver failure", v.Reasons[0]);
        }

        [Fact]
        public void Base_Only_Checks_Plausibility_But_Not_The_Ranking()
        {
            RankingVerdict v = Evaluate(new[] { 100f }, new[] { 104f });

            Assert.True(v.Accepted);
            Assert.False(v.RankingChecked);
        }

        [Theory]
        [InlineData(0f, WallRegime.Unknown)]
        [InlineData(1f, WallRegime.Resolved)]
        [InlineData(8f, WallRegime.Buffer)]
        [InlineData(30f, WallRegime.WallFunction)]
        public void Wall_Regime_Follows_The_Median_YPlus(float yPlus, WallRegime expected)
            => Assert.Equal(expected, RankingCalibrationEvaluator.ClassifyRegime(yPlus));

        // ---------------------------------------------------------------- probe designs

        [Fact]
        public void Probe_Designs_Stay_Inside_The_Bounds_And_Differ_In_Shape()
        {
            var baseParameters = new Dictionary<string, float> { ["A"] = 1f, ["B"] = 2f, ["Fixed"] = 5f };
            var bounds = new Dictionary<string, (float Min, float Max)> { ["A"] = (0f, 2f), ["B"] = (1f, 4f), ["Fixed"] = (5f, 5f) };

            var designs = CalibrationProbeDesigns.Build(baseParameters, bounds);

            Assert.Equal(3, designs.Count);
            Assert.Equal(baseParameters, designs[0]);
            Assert.True(designs[1]["A"] > 1f && designs[1]["B"] < 2f);
            Assert.True(designs[2]["A"] < 1f && designs[2]["B"] > 2f);
            Assert.All(designs, d => Assert.Equal(5f, d["Fixed"]));
            Assert.All(designs, d => Assert.InRange(d["A"], 0f, 2f));
        }

        // ---------------------------------------------------------------- orchestration

        private sealed class Case
        {
            public required ProjectContext Context { get; init; }
            public required SimulationContext Simulation { get; init; }
            public List<(float Factor, string Tag)> Candidates { get; } = new();
            public List<string> References { get; } = new();

            /// <summary>Value(design, factor); factor 0 = reference.</summary>
            public Func<float, float, float> Model { get; set; } = (p, f) => 100f * p + 2f * f;
            public Func<float, double> Seconds { get; set; } = f => f <= 0f ? 400 : 100 / (f * f);
            public string ReferenceKey { get; set; } = "key";
            public Func<float, float> Cells { get; set; } = f => f <= 0f ? 90000f : 10000f / (f * f);
            private double _last;

            /// <summary>Relative change of the reference on a mesh with the factor multiplier s.</summary>
            public Func<float, float, float> ReferenceScatter { get; set; } = (p, s) => 1f;

            private ModelRecord Record(Dictionary<string, float> parameters, float factor, float scale = 1f)
            {
                _last = Seconds(factor);
                var r = new ModelRecord { Fitness = -Model(parameters["P"], factor) * scale };
                r.PassiveParameters["PressureDrop"] = Model(parameters["P"], factor) * scale;
                r.PassiveParameters["MeshCells"] = Cells(factor);
                r.PassiveParameters["YPlus_Med"] = 30f;
                r.PassiveParameters["OpenFoam_Converged"] = 1f;
                return r;
            }

            public (CalibrationDecision Decision, string Path) Run() => RankingCalibration.Run(
                Context, Simulation,
                new RankingCalibrationSetup(
                    (p, f, t) => { Candidates.Add((f, t)); return Record(p, f); },
                    (p, s, t) =>
                    {
                        References.Add(t);
                        ModelRecord r = Record(p, 0f, ReferenceScatter(p["P"], s));
                        r.PassiveParameters["MeshCells"] = Cells(0f) / (s * s);
                        return r;
                    },
                    "Internal3D:Turbulent:StandardFine", 1f, ReferenceKey, () => _last, () => _last),
                Metrics, 150f);
        }

        private Case CreateCase(Action<MeshCalibrationConfig>? configure = null)
        {
            SimulationConfig sim = SimulationConfig.CreateDefault();
            sim.Preset = "Internal3D:Turbulent:Medium";
            sim.MeshCalibration.MeshNoiseRuns = 0;
            configure?.Invoke(sim.MeshCalibration);
            var project = new ProjectConfig { ProjectName = "T" };
            project.BaseParameters["P"] = 1f;
            project.ParameterBounds["P"] = (0.5f, 1.5f);
            return new Case
            {
                Context = new ProjectContext("T", null, null, sim, project),
                Simulation = new SimulationContext(sim, project, _dir)
            };
        }

        [Fact]
        public void Coarsens_Until_The_First_Rejection_And_Picks_The_Cheapest_Accepted_Mesh()
        {
            Case c = CreateCase();
            // Up to factor 2 a small constant offset; at 2.83 the design difference collapses.
            c.Model = (p, f) => f > 2.5f ? 100f : 100f * p + 2f * f;

            (CalibrationDecision decision, string path) = c.Run();

            Assert.True(decision.Success, decision.SummaryMessage);
            Assert.Equal(2.0f, decision.SelectedStage!.Factor, 2);
            Assert.Equal(new[] { 1.0f, 1.41f, 2.0f, 2.83f }, c.Candidates.Select(x => x.Factor).Distinct());
            Assert.Equal(3, c.References.Count);
            Assert.True(File.Exists(Path.Combine(_dir, path, "ranking.json")));
            Assert.Contains("faster", decision.SummaryMessage);
        }

        [Fact]
        public void Tags_Do_Not_Trigger_The_Su2_Control_Run_Profile()
        {
            Case c = CreateCase();
            c.Run();

            Assert.All(c.Candidates, x => Assert.False(Su2ResultArchiver.IsControlRunTag(x.Tag), x.Tag));
            Assert.All(c.References, t => Assert.False(Su2ResultArchiver.IsControlRunTag(t), t));
            Assert.False(Su2ResultArchiver.IsControlRunTag(ChampionFineVerifier.PresetVerificationTagPrefix + "1_Gen1_Var1"));
        }

        [Fact]
        public void Stops_When_The_Mesh_Does_Not_Get_Coarser_Any_More()
        {
            Case c = CreateCase();
            c.Cells = f => f <= 1.5f ? 10000f / (f * f) : 10000f / (1.41f * 1.41f); // limit reached at 1.41

            (CalibrationDecision decision, _) = c.Run();

            Assert.True(decision.Success);
            Assert.Equal(1.41f, decision.SelectedStage!.Factor, 2);
            Assert.DoesNotContain(c.Candidates, x => x.Factor > 2.5f);
        }

        [Theory]
        [InlineData(13.4f, 17.1f, true)]   // same boundary layer treatment, only the class edge lies in between
        [InlineData(8f, 30f, false)]
        public void Regime_Edge_Alone_Does_Not_Reject(float candidateYPlus, float referenceYPlus, bool accepted)
        {
            RankingVerdict v = RankingCalibrationEvaluator.Evaluate(
                new[] { Probe(100f, referenceYPlus) }, new[] { Probe(100f, candidateYPlus) }, Metrics, 0.1f, 0.25f);
            Assert.Equal(accepted, v.Accepted);
        }

        [Theory]
        [InlineData(0, 1, false)]   // scatter unknown: the candidate seems to miss the design differences
        [InlineData(1, 2, true)]    // scatter measured: the same deviation is within what the reference itself cannot resolve
        public void Measured_Reference_Scatter_Is_Not_Held_Against_A_Candidate(int noiseRuns, int runsPerDesign, bool accepted)
        {
            Case c = CreateCase(m => m.MeshNoiseRuns = noiseRuns);
            c.Model = (p, f) => f <= 0f ? 100f + 20f * (p - 1f) : 100f + 20f * (p - 1f) + (p > 1f ? -2.5f : 0f);
            c.ReferenceScatter = (p, s) => s == 1f ? 1f : p > 1f ? 0.95f : 1f;

            (CalibrationDecision decision, _) = c.Run();

            Assert.Equal(accepted, decision.Success);
            Assert.Equal(3 * runsPerDesign, c.References.Count);
            if (accepted) Assert.Contains("not resolved", decision.SummaryMessage);
        }

        [Fact]
        public void Unchanged_Mesh_Is_Not_Reported_As_Zero_Scatter()
        {
            Case c = CreateCase(m => m.MeshNoiseRuns = 1);
            c.Cells = f => f <= 0f ? 90000f : 10000f;
            (CalibrationDecision decision, _) = c.Run();
            Assert.Contains("not measured", decision.SummaryMessage);
        }

        [Fact]
        public void A_Noisy_Candidate_Does_Not_Pass_More_Easily()
        {
            var reference = new[] { Probe(100f), Probe(108f), Probe(92f) };
            var candidate = new[] { Probe(100f, uncertainty: 0.2f), Probe(108f, uncertainty: 0.2f), Probe(99.5f, uncertainty: 0.2f) };

            Assert.False(RankingCalibrationEvaluator.Evaluate(reference, candidate, Metrics, 0.1f, 0.25f).Accepted);
        }

        [Fact]
        public void Refines_When_The_Start_Mesh_Is_Rejected()
        {
            Case c = CreateCase();
            c.Model = (p, f) => 100f * p + (f > 0.8f ? 40f : 2f);

            (CalibrationDecision decision, _) = c.Run();

            Assert.True(decision.Success, decision.SummaryMessage);
            Assert.Equal(0.71f, decision.SelectedStage!.Factor, 2);
        }

        [Fact]
        public void Reports_A_Fallback_When_Nothing_Reproduces_The_Reference()
        {
            Case c = CreateCase();
            c.Model = (p, f) => f <= 0f ? 100f * p : 100f;

            (CalibrationDecision decision, _) = c.Run();

            Assert.False(decision.Success);
            Assert.NotNull(decision.FallbackStage);
            Assert.Contains("MaxRankingDeviation", decision.SummaryMessage);
        }

        [Fact]
        public void Base_Only_Runs_One_Design_Per_Mesh()
        {
            Case c = CreateCase(m => m.Probes = "BaseOnly");

            (CalibrationDecision decision, _) = c.Run();

            Assert.True(decision.Success);
            Assert.Single(c.References);
            Assert.Equal(c.Candidates.Count, c.Candidates.Select(x => x.Factor).Distinct().Count());
            Assert.Contains("ranking not checked", decision.SummaryMessage);
        }

        [Fact]
        public void Reference_Is_Reused_For_The_Same_Settings_Only()
        {
            CreateCase().Run();

            Case same = CreateCase();
            Assert.True(same.Run().Decision.Success);
            Assert.Empty(same.References);

            Case changed = CreateCase();
            changed.ReferenceKey = "other";
            changed.Run();
            Assert.Equal(3, changed.References.Count);
        }

        [Fact]
        public void Failed_Reference_Aborts_With_A_Clear_Message()
        {
            Case c = CreateCase();
            c.Model = (p, f) => f <= 0f ? float.NaN : 100f;

            var ex = Assert.Throws<InvalidOperationException>(() => c.Run());
            Assert.Contains("Reference run", ex.Message);
        }

        // ---------------------------------------------------------------- configuration and fine preset

        [Theory]
        [InlineData("MeshNoiseRuns", "3")]
        [InlineData("Criterion", "Foo")]
        [InlineData("Probes", "Two")]
        [InlineData("MaxAbsoluteDeviation", "0")]
        [InlineData("MaxRankingDeviation", "-1")]
        public void Invalid_Settings_Are_Rejected_At_Startup(string key, string value)
        {
            SimulationConfig sim = SimulationConfig.CreateDefault();
            switch (key)
            {
                case "Criterion": sim.MeshCalibration.Criterion = value; break;
                case "MeshNoiseRuns": sim.MeshCalibration.MeshNoiseRuns = int.Parse(value); break;
                case "Probes": sim.MeshCalibration.Probes = value; break;
                case "MaxAbsoluteDeviation": sim.MeshCalibration.MaxAbsoluteDeviation = float.Parse(value); break;
                default: sim.MeshCalibration.MaxRankingDeviation = float.Parse(value); break;
            }

            var ex = Assert.Throws<InvalidOperationException>(() => MeshCalibration.ValidateConfig(sim, null, "T"));
            Assert.Contains(key, ex.Message);
        }

        [Theory]
        [InlineData("Internal3D:Turbulent:Medium", "Internal3D:Turbulent:StandardFine")]
        [InlineData("External3D:Turbulent:FastAndDirty", "External3D:Turbulent:StandardFine")]
        [InlineData("External2D", "External2D:Turbulent:StandardFine")]
        [InlineData("Internal3D:Medium", "Internal3D:Turbulent:StandardFine")]
        [InlineData("Custom", null)]
        [InlineData("", null)]
        public void Fine_Preset_Follows_The_Domain(string preset, string? expected)
            => Assert.Equal(expected, FineReference.ResolvePresetName(preset));

        [Fact]
        public void Preset_Override_Loads_The_Fine_Numerics_And_Keeps_Project_Overrides()
        {
            IProjectDefinition definition = ProjectRegistry.Discover(typeof(Program).Assembly).Resolve("TwoTierRing");
            ProjectContext production = OptimizeCommand.LoadConfiguration(definition, null);
            ProjectContext fine = OptimizeCommand.LoadConfiguration(definition, null, "Internal3D:Turbulent:StandardFine");

            Assert.Equal("Internal3D:Turbulent:StandardFine", fine.Simulation.Preset);
            OpenFoamOptions a = production.LoadSolverOptions<OpenFoamOptions>("openfoam");
            OpenFoamOptions b = fine.LoadSolverOptions<OpenFoamOptions>("openfoam");
            Assert.True(b.SecondOrderTurbulence);
            Assert.Equal(a.InletVolumetricFlowRate, b.InletVolumetricFlowRate); // physics comes from the project
            Assert.Equal(a.TargetYPlus, b.TargetYPlus);                          // explicit project override wins in both
        }

        [Fact]
        public void Fine_Reference_Is_Created_From_A_Loaded_Project()
        {
            IProjectDefinition definition = ProjectRegistry.Discover(typeof(Program).Assembly).Resolve("TwoTierRing");
            ProjectContext production = OptimizeCommand.LoadConfiguration(definition, null);
            IFitnessCalculator fitness = definition.CreateFitness(production);

            FineReference? reference = FineReference.TryCreate(
                definition, production, new SimulationContext(production.Simulation, production.Project, _dir), fitness,
                new ChampionValidator(fitness, new Random(1), production.Project.ParameterBounds),
                OptimizationAlgorithmFactory.Create(production.Simulation.OptimizationAlgorithm, fitness, new Random(1)), null);

            Assert.NotNull(reference);
            Assert.Equal("Internal3D:Turbulent:StandardFine", reference!.PresetName);
            Assert.Equal(1.0f, reference.MeshFactor, 3);
            Assert.Equal(reference.Fingerprint(), reference.Fingerprint());
            Assert.Null(reference.LastDurationSeconds);
        }

        [Theory]
        [InlineData(true, 0.10f)]
        [InlineData(false, 0.05f)]
        public void Verification_Against_The_Fine_Preset_Allows_The_Calibrated_Offset(bool finePreset, float expected)
        {
            SimulationConfig sim = SimulationConfig.CreateDefault();
            FineVerification? fine = finePreset ? new FineVerification("x", 1f, (_, _, _, _) => new ModelRecord()) : null;
            Assert.Equal(expected, ChampionFineVerifier.VerificationTolerance(sim, fine), 3);
        }
    }
}
