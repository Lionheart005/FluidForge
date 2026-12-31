using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;
using Moq;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class DatasetManifestTests : TempDirectoryTest
    {
        private static ResultGradeReport FinalGrade => new(ResultGrading.Final, Array.Empty<string>());
        private static ResultGradeReport ExplorationGrade => new(ResultGrading.Exploration, new[] { "FastAndDirty preset" });

        private static SimulationContext CreateContext(string workDir, bool exportManifest, ResultGradeReport? grade = null)
        {
            var config = SimulationConfig.CreateDefault();
            config.Storage.ExportDatasetManifest = exportManifest;
            var project = new ProjectConfig
            {
                ProjectName = "ManifestTestProject",
                BaseParameters = new Dictionary<string, float> { ["X"] = 0.5f },
                ParameterBounds = new Dictionary<string, (float, float)> { ["X"] = (0f, 1f) }
            };
            return new SimulationContext(config, project, workDir)
            {
                ConfigResultGrade = grade ?? FinalGrade,
                EffectiveConfigHash = "sha256:deadbeef"
            };
        }

        private static ModelRecord MakeEligibleRecord(int iter = 1, int variant = 1) => new()
        {
            Iteration = iter,
            Variant = variant,
            SpecVersion = "v2",
            FidelityLevel = FidelityLevels.High,
            SimulationFailed = false,
            Disqualified = false,
            Feasible = true,
            BouncerVerified = false,
            WallTimeSeconds = 12.5,
            Fitness = 42.0f,
            ActiveParameters = new Dictionary<string, float>
            {
                ["X"] = 0.5f,
                ["BadParam"] = float.NaN
            },
            PassiveParameters = new Dictionary<string, float>
            {
                ["Drag"] = 1.25f,
                ["Uncertainty_Drag"] = 0.03f,
                ["Uncertainty_Inf"] = float.PositiveInfinity,
                ["BoundaryLayerCoverage"] = 0.99f,
                ["MeshCells_Total"] = 500000f,
                ["MeshFailed"] = 0f,
                ["FineVerified"] = 1f,
                ["NonFiniteMetric"] = float.NaN
            },
            Objectives =
            {
                new ObjectiveValue("Drag", 1.25f, OptimizationDirection.Minimize),
                new ObjectiveValue("BadObj", float.NaN, OptimizationDirection.Maximize)
            },
            Constraints =
            {
                new ConstraintEvaluation("WallThickness", 2.5f, 2.0f, true, 0.5f, IsPreSolve: true),
                new ConstraintEvaluation("BadCon", float.NaN, 1.0f, true, 0.0f, IsPreSolve: false)
            }
        };

        [Fact]
        public void IsEligible_Enforces_Strict_Final_And_Gate_Criteria()
        {
            // Eligible: Final config grade + feasible + non-coarse + non-failed + non-disqualified + non-control
            ModelRecord ok = MakeEligibleRecord();
            Assert.True(DatasetManifestWriter.IsEligible(ok, FinalGrade, out ResultGradeReport okGrade));
            Assert.True(okGrade.IsFinal);
            Assert.Equal(ResultGrading.Final, okGrade.Grade);

            // Excluded: Exploration config grade (FastAndDirty / Medium)
            Assert.False(DatasetManifestWriter.IsEligible(MakeEligibleRecord(), ExplorationGrade, out ResultGradeReport expGrade));
            Assert.False(expGrade.IsFinal);

            // Excluded: Coarse fidelity even with Final config grade
            ModelRecord coarse = MakeEligibleRecord();
            coarse.FidelityLevel = FidelityLevels.Coarse;
            Assert.False(DatasetManifestWriter.IsEligible(coarse, FinalGrade, out _));

            ModelRecord fastAndDirty = MakeEligibleRecord();
            fastAndDirty.FidelityLevel = "FastAndDirty";
            Assert.False(DatasetManifestWriter.IsEligible(fastAndDirty, FinalGrade, out _));

            // Excluded: SimulationFailed
            ModelRecord failed = MakeEligibleRecord();
            failed.SimulationFailed = true;
            Assert.False(DatasetManifestWriter.IsEligible(failed, FinalGrade, out _));

            // Excluded: Disqualified
            ModelRecord disqualified = MakeEligibleRecord();
            disqualified.Disqualified = true;
            Assert.False(DatasetManifestWriter.IsEligible(disqualified, FinalGrade, out _));

            // Excluded: !Feasible
            ModelRecord infeasible = MakeEligibleRecord();
            infeasible.Feasible = false;
            Assert.False(DatasetManifestWriter.IsEligible(infeasible, FinalGrade, out _));

            // Excluded: ControlRunVariant (99)
            ModelRecord control = MakeEligibleRecord(variant: SurrogateTrainingSet.ControlRunVariant);
            Assert.False(DatasetManifestWriter.IsEligible(control, FinalGrade, out _));

            // Excluded: null record
            Assert.False(DatasetManifestWriter.IsEligible(null!, FinalGrade, out _));
        }

        [Fact]
        public void WriteManifest_DefaultOptInOff_DoesNotCreateFile()
        {
            string workDir = Sub("optin_off");
            SimulationContext ctx = CreateContext(workDir, exportManifest: false);
            var history = new List<ModelRecord> { MakeEligibleRecord() };

            int written = DatasetManifestWriter.WriteManifest(workDir, ctx, history);

            Assert.Equal(0, written);
            Assert.False(File.Exists(Path.Combine(workDir, OutputConventions.DatasetManifestFileName)));
        }

        [Fact]
        public void ConfigFingerprint_RemainsInvariant_When_ExportDatasetManifest_IsDefaultFalse()
        {
            var sim = SimulationConfig.CreateDefault();
            Assert.False(sim.Storage.ExportDatasetManifest);

            string storageJson = JsonSerializer.Serialize(sim.Storage);
            Assert.DoesNotContain("ExportDatasetManifest", storageJson, StringComparison.Ordinal);

            var projectCtx = new ProjectContext("FpTest", Sub("fp_proj"), null, sim, new ProjectConfig { ProjectName = "FpTest" });
            projectCtx.Record("simulation.json", new ConfigLoadResult<SimulationConfig>(sim, new ConfigLoadReport()));
            SortedDictionary<string, string> sections = ConfigFingerprint.Sections(projectCtx);

            // Recompute simulation.json section hash after stripping Storage.ExportDatasetManifest (which is omitted when default)
            JsonObject built = EffectiveConfigWriter.Build(projectCtx);
            JsonObject simValues = built["Sections"]!["simulation.json"]!["Values"]!.DeepClone().AsObject();
            simValues.Remove(nameof(SimulationConfig.RandomSeed));
            Assert.Null(simValues["Storage"]?.AsObject()["ExportDatasetManifest"]);

            string expectedHash = "sha256:" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(simValues.ToJsonString()))).ToLowerInvariant();
            Assert.Equal(expectedHash, sections["simulation.json"]);

            // Turning opt-in on must change the fingerprint
            var simEnabled = SimulationConfig.CreateDefault();
            simEnabled.Storage.ExportDatasetManifest = true;
            var projectCtxEnabled = new ProjectContext("FpTest", Sub("fp_proj2"), null, simEnabled, new ProjectConfig { ProjectName = "FpTest" });
            projectCtxEnabled.Record("simulation.json", new ConfigLoadResult<SimulationConfig>(simEnabled, new ConfigLoadReport()));
            SortedDictionary<string, string> enabledSections = ConfigFingerprint.Sections(projectCtxEnabled);
            Assert.NotEqual(sections["simulation.json"], enabledSections["simulation.json"]);
        }

        [Fact]
        public void WriteManifest_SerializesExpectedSchema_FiltersArtifacts_And_Deduplicates()
        {
            string workDir = Sub("manifest_fields");
            string stlPath = Path.Combine(workDir, "geo", "model.stl");
            string sdfPath = Path.Combine(workDir, "geo", "model.vdb");
            string voxPath = Path.Combine(workDir, "geo", "voxels.npz");
            string vtuPath = Path.Combine(workDir, "fields", "volume.vtu");
            string vtpPath = Path.Combine(workDir, "fields", "surface.vtp");
            string zonesPath = Path.Combine(workDir, "geo", "zones.json");
            string heavyCase = Path.Combine(workDir, "OpenFoamCase_Gen1_Var1");
            Directory.CreateDirectory(Path.GetDirectoryName(stlPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(vtuPath)!);
            Directory.CreateDirectory(heavyCase);

            SimulationContext ctx = CreateContext(workDir, exportManifest: true);

            // Older duplicate of (1, 1) without BouncerVerified
            ModelRecord oldRec = MakeEligibleRecord(1, 1);
            oldRec.BouncerVerified = false;
            oldRec.PassiveParameters["FineVerified"] = 0f;

            // Newer duplicate of (1, 1) with BouncerVerified & FineVerified + mixed artifacts
            ModelRecord newRec = MakeEligibleRecord(1, 1);
            newRec.BouncerVerified = true;
            newRec.PassiveParameters["FineVerified"] = 1f;
            newRec.StlPath = stlPath;
            newRec.Artifacts[OutputConventions.GeometrySdfArtifactKey] = sdfPath;
            newRec.Artifacts[OutputConventions.GeometryVoxelsArtifactKey] = voxPath;
            newRec.Artifacts[OutputConventions.VolumeFieldVtuArtifactKey] = vtuPath;
            newRec.Artifacts[OutputConventions.SurfaceFieldVtpArtifactKey] = vtpPath;
            newRec.Artifacts[OutputConventions.ZonesManifestArtifactKey] = zonesPath;
            newRec.Artifacts["Geometry"] = stlPath;
            newRec.Artifacts["case.cfd"] = heavyCase;
            newRec.Artifacts["OpenFoamCase"] = heavyCase;
            newRec.Artifacts["mesh.cfd"] = Path.Combine(workDir, "mesh.msh");

            // Ineligible records that must never appear
            ModelRecord coarseRec = MakeEligibleRecord(1, 2);
            coarseRec.FidelityLevel = FidelityLevels.Coarse;
            ModelRecord controlRec = MakeEligibleRecord(1, SurrogateTrainingSet.ControlRunVariant);
            ModelRecord failedRec = MakeEligibleRecord(1, 3);
            failedRec.SimulationFailed = true;

            int count = DatasetManifestWriter.WriteManifest(workDir, ctx, new[] { oldRec, coarseRec, controlRec, failedRec, newRec });
            Assert.Equal(1, count);

            string manifestPath = Path.Combine(workDir, OutputConventions.DatasetManifestFileName);
            byte[] rawBytes = File.ReadAllBytes(manifestPath);
            // UTF-8 without BOM
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
            string text = Encoding.UTF8.GetString(rawBytes);
            Assert.DoesNotContain("\r", text, StringComparison.Ordinal);

            string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Single(lines);

            using JsonDocument doc = JsonDocument.Parse(lines[0]);
            JsonElement root = doc.RootElement;

            Assert.Equal("1.0", root.GetProperty("schemaVersion").GetString());
            Assert.Equal("ManifestTestProject", root.GetProperty("projectName").GetString());
            Assert.Equal(1, root.GetProperty("iteration").GetInt32());
            Assert.Equal(1, root.GetProperty("variant").GetInt32());
            Assert.Equal("v2", root.GetProperty("specVersion").GetString());
            Assert.Equal(FidelityLevels.High, root.GetProperty("fidelityLevel").GetString());
            Assert.Equal(ResultGrading.Final, root.GetProperty("resultGrade").GetString());
            Assert.True(root.GetProperty("bouncerVerified").GetBoolean());
            Assert.True(root.GetProperty("fineVerified").GetBoolean());
            Assert.Equal("sha256:deadbeef", root.GetProperty("effectiveConfigHash").GetString());
            Assert.Equal(12.5, root.GetProperty("wallTimeSeconds").GetDouble(), precision: 6);

            // Parameters: finite only
            JsonElement parameters = root.GetProperty("parameters");
            Assert.Equal(0.5, parameters.GetProperty("X").GetDouble(), precision: 5);
            Assert.False(parameters.TryGetProperty("BadParam", out _));

            // Metrics exclude mesh metadata and Uncertainty_* and non-finite
            JsonElement metrics = root.GetProperty("metrics");
            Assert.Equal(1.25, metrics.GetProperty("Drag").GetDouble(), precision: 5);
            Assert.False(metrics.TryGetProperty("Uncertainty_Drag", out _));
            Assert.False(metrics.TryGetProperty("BoundaryLayerCoverage", out _));
            Assert.False(metrics.TryGetProperty("MeshCells_Total", out _));
            Assert.False(metrics.TryGetProperty("MeshFailed", out _));
            Assert.False(metrics.TryGetProperty("NonFiniteMetric", out _));

            // Metric uncertainty separated with prefix stripped, finite only
            JsonElement unc = root.GetProperty("metricUncertainty");
            Assert.Equal(0.03, unc.GetProperty("Drag").GetDouble(), precision: 5);
            Assert.False(unc.TryGetProperty("Inf", out _));

            // Objectives & Constraints: finite only
            JsonElement objectives = root.GetProperty("objectives");
            Assert.Equal(1, objectives.GetArrayLength());
            Assert.Equal("Drag", objectives[0].GetProperty("name").GetString());
            Assert.Equal("Minimize", objectives[0].GetProperty("direction").GetString());
            Assert.Equal(1.25, objectives[0].GetProperty("value").GetDouble(), precision: 5);

            JsonElement constraints = root.GetProperty("constraints");
            Assert.Equal(1, constraints.GetArrayLength());
            Assert.Equal("WallThickness", constraints[0].GetProperty("name").GetString());
            Assert.True(constraints[0].GetProperty("isPreSolve").GetBoolean());
            Assert.Equal(2.5, constraints[0].GetProperty("value").GetDouble(), precision: 5);
            Assert.Equal(2.0, constraints[0].GetProperty("limit").GetDouble(), precision: 5);
            Assert.Equal(0.5, constraints[0].GetProperty("margin").GetDouble(), precision: 5);
            Assert.Equal(-0.5, constraints[0].GetProperty("violation").GetDouble(), precision: 5);
            Assert.True(constraints[0].GetProperty("satisfied").GetBoolean());

            // Artifacts: relative forward-slash lightweight entries only
            JsonElement artifacts = root.GetProperty("artifacts");
            Assert.Equal("geo/model.stl", artifacts.GetProperty(OutputConventions.PrimaryGeometryArtifactKey).GetString());
            Assert.Equal("geo/model.vdb", artifacts.GetProperty(OutputConventions.GeometrySdfArtifactKey).GetString());
            Assert.Equal("geo/voxels.npz", artifacts.GetProperty(OutputConventions.GeometryVoxelsArtifactKey).GetString());
            Assert.Equal("fields/volume.vtu", artifacts.GetProperty(OutputConventions.VolumeFieldVtuArtifactKey).GetString());
            Assert.Equal("fields/surface.vtp", artifacts.GetProperty(OutputConventions.SurfaceFieldVtpArtifactKey).GetString());
            Assert.Equal("geo/zones.json", artifacts.GetProperty(OutputConventions.ZonesManifestArtifactKey).GetString());
            Assert.Equal("geo/model.stl", artifacts.GetProperty("Geometry").GetString());
            Assert.False(artifacts.TryGetProperty("case.cfd", out _));
            Assert.False(artifacts.TryGetProperty("OpenFoamCase", out _));
            Assert.False(artifacts.TryGetProperty("mesh.cfd", out _));
        }

        [Fact]
        public void WriteManifest_FallsBackToEffectiveConfigFileHash_When_ContextHashMissing()
        {
            string workDir = Sub("manifest_hash_fallback");
            string effPath = Path.Combine(workDir, OutputConventions.EffectiveConfigFileName);
            byte[] content = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}\n");
            File.WriteAllBytes(effPath, content);
            string expected = "sha256:" + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

            SimulationContext ctx = CreateContext(workDir, exportManifest: true);
            ctx.EffectiveConfigHash = null;

            int count = DatasetManifestWriter.WriteManifest(workDir, ctx, new[] { MakeEligibleRecord() });
            Assert.Equal(1, count);

            string line = File.ReadAllLines(Path.Combine(workDir, OutputConventions.DatasetManifestFileName)).Single();
            using JsonDocument doc = JsonDocument.Parse(line);
            Assert.Equal(expected, doc.RootElement.GetProperty("effectiveConfigHash").GetString());
        }

        [Fact]
        public void ChampionValidator_SetsBouncerVerified_OnlyWhenResimulationConfirmsStability()
        {
            var fitness = new Mock<IFitnessCalculator>();
            fitness.SetupGet(f => f.RequiredMetrics).Returns(Array.Empty<string>());
            fitness.Setup(f => f.CalculateFitness(It.IsAny<ModelRecord>(), It.IsAny<SimulationConfig>()))
                .Callback((ModelRecord r, SimulationConfig _) =>
                {
                    if (r.PassiveParameters.TryGetValue("Score", out float s))
                        r.Fitness = s;
                });

            var validator = new ChampionValidator(fitness.Object, new Random(42));

            // 1. Skipped (BouncerEnabled = false) -> BouncerVerified stays false
            var cSkip = new ModelRecord { Iteration = 1, Variant = 1, Fitness = 10f, Feasible = true, ActiveParameters = { ["X"] = 0.5f } };
            var skipConfig = new SimulationConfig { BouncerEnabled = false, MaxIterations = 2, VariantsPerIteration = 2 };
            ModelRecord skipRes = validator.ValidateChampion(new List<ModelRecord> { cSkip }, skipConfig, _ => throw new InvalidOperationException("should not run"));
            Assert.False(skipRes.BouncerVerified);

            // 2. Fallback exit (resimulation diverges -> disqualified) -> BouncerVerified stays false
            var cUnstable = new ModelRecord { Iteration = 1, Variant = 1, Fitness = 10f, Feasible = true, ActiveParameters = { ["X"] = 0.5f } };
            var runConfig = new SimulationConfig { BouncerEnabled = true, BouncerJitter = 0.05f, BouncerTolerance = 0.1f, MaxIterations = 2, VariantsPerIteration = 2 };
            ModelRecord fallbackRes = validator.ValidateChampion(
                new List<ModelRecord> { cUnstable },
                runConfig,
                _ => new ModelRecord { Fitness = 1f, PassiveParameters = { ["Score"] = 1f } });
            Assert.True(fallbackRes.Disqualified);
            Assert.False(fallbackRes.BouncerVerified);

            // 3. Confirmed by resimulation -> BouncerVerified = true
            var cStable = new ModelRecord { Iteration = 1, Variant = 1, Fitness = 10f, Feasible = true, ActiveParameters = { ["X"] = 0.5f } };
            ModelRecord stableRes = validator.ValidateChampion(
                new List<ModelRecord> { cStable },
                runConfig,
                _ => new ModelRecord { Fitness = 10.2f, PassiveParameters = { ["Score"] = 10.2f } });
            Assert.True(stableRes.BouncerVerified);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void WorkflowController_WritesManifest_WithAccurateBouncerVerifiedFlag(bool bouncerEnabled)
        {
            string workDir = Sub(bouncerEnabled ? "wf_manifest_bouncer_on" : "wf_manifest_bouncer_off");

            var geo = new Mock<IGeometryGenerator>();
            geo.Setup(g => g.GenerateAndExport(
                    It.IsAny<int>(),
                    It.IsAny<int>(),
                    It.IsAny<Dictionary<string, float>>(),
                    It.IsAny<string>(),
                    It.IsAny<SimulationConfig>()))
                .Returns((int iter, int variant, Dictionary<string, float> _, string dir, SimulationConfig _) =>
                {
                    string stl = Path.Combine(dir, $"M_Gen{iter}_Var{variant}.stl");
                    File.WriteAllText(stl, "solid s\nendsolid s\n");
                    return new GeometryResult { StlPath = stl };
                });

            var mesher = new Mock<IMeshGenerator>();
            mesher.Setup(m => m.GenerateMesh(It.IsAny<MeshRequest>())).Returns((MeshRequest req) => req.GeometryPath);

            var solver = new Mock<ISimulationSolver>();
            solver.SetupGet(s => s.Name).Returns("MockSolver");
            solver.Setup(s => s.Solve(It.IsAny<string>(), It.IsAny<ModelRecord>(), It.IsAny<SimulationConfig>(), It.IsAny<string>()))
                .Callback((string _, ModelRecord r, SimulationConfig _, string _) =>
                {
                    r.PassiveParameters["Drag"] = 1.0f + 0.01f * r.Variant;
                    r.PassiveParameters["Uncertainty_Drag"] = 0.02f;
                });

            var fitness = new Mock<IFitnessCalculator>();
            fitness.SetupGet(f => f.RequiredMetrics).Returns(new[] { "Drag" });
            fitness.Setup(f => f.CalculateFitness(It.IsAny<ModelRecord>(), It.IsAny<SimulationConfig>()))
                .Callback((ModelRecord r, SimulationConfig _) => r.Fitness = 10.0f);

            var opt = new Mock<IOptimizationAlgorithm>();
            opt.SetupGet(o => o.Name).Returns("MockOpt");
            opt.Setup(o => o.GenerateParameters(It.IsAny<SimulationContext>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns(new Dictionary<string, float> { ["X"] = 0.5f });
            opt.Setup(o => o.EvaluateAndSelectBest(It.IsAny<List<ModelRecord>>(), It.IsAny<SimulationContext>()))
                .Returns((List<ModelRecord> recs, SimulationContext _) =>
                {
                    foreach (ModelRecord r in recs) r.Fitness = 10.0f;
                    return recs[0];
                });

            var validator = new ChampionValidator(fitness.Object, new Random(7));
            var config = new SimulationConfig
            {
                MaxIterations = 1,
                VariantsPerIteration = 2,
                BouncerEnabled = bouncerEnabled,
                BouncerJitter = 0.05f,
                BouncerTolerance = 0.2f,
                Storage = new StorageConfig { ExportDatasetManifest = true }
            };
            var project = new ProjectConfig
            {
                ProjectName = "WorkflowManifestTest",
                BaseParameters = new Dictionary<string, float> { ["X"] = 0.5f },
                ParameterBounds = new Dictionary<string, (float, float)> { ["X"] = (0f, 1f) }
            };
            var ctx = new SimulationContext(config, project, workDir)
            {
                ConfigResultGrade = FinalGrade,
                EffectiveConfigHash = "sha256:cafebabe"
            };

            var controller = new WorkflowController(
                geo.Object,
                new[] { new SolverStage(mesher.Object, solver.Object) },
                validator,
                opt.Object,
                ctx);
            controller.RunOptimization();

            string manifestPath = Path.Combine(workDir, OutputConventions.DatasetManifestFileName);
            Assert.True(File.Exists(manifestPath));

            string[] lines = File.ReadAllLines(manifestPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
            Assert.Equal(2, lines.Length);

            var entries = lines.Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();
            Assert.All(entries, e =>
            {
                Assert.Equal(ResultGrading.Final, e.GetProperty("resultGrade").GetString());
                Assert.Equal("sha256:cafebabe", e.GetProperty("effectiveConfigHash").GetString());
                Assert.Equal(0.02, e.GetProperty("metricUncertainty").GetProperty("Drag").GetDouble(), precision: 5);
            });

            if (bouncerEnabled)
                Assert.Contains(entries, e => e.GetProperty("bouncerVerified").GetBoolean());
            else
                Assert.All(entries, e => Assert.False(e.GetProperty("bouncerVerified").GetBoolean()));
        }
    }
}
