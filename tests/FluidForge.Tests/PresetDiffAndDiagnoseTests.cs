using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>Phase 6 (6A.2): <c>preset-diff.json</c>, <c>diagnose.json</c> and <c>--diagnose</c>. Solver-free.</summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class PresetDiffAndDiagnoseTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_diag_" + Guid.NewGuid().ToString("N"));

        public PresetDiffAndDiagnoseTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private string CopyProject(string name)
        {
            // Test-only fixture project (K11 criterion 7): public examples may change without breaking these tests.
            string source = Path.Combine(ProjectPaths.ResolveRepositoryRoot()!, "tests", "FluidForge.Tests", "Fixtures", name);
            string target = Path.Combine(_root, "projects", name);
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(source, file);
                if (rel.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj")) continue;
                string dest = Path.Combine(target, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
            return target;
        }

        private ProjectContext Load(string name)
        {
            IProjectDefinition definition = ProjectRegistry.FromDefinitions(new IProjectDefinition[] { new FluidForge.Tests.Fixtures.SpecFixture.SpecFixtureProject() }).Resolve(name);
            ProjectContext context = OptimizeCommand.LoadConfiguration(definition, Path.Combine(_root, "projects"));
            definition.CreateStages(context);
            return context;
        }

        private const string Fixture = FluidForge.Tests.Fixtures.SpecFixture.SpecFixtureProject.ProjectName;

        [Fact]
        public void Preset_Diff_Lists_Preset_Keys_And_Highlights_Overrides_With_Effective_Values()
        {
            CopyProject(Fixture);
            JsonObject diff = PresetDiffWriter.Build(Load(Fixture));

            JsonArray entries = (JsonArray)diff["Entries"]!;
            Assert.True(entries.Count > 5, "every key the preset sets is listed, not only overrides");
            Assert.Equal(0, diff["Summary"]!["Overridden"]!.GetValue<int>());
            Assert.Contains(entries, e => e!["Status"]!.GetValue<string>() == PresetDiffWriter.StatusPreset);
            JsonNode? stl = entries.FirstOrDefault(e => e!["Key"]!.GetValue<string>() == "UseStlSmoothing" && e["Section"]!.GetValue<string>() == "simulation.json");
            Assert.NotNull(stl);
            // The fixture repeats the preset value: not an override.
            Assert.Equal(PresetDiffWriter.StatusPreset, stl!["Status"]!.GetValue<string>());
            Assert.Equal("false", stl["EffectiveValue"]!.GetValue<string>());
            Assert.False((bool)diff["HasLock"]!);
            Assert.Null(stl["AllowedByBrief"]);
            Assert.Equal("Internal3D:Turbulent:StandardFine", diff["Presets"]![0]!["Preset"]!.GetValue<string>());
        }

        [Fact]
        public void Quality_Gate_Override_Is_Flagged_And_Brief_Approval_Is_Recorded()
        {
            string dir = CopyProject(Fixture);
            string of = Path.Combine(dir, "solvers", "openfoam.json");
            File.WriteAllText(of, File.ReadAllText(of).Replace("\"ExportVtk\": true,", "\"ExportVtk\": true, \"MaxMassBalanceErrorPercent\": 5.0,"));
            Directory.CreateDirectory(ControlRoomPaths.DirectoryFor(dir));
            File.WriteAllText(ControlRoomPaths.LockPath(dir), ControlRoomFiles.Serialize(new ConstraintsLock
            {
                Project = Fixture,
                AllowedDeviations = { new AllowedDeviation { Section = "simulation.json", Key = "UseStlSmoothing", Reason = "smoothing distorts the 0.5 mm outlets" } }
            }));

            JsonObject diff = PresetDiffWriter.Build(Load(Fixture));
            JsonArray entries = (JsonArray)diff["Entries"]!;
            JsonNode gate = entries.First(e => e!["Key"]!.GetValue<string>().EndsWith("MaxMassBalanceErrorPercent", StringComparison.Ordinal))!;
            Assert.Equal(PresetDiffWriter.StatusOverridden, gate["Status"]!.GetValue<string>());
            Assert.True(gate["QualityGate"]!.GetValue<bool>());
            Assert.False(gate["AllowedByBrief"]!.GetValue<bool>());
            Assert.Null(entries.First(e => e!["Key"]!.GetValue<string>() == "UseStlSmoothing")!["AllowedByBrief"]); // not an override
            Assert.Equal(1, diff["Summary"]!["NotAllowedByBrief"]!.GetValue<int>());
            Assert.True(diff["Summary"]!["QualityGateOverrides"]!.GetValue<int>() >= 1);
        }

        [Fact]
        public void Effective_Config_Writer_Also_Writes_Preset_Diff()
        {
            CopyProject(Fixture);
            string work = Path.Combine(_root, "work");
            EffectiveConfigWriter.Write(work, Load(Fixture));
            Assert.True(File.Exists(Path.Combine(work, PresetDiffWriter.FileName)));
        }

        private static ModelRecord R(int iter, int var, float fitness, EvaluationFailureStage stage = EvaluationFailureStage.None,
            string reason = "", float length = 100f, float margin = 1f)
        {
            var r = new ModelRecord { Iteration = iter, Variant = var, Fitness = fitness, FailedStage = stage, FailureReason = reason };
            r.SimulationFailed = stage is EvaluationFailureStage.Mesh or EvaluationFailureStage.Solver or EvaluationFailureStage.StageGate;
            r.ActiveParameters["Length"] = length;
            r.Constraints.Add(new ConstraintEvaluation("Stress", 100f, 160f, margin >= 0, margin));
            r.Feasible = !r.SimulationFailed && margin >= 0 && stage == EvaluationFailureStage.None;
            return r;
        }

        [Fact]
        public void Diagnose_Counts_Failures_Tightest_Constraints_And_Boundary_Hits()
        {
            var records = new List<ModelRecord>
            {
                R(1, 1, 1.0f, length: 199.5f, margin: 2f),
                R(1, 2, 0.0001f, EvaluationFailureStage.Mesh, "LayerCoverage"),
                R(1, 3, 0.0001f, EvaluationFailureStage.StageGate, "MassBalance"),
                R(2, 1, 2.0f, length: 200f, margin: 0.5f),
                R(2, 2, 0.5f, EvaluationFailureStage.PostConstraint, margin: -3f),
            };
            JsonObject d = DiagnoseWriter.Build(new DiagnoseWriter.DiagnoseInput
            {
                Project = "T",
                Records = records,
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["Length"] = (30f, 200f) }
            });

            Assert.Equal(5, d["Counts"]!["Total"]!.GetValue<int>());
            Assert.Equal(2, d["Counts"]!["Valid"]!.GetValue<int>());
            Assert.Equal(1, d["Counts"]!["MeshingFailed"]!.GetValue<int>());
            Assert.Equal(1, d["Counts"]!["GateAborted"]!.GetValue<int>());
            Assert.Equal(1, d["FailureStages"]!["PostConstraint"]!.GetValue<int>());
            Assert.Equal(1, d["FailureReasons"]!["LayerCoverage"]!.GetValue<int>());

            JsonNode stress = ((JsonArray)d["Constraints"]!).Single()!;
            Assert.Equal(1, stress["Violated"]!.GetValue<int>());
            Assert.Equal(-3.0, stress["MinMargin"]!.GetValue<double>());

            Assert.Equal("Gen2_Var1", d["Champion"]!["Id"]!.GetValue<string>());
            JsonNode hit = ((JsonArray)d["BoundaryHits"]!).Single()!;
            Assert.Equal("Length", hit["Parameter"]!.GetValue<string>());
            Assert.Equal("Max", hit["ChampionSide"]!.GetValue<string>());

            JsonArray iterations = (JsonArray)d["Iterations"]!;
            Assert.Equal(2, iterations.Count);
            Assert.Equal(2.0, iterations[1]!["BestSoFar"]!.GetValue<double>());
        }

        [Fact]
        public void Diagnose_Reads_Ard_Relevance_And_Flags_Dead_Parameters()
        {
            string work = Path.Combine(_root, "w");
            Directory.CreateDirectory(Path.Combine(work, OutputConventions.AnalysisDirectory));
            File.WriteAllText(Path.Combine(work, OutputConventions.AnalysisDirectory, OutputConventions.BayesHistoryCsvFileName),
                "Iteration;Mode;TrainingPoints;TrustRegion_L;MeanRelativeError;InBandShare;BestFitness;Relevance_A;Relevance_B\n"
                + "1;GP;5;;;;1.0;0.5;0.5\n2;GP;10;;;;1.2;0.97;0.01\n");
            JsonObject d = DiagnoseWriter.Build(new DiagnoseWriter.DiagnoseInput { WorkingDirectory = work, Records = new[] { R(1, 1, 1f) } });
            Assert.Equal(new[] { "B" }, ((JsonArray)d["ParameterImportance"]!["DeadParameters"]!).Select(n => n!.GetValue<string>()));
        }

        [Fact]
        public void Diagnose_Command_Rebuilds_Diagnostics_From_Results_Csv_Of_Workflow_Steps()
        {
            string root = Path.Combine(_root, "results", "P");
            string step = Path.Combine(root, "workflow", "opt");
            Directory.CreateDirectory(step);
            File.WriteAllText(Path.Combine(step, "results.csv"),
                "Iteration;Variant;Length;Fitness;StlPath;MeshPath;SimulationFailed;Disqualified;Feasible;FailedStage;FidelityLevel;ResultGrade;SpecVersion\n"
                + "1;1;100;0.5;a.stl;;0;0;1;None;High;Exploration;v1\n"
                + "1;2;110;0.0001;b.stl;;1;0;0;Mesh;High;Exploration;v1\n");
            var context = new ProjectContext("P", null, null, new SimulationConfig(), new ProjectConfig
            {
                ProjectName = "P",
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["Length"] = (50f, 150f) }
            });

            Assert.Equal(0, DiagnoseCommand.Run(context, root));
            Assert.Equal((byte)'{', File.ReadAllBytes(Path.Combine(step, DiagnoseWriter.FileName))[0]); // plain JSON, no BOM
            JsonObject d = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(step, DiagnoseWriter.FileName)))!;
            Assert.Equal("results.csv", d["Source"]!.GetValue<string>());
            Assert.Equal(1, d["Counts"]!["MeshingFailed"]!.GetValue<int>());
            Assert.Equal("Gen1_Var1", d["Champion"]!["Id"]!.GetValue<string>());
            Assert.Equal("v1", d["Champion"]!["SpecVersion"]!.GetValue<string>());

            Assert.Equal(1, DiagnoseCommand.Run(context, Path.Combine(_root, "results", "Missing")));
        }

        // ------------------------------------------------------------------ SI-6: champion only under the current spec

        [Fact]
        public void Champion_Is_Chosen_Only_Among_Records_Of_The_Current_Spec_Version()
        {
            // v1 has the better variant (fitness 5); after the change to v2 only v2 records can be the champion.
            var records = new[] { R(1, 1, 5.0f), R(1, 2, 1.0f), R(2, 1, 2.0f), R(2, 2, 0.5f) };
            var versions = new string?[] { "v1", "v1", "v2", "v2" };
            JsonObject d = DiagnoseWriter.Build(new DiagnoseWriter.DiagnoseInput { Records = records, SpecVersions = versions });

            Assert.Equal("v2", d["CurrentSpecVersion"]!.GetValue<string>());
            Assert.Equal("Gen2_Var1", d["Champion"]!["Id"]!.GetValue<string>());
            Assert.Equal("v2", d["Champion"]!["SpecVersion"]!.GetValue<string>());
            Assert.Equal("Gen1_Var1", d["FormerChampion"]!["Id"]!.GetValue<string>());
            Assert.Equal("v1", d["FormerChampion"]!["SpecVersion"]!.GetValue<string>());
            Assert.Equal("v2", d["FormerChampion"]!["NotReEvaluatedUnder"]!.GetValue<string>());
        }

        [Fact]
        public void New_Spec_Version_Without_Records_Has_No_Champion_Yet()
        {
            var records = new[] { R(1, 1, 5.0f) };
            JsonObject d = DiagnoseWriter.Build(new DiagnoseWriter.DiagnoseInput
            {
                Records = records, SpecVersions = new string?[] { "v1" }, CurrentSpecVersion = "v2"
            });
            Assert.Null(d["Champion"]);
            Assert.Equal("Gen1_Var1", d["FormerChampion"]!["Id"]!.GetValue<string>());
        }

        [Fact]
        public void Runs_Without_Spec_Versions_Keep_The_Old_Champion_Selection()
        {
            JsonObject d = DiagnoseWriter.Build(new DiagnoseWriter.DiagnoseInput { Records = new[] { R(1, 1, 5.0f), R(1, 2, 1.0f) } });
            Assert.Null(d["CurrentSpecVersion"]);
            Assert.Equal("Gen1_Var1", d["Champion"]!["Id"]!.GetValue<string>());
            Assert.Null(d["FormerChampion"]);
        }

        [Fact]
        public void Versions_Are_Compared_By_Number()
            => Assert.Equal("v10", DiagnoseWriter.LatestSpecVersion(new string?[] { "v2", null, "v10", "v9" }));
    }
}
