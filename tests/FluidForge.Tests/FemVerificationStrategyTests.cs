using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5-FEM.3A: verification strategy (single production mesh in optimization loops, h + h/1.5 for standalone runs
    /// and ChampionVerification) and the hardware limit MaxElements outside the physics presets.
    /// </summary>
    public sealed class FemVerificationStrategyTests : IDisposable
    {
        private const string StandardFine = "Fem:StaticLinear:StandardFine";
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fem_verif_strategy_" + Guid.NewGuid().ToString("N"));

        public FemVerificationStrategyTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        // ---------------- 1. No physics preset carries a hardware limit ----------------

        [Fact]
        public void No_Physics_Preset_Contains_MaxElements()
        {
            foreach (PresetDefinition preset in SimulationPresets.All)
            {
                foreach (var (file, overrides) in preset.SolverOverrides)
                    Assert.False(overrides.ContainsKey("MaxElements"), $"Preset '{preset.Name}' ({file}) still sets MaxElements.");
                Assert.False(preset.SimulationOverrides?.ContainsKey("MaxElements") == true, $"Preset '{preset.Name}' sets MaxElements.");
            }
        }

        [Fact]
        public void StandardFine_Fem_Preset_Verifies_The_Top3_Champions()
        {
            // WP 7.5-FEM.3C: the former name resolves to the canonical Fem:Structural:StandardFine preset
            PresetDefinition preset = SimulationPresets.All.Single(p => p.FormerName == StandardFine);
            Assert.Same(preset, SimulationPresets.Resolve(StandardFine));
            JsonObject verification = preset.SimulationOverrides!["ChampionVerification"]!.AsObject();
            Assert.Equal("FinalTopN", verification["Mode"]!.GetValue<string>());
            Assert.Equal(3, verification["TopN"]!.GetValue<int>());
            Assert.Equal(1, verification["RefinementSteps"]!.GetValue<int>());
            Assert.True(preset.SolverOverrides["solvers/fem.json"]["MeshConvergenceCheck"]!.GetValue<bool>());
        }

        // ---------------- 2. MaxElements derived from MaxRamGb; legacy override stays valid ----------------

        [Theory]
        [InlineData(8.0, 1_000_000)]
        [InlineData(16.0, 2_000_000)]
        [InlineData(0.5, 100_000)]      // clamped to the lower bound
        [InlineData(1000.0, 20_000_000)] // clamped to the upper bound
        public void Effective_MaxElements_Is_Derived_Deterministically_From_MaxRamGb(double ramGb, int expected)
        {
            var (limit, source) = FemOptions.ResolveMaxElements(null, ramGb);
            Assert.Equal(expected, limit);
            Assert.Contains("MaxRamGb", source);
            Assert.Equal(limit, FemOptions.ResolveMaxElements(null, ramGb).MaxElements); // deterministic
        }

        [Fact]
        public void Effective_MaxElements_Defaults_Without_MaxRamGb_And_Honours_The_Legacy_Override()
        {
            Assert.Null(new FemOptions().MaxElements);
            Assert.Equal(FemOptions.DefaultMaxElements, FemOptions.ResolveMaxElements(null, null).MaxElements);
            Assert.Equal(2_000_000, FemOptions.DefaultMaxElements);
            var (explicitLimit, source) = FemOptions.ResolveMaxElements(300_000, 64.0);
            Assert.Equal(300_000, explicitLimit);
            Assert.Contains("deprecated", source);
        }

        [Fact]
        public void Legacy_MaxElements_In_FemJson_Is_Valid_With_A_Deprecation_Warning()
        {
            FemOptions legacy = JsonSerializer.Deserialize<FemOptions>("{ \"MaxElements\": 500000, \"Material\": { \"Preset\": \"PA12_SLS\" } }")!;
            Assert.Equal(500_000, legacy.MaxElements);
            IReadOnlyList<string> warnings = legacy.Validate(); // no exception
            Assert.Contains(warnings, w => w.Contains("MaxElements", StringComparison.Ordinal) && w.Contains("deprecated", StringComparison.Ordinal));
            var modern = new FemOptions { Material = new FemMaterialOptions { Preset = "PA12_SLS" } };
            Assert.DoesNotContain(modern.Validate(), w => w.Contains("MaxElements", StringComparison.Ordinal));
        }

        [Fact]
        public void Legacy_MaxElements_Is_No_Preset_Override_And_Not_Fingerprinted()
        {
            Assert.DoesNotContain("MaxElements", WorkflowValidator.PresetOwnedKeys["solvers/fem.json"]);
            Assert.Contains("MaxElements", ConfigFingerprint.ExcludedSolverKeys);

            var sim = SimulationConfig.CreateDefault();
            sim.Preset = StandardFine;
            var context = new ProjectContext("LegacyFem", null, null, sim, new ProjectConfig());
            var report = new ConfigLoadReport();
            report.Origins["MaxElements"] = "src/projects/LegacyFem/solvers/fem.json";
            context.Loaded.Add(new LoadedConfiguration("solvers/fem.json", new FemOptions { MaxElements = 500_000 }, report));

            List<PresetOverrideSummary> overrides = WorkflowValidator.CollectPresetOverrides(context);
            Assert.DoesNotContain(overrides, o => o.Key == "MaxElements");
            Assert.True(ResultGrading.ForConfiguration(sim, null, overrides).IsFinal);
        }

        [Fact]
        public void Mesher_Resolves_The_Budget_From_MaxRamGb_Of_The_Request()
        {
            var sim = SimulationConfig.CreateDefault();
            sim.MaxRamGb = 4f;
            var (mesher, meta) = MeshCube(new FemOptions { TargetElementSizeMm = 5 }, CubeGmsh(), sim, defer: false);
            Assert.Equal(500_000, mesher.EffectiveMaxElements);
            Assert.Equal(500_000, meta.MaxElements);
            Assert.Contains("MaxRamGb", meta.MaxElementsSource);
        }

        // ---------------- 3. Loop = single mesh; standalone + ChampionVerification = h + h/1.5 ----------------

        [Fact]
        public void Loop_Evaluation_Builds_Only_The_Production_Mesh()
        {
            var gmsh = CubeGmsh();
            var (mesher, meta) = MeshCube(new FemOptions { TargetElementSizeMm = 5, MeshConvergenceCheck = true }, gmsh, null, defer: true);
            Assert.Single(gmsh.RequestedSizes);
            Assert.Null(meta.ConvergenceMeshInp);
            Assert.True(meta.ConvergenceDeferred);
            Assert.Equal(1f, mesher.LastMeshMetrics[ResultGrading.MeshConvergenceDeferredMetric]);
            Assert.Equal(0f, mesher.LastMeshMetrics["Fem_BudgetCapped"]);
        }

        [Fact]
        public void Standalone_And_Verification_Runs_Build_The_Full_H_And_H15_Pair()
        {
            var gmsh = CubeGmsh();
            var (mesher, meta) = MeshCube(new FemOptions { TargetElementSizeMm = 5, MeshConvergenceCheck = true }, gmsh, null, defer: false);
            Assert.Equal(2, gmsh.RequestedSizes.Count);
            Assert.Equal(gmsh.RequestedSizes[0] / 1.5, gmsh.RequestedSizes[1], 6);
            Assert.NotNull(meta.ConvergenceMeshInp);
            Assert.False(meta.ConvergenceDeferred);
            Assert.False(mesher.LastMeshMetrics.ContainsKey(ResultGrading.MeshConvergenceDeferredMetric));
        }

        [Fact]
        public void Deferral_Is_A_NoOp_Without_A_Requested_Convergence_Check()
        {
            var gmsh = CubeGmsh();
            var (_, meta) = MeshCube(new FemOptions { TargetElementSizeMm = 5, MeshConvergenceCheck = false }, gmsh, null, defer: true);
            Assert.Single(gmsh.RequestedSizes);
            Assert.False(meta.ConvergenceDeferred);
        }

        [Fact]
        public void Context_Flag_Is_Active_Only_For_Loop_Evaluations()
        {
            var context = new SimulationContext(SimulationConfig.CreateDefault(), new ProjectConfig(), _dir);
            Assert.False(context.DeferFemConvergenceToVerification); // standalone (--run-once, --verify-fem) default
            Assert.False(context.IsOptimizationLoopEvaluation);

            context.DeferFemConvergenceToVerification = true;
            Assert.True(context.IsOptimizationLoopEvaluation);
            context.CurrentFidelityLevel = FidelityLevels.Verification;
            Assert.False(context.IsOptimizationLoopEvaluation); // ChampionVerification / reference runs keep the full check
        }

        [Fact]
        public void Policy_Defers_Only_For_StandardFine_Fem_With_Champion_Verification()
        {
            var sim = SimulationConfig.CreateDefault();
            sim.Preset = StandardFine;
            sim.ChampionVerification.Mode = "FinalTopN";
            Assert.True(FemVerificationPolicy.DefersMeshConvergence(sim, null));

            sim.ChampionVerification.Mode = "Off"; // no verification -> every candidate keeps h + h/1.5
            Assert.False(FemVerificationPolicy.DefersMeshConvergence(sim, null));

            sim.ChampionVerification.Mode = "FinalTopN";
            sim.Preset = "Fem:StaticLinear:Medium";
            Assert.False(FemVerificationPolicy.DefersMeshConvergence(sim, null));

            sim.Preset = "Internal3D:Turbulent:StandardFine"; // CFD stays untouched
            Assert.False(FemVerificationPolicy.DefersMeshConvergence(sim, null));
        }

        [Fact]
        public void Champion_Verification_Runs_At_The_Production_Factor_When_The_Loop_Deferred()
        {
            var sim = SimulationConfig.CreateDefault();
            sim.ChampionVerification.RefinementSteps = 1;
            var context = new SimulationContext(sim, new ProjectConfig(), _dir) { EffectiveMeshRefinementFactor = 1.0f };
            Assert.Equal(1.0f / MathF.Sqrt(2f), ChampionFineVerifier.ResolveFineFactor(context, null), 5); // CFD / legacy behaviour

            context.DeferFemConvergenceToVerification = true;
            Assert.Equal(1.0f, ChampionFineVerifier.ResolveFineFactor(context, null)); // no extra MeshFactor on StandardFine
        }

        [Fact]
        public void Loop_Candidate_Is_Exploration_And_A_Verified_Converged_Champion_Is_Final()
        {
            ResultGradeReport config = new(ResultGrading.Final, Array.Empty<string>());
            var loop = new ModelRecord { FidelityLevel = FidelityLevels.High };
            loop.PassiveParameters["Fem_MaxVonMisesMPa"] = 100f;
            loop.PassiveParameters[ResultGrading.MeshConvergenceDeferredMetric] = 1f;
            ResultGradeReport loopGrade = ResultGrading.ForResult(config, loop.PassiveParameters, true, true, loop.FidelityLevel);
            Assert.Equal(ResultGrading.Exploration, loopGrade.Grade);
            Assert.Contains(loopGrade.Reasons, r => r.Contains("deferred to ChampionVerification", StringComparison.Ordinal));
            Assert.False(loop.PassiveParameters.ContainsKey("Fem_MeshConverged"));

            var verified = new ModelRecord { FidelityLevel = FidelityLevels.Verification };
            verified.PassiveParameters["Fem_MeshConverged"] = 1f;
            verified.PassiveParameters["Fem_MeshDeltaCompliance"] = 0.004f;
            verified.PassiveParameters["Fem_StressSingularityDetected"] = 0f;
            Assert.Equal(ResultGrading.Final, ResultGrading.ForResult(config, verified.PassiveParameters, true, true, verified.FidelityLevel).Grade);

            ChampionFineVerifier.PromoteFemConvergence(loop, verified);
            Assert.False(loop.PassiveParameters.ContainsKey(ResultGrading.MeshConvergenceDeferredMetric));
            Assert.Equal(1f, loop.PassiveParameters["Fem_MeshConverged"]);
            Assert.Equal(1f, loop.PassiveParameters["FemConvergenceVerified"]);
            Assert.Equal(ResultGrading.Final, ResultGrading.ForResult(config, loop.PassiveParameters, true, true, loop.FidelityLevel).Grade);
        }

        [Fact]
        public void Verified_Champion_With_Failed_Convergence_Is_Exploration()
        {
            ResultGradeReport config = new(ResultGrading.Final, Array.Empty<string>());
            var loop = new ModelRecord();
            loop.PassiveParameters[ResultGrading.MeshConvergenceDeferredMetric] = 1f;
            var verified = new ModelRecord { FidelityLevel = FidelityLevels.Verification };
            verified.PassiveParameters["Fem_MeshConverged"] = 0f;

            ChampionFineVerifier.PromoteFemConvergence(loop, verified);
            Assert.Equal(ResultGrading.Exploration, ResultGrading.ForResult(config, loop.PassiveParameters, true, true).Grade);

            // A failed verification run verifies nothing: the deferred marker stays, grade stays Exploration.
            var loop2 = new ModelRecord();
            loop2.PassiveParameters[ResultGrading.MeshConvergenceDeferredMetric] = 1f;
            ChampionFineVerifier.PromoteFemConvergence(loop2, new ModelRecord { SimulationFailed = true });
            Assert.Equal(1f, loop2.PassiveParameters[ResultGrading.MeshConvergenceDeferredMetric]);
            Assert.Equal(0f, loop2.PassiveParameters["FemConvergenceVerified"]);
            Assert.Equal(ResultGrading.Exploration, ResultGrading.ForResult(config, loop2.PassiveParameters, true, true).Grade);
        }

        [Fact]
        public void Promotion_Is_A_NoOp_For_Cfd_Records()
        {
            var cfd = new ModelRecord();
            cfd.PassiveParameters["Drag"] = 1.5f;
            ChampionFineVerifier.PromoteFemConvergence(cfd, new ModelRecord());
            Assert.Single(cfd.PassiveParameters);
        }

        // ---------------- helpers ----------------

        private sealed class CountingGmsh : IFemCommandRunner
        {
            private readonly Func<double, int> _count;

            public CountingGmsh(Func<double, int> count) => _count = count;

            public List<double> RequestedSizes { get; } = new();

            public FemCommandResult Run(string executable, string arguments, string workingDirectory,
                IReadOnlyDictionary<string, string>? environmentVariables = null, int timeoutSeconds = 600)
            {
                string geo = File.ReadAllText(Path.Combine(workingDirectory, arguments.Split('"')[1]));
                double h = double.Parse(
                    Regex.Match(geo, @"Mesh\.CharacteristicLengthMax = ([^;]+);").Groups[1].Value, CultureInfo.InvariantCulture);
                RequestedSizes.Add(h);
                int n = _count(h);
                var msh = new StringBuilder("$Nodes\n4\n1 0 0 0\n2 10 0 0\n3 0 10 0\n4 0 0 10\n$EndNodes\n$Elements\n").Append(n).Append('\n');
                for (int i = 1; i <= n; i++) msh.Append(i).Append(" 4 2 1 1 1 2 3 4\n");
                File.WriteAllText(Path.Combine(workingDirectory, "mesh.msh"), msh.Append("$EndElements\n").ToString());
                return new FemCommandResult(0, "ok", "", false, TimeSpan.Zero);
            }
        }

        private static CountingGmsh CubeGmsh() => new(h => (int)Math.Round(10_000.0 / (h * h * h)));

        private (GmshFemMesher Mesher, FemMeshMeta Meta) MeshCube(FemOptions options, IFemCommandRunner runner, SimulationConfig? sim, bool defer)
        {
            string stl = Path.Combine(_dir, "cube.stl");
            StlWriter.WriteBinary(stl, BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10));
            options.ElementOrder = 1;
            var mesher = new GmshFemMesher(options, runner);
            string inp = mesher.GenerateMesh(new MeshRequest(
                stl, 1, 1, sim ?? SimulationConfig.CreateDefault(), 1.0f, _dir, DeferMeshConvergenceCheck: defer));
            string metaJson = File.ReadAllText(Path.Combine(Path.GetDirectoryName(inp)!, "mesh_meta.json"));
            return (mesher, JsonSerializer.Deserialize<FemMeshMeta>(metaJson)!);
        }
    }
}
