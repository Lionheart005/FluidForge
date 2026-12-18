using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;
using FluidForge.Core.Specification;
using Moq;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 6 (6A.5): specification fingerprint, versioning with display classes, SpecChangePolicy, baseline run 0,
    /// honest outcome classification and change-card flags (plan §2a, §7 Silent Spec Change / Policy / Reference
    /// Verification / Negative Result tests). Deterministic and solver-free.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class SpecificationVersioningTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_spec_" + Guid.NewGuid().ToString("N"));
        private readonly string _work;

        public SpecificationVersioningTests()
        {
            Directory.CreateDirectory(_root);
            _work = Path.Combine(_root, "results");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private static string RepoRoot => ProjectPaths.ResolveRepositoryRoot() ?? throw new InvalidOperationException();

        /// <summary>Public project used as the specification fixture.</summary>
        private const string Fixture = "TwoTierRing";

        /// <summary>
        /// Copies the public fixture project into a temp projects root (so it can be edited) and adds a stress and a
        /// displacement limit to its <c>OptimizationTargets</c> (the requirements the versioning tests change).
        /// </summary>
        private string CopyProject(string name)
        {
            string dir = CopyProjectFolder(name);
            Replace(Path.Combine(dir, "project.json"), "\"OptimizationTargets\": {",
                "\"OptimizationTargets\": {\n    \"MaxVonMisesMPa\": 160.0,\n    \"MaxDisplacementMm\": 5.0,");
            return dir;
        }

        private string CopyProjectFolder(string name)
        {
            string source = Path.Combine(RepoRoot, "src", "projects", name);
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
            IProjectDefinition definition = ProjectRegistry.Discover(typeof(Program).Assembly).Resolve(name);
            ProjectContext context = OptimizeCommand.LoadConfiguration(definition, Path.Combine(_root, "projects"));
            definition.CreateStages(context); // loads solvers/*.json sections into context.Loaded
            return context;
        }

        private static void Replace(string file, string from, string to)
        {
            string text = File.ReadAllText(file);
            Assert.Contains(from, text);
            File.WriteAllText(file, text.Replace(from, to));
        }

        private static ModelRecord Record(int iteration, int variant, float drag, float mass, float stress, float stressLimit = 160f,
            float uDrag = 0f, bool failed = false)
        {
            var r = new ModelRecord { Iteration = iteration, Variant = variant, SimulationFailed = failed, Fitness = 1f / (1f + drag) };
            r.PassiveParameters["CfdWind_Drag"] = drag;
            r.PassiveParameters["FemStatic_MassKg"] = mass;
            if (uDrag > 0) r.PassiveParameters["CfdWind_Uncertainty_Drag"] = uDrag;
            r.Objectives.Add(new ObjectiveValue("Drag", drag, OptimizationDirection.Minimize));
            r.Objectives.Add(new ObjectiveValue("MassKg", mass, OptimizationDirection.Minimize));
            r.Constraints.Add(ConstraintEvaluation.AtMost("MaxVonMisesMPa", stress, stressLimit));
            r.Feasible = !failed && stress <= stressLimit;
            return r;
        }

        // ------------------------------------------------------------------ fingerprint

        [Fact]
        public void Fingerprint_Is_Stable_And_Ignores_Comments_And_Design_Space()
        {
            string dir = CopyProject(Fixture);
            SpecificationSnapshot a = SpecificationFingerprinter.Build(Load(Fixture));
            SpecificationSnapshot b = SpecificationFingerprinter.Build(Load(Fixture));
            Assert.Equal(a.Fingerprint, b.Fingerprint);
            Assert.StartsWith("sha256:", a.Fingerprint);
            Assert.Contains("TwoTierRingFitnessCalculator.cs", a.EvaluatorFiles);
            Assert.NotNull(a.WorkflowHash);
            Assert.NotEmpty(a.SetupHashes);

            // A comment in workflow.json is not a specification change.
            File.WriteAllText(Path.Combine(dir, "workflow.json"), "// reviewed\n" + File.ReadAllText(Path.Combine(dir, "workflow.json")));
            // Bounds are design space: logged, not versioned.
            Replace(Path.Combine(dir, "project.json"), "\"BranchingAlpha\":       { \"Min\": 0.22,", "\"BranchingAlpha\":       { \"Min\": 0.20,");
            SpecificationSnapshot c = SpecificationFingerprinter.Build(Load(Fixture));
            Assert.Equal(a.Fingerprint, c.Fingerprint);
            Assert.NotEqual(a.DesignSpaceHash, c.DesignSpaceHash);
        }

        [Fact]
        public void Machine_Settings_Do_Not_Change_The_Setup_Hash_But_Load_Cases_Do()
        {
            string dir = CopyProject(Fixture);
            SpecificationSnapshot a = SpecificationFingerprinter.Build(Load(Fixture));

            // Cores and tool paths describe the machine, not the problem.
            Replace(Path.Combine(dir, "simulation.json"), "\"MpiCores\": 8", "\"MpiCores\": 3");
            Replace(Path.Combine(dir, "solvers", "openfoam.json"), "\"Density\"", "\"MpiRunPath\": \"/opt/mpi/bin/mpirun\",\n  \"Density\"");
            SpecificationSnapshot b = SpecificationFingerprinter.Build(Load(Fixture));
            Assert.Equal(a.Fingerprint, b.Fingerprint);

            // The flow rate is part of the load case.
            Replace(Path.Combine(dir, "solvers", "openfoam.json"), "\"InletVolumetricFlowRate\": 0.00083333", "\"InletVolumetricFlowRate\": 0.0007");
            SpecificationSnapshot c = SpecificationFingerprinter.Build(Load(Fixture));
            Assert.NotEqual(a.Fingerprint, c.Fingerprint);
            List<SpecChange> diff = SpecificationDiff.Compare(a, c);
            SpecChange setup = Assert.Single(diff.Where(d => d.Category == "Setup"));
            Assert.Equal(SpecDisplayClasses.RequirementRelaxed, setup.DisplayClass);
        }

        // ------------------------------------------------------------------ silent spec change

        [Fact]
        public void Silent_Constraint_Relaxation_Creates_A_New_Red_Version()
        {
            string dir = CopyProject(Fixture);

            SpecTracker v1 = SpecTracker.Start(Load(Fixture), _work);
            Assert.Equal("v1", v1.Version);
            Assert.Equal("Reference", v1.Entry.ApprovalState); // no .control-room/: the first version is the reference
            var sim = new SimulationContext(new SimulationConfig(), new ProjectConfig { ProjectName = Fixture }, _work);
            ModelRecord r1 = Record(1, 1, drag: 10f, mass: 1f, stress: 150f);
            r1.SpecVersion = v1.Version;
            sim.History.Add(r1);
            v1.Update(sim);

            // Same configuration again: same version.
            Assert.Equal("v1", SpecTracker.Start(Load(Fixture), _work).Version);

            // Hand edit, no logbook entry: the stress limit used by the evaluator goes 160 -> 220.
            Replace(Path.Combine(dir, "project.json"), "\"MaxVonMisesMPa\": 160.0", "\"MaxVonMisesMPa\": 220.0");
            SpecTracker v2 = SpecTracker.Start(Load(Fixture), _work);
            Assert.Equal("v2", v2.Version);
            Assert.Equal("v1", v2.Entry.PreviousVersion);
            Assert.Contains(v2.Entry.ChangesFromPrevious, c => c.Category == "OptimizationTarget" && c.Text.Contains("160 → 220"));

            // Once the evaluator has reported its constraints, the diff names the relaxed limit: red.
            sim.History.Clear();
            ModelRecord r2 = Record(1, 1, drag: 8f, mass: 1f, stress: 200f, stressLimit: 220f);
            r2.SpecVersion = v2.Version;
            sim.History.Add(r2);
            JsonObject? outcome = v2.Update(sim);
            Assert.NotNull(outcome);
            Assert.Equal(SpecDisplayClasses.RequirementRelaxed, v2.Entry.DisplayClass);
            Assert.Contains(v2.Entry.ChangesFromPrevious, c => c.Category == "Constraint" && c.Text == "Constraint MaxVonMisesMPa: limit 160 → 220 (relaxed)");

            // results.csv carries the SpecVersion column.
            sim.ExportToCsv();
            string csv = File.ReadAllText(Path.Combine(_work, "results.csv"));
            Assert.EndsWith(";ResultGrade;SpecVersion", csv.Split('\n')[0].TrimEnd('\r'));
            Assert.Contains(";v2", csv.Split('\n')[1]);

            // Reference = first version: the new champion violates it and the card is flagged.
            Assert.Equal("first-version", v2.History.Reference.Source);
            Assert.False(v2.Entry.Flags!.MeetsReferenceRequirements);
            Assert.Equal("Flagged", v2.Entry.Flags.Verdict);

            SpecHistory stored = SpecHistory.Load(_work);
            Assert.Equal(new[] { "v1", "v2" }, stored.Versions.Select(v => v.Version));
            Assert.Equal("v2", stored.CurrentVersion);
        }

        /// <summary>
        /// K2 / E4: projects have no git history (SI-8). An evaluator change stores its code diff in the new version's
        /// entry of spec-history.json, and only the sources of the version that ran last are kept as the next basis.
        /// </summary>
        [Fact]
        public void Evaluator_Code_Change_Stores_Its_Diff_In_The_Spec_History()
        {
            string dir = CopyProject(Fixture);
            string evaluator = Path.Combine(dir, "TwoTierRingFitnessCalculator.cs");
            SpecTracker v1 = SpecTracker.Start(Load(Fixture), _work);
            Assert.Null(v1.Entry.EvaluatorDiff);
            Assert.Equal("v1", v1.History.EvaluatorSources!.Version);
            Assert.Contains("TwoTierRingFitnessCalculator.cs", v1.History.EvaluatorSources.Files.Keys);

            Replace(evaluator, "public const float MaxDisplacementLimitMm = 2.0f;", "public const float MaxDisplacementLimitMm = 3.0f;");
            SpecTracker v2 = SpecTracker.Start(Load(Fixture), _work);

            Assert.Equal("v2", v2.Version);
            Assert.Contains(v2.Entry.ChangesFromPrevious, c => c.Category == "EvaluatorCode" && c.Text == "Evaluator code changed (code diff in the change card)");
            string diff = v2.Entry.EvaluatorDiff!;
            Assert.StartsWith("--- a/TwoTierRingFitnessCalculator.cs\n+++ b/TwoTierRingFitnessCalculator.cs\n@@ ", diff);
            Assert.Contains("\n-        public const float MaxDisplacementLimitMm = 2.0f;\n+        public const float MaxDisplacementLimitMm = 3.0f;\n", diff);

            SpecHistory stored = SpecHistory.Load(_work);
            Assert.Equal(diff, stored.Find("v2")!.EvaluatorDiff);
            Assert.Equal("v2", stored.EvaluatorSources!.Version);
            Assert.Contains("MaxDisplacementLimitMm = 3.0f", stored.EvaluatorSources.Files["TwoTierRingFitnessCalculator.cs"]);

            // The same sources again: the same version, nothing new to diff.
            SpecTracker again = SpecTracker.Start(Load(Fixture), _work);
            Assert.Equal("v2", again.Version);
            Assert.Equal(diff, again.Entry.EvaluatorDiff);
        }

        [Fact]
        public void History_Without_Recorded_Sources_Says_Why_There_Is_No_Evaluator_Diff()
        {
            string dir = CopyProject(Fixture);
            SpecTracker.Start(Load(Fixture), _work);
            SpecHistory old = SpecHistory.Load(_work);
            old.EvaluatorSources = null; // as written before K2
            old.Save(_work);

            Replace(Path.Combine(dir, "TwoTierRingFitnessCalculator.cs"), "MaxDisplacementLimitMm = 2.0f;", "MaxDisplacementLimitMm = 3.0f;");
            SpecTracker v2 = SpecTracker.Start(Load(Fixture), _work);
            Assert.Null(v2.Entry.EvaluatorDiff);
            Assert.Contains("were not recorded", v2.Entry.EvaluatorDiffNote);
        }

        [Fact]
        public void Declared_Constraint_Relaxation_Is_Red_Immediately_And_Tightening_Is_Not()
        {
            var before = new SpecificationSnapshot
            {
                ConstraintsSource = "Declared",
                Constraints = { new SpecConstraint { Name = "MinWallMm", Kind = "AtLeast", Limit = 1.2f }, new SpecConstraint { Name = "MaxStress", Kind = "AtMost", Limit = 160 } }
            };
            var after = new SpecificationSnapshot
            {
                ConstraintsSource = "Declared",
                Constraints = { new SpecConstraint { Name = "MinWallMm", Kind = "AtLeast", Limit = 1.0f }, new SpecConstraint { Name = "MaxStress", Kind = "AtMost", Limit = 150 } }
            };
            List<SpecChange> diff = SpecificationDiff.Compare(before, after);
            Assert.Equal(SpecDisplayClasses.RequirementRelaxed, diff.Single(d => d.Item == "MinWallMm").DisplayClass);
            Assert.Equal(SpecDisplayClasses.ObjectiveChanged, diff.Single(d => d.Item == "MaxStress").DisplayClass);
            Assert.Contains("tightened", diff.Single(d => d.Item == "MaxStress").Text);
        }

        [Fact]
        public void Preset_Tier_Lowered_Is_Red_Raised_Is_Logged_Only()
        {
            var a = new SpecificationSnapshot { Presets = { ["(single stage)"] = "Internal3D:Turbulent:StandardFine" } };
            var b = new SpecificationSnapshot { Presets = { ["(single stage)"] = "Internal3D:Turbulent:FastAndDirty" } };
            Assert.Equal(SpecDisplayClasses.RequirementRelaxed, SpecificationDiff.Compare(a, b).Single().DisplayClass);
            Assert.Equal(SpecDisplayClasses.LoggedOnly, SpecificationDiff.Compare(b, a).Single().DisplayClass);
        }

        [Fact]
        public void Objective_Weight_Change_Is_Orange_With_Plain_Language()
        {
            var a = new SpecificationSnapshot { ObjectivesSource = "Observed", Objectives = { new SpecObjective { Name = "MassKg", Weight = 0.5f } } };
            var b = new SpecificationSnapshot { ObjectivesSource = "Declared", Objectives = { new SpecObjective { Name = "MassKg", Weight = 0.3f } } };
            SpecChange change = SpecificationDiff.Compare(a, b).Single();
            Assert.Equal(SpecDisplayClasses.ObjectiveChanged, change.DisplayClass);
            Assert.Equal("Weight MassKg 0.5 → 0.3", change.Text);
        }

        [Fact]
        public void Failed_Variants_Are_Never_A_Champion_And_Setup_Changes_Keep_Flag_One_Pending()
        {
            var entry = new SpecVersionEntry { Version = "v2", PreviousVersion = "v1" };
            ChangeCardFlags none = SpecTracker.ComputeFlags(entry, null, new List<SpecObjective>(), new List<SpecConstraint>());
            Assert.Null(none.MeetsReferenceRequirements);
            Assert.Equal("Pending", none.Verdict);

            entry.Champion = new SpecChampion { Id = "Gen1_Var1", Objectives = { ["Drag"] = 1 } };
            entry.ChangesFromPrevious.Add(new SpecChange { Category = "Setup", Item = "solvers/openfoam.json", DisplayClass = SpecDisplayClasses.RequirementRelaxed });
            ChangeCardFlags setup = SpecTracker.ComputeFlags(entry, null, new List<SpecObjective>(), new List<SpecConstraint>());
            Assert.Null(setup.MeetsReferenceRequirements);
            Assert.Contains(setup.Notes, n => n.Contains("re-evaluation under the reference setup"));
        }

        [Fact]
        public void Update_Ignores_Failed_Records_When_Choosing_The_Version_Champion()
        {
            CopyProject(Fixture);
            SpecTracker t = SpecTracker.Start(Load(Fixture), _work);
            var sim = new SimulationContext(new SimulationConfig(), new ProjectConfig { ProjectName = Fixture }, _work);
            ModelRecord failed = Record(1, 1, drag: 1f, mass: 1f, stress: 0f, failed: true);
            failed.SpecVersion = t.Version;
            sim.History.Add(failed);
            t.Update(sim);
            Assert.Null(t.Entry.Champion);
            ModelRecord ok = Record(1, 2, drag: 9f, mass: 1f, stress: 100f);
            ok.SpecVersion = t.Version;
            sim.History.Add(ok);
            t.Update(sim);
            Assert.Equal("Gen1_Var2", t.Entry.Champion!.Id);
        }

        // ------------------------------------------------------------------ policy

        private void WriteLock(string projectDir, string policy, BaselineSpec? baseline = null)
        {
            Directory.CreateDirectory(ControlRoomPaths.DirectoryFor(projectDir));
            File.WriteAllText(ControlRoomPaths.LockPath(projectDir), ControlRoomFiles.Serialize(new ConstraintsLock
            {
                Project = Fixture,
                SignedOffUtc = "2026-12-18T00:00:00Z",
                SpecChangePolicy = policy,
                Baseline = baseline ?? new BaselineSpec { Mode = BaselineModes.Nominal },
                Presets = new BriefPresets { Fem = "Fem:StaticLinear:StandardFine" },
                Objectives = { new BriefObjective { Name = "Drag" }, new BriefObjective { Name = "MassKg" } },
                Constraints = { new BriefConstraint { Name = "MaxVonMisesMPa", Kind = "AtMost", Limit = 160 } }
            }));
        }

        private static void Approve(string projectDir, string fingerprint, string decision)
        {
            Directory.CreateDirectory(ControlRoomPaths.DirectoryFor(projectDir));
            ApprovalsFile approvals = ControlRoomFiles.ReadApprovals(projectDir);
            approvals.Decisions.Add(new SpecApproval { Fingerprint = fingerprint, Decision = decision, TimestampUtc = "2026-12-18T01:00:00Z" });
            File.WriteAllText(ControlRoomPaths.ApprovalsPath(projectDir), ControlRoomFiles.Serialize(approvals));
        }

        [Fact]
        public void Autonomous_Run_Continues_And_ApprovalRequired_Run_Pauses_Until_Approved()
        {
            foreach (string policy in new[] { SpecChangePolicies.Autonomous, SpecChangePolicies.ApprovalRequired })
            {
                string dir = CopyProject(Fixture);
                WriteLock(dir, policy);
                string work = Path.Combine(_root, "work_" + policy);
                SpecTracker.Start(Load(Fixture), work); // v1 (matches the brief or not; approve it explicitly)
                Approve(dir, SpecHistory.Load(work).Versions[0].Fingerprint, ApprovalDecisions.Approve);

                Replace(Path.Combine(dir, "project.json"), "\"MaxVonMisesMPa\": 160.0", "\"MaxVonMisesMPa\": 220.0");
                int sleeps = 0;
                SpecTracker v2 = null!;
                v2 = SpecTracker.Start(Load(Fixture), work, sleep: _ =>
                {
                    sleeps++;
                    if (sleeps == 3) Approve(dir, v2.Fingerprint, ApprovalDecisions.Approve);
                }, pollInterval: TimeSpan.Zero);
                Assert.Equal("v2", v2.Version);

                v2.BeforeEvaluation();
                v2.BeforeEvaluation();
                if (policy == SpecChangePolicies.Autonomous)
                {
                    Assert.Equal(0, sleeps);
                    Assert.False(File.Exists(Path.Combine(work, SpecApprovalGate.PauseFileName)));
                }
                else
                {
                    Assert.Equal(3, sleeps); // paused at the first evaluation, released by the approval
                    Assert.False(File.Exists(Path.Combine(work, SpecApprovalGate.PauseFileName)));
                }
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void Rejected_Specification_Stops_An_ApprovalRequired_Run()
        {
            string dir = CopyProject(Fixture);
            WriteLock(dir, SpecChangePolicies.ApprovalRequired);
            SpecTracker t = SpecTracker.Start(Load(Fixture), _work, sleep: _ => { }, pollInterval: TimeSpan.Zero);
            Approve(dir, t.Fingerprint, ApprovalDecisions.Reject);
            var ex = Assert.Throws<InvalidOperationException>(() => t.BeforeEvaluation());
            Assert.StartsWith("[SPEC]", ex.Message);
            Assert.Contains("Rejected", File.ReadAllText(Path.Combine(_work, SpecApprovalGate.PauseFileName)));
        }

        [Fact]
        public void Acknowledged_Version_Becomes_The_Reference()
        {
            string dir = CopyProject(Fixture);
            SpecTracker.Start(Load(Fixture), _work);
            Replace(Path.Combine(dir, "project.json"), "\"MaxVonMisesMPa\": 160.0", "\"MaxVonMisesMPa\": 220.0");
            SpecTracker v2 = SpecTracker.Start(Load(Fixture), _work);
            Approve(dir, v2.Fingerprint, ApprovalDecisions.Acknowledge);
            SpecTracker again = SpecTracker.Start(Load(Fixture), _work);
            Assert.Equal("acknowledged", again.History.Reference.Source);
            Assert.Equal("v2", again.History.Reference.SpecVersion);
            Assert.Equal("Reference", again.Entry.ApprovalState);
            Assert.Empty(again.Entry.ChangesFromReference);
        }

        // ------------------------------------------------------------------ baseline & outcome

        private static readonly List<SpecObjective> DragMass = new()
        {
            new SpecObjective { Name = "Drag", Direction = "Minimize" },
            new SpecObjective { Name = "MassKg", Direction = "Minimize" }
        };

        private static readonly List<SpecConstraint> Stress160 = new() { new SpecConstraint { Name = "MaxVonMisesMPa", Kind = "AtMost", Limit = 160 } };

        [Fact]
        public void Negative_Result_Within_The_Uncertainty_Band_Is_Not_An_Improvement()
        {
            var records = new List<ModelRecord>
            {
                Record(0, 0, drag: 10.0f, mass: 1.0f, stress: 120f, uDrag: 0.02f),  // baseline
                Record(1, 1, drag: 9.8f, mass: 1.0f, stress: 120f, uDrag: 0.02f),   // 2 % better, band ≈ 5.7 %
                Record(1, 2, drag: 12f, mass: 0.9f, stress: 170f)                   // infeasible under reference
            };
            RunOutcome outcome = OutcomeClassifier.Classify(records, DragMass, Stress160);
            Assert.Equal(OutcomeClasses.NoSignificantImprovement, outcome.Classification);
            Assert.Equal("Gen1_Var1", outcome.BestId);
            ObjectiveGain drag = outcome.Gains.Single(g => g.Objective == "Drag");
            Assert.Equal(0.02, drag.RelativeGain, 6);
            Assert.Equal(2 * Math.Sqrt(2 * 0.02 * 0.02), drag.Band, 4);
            Assert.False(drag.Significant);
        }

        [Fact]
        public void Gain_Beyond_The_Band_Without_Losses_Is_Improved()
        {
            var records = new List<ModelRecord>
            {
                Record(0, 0, drag: 10.0f, mass: 1.0f, stress: 120f, uDrag: 0.01f),
                Record(1, 1, drag: 8.0f, mass: 1.0f, stress: 150f, uDrag: 0.01f)
            };
            RunOutcome outcome = OutcomeClassifier.Classify(records, DragMass, Stress160, minSignificantImprovement: 0.03);
            Assert.Equal(OutcomeClasses.Improved, outcome.Classification);
            Assert.True(outcome.Gains.Single(g => g.Objective == "Drag").Significant);
        }

        [Fact]
        public void Significantly_Worse_Objective_Blocks_Improved()
        {
            var records = new List<ModelRecord>
            {
                Record(0, 0, drag: 10.0f, mass: 1.0f, stress: 120f),
                Record(1, 1, drag: 8.0f, mass: 1.5f, stress: 150f)
            };
            Assert.Equal(OutcomeClasses.NoSignificantImprovement, OutcomeClassifier.Classify(records, DragMass, Stress160).Classification);
        }

        [Fact]
        public void No_Variant_Meeting_The_Reference_Is_Infeasible_And_No_Baseline_Is_Not_Classified()
        {
            var infeasible = new List<ModelRecord> { Record(0, 0, 10, 1, 120), Record(1, 1, 8, 1, 200, stressLimit: 220f), Record(1, 2, 8, 1, 0, failed: true) };
            RunOutcome a = OutcomeClassifier.Classify(infeasible, DragMass, Stress160);
            Assert.Equal(OutcomeClasses.Infeasible, a.Classification);

            RunOutcome b = OutcomeClassifier.Classify(new List<ModelRecord> { Record(1, 1, 8, 1, 120) }, DragMass, Stress160);
            Assert.Equal(OutcomeClasses.NotClassified, b.Classification);
            Assert.Contains("no baseline", b.Reason);
        }

        [Fact]
        public void Documented_Fem_Accuracy_Matches_The_Fem_Benchmark_Suite()
        {
            foreach (string preset in FluidForge.Solvers.Fem.Verification.FemBenchmarkSuite.Presets)
                Assert.Equal(FluidForge.Solvers.Fem.Verification.FemBenchmarkSuite.ToleranceFor(preset), PresetAccuracy.DocumentedRelativeAccuracy(preset));
            Assert.Null(PresetAccuracy.DocumentedRelativeAccuracy("Internal3D:Turbulent:StandardFine"));
        }

        // ------------------------------------------------------------------ controller integration

        [Fact]
        public void Controller_Evaluates_Baseline_First_Stamps_SpecVersion_And_Writes_Diagnostics()
        {
            Directory.CreateDirectory(_work);
            var config = new SimulationConfig
            {
                MaxIterations = 1,
                VariantsPerIteration = 2,
                TargetPicoGkSize = 50f,
                ChampionVerification = new ChampionVerificationConfig { Mode = "Off" }
            };
            var project = new ProjectConfig
            {
                ProjectName = "Test",
                BaseParameters = new Dictionary<string, float> { ["Length"] = 100f },
                MaxDeviations = new Dictionary<string, float> { ["Length"] = 5f },
                ParameterBounds = new Dictionary<string, (float Min, float Max)> { ["Length"] = (30f, 200f) }
            };
            var context = new SimulationContext(config, project, _work);

            var geometry = new Mock<IGeometryGenerator>();
            geometry.Setup(g => g.GenerateAndExport(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<Dictionary<string, float>>(), It.IsAny<string>(), It.IsAny<SimulationConfig>()))
                .Returns((int i, int v, Dictionary<string, float> p, string d, SimulationConfig c) => new GeometryResult { StlPath = $"m_{i}_{v}.stl" });
            var optimizer = new Mock<IOptimizationAlgorithm>();
            optimizer.SetupGet(o => o.Name).Returns("Stub");
            optimizer.Setup(o => o.GenerateParameters(It.IsAny<SimulationContext>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns((SimulationContext c, int i, int v, int m) => new Dictionary<string, float> { ["Length"] = 100f + v });
            optimizer.Setup(o => o.EvaluateAndSelectBest(It.IsAny<List<ModelRecord>>(), It.IsAny<SimulationContext>()))
                .Returns((List<ModelRecord> rs, SimulationContext c) => { foreach (var r in rs) r.Fitness = r.Variant + 1; return rs.OrderByDescending(r => r.Fitness).First(); });
            var validator = new Mock<IModelValidator>();
            validator.Setup(v => v.ValidateChampion(It.IsAny<List<ModelRecord>>(), It.IsAny<SimulationConfig>(), It.IsAny<Func<Dictionary<string, float>, ModelRecord>>()))
                .Returns((List<ModelRecord> c, SimulationConfig cfg, Func<Dictionary<string, float>, ModelRecord> re) => c.OrderByDescending(r => r.Fitness).First());
            var solver = new Mock<ISimulationSolver>();
            solver.SetupGet(s => s.Name).Returns("S");
            var mesher = new Mock<IMeshGenerator>();
            mesher.Setup(m => m.GenerateMesh(It.IsAny<MeshRequest>())).Returns("mesh.su2");

            int calls = 0;
            var controller = new WorkflowController(geometry.Object, new[] { new SolverStage(mesher.Object, solver.Object) }, validator.Object, optimizer.Object, context)
            {
                SpecVersion = "v7",
                BeforeEvaluation = () => calls++,
                BaselineParameters = new Dictionary<string, float> { ["Length"] = 100f },
                OutcomeProvider = _ => new JsonObject { ["Classification"] = "Test" }
            };
            controller.RunOptimization();

            Assert.Equal(3, calls); // baseline + 2 variants
            Assert.Equal(0, context.History[0].Iteration);
            Assert.Equal(0, context.History[0].Variant);
            Assert.All(context.History, r => Assert.Equal("v7", r.SpecVersion));

            JsonObject diagnose = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(_work, DiagnoseWriter.FileName)))!;
            Assert.Equal(3, diagnose["Counts"]!["Total"]!.GetValue<int>());
            Assert.Equal("Test", diagnose["Outcome"]!["Classification"]!.GetValue<string>());
            Assert.Equal(3, diagnose["SpecVersions"]!["v7"]!.GetValue<int>());
        }

        // ------------------------------------------------------------------ declarative objectives

        [Fact]
        public void Declarative_Evaluator_Reads_Metrics_With_Fallbacks_And_Transforms()
        {
            var evaluator = new DeclarativeObjectiveEvaluator(
                new List<ObjectiveDeclaration>
                {
                    new() { Name = "Drag", Metric = "CfdWind_Drag", Transform = "Abs" },
                    new() { Name = "MassKg", Metric = "FemStatic_MassKg", FallbackMetrics = { "FemStatic_Fem_MassKg" }, Weight = 2f }
                },
                new List<ConstraintDeclaration> { new() { Name = "MaxVonMisesMPa", Metric = "FemStatic_MaxVonMisesMPa", AtMost = 160f } });

            var r = new ModelRecord();
            r.PassiveParameters["CfdWind_Drag"] = -3f;
            r.PassiveParameters["FemStatic_Fem_MassKg"] = 0.4f;
            r.PassiveParameters["FemStatic_MaxVonMisesMPa"] = 170f;
            evaluator.CalculateFitness(r, new SimulationConfig());
            Assert.Equal(3f, r.Objectives.Single(o => o.Name == "Drag").Value);
            Assert.Equal(0.4f, r.Objectives.Single(o => o.Name == "MassKg").Value);
            Assert.False(r.Feasible);
            Assert.Equal(EvaluationFailureStage.PostConstraint, r.FailedStage);

            var missing = new ModelRecord();
            evaluator.CalculateFitness(missing, new SimulationConfig());
            Assert.Equal(ObjectiveEvaluatorBase.DefaultFailedFitness, missing.Fitness);

            Assert.Throws<InvalidOperationException>(() => new DeclarativeObjectiveEvaluator(
                new List<ObjectiveDeclaration> { new() { Name = "X" } },
                new List<ConstraintDeclaration> { new() { Name = "Y", AtMost = 1, AtLeast = 0 } }));
        }

        [Fact]
        public void Declared_Objectives_In_Project_Json_Enter_The_Fingerprint()
        {
            string dir = CopyProject(Fixture);
            string a = SpecificationFingerprinter.Build(Load(Fixture)).Fingerprint;
            Replace(Path.Combine(dir, "project.json"), "\"DimensionalParameters\": []",
                "\"DimensionalParameters\": [], \"Objectives\": [ { \"Name\": \"Drag\", \"Metric\": \"CfdWind_Drag\", \"Transform\": \"Abs\" } ], \"Constraints\": [ { \"Name\": \"MaxVonMisesMPa\", \"AtMost\": 160 } ]");
            SpecificationSnapshot b = SpecificationFingerprinter.Build(Load(Fixture));
            Assert.Equal("Declared", b.ObjectivesSource);
            Assert.Equal("Declared", b.ConstraintsSource);
            Assert.NotEqual(a, b.Fingerprint);
        }

        // ------------------------------------------------------------------ backward compatibility

        [Fact]
        public void Results_Csv_Without_SpecVersion_Still_Reads()
        {
            Directory.CreateDirectory(_work);
            string path = Path.Combine(_work, "results.csv");
            File.WriteAllText(path,
                "Iteration;Variant;Length;Volume;Fitness;StlPath;MeshPath;SimulationFailed;Disqualified;Feasible;FailedStage;FidelityLevel;Obj_Drag;Con_Stress_Margin;ResultGrade\n"
                + "1;1;100;5.0;0.5;a.stl;;0;0;1;None;High;10.0;3.0;Exploration\n"
                + "1;2;110;6.0;0.0001;b.stl;;1;0;0;Mesh;High;;;Exploration\n");
            var rows = ResultsCsvReader.Read(path, new[] { "Length" });
            Assert.Equal(2, rows.Count);
            Assert.Null(rows[0].SpecVersion);
            Assert.Equal(100f, rows[0].Record.ActiveParameters["Length"]);
            Assert.Equal(5f, rows[0].Record.PassiveParameters["Volume"]);
            Assert.Equal(EvaluationFailureStage.Mesh, rows[1].Record.FailedStage);
            Assert.True(rows[1].Record.SimulationFailed);
            Assert.Equal(3f, rows[0].Record.Constraints.Single().Margin);
        }
    }
}
