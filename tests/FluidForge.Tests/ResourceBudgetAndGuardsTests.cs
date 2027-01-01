using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.Su2;
using Moq;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5.5: time / RAM / disk budgets, solver timeouts and hard resource guards. Every OS access (clock, directory
    /// size, free space, RAM sampler, /proc) is injected, so the tests are deterministic; only the process tests start real
    /// short-lived <c>sleep</c> processes (Linux).
    /// </summary>
    public class ResourceBudgetAndGuardsTests : TempDirectoryTest
    {
        private const double Gb = 1024.0 * 1024.0 * 1024.0;

        // =====================================================================================================
        // 1. ConfigFingerprint & RunResume
        // =====================================================================================================

        private ProjectContext Load(string simulationJson, IDictionary<string, string>? solverFiles = null)
        {
            string project = Path.Combine(Root, "p_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(project, "solvers"));
            File.WriteAllText(Path.Combine(project, "simulation.json"), simulationJson);
            foreach (var kvp in solverFiles ?? new Dictionary<string, string>())
                File.WriteAllText(Path.Combine(project, "solvers", kvp.Key + ".json"), kvp.Value);

            var simulation = JsonConfigLoader.LoadForProject(SimulationConfig.CreateDefault(), "simulation.json", project);
            var context = new ProjectContext("Test", project, null, simulation.Value, new ProjectConfig());
            context.Record("simulation.json", simulation);
            context.LoadSolverOptions<OpenFoamOptions>("openfoam");
            context.LoadSolverOptions<Su2SolverOptions>("su2");
            context.LoadSolverOptions<GmshMesherOptions>("gmsh");
            context.LoadSolverOptions<Solvers.Fem.FemOptions>("fem");
            return context;
        }

        [Fact]
        public void Unset_Budgets_And_Timeouts_Are_Not_Serialized_So_Existing_Hashes_Stay_Identical()
        {
            ProjectContext context = Load("{ \"MaxIterations\": 3 }");

            string simJson = System.Text.Json.JsonSerializer.Serialize(context.Simulation);
            Assert.DoesNotContain("MaxWallTimeHours", simJson);
            Assert.DoesNotContain("MaxRamGb", simJson);
            Assert.DoesNotContain("MaxDiskUsageGb", simJson);
            Assert.DoesNotContain("MinFreeDiskSpaceGb", simJson);
            Assert.DoesNotContain("TimeoutSeconds", System.Text.Json.JsonSerializer.Serialize(new OpenFoamOptions()));
            Assert.DoesNotContain("TimeoutSeconds", System.Text.Json.JsonSerializer.Serialize(new Su2SolverOptions()));
            Assert.DoesNotContain("TimeoutSeconds", System.Text.Json.JsonSerializer.Serialize(new GmshMesherOptions()));
            Assert.DoesNotContain("TimeoutSeconds", System.Text.Json.JsonSerializer.Serialize(new Gmsh2DMesherOptions()));

            // Pre-WP 7.5.5 fingerprint (only RandomSeed excluded) == current fingerprint for every CFD section.
            var current = ConfigFingerprint.Sections(context);
            var legacy = ConfigFingerprint.LegacySections(context);
            foreach (string section in new[] { "simulation.json", "solvers/openfoam.json", "solvers/su2.json", "solvers/gmsh.json" })
                Assert.Equal(legacy[section], current[section]);
            // FEM always serialized TimeoutSeconds (default 600): only that section differs from the legacy form.
            Assert.Equal(new[] { "solvers/fem.json" }, ConfigFingerprint.Differences(legacy, current));
        }

        [Fact]
        public void Setting_Or_Raising_Budgets_And_TimeoutSeconds_Never_Changes_The_Fingerprint()
        {
            ProjectContext before = Load("{ \"MaxIterations\": 3 }");
            ProjectContext after = Load(
                "{ \"MaxIterations\": 3, \"MaxWallTimeHours\": 12, \"MaxRamGb\": 64, "
                + "\"Storage\": { \"MaxDiskUsageGb\": 500, \"MinFreeDiskSpaceGb\": 20 } }",
                new Dictionary<string, string>
                {
                    ["openfoam"] = "{ \"TimeoutSeconds\": 7200 }",
                    ["su2"] = "{ \"TimeoutSeconds\": 3600 }",
                    ["gmsh"] = "{ \"TimeoutSeconds\": 900 }",
                    ["fem"] = "{ \"TimeoutSeconds\": 1800 }"
                });

            Assert.Equal(12f, after.Simulation.MaxWallTimeHours);
            Assert.Equal(500f, after.Simulation.Storage.MaxDiskUsageGb);

            var a = ConfigFingerprint.Sections(before);
            var b = ConfigFingerprint.Sections(after);
            Assert.Empty(ConfigFingerprint.Differences(a, b));
            Assert.Equal(ConfigFingerprint.Combine(a), ConfigFingerprint.Combine(b));
            Assert.Equal(ConfigFingerprint.SimulationHashWithoutMaxIterations(before), ConfigFingerprint.SimulationHashWithoutMaxIterations(after));

            // A physics change is still detected.
            ProjectContext physics = Load("{ \"MaxIterations\": 3, \"MachNumber\": 0.2 }");
            Assert.Equal(new[] { "simulation.json" }, ConfigFingerprint.Differences(a, ConfigFingerprint.Sections(physics)));
        }

        [Fact]
        public void Stage_TimeoutSeconds_In_Simulation_Stages_Are_Excluded_Too()
        {
            var a = ConfigFingerprint.Sections(Load(
                "{ \"Stages\": [ { \"Id\": \"Cfd\", \"Solver\": \"OpenFoam\", \"SolverOverrides\": { \"EndTime\": 500 } } ] }"));
            var b = ConfigFingerprint.Sections(Load(
                "{ \"Stages\": [ { \"Id\": \"Cfd\", \"Solver\": \"OpenFoam\", \"SolverOverrides\": { \"EndTime\": 500, \"TimeoutSeconds\": 60 } } ] }"));
            var c = ConfigFingerprint.Sections(Load(
                "{ \"Stages\": [ { \"Id\": \"Cfd\", \"Solver\": \"OpenFoam\", \"SolverOverrides\": { \"EndTime\": 900 } } ] }"));

            Assert.Empty(ConfigFingerprint.Differences(a, b));
            Assert.Equal(new[] { "simulation.json" }, ConfigFingerprint.Differences(a, c));
        }

        [Fact]
        public void Resume_After_A_Guard_Stop_With_Raised_Limits_And_Timeouts_Is_Accepted()
        {
            ProjectContext started = Load("{ \"MaxIterations\": 3, \"MaxWallTimeHours\": 1 }");
            string directory = Sub("resume_raised");
            RunJournal journal = RunJournal.StartNew(directory, RunResume.CreateHeader(
                "Test", 42, ConfigFingerprint.Sections(started), new RunInfoSource(), 3, ConfigFingerprint.SimulationHashWithoutMaxIterations(started)));
            journal.Append(1, 1, 1f, "", new Dictionary<string, float> { ["L"] = 1f }, new ModelRecord(), 12.5);

            ProjectContext raised = Load(
                "{ \"MaxIterations\": 3, \"MaxWallTimeHours\": 48, \"MaxRamGb\": 32, \"Storage\": { \"MaxDiskUsageGb\": 900 } }",
                new Dictionary<string, string> { ["openfoam"] = "{ \"TimeoutSeconds\": 600 }", ["fem"] = "{ \"TimeoutSeconds\": 60 }" });

            ResumePlan plan = RunResume.Prepare(
                directory, "Test", ConfigFingerprint.Sections(raised), 0, new RunInfoSource(), 3,
                ConfigFingerprint.SimulationHashWithoutMaxIterations(raised), ConfigFingerprint.LegacySections(raised));

            Assert.False(plan.AlreadyCompleted);
            Assert.Equal(1, plan.StoredSimulations);
        }

        [Fact]
        public void A_Journal_Written_Before_WP755_With_Fem_TimeoutSeconds_In_The_Hash_Stays_Resumable()
        {
            ProjectContext context = Load("{ \"MaxIterations\": 3 }");
            string directory = Sub("legacy_fem");
            // Old FluidForge: header holds the legacy fingerprint (FEM TimeoutSeconds = 600 hashed).
            RunJournal.StartNew(directory, RunResume.CreateHeader("Test", 7, ConfigFingerprint.LegacySections(context), new RunInfoSource()))
                .Append(1, 1, 1f, "", new Dictionary<string, float> { ["L"] = 1f }, new ModelRecord());

            var sections = ConfigFingerprint.Sections(context);
            Assert.Throws<InvalidOperationException>(() => RunResume.Prepare(directory, "Test", sections, 0, new RunInfoSource()));

            ResumePlan plan = RunResume.Prepare(directory, "Test", sections, 0, new RunInfoSource(),
                legacyConfigurationSections: ConfigFingerprint.LegacySections(context));
            Assert.NotNull(plan.Journal);
            plan.Journal!.MarkCompleted();

            // The header was upgraded to the current fingerprint: later resumes match directly.
            RunJournalContent rewritten = RunJournal.Read(RunJournal.PathFor(directory))!;
            Assert.Equal(sections["solvers/fem.json"], rewritten.Header.KonfigurationsAbschnitte["solvers/fem.json"]);
        }

        [Fact]
        public void Workflow_Step_Hash_Ignores_Solver_TimeoutSeconds_And_Accepts_Legacy_Hashes()
        {
            ProjectContext context = Load("{ \"MaxIterations\": 3 }", new Dictionary<string, string> { ["openfoam"] = "{ \"EndTime\": 500 }" });
            var step = new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize };
            string plain = WorkflowOrchestrator.ComputeStepConfigHash(step, context);
            Assert.Equal(WorkflowOrchestrator.ComputeLegacyStepConfigHash(step, context), plain); // unchanged without budget keys

            File.WriteAllText(Path.Combine(context.ProjectDirectory!, "solvers", "openfoam.json"), "{ \"EndTime\": 500, \"TimeoutSeconds\": 3600 }");
            Assert.Equal(plain, WorkflowOrchestrator.ComputeStepConfigHash(step, context));
            string legacyWithTimeout = WorkflowOrchestrator.ComputeLegacyStepConfigHash(step, context);
            Assert.NotEqual(plain, legacyWithTimeout);
            Assert.True(WorkflowOrchestrator.StepHashMatches(legacyWithTimeout, step, context));
            Assert.True(WorkflowOrchestrator.StepHashMatches(plain, step, context));

            File.WriteAllText(Path.Combine(context.ProjectDirectory!, "solvers", "openfoam.json"), "{ \"EndTime\": 900 }");
            Assert.False(WorkflowOrchestrator.StepHashMatches(plain, step, context));
        }

        // =====================================================================================================
        // 2. ResourceBudgetResolver
        // =====================================================================================================

        [Fact]
        public void Simulation_Json_Wins_And_Each_Unset_Field_Falls_Back_To_The_Brief()
        {
            var config = new SimulationConfig { MaxWallTimeHours = 6, Storage = new StorageConfig { MinFreeDiskSpaceGb = 10 } };
            var brief = new BriefBudget { MaxWallTimeHours = 48, MaxRamGb = 32, MaxDiskUsageGb = 250 };

            ResourceBudget budget = ResourceBudgetResolver.Resolve(config, brief);

            Assert.Equal(6, budget.MaxWallTimeHours);
            Assert.Equal(ResourceBudgetSources.Simulation, budget.WallTimeSource);
            Assert.Equal(32, budget.MaxRamGb);
            Assert.Equal(ResourceBudgetSources.Brief, budget.RamSource);
            Assert.Equal(250, budget.MaxDiskUsageGb);
            Assert.Equal(ResourceBudgetSources.Brief, budget.DiskSource);
            Assert.Equal(10, budget.MinFreeDiskSpaceGb);
        }

        [Fact]
        public void Without_Config_Or_Brief_Every_Limit_Is_Unlimited_And_Invalid_Values_Count_As_Unset()
        {
            Assert.False(ResourceBudgetResolver.Resolve(new SimulationConfig(), (BriefBudget?)null).HasAnyLimit);

            var config = new SimulationConfig { MaxWallTimeHours = 0, MaxRamGb = -4, Storage = new StorageConfig { MaxDiskUsageGb = float.NaN } };
            ResourceBudget budget = ResourceBudgetResolver.Resolve(config, new BriefBudget { MaxRamGb = 16 });
            Assert.Null(budget.MaxWallTimeHours);
            Assert.Equal(16, budget.MaxRamGb);     // invalid config value falls back to the brief
            Assert.Null(budget.MaxDiskUsageGb);
        }

        [Fact]
        public void The_Brief_Is_Read_From_The_Control_Room_Folder_Of_The_Project()
        {
            string project = Sub("brief_project");
            Directory.CreateDirectory(Path.Combine(project, ".control-room"));
            File.WriteAllText(ControlRoomPaths.BriefPath(project),
                "{ \"ProjectName\": \"X\", \"Budget\": { \"MaxIterations\": 5, \"VariantsPerIteration\": 2, \"MaxWallTimeHours\": 3.5, \"MaxDiskUsageGb\": 40 } }");

            ResourceBudget budget = ResourceBudgetResolver.Resolve(new SimulationConfig { MaxRamGb = 8 }, project);

            Assert.Equal(3.5, budget.MaxWallTimeHours);
            Assert.Equal(8, budget.MaxRamGb);
            Assert.Equal(40, budget.MaxDiskUsageGb);
            Assert.False(ResourceBudgetResolver.Resolve(new SimulationConfig(), Sub("no_brief")).HasAnyLimit);
        }

        // =====================================================================================================
        // 3. Wall-time guard (cumulative across --resume)
        // =====================================================================================================

        private sealed class FakeClock
        {
            public DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            public DateTime Read() => Now;
            public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
        }

        [Fact]
        public void Wall_Time_Guard_Counts_Earlier_Sessions_And_Stops_At_The_Limit()
        {
            var clock = new FakeClock();
            var guard = new ResourceGuardMonitor(new ResourceBudget(2, null, null, null), Root, priorElapsedSeconds: 3600, clock: clock.Read);

            Assert.Equal(3600, guard.RemainingWallTimeSeconds);
            clock.Advance(1800);
            guard.ThrowIfWallTimeExceeded();
            Assert.Equal(5400, guard.ElapsedSeconds);

            clock.Advance(1800);
            var stop = Assert.Throws<ResourceLimitException>(() => guard.ThrowIfWallTimeExceeded());
            Assert.Equal(ResourceLimitKind.WallTimeLimitExceeded, stop.Kind);
            Assert.Equal("WallTimeLimitExceeded", stop.StopReason);
            Assert.Equal(2.0, stop.Measured, 6);
            Assert.Same(stop, guard.Tripped);
            Assert.Contains("--resume", stop.Message);
            Assert.Equal(0, guard.RemainingWallTimeSeconds);
        }

        [Fact]
        public void A_Resume_With_The_Budget_Already_Used_Up_Asks_To_Raise_MaxWallTimeHours()
        {
            var guard = new ResourceGuardMonitor(new ResourceBudget(1, null, null, null), Root, priorElapsedSeconds: 3700, clock: new FakeClock().Read);
            var stop = Assert.Throws<ResourceLimitException>(() => guard.EnsureWallTimeAvailableAtStart());
            Assert.Equal(ResourceLimitKind.WallTimeLimitExceeded, stop.Kind);
            Assert.Contains("raise MaxWallTimeHours", stop.Message);
        }

        [Fact]
        public void Prior_Elapsed_Time_Uses_RunInfo_And_Falls_Back_To_The_Journal_Durations()
        {
            string directory = Sub("prior");
            RunJournal journal = RunJournal.StartNew(directory, RunResume.CreateHeader("T", 1, new SortedDictionary<string, string>(StringComparer.Ordinal), new RunInfoSource()));
            journal.Append(1, 1, 1f, "", new Dictionary<string, float>(), new ModelRecord(), 100);
            journal.Append(1, 2, 1f, "", new Dictionary<string, float>(), new ModelRecord(), 250);

            Assert.Equal(350, ResourceGuardMonitor.LoadPriorElapsedSeconds(null, new[] { directory }));
            Assert.Equal(900, ResourceGuardMonitor.LoadPriorElapsedSeconds(900, new[] { directory }));
            Assert.Equal(350, ResourceGuardMonitor.LoadPriorElapsedSeconds(120, new[] { directory })); // stale run-info after a hard kill
            Assert.Equal(0, ResourceGuardMonitor.LoadPriorElapsedSeconds(null, new[] { Sub("empty_journal") }));
        }

        // --- Level-1 loop integration (mocked geometry / solver, real optimizer, journal and guard) ---

        private sealed class TestFitness : IFitnessCalculator
        {
            public void CalculateFitness(ModelRecord record, SimulationConfig config)
                => record.Fitness = record.SimulationFailed || !record.PassiveParameters.TryGetValue("Drag", out float d) ? 0.0001f : 10f / (1f + d);
        }

        private sealed class Loop
        {
            public WorkflowController Controller = null!;
            public SimulationContext Context = null!;
            public int SolverCalls;
        }

        private static Loop BuildLoop(string directory, RunJournal? journal, ResourceGuardMonitor guard, Action? onSolve = null, StorageConfig? storage = null)
        {
            var loop = new Loop();
            var config = new SimulationConfig
            {
                MaxIterations = 3,
                VariantsPerIteration = 4,
                IdwVirtualSimulations = 200,
                BouncerEnabled = false,
                ChampionVerification = new ChampionVerificationConfig { Mode = "Off" },
                Storage = storage ?? new StorageConfig()
            };
            var project = new ProjectConfig
            {
                ProjectName = "Test",
                BaseParameters = new Dictionary<string, float> { ["Length"] = 100f },
                MaxDeviations = new Dictionary<string, float> { ["Length"] = 10f },
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["Length"] = (30f, 200f) }
            };
            loop.Context = new SimulationContext(config, project, directory);

            var geometry = new Mock<IGeometryGenerator>();
            geometry.Setup(g => g.GenerateAndExport(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<Dictionary<string, float>>(), It.IsAny<string>(), It.IsAny<SimulationConfig>()))
                .Returns((int i, int v, Dictionary<string, float> p, string d, SimulationConfig c) => new GeometryResult { StlPath = $"m_{i}_{v}.stl" });
            var mesher = new Mock<IMeshGenerator>();
            mesher.Setup(m => m.GenerateMesh(It.IsAny<MeshRequest>())).Returns((MeshRequest r) => $"mesh_{r.Iteration}_{r.Variant}");
            var solver = new Mock<ISimulationSolver>();
            solver.SetupGet(s => s.Name).Returns("Dummy");
            solver.Setup(s => s.Solve(It.IsAny<string>(), It.IsAny<ModelRecord>(), It.IsAny<SimulationConfig>(), It.IsAny<string>()))
                .Callback((string mesh, ModelRecord record, SimulationConfig c, string d) =>
                {
                    loop.SolverCalls++;
                    record.PassiveParameters["Drag"] = MathF.Abs(record.ActiveParameters["Length"] - 120f) / 50f;
                    onSolve?.Invoke();
                });

            var fitness = new TestFitness();
            loop.Controller = new WorkflowController(
                geometry.Object, new[] { new SolverStage(mesher.Object, solver.Object) },
                new ChampionValidator(fitness, RunSeed.ForValidator(11)),
                OptimizationAlgorithmFactory.Create("IdwBaseline", fitness, RunSeed.ForOptimizer(11)),
                loop.Context, new[] { "Drag" }, journal)
            {
                ResourceGuard = guard
            };
            return loop;
        }

        private static RunJournalHeader Header() => RunResume.CreateHeader(
            "Test", 11, new SortedDictionary<string, string>(StringComparer.Ordinal) { ["simulation.json"] = "sha256:t" }, new RunInfoSource());

        [Fact]
        public void Wall_Time_Stop_Is_Clean_And_Resumable_And_Raising_The_Limit_Continues_The_Run()
        {
            string directory = Sub("walltime_loop");
            var clock = new FakeClock();
            double persisted = 0;
            var guard = new ResourceGuardMonitor(new ResourceBudget(1, null, null, null), directory, 0, clock.Read)
            {
                PersistElapsed = s => persisted = s
            };
            RunJournal journal = RunJournal.StartNew(directory, Header());
            Loop first = BuildLoop(directory, journal, guard, onSolve: () => clock.Advance(600)); // 10 min per evaluation

            var stop = Assert.Throws<ResourceLimitException>(() => first.Controller.RunOptimization());

            Assert.Equal(ResourceLimitKind.WallTimeLimitExceeded, stop.Kind);
            Assert.Equal(6, first.SolverCalls);                          // 6 × 10 min = 1 h, the 7th never starts
            Assert.Equal(3600, persisted, 3);                            // cumulative time persisted for --resume
            RunJournalContent afterStop = RunJournal.Read(RunJournal.PathFor(directory))!;
            Assert.False(afterStop.Completed);                           // --resume must continue
            Assert.Equal(6, afterStop.Entries.Count);
            Assert.True(File.Exists(Path.Combine(directory, OutputConventions.ResultsCsvFileName)));
            JsonObject diagnose = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, DiagnoseWriter.FileName)))!.AsObject();
            Assert.Equal("WallTimeLimitExceeded", diagnose["StopReason"]!.GetValue<string>());
            Assert.Contains("MaxWallTimeHours", diagnose["StopMessage"]!.GetValue<string>());

            // Resume with the same limit: refused immediately with a clear hint.
            double prior = ResourceGuardMonitor.LoadPriorElapsedSeconds(persisted, new[] { directory });
            var sameLimit = new ResourceGuardMonitor(new ResourceBudget(1, null, null, null), directory, prior, new FakeClock().Read);
            RunJournal retry = RunJournal.Resume(directory, RunJournal.Read(RunJournal.PathFor(directory))!);
            Loop refused = BuildLoop(directory, retry, sameLimit);
            Assert.Contains("raise MaxWallTimeHours", Assert.Throws<ResourceLimitException>(() => refused.Controller.RunOptimization()).Message);
            Assert.Equal(0, refused.SolverCalls);

            // Resume with MaxWallTimeHours raised to 4 h: replays 6, computes the rest, completes.
            var clock2 = new FakeClock();
            var raised = new ResourceGuardMonitor(new ResourceBudget(4, null, null, null), directory, prior, clock2.Read);
            RunJournal resumed = RunJournal.Resume(directory, RunJournal.Read(RunJournal.PathFor(directory))!);
            Loop second = BuildLoop(directory, resumed, raised, onSolve: () => clock2.Advance(600));
            second.Controller.RunOptimization();
            resumed.MarkCompleted();

            Assert.Equal(6, resumed.ReplayedCount);
            Assert.Equal(12 - 6, second.SolverCalls);                    // 3 × 4 variants in total
            Assert.Equal(3600 + 6 * 600, raised.ElapsedSeconds, 3);      // cumulative across sessions
            Assert.True(RunJournal.Read(RunJournal.PathFor(directory))!.Completed);
        }

        [Fact]
        public void RunInfo_Records_StopReason_And_Elapsed_Time_And_A_Resume_Clears_The_Stop()
        {
            string directory = Sub("runinfo");
            RunInfoWriter.Write(directory, RunInfoWriter.Create("T", 1, Array.Empty<string>(), new RunInfoSource(), new Dictionary<string, string>(), "h"));
            Assert.DoesNotContain("StopReason", File.ReadAllText(RunInfoWriter.PathIn(directory))); // unset = not written

            RunInfoWriter.UpdateElapsed(directory, 1234.56);
            RunInfoWriter.Finish(directory, RunInfo.StatusAborted, "DiskLimitExceeded", "[BUDGET] disk", 2000);
            RunInfo stopped = RunInfoWriter.Read(directory)!;
            Assert.Equal("DiskLimitExceeded", stopped.StopReason);
            Assert.Equal("[BUDGET] disk", stopped.StopMessage);
            Assert.Equal(2000, stopped.ElapsedWallTimeSeconds);

            RunInfoWriter.AddResume(directory, 5);
            RunInfo resumed = RunInfoWriter.Read(directory)!;
            Assert.Null(resumed.StopReason);
            Assert.Null(resumed.StopMessage);
            Assert.Equal(2000, resumed.ElapsedWallTimeSeconds); // wall time is cumulative
        }

        // =====================================================================================================
        // 4. Disk guard
        // =====================================================================================================

        [Fact]
        public void Disk_Guard_Throttles_The_Directory_Walk_And_Forces_It_After_Heavy_Writes()
        {
            var clock = new FakeClock();
            long bytes = (long)(0.5 * Gb);
            var guard = new ResourceGuardMonitor(new ResourceBudget(null, null, 1, null), Root, 0, clock.Read, directorySize: _ => bytes);

            guard.ThrowIfDiskExceeded();
            Assert.Equal(1, guard.DiskWalkCount);

            bytes = (long)(2 * Gb);
            clock.Advance(10);
            guard.ThrowIfDiskExceeded();             // within 30 s: cached value, no walk
            Assert.Equal(1, guard.DiskWalkCount);

            var forced = Assert.Throws<ResourceLimitException>(() => guard.ThrowIfDiskExceeded(force: true));
            Assert.Equal(ResourceLimitKind.DiskLimitExceeded, forced.Kind);
            Assert.Equal(2, guard.DiskWalkCount);
            Assert.Equal(2.0, forced.Measured, 6);

            var throttled = new ResourceGuardMonitor(new ResourceBudget(null, null, 1, null), Root, 0, clock.Read, directorySize: _ => bytes);
            bytes = (long)(0.1 * Gb);
            throttled.ThrowIfDiskExceeded();
            bytes = (long)(3 * Gb);
            clock.Advance(31);                       // after the throttle interval the walk runs again
            Assert.Equal(ResourceLimitKind.DiskLimitExceeded, Assert.Throws<ResourceLimitException>(() => throttled.ThrowIfDiskExceeded()).Kind);
        }

        [Fact]
        public void Disk_Guard_Checks_Minimum_Free_Space_And_Measures_Real_Directories()
        {
            var guard = new ResourceGuardMonitor(new ResourceBudget(null, null, null, 10), Root, 0, new FakeClock().Read,
                directorySize: _ => 0, freeSpace: _ => (long)(4 * Gb));
            var stop = Assert.Throws<ResourceLimitException>(() => guard.ThrowIfDiskExceeded());
            Assert.Equal(ResourceLimitKind.DiskLimitExceeded, stop.Kind);
            Assert.Contains("MinFreeDiskSpaceGb", stop.Message);

            string dir = Sub("sizes");
            Directory.CreateDirectory(Path.Combine(dir, "nested"));
            File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[1000]);
            File.WriteAllBytes(Path.Combine(dir, "nested", "b.bin"), new byte[2345]);
            Assert.Equal(3345, ResourceGuardMonitor.DirectorySizeBytes(dir));
            Assert.Equal(0, ResourceGuardMonitor.DirectorySizeBytes(Path.Combine(dir, "missing")));
            Assert.NotNull(ResourceGuardMonitor.AvailableFreeSpaceBytes(dir));
        }

        [Fact]
        public void Disk_Limit_Stops_The_Loop_Hard_Without_Touching_Janitor_Or_Compaction_Settings()
        {
            string directory = Sub("disk_loop");
            long bytes = 0;
            var guard = new ResourceGuardMonitor(new ResourceBudget(null, null, 1, null), directory, 0, new FakeClock().Read, directorySize: _ => bytes);
            var storage = new StorageConfig { JanitorSchedule = "Off", CompactionMode = "Off", KeepHeavyArtifacts = "All" };
            RunJournal journal = RunJournal.StartNew(directory, Header());
            Loop loop = BuildLoop(directory, journal, guard, onSolve: () => bytes += (long)(0.3 * Gb), storage: storage);

            var stop = Assert.Throws<ResourceLimitException>(() => loop.Controller.RunOptimization());

            Assert.Equal(ResourceLimitKind.DiskLimitExceeded, stop.Kind);
            Assert.Equal(4, loop.SolverCalls);                  // 4 × 0.3 GB > 1 GB: forced check after the 4th heavy evaluation
            Assert.Equal(4, RunJournal.Read(RunJournal.PathFor(directory))!.Entries.Count); // the 4th result is kept
            Assert.False(RunJournal.Read(RunJournal.PathFor(directory))!.Completed);
            Assert.Same(storage, loop.Context.Config.Storage);
            Assert.Equal("Off", storage.JanitorSchedule);       // the guard never enables the janitor ...
            Assert.Equal("Off", storage.CompactionMode);        // ... nor compaction
            Assert.Equal("All", storage.KeepHeavyArtifacts);
            Assert.Equal(5, storage.KeepTopK);
        }

        // =====================================================================================================
        // 5. RAM watchdog (child process terminated, host alive)
        // =====================================================================================================

        private static Process StartSleep(int seconds)
        {
            var psi = new ProcessStartInfo("sleep", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            return Process.Start(psi)!;
        }

        [Fact]
        public void Ram_Watchdog_Terminates_Only_The_Child_And_Reports_RamLimitExceeded()
        {
            if (!OperatingSystem.IsLinux()) return;

            var sampledChildren = new List<int?>();
            int samples = 0;
            var guard = new ResourceGuardMonitor(new ResourceBudget(null, 4, null, null), Root, 0,
                ramSampler: child => { sampledChildren.Add(child); return ++samples >= 2 ? 9.5 : 1.0; })
            {
                WatchdogInterval = TimeSpan.FromMilliseconds(100)
            };

            using Process child = StartSleep(30);
            var timer = Stopwatch.StartNew();
            ProcessGuardResult result = ProcessExecutionGuard.WaitForExitWithGuards(child, 0, guard);

            Assert.Equal(ProcessGuardOutcome.RamExceeded, result.Outcome);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), $"took {timer.Elapsed}");
            Assert.True(child.HasExited);
            Assert.Contains(child.Id, sampledChildren.Where(c => c.HasValue).Select(c => c!.Value));
            Assert.Equal(ResourceLimitKind.RamLimitExceeded, result.Breach!.Kind);
            Assert.Same(result.Breach, guard.Tripped);
            Assert.Equal(9.5, result.Breach.Measured, 6);
            Assert.Equal(ResourceLimitKind.RamLimitExceeded, Assert.Throws<ResourceLimitException>(() => result.ThrowIfBreach()).Kind);
            Assert.False(Process.GetCurrentProcess().HasExited); // the FluidForge host keeps running
            Assert.Equal(ResourceLimitKind.RamLimitExceeded, Assert.Throws<ResourceLimitException>(() => guard.ThrowIfTripped()).Kind);
        }

        [Fact]
        public void A_Ram_Breach_Swallowed_By_A_Solver_Is_Not_Journaled_And_Stops_The_Loop()
        {
            string directory = Sub("ram_loop");
            int calls = 0;
            var guard = new ResourceGuardMonitor(new ResourceBudget(null, 4, null, null), directory, 0, new FakeClock().Read, ramSampler: _ => 1.0);
            RunJournal journal = RunJournal.StartNew(directory, Header());
            Loop loop = BuildLoop(directory, journal, guard, onSolve: () =>
            {
                if (++calls == 3)
                {
                    // What a solver runner does on a watchdog breach; the solver itself swallows the exception.
                    try { throw guard.Trip(guard.CheckRam() ?? new ResourceLimitException(ResourceLimitKind.RamLimitExceeded, "[BUDGET] RamLimitExceeded", 9, 4, "GB")); }
                    catch (ResourceLimitException) { /* swallowed like a generic solver failure */ }
                }
            });

            var stop = Assert.Throws<ResourceLimitException>(() => loop.Controller.RunOptimization());

            Assert.Equal(ResourceLimitKind.RamLimitExceeded, stop.Kind);
            Assert.Equal(2, RunJournal.Read(RunJournal.PathFor(directory))!.Entries.Count); // the killed evaluation is re-run on resume
            Assert.DoesNotContain(loop.Context.History, r => r.Variant == 3);
        }

        [Fact]
        public void Process_Tree_Sampler_Sums_VmRSS_Of_Host_And_All_Descendants_From_Proc()
        {
            var stat = new Dictionary<int, string>
            {
                [100] = "100 (dotnet) S 1 100 100 0",
                [200] = "200 (mpirun) S 100 200 200 0",
                [300] = "300 (simple Foam (rank)) R 200 300 300 0",
                [301] = "301 (simpleFoam) R 200 301 301 0",
                [400] = "400 (unrelated) S 1 400 400 0"
            };
            var status = new Dictionary<int, string>
            {
                [100] = "Name:\tdotnet\nVmRSS:\t  1048576 kB\n",
                [200] = "Name:\tmpirun\nVmRSS:\t     1024 kB\n",
                [300] = "Name:\tsimpleFoam\nVmRSS:\t  2097152 kB\n",
                [301] = "Name:\tsimpleFoam\nVmRSS:\t  2097152 kB\n",
                [400] = "Name:\tunrelated\nVmRSS:\t 99999999 kB\n"
            };
            var sampler = new ProcessTreeMemorySampler
            {
                IsLinux = () => true,
                HostPid = 100,
                EnumeratePids = () => stat.Keys,
                ReadStat = pid => stat.TryGetValue(pid, out string? s) ? s : null,
                ReadStatus = pid => status.TryGetValue(pid, out string? s) ? s : null,
                ReadSmapsRollup = _ => null // no smaps_rollup: VmRSS fallback
            };

            Assert.Equal(new[] { 200, 300, 301 }, sampler.GetDescendants(100));
            Assert.Equal((1048576L + 1024 + 2097152 + 2097152) * 1024, sampler.SampleBytes());
            Assert.Equal(200, ProcessTreeMemorySampler.ParseParentPid(stat[300]));
            Assert.Null(ProcessTreeMemorySampler.ParseVmRssBytes("Name:\tzombie\n"));

            var fallback = new ProcessTreeMemorySampler { IsLinux = () => false, HostPid = 1, WorkingSetOf = pid => pid == 1 ? 1000 : 500 };
            Assert.Equal(1500, fallback.SampleBytes(childPid: 7));
            Assert.Empty(fallback.GetDescendants(1));
        }

        [Fact]
        public void Sampler_Prefers_Pss_From_Smaps_Rollup_And_Falls_Back_To_VmRSS_Per_Process()
        {
            var stat = new Dictionary<int, string>
            {
                [10] = "10 (dotnet) S 1 10 10 0",
                [20] = "20 (rank0) R 10 20 20 0",
                [30] = "30 (rank1) R 10 30 30 0"
            };
            // Both ranks map the same 4 GB shared segment: VmRSS counts it twice, Pss splits it.
            var status = new Dictionary<int, string>
            {
                [10] = "VmRSS:\t  1000 kB\n",
                [20] = "VmRSS:\t  4194304 kB\n",
                [30] = "VmRSS:\t  4194304 kB\n"
            };
            var smaps = new Dictionary<int, string>
            {
                [20] = "Rss:\t  4194304 kB\nPss:\t  2097152 kB\nShared_Clean:\t 0 kB\n",
                [30] = "Rss:\t  4194304 kB\nPss:\t  2097152 kB\n"
                // PID 10: smaps_rollup missing -> VmRSS fallback
            };
            var sampler = new ProcessTreeMemorySampler
            {
                IsLinux = () => true,
                HostPid = 10,
                EnumeratePids = () => stat.Keys,
                ReadStat = pid => stat.TryGetValue(pid, out string? s) ? s : null,
                ReadStatus = pid => status.TryGetValue(pid, out string? s) ? s : null,
                ReadSmapsRollup = pid => smaps.TryGetValue(pid, out string? s) ? s : null
            };

            Assert.Equal((1000L + 2097152 + 2097152) * 1024, sampler.SampleBytes());          // (a) Pss summed, (b) host via VmRSS
            smaps[20] = "Rss:\t  4194304 kB\n";                                                // smaps_rollup without Pss:
            Assert.Equal((1000L + 4194304 + 2097152) * 1024, sampler.SampleBytes());          // -> VmRSS for that PID
        }

        // =====================================================================================================
        // 6. Process timeout (real short child processes)
        // =====================================================================================================

        [Fact]
        public void A_Sleeping_Child_Is_Terminated_By_TimeoutSeconds_Within_A_Few_Seconds()
        {
            if (!OperatingSystem.IsLinux()) return;

            using Process child = StartSleep(30);
            var timer = Stopwatch.StartNew();
            ProcessGuardResult result = ProcessExecutionGuard.WaitForExitWithGuards(child, 1, guard: null);

            Assert.Equal(ProcessGuardOutcome.TimedOut, result.Outcome);
            Assert.Null(result.Breach);
            Assert.True(child.HasExited);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(6), $"took {timer.Elapsed}");
        }

        [Fact]
        public void Killing_A_Process_Tree_Leaves_No_Orphaned_Descendants()
        {
            if (!OperatingSystem.IsLinux()) return;

            var psi = new ProcessStartInfo("bash", "-c \"sleep 30 & sleep 30 & wait\"") { UseShellExecute = false };
            using Process shell = Process.Start(psi)!;
            var sampler = new ProcessTreeMemorySampler();
            IReadOnlyList<int> children = Array.Empty<int>();
            for (int i = 0; i < 50 && children.Count < 2; i++)
            {
                System.Threading.Thread.Sleep(50);
                children = sampler.GetDescendants(shell.Id);
            }
            Assert.True(children.Count >= 2, "bash should have started two sleep children");

            ProcessExecutionGuard.KillProcessTree(shell, sampler: sampler);

            Assert.True(shell.HasExited);
            System.Threading.Thread.Sleep(200);
            foreach (int pid in children)
            {
                string? stat = sampler.ReadStat(pid);
                Assert.True(stat == null || stat.Contains(") Z ", StringComparison.Ordinal), $"descendant {pid} still alive: {stat}");
            }
        }

        private string FakeTool(string name)
        {
            string path = Path.Combine(Sub("tools"), name);
            File.WriteAllText(path, "#!/bin/sh\nsleep 30\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        [Fact]
        public void Su2_And_Gmsh_Runners_Honour_TimeoutSeconds()
        {
            if (!OperatingSystem.IsLinux()) return;
            string work = Sub("runner_work");

            var su2Config = new SimulationConfig { Su2Path = FakeTool("fake_su2"), MpiRunPath = "none", MpiCores = 1 };
            var timer = Stopwatch.StartNew();
            var (exitCode, output) = Su2ProcessRunner.ExecuteSu2Process(work, su2Config, runSu2Override: null, timeoutSeconds: 1);
            Assert.Equal(ProcessExecutionGuard.TimeoutExitCode, exitCode);
            Assert.Contains("TimeoutSeconds = 1", output);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(6), $"SU2 took {timer.Elapsed}");

            var gmshConfig = new SimulationConfig { GmshPath = FakeTool("fake_gmsh") };
            timer.Restart();
            GmshRunResult gmsh = GmshProcessRunner.Run(gmshConfig, "-3", work, Path.Combine(work, "x.geo"), captureOutput: true, timeoutSeconds: 1);
            Assert.Equal(ProcessExecutionGuard.TimeoutExitCode, gmsh.ExitCode);
            Assert.Contains("TimeoutSeconds", gmsh.FirstError);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(6), $"Gmsh took {timer.Elapsed}");
        }

        [Fact]
        public void The_Ambient_Guard_Scope_Is_Restored_After_Disposal()
        {
            var outer = new ResourceGuardMonitor(ResourceBudget.Unlimited, Root);
            var inner = new ResourceGuardMonitor(ResourceBudget.Unlimited, Root);
            Assert.Null(ResourceGuardScope.Current);
            using (ResourceGuardScope.Activate(outer))
            {
                Assert.Same(outer, ResourceGuardScope.Current);
                using (ResourceGuardScope.Activate(inner)) Assert.Same(inner, ResourceGuardScope.Current);
                Assert.Same(outer, ResourceGuardScope.Current);
            }
            Assert.Null(ResourceGuardScope.Current);
        }
    }
}
