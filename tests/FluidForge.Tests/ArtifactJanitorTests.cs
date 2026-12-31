using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam;
using Moq;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class ArtifactJanitorTests : TempDirectoryTest
    {
        private string CreateSyntheticOpenFoamCase(
            string name,
            int[] processorTimes,
            int[] reconstructedTimes,
            bool writeReconFields = true,
            bool includeVtk = false)
        {
            string caseDir = Path.Combine(Sub("of_cases"), name);
            Directory.CreateDirectory(Path.Combine(caseDir, "0"));
            Directory.CreateDirectory(Path.Combine(caseDir, "constant", "polyMesh"));
            Directory.CreateDirectory(Path.Combine(caseDir, "system"));
            Directory.CreateDirectory(Path.Combine(caseDir, "postProcessing", "pressure_inlet", "0"));

            File.WriteAllText(Path.Combine(caseDir, "0", "U"), "internalField uniform (1 0 0);");
            File.WriteAllText(Path.Combine(caseDir, "constant", "polyMesh", "points"), new string('A', 4096));
            File.WriteAllText(Path.Combine(caseDir, "system", "controlDict"), "endTime 1000;");
            File.WriteAllText(Path.Combine(caseDir, "postProcessing", "pressure_inlet", "0", "surfaceFieldValue.dat"), "1000 1.0");
            File.WriteAllText(Path.Combine(caseDir, "case.foam"), "");

            for (int rank = 0; rank < 4; rank++)
            {
                foreach (int t in processorTimes)
                {
                    string pTime = Path.Combine(caseDir, $"processor{rank}", t.ToString());
                    Directory.CreateDirectory(pTime);
                    File.WriteAllText(Path.Combine(pTime, "U"), new string('P', 2048));
                }
            }

            foreach (int t in reconstructedTimes)
            {
                string rTime = Path.Combine(caseDir, t.ToString());
                Directory.CreateDirectory(rTime);
                if (writeReconFields)
                {
                    File.WriteAllText(Path.Combine(rTime, "U"), new string('R', 2048));
                    File.WriteAllText(Path.Combine(rTime, "p"), new string('R', 1024));
                }
            }

            if (includeVtk)
            {
                string vtkDir = Path.Combine(caseDir, "VTK");
                Directory.CreateDirectory(vtkDir);
                File.WriteAllText(Path.Combine(vtkDir, "case_1000.vtk"), new string('V', 2048));
            }

            return caseDir;
        }

        [Fact]
        public void DeleteProcessors_AbortsSafely_When_ReconstructedMissing_Empty_Or_Stale()
        {
            var compactor = new OpenFoamArtifactCompactor();
            var storage = new StorageConfig { CompactionMode = "DeleteProcessors" };

            // 1. Missing reconstructed time dir
            string missingDir = CreateSyntheticOpenFoamCase("missing_recon", processorTimes: new[] { 1000 }, reconstructedTimes: Array.Empty<int>());
            var recMissing = new ModelRecord { Iteration = 1, Variant = 1 };
            recMissing.Artifacts["OpenFoamCase"] = missingDir;
            CompactionResult r1 = compactor.Compact(recMissing, storage);
            Assert.False(r1.Succeeded);
            Assert.True(Directory.Exists(Path.Combine(missingDir, "processor0")));

            // 2. Empty reconstructed time dir (no field files)
            string emptyDir = CreateSyntheticOpenFoamCase("empty_recon", processorTimes: new[] { 1000 }, reconstructedTimes: new[] { 1000 }, writeReconFields: false);
            var recEmpty = new ModelRecord { Iteration = 1, Variant = 2 };
            recEmpty.Artifacts["OpenFoamCase"] = emptyDir;
            CompactionResult r2 = compactor.Compact(recEmpty, storage);
            Assert.False(r2.Succeeded);
            Assert.True(Directory.Exists(Path.Combine(emptyDir, "processor0")));

            // 3. Stale reconstructed time (latestReconstructedTime 1000 < latestProcessorTime 1500 after chunk restart)
            string staleDir = CreateSyntheticOpenFoamCase("stale_recon", processorTimes: new[] { 1000, 1500 }, reconstructedTimes: new[] { 1000 });
            var recStale = new ModelRecord { Iteration = 1, Variant = 3 };
            recStale.Artifacts["OpenFoamCase"] = staleDir;
            CompactionResult r3 = compactor.Compact(recStale, storage);
            Assert.False(r3.Succeeded);
            Assert.Contains("latestReconstructedTime", r3.Message);
            Assert.True(Directory.Exists(Path.Combine(staleDir, "processor0")));
            Assert.True(Directory.Exists(Path.Combine(staleDir, "processor3")));
        }

        [Fact]
        public void DeleteProcessors_HappyPath_DeletesProcessorsAndIntermediateTimes_PreservesLatestAndMetadata()
        {
            string caseDir = CreateSyntheticOpenFoamCase("happy_del", processorTimes: new[] { 500, 1000 }, reconstructedTimes: new[] { 500, 1000 });
            var rec = new ModelRecord { Iteration = 1, Variant = 1 };
            rec.Artifacts["OpenFoamCase"] = caseDir;

            var compactor = new OpenFoamArtifactCompactor();
            CompactionResult res = compactor.Compact(rec, new StorageConfig { CompactionMode = "DeleteProcessors" });

            Assert.True(res.Succeeded, res.Message);
            Assert.True(res.BytesFreed > 0);
            Assert.False(Directory.Exists(Path.Combine(caseDir, "processor0")));
            Assert.False(Directory.Exists(Path.Combine(caseDir, "processor3")));
            Assert.False(Directory.Exists(Path.Combine(caseDir, "500")));
            Assert.True(Directory.Exists(Path.Combine(caseDir, "0")));
            Assert.True(Directory.Exists(Path.Combine(caseDir, "1000")));
            Assert.True(Directory.Exists(Path.Combine(caseDir, "constant")));
            Assert.True(Directory.Exists(Path.Combine(caseDir, "system")));
            Assert.True(Directory.Exists(Path.Combine(caseDir, "postProcessing")));
            Assert.True(File.Exists(Path.Combine(caseDir, "case.foam")));
        }

        [Fact]
        public void CompactVtkArchive_HappyPath_And_VerificationFailurePreservesRawFiles()
        {
            // 1. Happy path
            string happyDir = CreateSyntheticOpenFoamCase("happy_zip", processorTimes: new[] { 1000 }, reconstructedTimes: new[] { 1000 }, includeVtk: true);
            var recHappy = new ModelRecord { Iteration = 1, Variant = 1 };
            recHappy.Artifacts["OpenFoamCase"] = happyDir;

            var compactor = new OpenFoamArtifactCompactor();
            CompactionResult ok = compactor.Compact(recHappy, new StorageConfig { CompactionMode = "CompactVtkArchive", VerifyArchiveBeforeDelete = true });

            Assert.True(ok.Succeeded, ok.Message);
            Assert.NotNull(ok.ArchivePath);
            Assert.True(File.Exists(ok.ArchivePath));
            Assert.Equal(ok.ArchivePath, recHappy.Artifacts["OpenFoamArchive"]);
            Assert.False(Directory.Exists(Path.Combine(happyDir, "processor0")));
            Assert.False(Directory.Exists(Path.Combine(happyDir, "1000")));
            Assert.False(Directory.Exists(Path.Combine(happyDir, "constant", "polyMesh")));

            using (ZipArchive zip = ZipFile.OpenRead(ok.ArchivePath!))
            {
                Assert.True(zip.Entries.Count >= 4);
                Assert.Contains(zip.Entries, e => e.FullName.StartsWith("VTK/", StringComparison.OrdinalIgnoreCase));
            }

            // 2. Simulated archive verification failure: raw files must stay 100% intact
            string failDir = CreateSyntheticOpenFoamCase("fail_zip", processorTimes: new[] { 1000 }, reconstructedTimes: new[] { 1000 }, includeVtk: true);
            var recFail = new ModelRecord { Iteration = 1, Variant = 2 };
            recFail.Artifacts["OpenFoamCase"] = failDir;

            var failingCompactor = new OpenFoamArtifactCompactor { ArchiveVerifierOverride = _ => false };
            CompactionResult fail = failingCompactor.Compact(recFail, new StorageConfig { CompactionMode = "CompactVtkArchive", VerifyArchiveBeforeDelete = true });

            Assert.False(fail.Succeeded);
            Assert.True(Directory.Exists(Path.Combine(failDir, "processor0")));
            Assert.True(Directory.Exists(Path.Combine(failDir, "1000")));
            Assert.True(Directory.Exists(Path.Combine(failDir, "constant", "polyMesh")));
            Assert.False(File.Exists(failDir + ".archive.zip"));
        }

        [Fact]
        public void ParetoAndTopK_Protects_Pareto_TopK_Control_Pinned_And_Preserves_Metadata_And_Stls()
        {
            string workDir = Sub("janitor_prune");
            File.WriteAllText(Path.Combine(workDir, "results.csv"), "Iteration;Variant;Fitness\n");
            File.WriteAllText(Path.Combine(workDir, "run-journal.jsonl"), "{}\n");
            File.WriteAllText(Path.Combine(workDir, "effective-config.json"), "{}\n");
            Directory.CreateDirectory(Path.Combine(workDir, "error_logs"));
            File.WriteAllText(Path.Combine(workDir, "error_logs", "err.txt"), "log");

            var history = new List<ModelRecord>();
            ModelRecord AddRec(int iter, int var, float fit, float f1, float f2)
            {
                string caseDir = Path.Combine(workDir, $"OpenFoamCase_Gen{iter}_Var{var}");
                Directory.CreateDirectory(caseDir);
                File.WriteAllText(Path.Combine(caseDir, "mesh.dat"), new string('X', 4096));
                string stlPath = Path.Combine(workDir, $"Model_Gen{iter}_Var{var}.stl");
                File.WriteAllText(stlPath, "solid dummy\nendsolid dummy\n");

                var r = new ModelRecord
                {
                    Iteration = iter,
                    Variant = var,
                    Fitness = fit,
                    Feasible = true,
                    Objectives =
                    {
                        new ObjectiveValue("F1", f1, OptimizationDirection.Minimize),
                        new ObjectiveValue("F2", f2, OptimizationDirection.Minimize)
                    }
                };
                r.Artifacts["Geometry"] = stlPath;
                r.Artifacts["OpenFoamCase"] = caseDir;
                history.Add(r);
                return r;
            }

            // Pareto front: Var 1 (1, 10) & Var 2 (10, 1); Top-1 scalar: Var 1; ControlRun: Var 0; Pinned: Var 4; Dominated: Var 3 & Var 5
            ModelRecord rControl = AddRec(1, SurrogateTrainingSet.ControlRunVariant, fit: 1f, f1: 20f, f2: 20f);
            ModelRecord rParetoA = AddRec(1, 1, fit: 100f, f1: 1f, f2: 10f);
            ModelRecord rParetoB = AddRec(1, 2, fit: 50f, f1: 10f, f2: 1f);
            ModelRecord rDomPrune1 = AddRec(1, 3, fit: 10f, f1: 15f, f2: 15f);
            ModelRecord rPinned = AddRec(1, 4, fit: 5f, f1: 18f, f2: 18f);
            ModelRecord rDomPrune2 = AddRec(1, 5, fit: 2f, f1: 19f, f2: 19f);

            var pins = new ArtifactPinRegistry();
            pins.Pin(1, 4, "downstream_fea");

            var storage = new StorageConfig
            {
                KeepHeavyArtifacts = "ParetoAndTopK",
                KeepTopK = 1,
                KeepAllStls = true
            };

            JanitorReport report = ArtifactJanitor.Prune(workDir, history, storage, pins, dryRun: false);

            Assert.Equal(6, report.VariantsScanned);
            Assert.Equal(4, report.VariantsProtected); // Control, ParetoA, ParetoB, Pinned
            Assert.Equal(2, report.VariantsPruned);    // Var 3 & Var 5
            Assert.True(report.BytesFreed >= 8192);

            // Protected cases remain intact
            Assert.True(Directory.Exists(rControl.Artifacts["OpenFoamCase"]));
            Assert.True(Directory.Exists(rParetoA.Artifacts["OpenFoamCase"]));
            Assert.True(Directory.Exists(rParetoB.Artifacts["OpenFoamCase"]));
            Assert.True(Directory.Exists(rPinned.Artifacts["OpenFoamCase"]));

            // Dominated cases pruned, but their STLs and all metadata are 100% preserved!
            Assert.False(Directory.Exists(rDomPrune1.Artifacts["OpenFoamCase"]));
            Assert.False(Directory.Exists(rDomPrune2.Artifacts["OpenFoamCase"]));
            Assert.True(File.Exists(rDomPrune1.Artifacts["Geometry"]));
            Assert.True(File.Exists(rDomPrune2.Artifacts["Geometry"]));
            Assert.True(File.Exists(Path.Combine(workDir, "results.csv")));
            Assert.True(File.Exists(Path.Combine(workDir, "run-journal.jsonl")));
            Assert.True(File.Exists(Path.Combine(workDir, "effective-config.json")));
            Assert.True(File.Exists(Path.Combine(workDir, "error_logs", "err.txt")));
        }

        private sealed class TrackingCompactingSolver : ISimulationSolver, ISolverArtifactCompactor
        {
            private readonly Action<ModelRecord> _onSolve;
            private readonly Action<ModelRecord> _onCompact;
            public TrackingCompactingSolver(string name, Action<ModelRecord> onSolve, Action<ModelRecord> onCompact)
            {
                Name = name;
                _onSolve = onSolve;
                _onCompact = onCompact;
            }
            public string Name { get; }
            public string ArtifactKey => "Stage1Artifact";
            public void Solve(string meshPath, ModelRecord record, SimulationConfig config, string workingDirectory) => _onSolve(record);
            public CompactionResult Compact(ModelRecord record, StorageConfig storage, bool dryRun = false)
            {
                _onCompact(record);
                return new CompactionResult(true, ArtifactKey, 1024, "compacted");
            }
        }

        [Fact]
        public void WorkflowController_Compacts_Strictly_After_All_SolverStages_Complete()
        {
            string workDir = Sub("multistage_barrier");
            var events = new List<string>();
            bool allStage2SawStage1File = true;
            string stage1Artifact = Path.Combine(workDir, "stage1_data.bin");

            var stage1Solver = new TrackingCompactingSolver(
                "Stage1CFD",
                onSolve: r =>
                {
                    File.WriteAllText(stage1Artifact, "cfd_field");
                    r.Artifacts["Stage1Artifact"] = stage1Artifact;
                    events.Add("Stage1Solve");
                },
                onCompact: _ =>
                {
                    events.Add("Stage1Compact");
                    if (File.Exists(stage1Artifact)) File.Delete(stage1Artifact);
                });

            var stage2Solver = new Mock<ISimulationSolver>();
            stage2Solver.SetupGet(s => s.Name).Returns("Stage2FEA");
            stage2Solver.Setup(s => s.Solve(It.IsAny<string>(), It.IsAny<ModelRecord>(), It.IsAny<SimulationConfig>(), It.IsAny<string>()))
                .Callback(() =>
                {
                    if (!File.Exists(stage1Artifact))
                        allStage2SawStage1File = false;
                    events.Add("Stage2Solve");
                });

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

            var validator = new Mock<IModelValidator>();
            validator.Setup(v => v.ValidateChampion(
                    It.IsAny<List<ModelRecord>>(),
                    It.IsAny<SimulationConfig>(),
                    It.IsAny<Func<Dictionary<string, float>, ModelRecord>>()))
                .Returns((List<ModelRecord> candidates, SimulationConfig _, Func<Dictionary<string, float>, ModelRecord> _) => candidates[0]);

            var opt = new Mock<IOptimizationAlgorithm>();
            opt.SetupGet(o => o.Name).Returns("MockOpt");
            opt.Setup(o => o.GenerateParameters(It.IsAny<SimulationContext>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns(new Dictionary<string, float> { ["X"] = 0.5f });
            opt.Setup(o => o.EvaluateAndSelectBest(It.IsAny<List<ModelRecord>>(), It.IsAny<SimulationContext>()))
                .Returns((List<ModelRecord> recs, SimulationContext _) => { recs[0].Fitness = 1f; return recs[0]; });

            var config = new SimulationConfig
            {
                MaxIterations = 1,
                VariantsPerIteration = 1,
                BouncerEnabled = false,
                Storage = new StorageConfig { CompactionMode = "DeleteProcessors" }
            };
            var project = new ProjectConfig
            {
                ProjectName = "BarrierTest",
                BaseParameters = new Dictionary<string, float> { ["X"] = 0.5f },
                ParameterBounds = new Dictionary<string, (float, float)> { ["X"] = (0f, 1f) }
            };
            var ctx = new SimulationContext(config, project, workDir);

            var stages = new[]
            {
                new SolverStage(mesher.Object, stage1Solver),
                new SolverStage(mesher.Object, stage2Solver.Object)
            };

            var controller = new WorkflowController(geo.Object, stages, validator.Object, opt.Object, ctx);
            controller.RunOptimization();

            Assert.True(allStage2SawStage1File, "Stage-1 artifact was compacted prematurely before Stage 2 ran!");
            // Baseline (Gen 0) + Generation 1 Variant 1: each must execute Stage1Solve -> Stage2Solve -> Stage1Compact.
            Assert.Equal(
                new[] { "Stage1Solve", "Stage2Solve", "Stage1Compact", "Stage1Solve", "Stage2Solve", "Stage1Compact" },
                events);
            Assert.False(File.Exists(stage1Artifact));
        }

        [Fact]
        public void CliArguments_And_DryRun_Parse_And_Preserve_Files()
        {
            string resDir = Sub("cli_dryrun");
            string caseDir = Path.Combine(resDir, "OpenFoamCase_Gen1_Var1");
            Directory.CreateDirectory(Path.Combine(caseDir, "processor0", "1000"));
            Directory.CreateDirectory(Path.Combine(caseDir, "1000"));
            File.WriteAllText(Path.Combine(caseDir, "processor0", "1000", "U"), new string('P', 1024));
            File.WriteAllText(Path.Combine(caseDir, "1000", "U"), new string('R', 1024));
            File.WriteAllText(Path.Combine(resDir, "results.csv"), "Iteration;Variant;Fitness\n1;1;10.0\n");

            CliArguments parsedCompact = CliArguments.Parse(new[] { "--compact", resDir, "--dry-run" });
            Assert.True(parsedCompact.Compact);
            Assert.False(parsedCompact.Prune);
            Assert.True(parsedCompact.DryRun);
            Assert.Equal(resDir, parsedCompact.StorageTargetDirectory);

            CliArguments parsedPrune = CliArguments.Parse(new[] { $"--prune={resDir}", "--dry-run" });
            Assert.True(parsedPrune.Prune);
            Assert.True(parsedPrune.DryRun);
            Assert.Equal(resDir, parsedPrune.StorageTargetDirectory);

            // Non-destructive dry-run reports bytes to free without deleting processor0
            JanitorReport report = InfoCommands.RunStorageMaintenance(resDir, compactOnly: true, dryRun: true);
            Assert.True(report.DryRun);
            Assert.True(report.BytesFreed > 0);
            Assert.True(Directory.Exists(Path.Combine(caseDir, "processor0")));
        }

        [Fact]
        public void Prune_Protects_DatasetManifest_And_LightweightDatasetArtifacts_While_Pruning_HeavyCases()
        {
            string workDir = Sub("janitor_dataset_protect");
            string manifestPath = Path.Combine(workDir, OutputConventions.DatasetManifestFileName);
            File.WriteAllText(manifestPath, "{\"schemaVersion\":\"1.0\"}\n");

            string heavyCaseDom = Path.Combine(workDir, "OpenFoamCase_Gen1_Var2");
            Directory.CreateDirectory(heavyCaseDom);
            File.WriteAllText(Path.Combine(heavyCaseDom, "mesh.dat"), new string('H', 4096));

            string sdfVdb = Path.Combine(workDir, "Model_Gen1_Var2.vdb");
            string sdfNpz = Path.Combine(workDir, "Model_Gen1_Var2_sdf.npz");
            string surfaceVtp = Path.Combine(workDir, "Model_Gen1_Var2.vtp");
            string volumeVtu = Path.Combine(workDir, "Model_Gen1_Var2.vtu");
            string wallPressureCsv = Path.Combine(workDir, "Model_Gen1_Var2_wall_pressure.csv");
            string stlPath = Path.Combine(workDir, "Model_Gen1_Var2.stl");
            string zonesJson = Path.Combine(workDir, "Model_Gen1_Var2_zones.json");

            File.WriteAllText(sdfVdb, "vdb");
            File.WriteAllText(sdfNpz, "npz");
            File.WriteAllText(surfaceVtp, "vtp");
            File.WriteAllText(volumeVtu, "vtu");
            File.WriteAllText(wallPressureCsv, "x,y,z,p");
            File.WriteAllText(stlPath, "solid s\nendsolid s\n");
            File.WriteAllText(zonesJson, "{}");

            var champ = new ModelRecord { Iteration = 1, Variant = 1, Fitness = 100f, Feasible = true };
            var dominated = new ModelRecord { Iteration = 1, Variant = 2, Fitness = 1f, Feasible = true };
            dominated.Artifacts["OpenFoamCase"] = heavyCaseDom;
            dominated.Artifacts[OutputConventions.GeometrySdfArtifactKey] = sdfVdb;
            dominated.Artifacts[OutputConventions.GeometryVoxelsArtifactKey] = sdfNpz;
            dominated.Artifacts[OutputConventions.SurfaceFieldVtpArtifactKey] = surfaceVtp;
            dominated.Artifacts[OutputConventions.VolumeFieldVtuArtifactKey] = volumeVtu;
            dominated.Artifacts[ModelRecord.CfdWallPressureField] = wallPressureCsv;
            dominated.Artifacts[OutputConventions.PrimaryGeometryArtifactKey] = stlPath;
            dominated.Artifacts[OutputConventions.ZonesManifestArtifactKey] = zonesJson;

            var storage = new StorageConfig
            {
                KeepHeavyArtifacts = "ChampionOnly",
                KeepAllStls = false,
                ExportDatasetManifest = true
            };

            JanitorReport report = ArtifactJanitor.Prune(workDir, new[] { champ, dominated }, storage, dryRun: false);

            Assert.Equal(1, report.VariantsPruned);
            Assert.False(Directory.Exists(heavyCaseDom));
            Assert.True(File.Exists(manifestPath));
            Assert.True(File.Exists(sdfVdb));
            Assert.True(File.Exists(sdfNpz));
            Assert.True(File.Exists(surfaceVtp));
            Assert.True(File.Exists(volumeVtu));
            Assert.True(File.Exists(wallPressureCsv));
            Assert.True(File.Exists(stlPath));
            Assert.True(File.Exists(zonesJson));
        }
    }
}
