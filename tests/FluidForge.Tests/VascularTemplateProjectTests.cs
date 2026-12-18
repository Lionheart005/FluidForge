using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Projects.MyVascularProject;
using FluidForge.Projects.TwoTierRing;
using Xunit;
using Xunit.Abstractions;
using KV = FluidForge.Kernels.Vascular;

namespace FluidForge.Tests
{
    /// <summary>
    /// V.14 / K10: the vascular project template <c>_TemplateVascular3D</c> (box 1-to-6 = kernel reference
    /// domain) and the live vascular project <c>TwoTierRing</c> run through the vascular kernel consistently.
    /// </summary>
    public sealed class VascularTemplateProjectTests
    {
        private const string TemplateFolder = "_TemplateVascular3D";
        private readonly ITestOutputHelper _output;
        public VascularTemplateProjectTests(ITestOutputHelper output) => _output = output;

        internal static ProjectConfig LoadProject(string folder, IProjectDefinition definition)
        {
            string root = ProjectPaths.ResolveProjectsRoot()!;
            return JsonConfigLoader.Load(
                ProjectConfigDto.FromProjectConfig(definition.CreateDefaults()),
                Path.Combine(root, folder, ProjectPaths.ManifestFileName)).ToProjectConfig();
        }

        [Theory]
        [InlineData("project.json")]
        [InlineData("simulation.json")]
        [InlineData("solvers/openfoam.json")]
        [InlineData("MyVascularProjectProject.cs")]
        [InlineData("MyVascularProjectProblem.cs")]
        [InlineData("MyVascularProjectGeometryGenerator.cs")]
        [InlineData("MyVascularProjectGeometryConstraints.cs")]
        [InlineData("MyVascularProjectFitnessCalculator.cs")]
        [InlineData("README.md")]
        public void The_Vascular3D_Template_Is_Complete(string relativeName)
        {
            string root = ProjectPaths.ResolveProjectsRoot()!;
            Assert.True(File.Exists(Path.Combine(root, TemplateFolder, relativeName.Replace('/', Path.DirectorySeparatorChar))));
        }

        [Fact]
        public void The_Vascular3D_Template_Is_Commented_Isolated_And_Not_A_Project()
        {
            string templateDir = Path.Combine(ProjectPaths.ResolveProjectsRoot()!, TemplateFolder);
            foreach (string rel in new[] { "project.json", "simulation.json", "solvers/openfoam.json" })
            {
                string filePath = Path.Combine(templateDir, rel.Replace('/', Path.DirectorySeparatorChar));
                string text = File.ReadAllText(filePath);
                Assert.Contains("//", text);
                var obj = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
                string? schemaRel = obj!["$schema"]?.GetValue<string>();
                Assert.True(File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(filePath)!, schemaRel!))), $"{rel}: $schema target missing");
            }
            Assert.DoesNotContain(TemplateFolder, ProjectPaths.ListProjectNames(), StringComparer.OrdinalIgnoreCase);
            Assembly program = typeof(TwoTierRingProject).Assembly;
            Assert.NotEqual(program, typeof(MyVascularProjectProject).Assembly);
            Assert.DoesNotContain("MyVascularProject", ProjectRegistry.Discover(program).Names, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("TwoTierRing", ProjectRegistry.Discover(program).Names, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void Template_Reproduces_The_Kernel_Reference_Domain_Bit_Identically()
        {
            ProjectConfig tpl = LoadProject(TemplateFolder, new MyVascularProjectProject());
            var cases = new (string Name, KV.VascularProblemSpec Project, KV.VascularProblemSpec Fixture, IReadOnlyDictionary<string, float> Base, KV.VascularSynthesisOptions Options)[]
            {
                ("Box1to6", MyVascularProjectProblem.BuildSpec(tpl), VascularKernelTests.CreateBoxCoolingManifold1to6Spec(), tpl.BaseParameters, MyVascularProjectProblem.ToOptions(tpl.BaseParameters))
            };
            foreach (var c in cases)
            {
                Assert.Equal(VascularGalleryAtlas.ToOptions(c.Base.ToDictionary(kv => kv.Key, kv => kv.Value)), c.Options);
                KV.VascularNetwork a = KV.VascularEngine.Build(c.Project, c.Options);
                KV.VascularNetwork b = KV.VascularEngine.Build(c.Fixture, c.Options);
                Assert.True(a.Quality.IsFeasible, $"{c.Name}: Base design of the project must be feasible");
                Assert.Equal(b.PredictedPressureDropPa, a.PredictedPressureDropPa);
                Assert.Equal(b.PredictedFlowImbalanceCv, a.PredictedFlowImbalanceCv);
                Assert.Equal(b.Graph.Edges.Count, a.Graph.Edges.Count);
                for (int e = 0; e < a.Graph.Edges.Count; e++)
                    Assert.True(a.Graph.Edges[e].Points.SequenceEqual(b.Graph.Edges[e].Points), $"{c.Name}: edge {e} differs");
                _output.WriteLine($"{c.Name}: project == fixture, dP {a.PredictedPressureDropPa:0.0} Pa, Cv {a.PredictedFlowImbalanceCv:0.000}");
            }
        }

        [Fact]
        public void Gate_Margins_Become_PreSolve_Constraints_And_Missing_Metrics_Fail()
        {
            ProjectConfig tpl = LoadProject(TemplateFolder, new MyVascularProjectProject());
            KV.VascularNetwork net = KV.VascularEngine.Build(MyVascularProjectProblem.BuildSpec(tpl), MyVascularProjectProblem.ToOptions(tpl.BaseParameters));
            var record = new ModelRecord();
            foreach (KV.VascularGateResult g in net.Quality.Gates)
                record.PassiveParameters[MyVascularProjectGeometryGenerator.GateMetricName(g.Name)] = g.NormalizedMargin;
            var constraints = new MyVascularProjectGeometryConstraints().EvaluateGeometryConstraints(record, tpl);
            Assert.Equal(KV.VascularQualityEvaluator.HardGateNames.Count, constraints.Count);
            Assert.All(constraints, c => Assert.True(c.IsPreSolve && c.IsSatisfied, c.Name));
            record.PassiveParameters.Remove(MyVascularProjectGeometryGenerator.GateMetricName("SliverGap"));
            Assert.Contains(new MyVascularProjectGeometryConstraints().EvaluateGeometryConstraints(record, tpl), c => !c.IsSatisfied);
        }

        [Fact]
        public void PreBalancing_Mode_Is_Switchable_Per_Project_And_In_The_Kernel()
        {
            ProjectConfig tpl = LoadProject(TemplateFolder, new MyVascularProjectProject());
            Assert.True(MyVascularProjectProblem.ToOptions(tpl.BaseParameters, tpl).AdditivePreBalancing);
            var off = new ProjectConfig { OptimizationTargets = new Dictionary<string, float>(tpl.OptimizationTargets) { ["AdditivePreBalancing"] = 0f } };
            Assert.False(MyVascularProjectProblem.ToOptions(tpl.BaseParameters, off).AdditivePreBalancing);
            Assert.True(MyVascularProjectProblem.ToOptions(tpl.BaseParameters).AdditivePreBalancing);

            // Kernel: additive keeps the synthesis profile, rebuild replaces it by one ramp -> different terminal radii.
            var spec = VascularKernelTests.CreateBoxCoolingManifold1to6Spec();
            var graph = new KV.GeodesicBotTopologySynthesizer().Synthesize(spec, KV.VascularSynthesisOptions.Default, new KV.VascularGeodesicField(spec));
            var opts = KV.VascularSynthesisOptions.Default with { HydraulicBalanceGain = 0.55f };
            var additive = KV.VascularHydraulics1D.ApplyPreBalancing(graph, spec, opts);
            var rebuild = KV.VascularHydraulics1D.ApplyPreBalancing(graph, spec, opts with { AdditivePreBalancing = false });
            double maxDiff = 0;
            for (int e = 0; e < graph.Edges.Count; e++)
                for (int k = 0; k < additive.Edges[e].RadiiMm.Count; k++)
                    maxDiff = Math.Max(maxDiff, Math.Abs(additive.Edges[e].RadiiMm[k] - rebuild.Edges[e].RadiiMm[k]));
            Assert.True(maxDiff > 0.05, $"both modes must differ (max radius difference {maxDiff:F3} mm)");
            Assert.True(KV.VascularEngine.Build(spec, opts with { AdditivePreBalancing = false }).Quality.IsFeasible);
        }

        /// <summary>Opt-in (<c>RUN_VASCULAR_PROJECT_ATLAS=1</c>, <c>VASCULAR_PROJECT_ATLAS_N</c>): Halton feasibility atlas through
        /// the real project adapters and their own <c>project.json</c> bounds.</summary>
        [OptInFact("RUN_VASCULAR_PROJECT_ATLAS", "the project feasibility atlas")]
        [Trait("Category", "AtlasV5")]
        public void RunProjectAtlas()
        {
            int n = int.TryParse(Environment.GetEnvironmentVariable("VASCULAR_PROJECT_ATLAS_N"), out int nv) ? nv : 200;
            ProjectConfig tpl = LoadProject(TemplateFolder, new MyVascularProjectProject());
            ProjectConfig ring = LoadProject("TwoTierRing", new TwoTierRingProject());
            var projects = new (string Name, ProjectConfig Config, Func<ProjectConfig, KV.VascularProblemSpec> Spec, Func<IReadOnlyDictionary<string, float>, KV.VascularSynthesisOptions> Opt)[]
            {
                ("_TemplateVascular3D", tpl, MyVascularProjectProblem.BuildSpec, p => MyVascularProjectProblem.ToOptions(p, tpl)),
                ("TwoTierRing", ring, TwoTierRingProblem.BuildSpec, p => TwoTierRingProblem.ToOptions(p, ring))
            };
            foreach (var p in projects)
            {
                var axes = p.Config.ParameterBounds.Select(kv => (kv.Key, kv.Value.Min, kv.Value.Max, p.Config.BaseParameters[kv.Key])).ToArray();
                var samples = VascularGalleryAtlas.BuildSamples(axes, n).Where(s => s.Set == "Halton").ToList();
                KV.VascularProblemSpec spec = p.Spec(p.Config);
                var feasible = new bool[samples.Count]; var dp = new float[samples.Count]; var cv = new float[samples.Count];
                System.Threading.Tasks.Parallel.For(0, samples.Count, i =>
                {
                    KV.VascularNetwork net = KV.VascularEngine.Build(spec, p.Opt(samples[i].Params));
                    feasible[i] = net.Quality.IsFeasible; dp[i] = net.PredictedPressureDropPa; cv[i] = net.PredictedFlowImbalanceCv;
                });
                int ok = feasible.Count(f => f);
                int[] okIdx = Enumerable.Range(0, feasible.Length).Where(i => feasible[i]).ToArray();
                double meanDp = okIdx.Length > 0 ? okIdx.Average(i => dp[i]) : double.NaN, meanCv = okIdx.Length > 0 ? okIdx.Average(i => cv[i]) : double.NaN;
                _output.WriteLine($"PROJECT_ATLAS {p.Name}: N={samples.Count} feasible {100.0 * ok / Math.Max(1, samples.Count):0.00} % mean dP {meanDp:0} Pa mean Cv {meanCv:0.000}");
            }
        }
    }
}
