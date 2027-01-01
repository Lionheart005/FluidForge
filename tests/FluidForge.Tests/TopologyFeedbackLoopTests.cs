using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Topology;
using FluidForge.Solvers.Fem.Verification;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5-FEM.2B acceptance criteria of the CalculiX → grower feedback loop (<see cref="TopologyFeedbackOrchestrator"/>):
    /// under-designed part within 3 corrections (warm start p = 3, β = 2, fresh MMA), oversized part saves material and stops
    /// when the minimum thickness governs, sharp-corner singularity is reported and never chased, impossible case ends
    /// "not feasible in this design space" after form 0 + repulsion form 1 with the blocking requirement, determinism, and a
    /// real native grower + PicoGK + CalculiX feedback cycle.
    /// </summary>
    [Collection("NativeGrower")]
    public sealed class TopologyFeedbackLoopTests : TempDirectoryTest
    {
        private readonly ITestOutputHelper _output;

        public TopologyFeedbackLoopTests(ITestOutputHelper output) => _output = output;

        // ------------------------------------------------------------------------------------------------------------
        // Deterministic fakes: material = base / ComplianceLimitScale (+ reinforcement), CalculiX S derived from material
        // ------------------------------------------------------------------------------------------------------------

        private sealed class FakeGrower : ITopologyOptimizer
        {
            private readonly double _baseMaterial;
            private readonly Func<double, bool>? _minThicknessGoverns;
            public readonly List<TopologyFeedback?> Requests = new();

            public FakeGrower(double baseMaterial, Func<double, bool>? minThicknessGoverns = null)
            {
                _baseMaterial = baseMaterial;
                _minThicknessGoverns = minThicknessGoverns;
            }

            public string BackendName => "Fake";

            public CandidateRecord Optimize(TopologyOptimizationRequest request)
            {
                TopologyFeedback? fb = request.Feedback;
                Requests.Add(fb);
                double material = _baseMaterial / (fb?.ComplianceLimitScale ?? 1.0) + 2.0 * (fb?.ReinforcementRegions.Count ?? 0);
                CandidateRecord c = request.Candidate.Clone();
                c.Metrics["TopoOpt_MaterialPercent"] = (float)material;
                c.Metrics["TopoOpt_MinMemberSizeMm"] = 2f;
                c.Metrics["TopoOpt_MinimumThicknessGoverns"] = _minThicknessGoverns?.Invoke(material) == true ? 1f : 0f;
                c.Artifacts[VoxelDensityField.ArtifactKey] = Path.Combine(request.StepWorkingDirectory, "density_field.ffdf");
                return c;
            }
        }

        /// <summary>CalculiX stand-in: (material, fullCheck) → Fem_* metrics.</summary>
        private static Func<CandidateRecord, bool, CandidateRecord> Evaluator(Func<double, bool, Dictionary<string, float>> metrics, List<bool>? calls = null)
            => (candidate, full) =>
            {
                calls?.Add(full);
                CandidateRecord c = candidate.Clone();
                foreach (var kv in metrics(c.Metrics["TopoOpt_MaterialPercent"], full)) c.Metrics[kv.Key] = kv.Value;
                return c;
            };

        private static Dictionary<string, float> Fem(double s, double vm = 100, double p99 = 90, double singular = 0, double u = 0.1)
            => new()
            {
                ["Fem_MinSafetyFactor"] = (float)s,
                ["Fem_MaxVonMisesMPa"] = (float)vm,
                ["Fem_VonMisesP99MPa"] = (float)p99,
                ["Fem_MaxDisplacementMm"] = (float)u,
                ["Fem_PeakStressX"] = 10f, ["Fem_PeakStressY"] = 4f, ["Fem_PeakStressZ"] = 2f,
                ["Fem_StressSingularityDetected"] = (float)singular
            };

        private TopologyFeedbackResult RunLoop(TopologyFeedbackConfig cfg, FakeGrower grower, Func<CandidateRecord, bool, CandidateRecord> evaluate, string name)
        {
            var ctx = new ProjectContext("Feedback", null, null, SimulationConfig.CreateDefault(), new ProjectConfig { ProjectName = "Feedback" });
            var topo = new WorkflowStepConfig { Id = "topo", Type = WorkflowStepType.TopologyOptimize, Backend = "Fake" };
            var loop = new TopologyFeedbackOrchestrator(cfg, grower, topo, null, null, ctx, evaluate, Sub(name))
            {
                Clock = () => 0.0,
                Log = _output.WriteLine
            };
            TopologyFeedbackResult r = loop.Run(new CandidateRecord { CandidateId = "Bracket" });
            foreach (TopologyFeedbackCycleRecord c in r.Journal)
                _output.WriteLine(Inv($"F{c.FormIndex} C{c.CycleIndex}: {c.Diagnosis} -> {c.Action}, scale {c.ComplianceLimitScale:G4}, material {c.MaterialPercent:G4}, S {c.MinSafetyFactor:G4}, full {c.FullConvergenceCheck}"));
            _output.WriteLine(r.Status);
            Assert.True(File.Exists(Path.Combine(Sub(name), TopologyFeedbackOrchestrator.JournalFileName)));
            return r;
        }

        // ------------------------------------------------------------------------------------------------------------
        // 1. Under-designed part
        // ------------------------------------------------------------------------------------------------------------

        [Fact]
        public void Underdesigned_Bracket_Reaches_Required_Safety_Factor_Within_Three_Corrections_With_Warm_Start()
        {
            var grower = new FakeGrower(20.0);
            var calls = new List<bool>();
            // S = material² / 1000: 20 % → S = 0.4 (required 1.5) → damped tightening (clamp 0.5) → 40 % → S = 1.6
            TopologyFeedbackResult r = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5 },
                grower, Evaluator((m, _) => Fem(m * m / 1000.0), calls), "under");

            Assert.True(r.Feasible, r.Status);
            Assert.Equal("feasible", r.Status);
            int corrections = r.Journal.Count(c => c.Action is TopologyFeedbackAction.TightenLimits or TopologyFeedbackAction.Reinforce or TopologyFeedbackAction.RelaxLimits);
            Assert.InRange(corrections, 1, 3);
            Assert.Equal(1, r.FormsTried);
            Assert.All(r.Journal.Take(r.Journal.Count - 1), c => Assert.Equal(TopologyFeedbackDiagnosis.TooWeak, c.Diagnosis));
            Assert.True(r.Journal[^1].FullConvergenceCheck, "an accepted design must be verified with h vs. h/1.5");
            Assert.True(r.Journal[^1].MinSafetyFactor >= 1.5);
            Assert.Contains(true, calls);
            Assert.False(calls[0], "the first loop evaluation runs the single production mesh");

            // corrections warm-start from the last x at beta = 2 and tighten monotonically
            Assert.Null(grower.Requests[0]!.WarmStartFieldPath);
            for (int i = 1; i < grower.Requests.Count; i++)
            {
                TopologyFeedback fb = grower.Requests[i]!;
                Assert.NotNull(fb.WarmStartFieldPath);
                Assert.Equal(2.0, fb.WarmStartBeta);
                Assert.True(fb.ComplianceLimitScale < grower.Requests[i - 1]!.ComplianceLimitScale);
                Assert.InRange(fb.ComplianceLimitScale / grower.Requests[i - 1]!.ComplianceLimitScale, 0.5, 1.5);
            }
        }

        [Fact]
        public void Native_Grower_Warm_Start_Keeps_P3_Restarts_Beta2_With_Fresh_Mma_And_Reinforces_In_Design_Space()
        {
            (VoxelGrid grid, IncompatibleVoxelElement element, VoxelLoadCase[] cases) = Cantilever(16, 6, 10);
            NativeGrowerResult cold = new NativeGrowerEngine(grid, element, cases, new GrowerConfig { MinMemberSizeMm = 3.0, MaxDegreeOfParallelism = 2 }).Run();
            Assert.True(cold.History[0].Penalty < 3.0, "the cold start runs the penalty continuation");

            var warmEngine = new NativeGrowerEngine(grid, element, cases, new GrowerConfig
            {
                MinMemberSizeMm = 3.0,
                MaxDegreeOfParallelism = 2,
                InitialDesignX = cold.DesignVariables,
                ComplianceLimitScale = 0.8,
                ReinforcementRegions = new[] { (8.0, 3.0, 9.0, 2.0) }
            });
            NativeGrowerResult warm = warmEngine.Run();
            _output.WriteLine(Inv($"cold: {cold.Iterations} it, {cold.Metrics["TopoOpt_MaterialPercent"]:F2} %; warm (x0.8): {warm.Iterations} it, {warm.Metrics["TopoOpt_MaterialPercent"]:F2} %, reinforced {warmEngine.ReinforcedVoxels}"));

            Assert.Equal(3.0, warmEngine.InitialPenalty);
            Assert.Equal(2.0, warmEngine.InitialBeta);
            Assert.Equal(0, warmEngine.MmaIterationsAtStart);
            Assert.Equal(3.0, warm.History[0].Penalty);
            Assert.Equal(2.0, warm.History[0].Beta);
            Assert.Equal(1.0, warm.Metrics["TopoOpt_WarmStart"]);
            Assert.True(warmEngine.ReinforcedVoxels > 0);
            Assert.Equal((double)warmEngine.ReinforcedVoxels, warm.Metrics["TopoOpt_ReinforcedVoxels"]);
            // reinforced voxels are solid, the active set (design space) is unchanged
            Assert.Equal(grid.ActiveElementCount, warm.Grid.ActiveElementCount);
            int reinforcedSolid = Enumerable.Range(0, warm.Grid.ActiveElementCount).Count(a => warm.Grid.ActiveNonDesign[a] && warm.Solid[a]);
            Assert.Equal(warmEngine.ReinforcedVoxels, reinforcedSolid);
        }

        // ------------------------------------------------------------------------------------------------------------
        // 2. Oversized part
        // ------------------------------------------------------------------------------------------------------------

        [Fact]
        public void Oversized_Bracket_Loses_Material_Passes_And_Stops_When_Minimum_Thickness_Governs()
        {
            // S = material / 5: 40 % → S = 8 (> 1.5 x 1.5) → relax x1.5 → 26.7 % → relax → 17.8 % (d_min governs below 20 %)
            var grower = new FakeGrower(40.0, m => m < 20.0);
            TopologyFeedbackResult r = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5 },
                grower, Evaluator((m, _) => Fem(m / 5.0)), "over");

            Assert.True(r.Feasible, r.Status);
            Assert.Contains(r.Journal, c => c.Action == TopologyFeedbackAction.RelaxLimits && c.Diagnosis == TopologyFeedbackDiagnosis.Oversized);
            TopologyFeedbackCycleRecord last = r.Journal[^1];
            Assert.Equal(TopologyFeedbackDiagnosis.MinimumThicknessGoverns, last.Diagnosis);
            Assert.Equal(TopologyFeedbackAction.Accept, last.Action);
            Assert.True(r.BestMaterialPercent < 0.5 * r.Journal[0].MaterialPercent, "significant material saving");
            Assert.True(last.MinSafetyFactor >= 1.5 && last.FullConvergenceCheck);
            Assert.True(r.BestCandidate!.Metrics["TopoOpt_FeedbackFeasible"] == 1f);
            Assert.Equal((float)r.BestMaterialPercent!.Value, r.BestCandidate.Metrics["TopoOpt_FeedbackBestMaterialPercent"]);
        }

        [Fact]
        public void Relaxation_That_Breaks_The_Requirement_Keeps_The_Best_Verified_Design()
        {
            // S = material^2 / 400 (oversized above 1.1 x 1.5): 60 % → 9 → x1.5 → 40 % → 4 → x1.5 → 26.7 % → 1.78 → x1.19 → 22.5 % → 1.27 < 1.5
            var grower = new FakeGrower(60.0);
            TopologyFeedbackResult r = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5, MaxCorrections = 5, OversizedSafetyFactorMultiplier = 1.1 },
                grower, Evaluator((m, _) => Fem(m * m / 400.0)), "overshoot");
            Assert.True(r.Feasible, r.Status);
            Assert.Equal(TopologyFeedbackAction.Stop, r.Journal[^1].Action);
            Assert.False(r.Journal[^1].Feasible);
            double bestVerified = r.Journal.Where(c => c.Feasible && c.FullConvergenceCheck).Min(c => c.MaterialPercent!.Value);
            Assert.Equal(bestVerified, r.BestMaterialPercent!.Value, 6);
            Assert.True(r.BestCandidate!.Metrics["Fem_MinSafetyFactor"] >= 1.5f);
        }

        // ------------------------------------------------------------------------------------------------------------
        // 3. Sharp-corner singularity
        // ------------------------------------------------------------------------------------------------------------

        [Fact]
        public void Sharp_Corner_Singularity_Is_Reported_And_Never_Chased_By_Reinforcement()
        {
            // single mesh: strongly localized peak (hot-spot pattern); the h vs. h/1.5 check flags a singularity and the
            // singularity-cleaned safety factor is sufficient → accepted without any reinforcement
            var grower = new FakeGrower(30.0);
            TopologyFeedbackResult ok = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5 },
                grower, Evaluator((m, full) => full ? Fem(1.8, vm: 120, p99: 100, singular: 1) : Fem(0.9, vm: 400, p99: 100)), "corner_ok");
            Assert.True(ok.Feasible, ok.Status);
            Assert.Single(ok.Journal);
            Assert.Equal(TopologyFeedbackDiagnosis.StressSingularity, ok.Journal[0].Diagnosis);
            Assert.True(ok.Journal[0].SingularityDetected);
            Assert.Contains("singularity", ok.Journal[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(ok.Journal, c => c.Action == TopologyFeedbackAction.Reinforce);

            // the singularity stays and the cleaned stress is not enough: still never reinforced, the budget ends the loop
            var grower2 = new FakeGrower(30.0);
            TopologyFeedbackResult bad = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5, MaxRepulsionForms = 0 },
                grower2, Evaluator((m, full) => Fem(full ? 1.0 : 0.6, vm: 400, p99: 100, singular: full ? 1 : 0)), "corner_bad");
            Assert.DoesNotContain(bad.Journal, c => c.Action == TopologyFeedbackAction.Reinforce);
            Assert.All(grower2.Requests, fb => Assert.Empty(fb?.ReinforcementRegions ?? Array.Empty<TopologyReinforcementRegion>()));
            Assert.All(bad.Journal, c => Assert.True(c.SingularityDetected));
            Assert.True(bad.Journal.Count <= 4);
        }

        [Fact]
        public void Local_Hot_Spot_Without_Singularity_Is_Reinforced_At_Its_World_Position()
        {
            var grower = new FakeGrower(30.0);
            // localized peak, confirmed by the double-mesh check (no singularity); one reinforcement (+2 %) fixes it
            TopologyFeedbackResult r = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5 },
                grower, Evaluator((m, _) => m > 31 ? Fem(1.6) : Fem(1.0, vm: 300, p99: 100)), "hotspot");
            Assert.True(r.Feasible, r.Status);
            Assert.Equal(TopologyFeedbackAction.Reinforce, r.Journal[0].Action);
            Assert.True(r.Journal[0].FullConvergenceCheck);
            TopologyReinforcementRegion region = grower.Requests[1]!.ReinforcementRegions.Single();
            Assert.Equal(new TopologyReinforcementRegion(10, 4, 2, 2), region); // peak coordinate in world mm, radius d_min
        }

        // ------------------------------------------------------------------------------------------------------------
        // 4. Impossible case
        // ------------------------------------------------------------------------------------------------------------

        [Fact]
        public void Impossible_Case_Tries_Form0_And_Repulsion_Form1_Then_Reports_Not_Feasible_With_Blocking_Requirement()
        {
            var grower = new FakeGrower(30.0);
            TopologyFeedbackResult r = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5 },
                grower, Evaluator((_, _) => Fem(0.4)), "impossible");

            Assert.False(r.Feasible);
            Assert.StartsWith(TopologyFeedbackResult.NotFeasibleStatus, r.Status);
            Assert.Equal("MinSafetyFactor", r.BlockingRequirement);
            Assert.Equal(2, r.FormsTried);
            Assert.Equal(8, r.Cycles);
            Assert.Equal(4, r.Journal.Count(c => c.FormIndex == 0));
            Assert.Equal(4, r.Journal.Count(c => c.FormIndex == 1));
            Assert.Equal(TopologyFeedbackAction.DiscardForm, r.Journal.Last(c => c.FormIndex == 0).Action);

            // form 1: repulsion from form 0's field, cold start (no warm start, scales reset, no old reinforcement)
            TopologyFeedback form1 = grower.Requests[4]!;
            Assert.Equal(1, form1.FormIndex);
            Assert.Equal(0, form1.CycleIndex);
            Assert.Equal(grower.Requests[3]!.WarmStartFieldPath!.Replace("cycle2", "cycle3"), form1.RepulsionFieldPath);
            Assert.Null(form1.WarmStartFieldPath);
            Assert.Equal(1.0, form1.ComplianceLimitScale);
            Assert.Empty(form1.ReinforcementRegions);
            Assert.False(r.BestCandidate!.Feasible);
            Assert.Equal(0f, r.BestCandidate.Metrics["TopoOpt_FeedbackFeasible"]);
            Assert.Equal(8f, r.BestCandidate.Metrics["TopoOpt_FeedbackCycles"]);
            Assert.Equal(2f, r.BestCandidate.Metrics["TopoOpt_FeedbackFormsTried"]);

            // displacement as the blocking requirement
            TopologyFeedbackResult d = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5, AllowedDisplacementMm = 0.1, MaxRepulsionForms = 1 },
                new FakeGrower(30.0), Evaluator((_, _) => Fem(5.0, u: 1.0)), "impossible_u");
            Assert.StartsWith(TopologyFeedbackResult.NotFeasibleStatus, d.Status);
            Assert.Equal("MaxDisplacementMm", d.BlockingRequirement);
        }

        [Fact]
        public void Time_Budget_Stops_Between_Cycles_With_Best_Verified_Fallback()
        {
            double now = 0.0;
            var grower = new FakeGrower(20.0);
            var ctx = new ProjectContext("Feedback", null, null, SimulationConfig.CreateDefault(), new ProjectConfig { ProjectName = "Feedback" });
            var topo = new WorkflowStepConfig { Id = "topo", Type = WorkflowStepType.TopologyOptimize, Backend = "Fake" };
            var loop = new TopologyFeedbackOrchestrator(new TopologyFeedbackConfig { Enabled = true, TimeoutSeconds = 25 }, grower, topo, null, null, ctx,
                (c, full) => { now += 10; return Evaluator((m, _) => Fem(m / 30.0))(c, full); }, Sub("timeout"))
            { Clock = () => now };
            TopologyFeedbackResult r = loop.Run(new CandidateRecord { CandidateId = "B" });
            Assert.False(r.Feasible);
            Assert.StartsWith("stopped (feedback TimeoutSeconds", r.Status);
            Assert.True(r.Cycles < 4);
        }

        // ------------------------------------------------------------------------------------------------------------
        // 5. Determinism
        // ------------------------------------------------------------------------------------------------------------

        [Fact]
        public void Repeated_Runs_Give_Identical_Cycles_Scales_Materials_And_Results()
        {
            string Journal(string name)
            {
                TopologyFeedbackResult r = RunLoop(new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5, HotSpotConcentrationRatio = 2.0 },
                    new FakeGrower(25.0), Evaluator((m, full) => Fem(m / 27.0, vm: m < 40 ? 250 : 100, p99: 100)), name);
                foreach (TopologyFeedbackCycleRecord c in r.Journal) c.ElapsedSeconds = 0;
                return JsonSerializer.Serialize(new { r.Status, r.Feasible, r.Cycles, r.FormsTried, r.BestMaterialPercent, r.BlockingRequirement, r.Journal });
            }
            string a = Journal("det_a"), b = Journal("det_b");
            _output.WriteLine(a);
            Assert.Equal(a, b);
        }

        [Fact]
        public void Steps_Resolve_Along_The_Input_Chain_And_Invalid_References_Are_Rejected()
        {
            var steps = new[]
            {
                new WorkflowStepConfig { Id = "opt", Type = WorkflowStepType.Optimize },
                new WorkflowStepConfig { Id = "topo", Type = WorkflowStepType.TopologyOptimize, InputStep = "opt", Backend = "NativeAmGrower" },
                new WorkflowStepConfig { Id = "recon", Type = WorkflowStepType.Transform, InputStep = "topo", Transformer = "PicoGkSimpReconstruct" },
                new WorkflowStepConfig { Id = "fem", Type = WorkflowStepType.Evaluate, InputStep = "recon", FeedbackLoop = new TopologyFeedbackConfig { Enabled = true } }
            };
            var byId = steps.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            Assert.True(TopologyFeedbackOrchestrator.TryResolveSteps(steps[3], byId, out var t, out var rc, out _));
            Assert.Equal("topo", t!.Id);
            Assert.Equal("recon", rc!.Id);

            steps[3].FeedbackLoop!.TopologyStepId = "recon";
            Assert.False(TopologyFeedbackOrchestrator.TryResolveSteps(steps[3], byId, out _, out _, out string? problem));
            Assert.Contains("not a TopologyOptimize step", problem);
        }

        // ------------------------------------------------------------------------------------------------------------
        // 6. End-to-end: native grower + PicoGK + Gmsh/CalculiX
        // ------------------------------------------------------------------------------------------------------------

        [Fact]
        [Trait("Category", "FemIntegration")]
        public void EndToEnd_Oversized_Beam_Native_Grower_PicoGk_CalculiX_Saves_Material_And_Passes()
        {
            string geomDir = Sub("e2e_geom");
            string envStl = Path.Combine(geomDir, "envelope.stl");
            string ndStl = Path.Combine(geomDir, "non_design.stl");
            string zonesPath = Path.Combine(geomDir, "zones.json");
            StlWriter.WriteBinary(envStl, BenchmarkGeometry.Box(0, 20, 0, 8, 0, 10));
            var nd = new List<StlTriangle>();
            nd.AddRange(BenchmarkGeometry.Box(0, 2, 0, 8, 0, 10));
            nd.AddRange(BenchmarkGeometry.Box(18, 20, 0, 8, 0, 4));
            StlWriter.WriteBinary(ndStl, nd);
            var zones = new List<BoundaryZoneSpec>
            {
                new("root", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: new Vector3(0f, 4f, 5f), Axis: Vector3.UnitX, LengthMm: 0.4f),
                new("tip", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(20f, 4f, 2f), Axis: Vector3.UnitX, LengthMm: 0.4f)
            };
            File.WriteAllText(zonesPath, JsonSerializer.Serialize(new
            {
                boundaryZones = zones.Select(z => new
                {
                    name = z.Name, role = z.Role.ToString(), shape = z.Shape.ToString(),
                    origin = new[] { z.Origin.X, z.Origin.Y, z.Origin.Z }, axis = new[] { z.Axis.X, z.Axis.Y, z.Axis.Z }, lengthMm = z.LengthMm
                })
            }));
            var bcs = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -40.0 } }
            };
            var growerFem = new FemOptions { Material = new FemMaterialOptions { Preset = FemBenchmarkSuite.Material }, BoundaryConditions = bcs };

            var ctx = new ProjectContext("FeedbackE2E", null, null, SimulationConfig.CreateDefault(), new ProjectConfig { ProjectName = "FeedbackE2E" });
            var topo = new WorkflowStepConfig
            {
                Id = "grow", Type = WorkflowStepType.TopologyOptimize, Backend = VoxelSimpTopologyOptimizer.DefaultBackendName,
                BuildDirection = new[] { 0f, 0f, 1f }, NonDesignArtifact = "geometry.non_design",
                Options = new JsonObject
                {
                    ["MinThicknessMm"] = 3.0, ["VoxelSizeMm"] = 1.0, ["SelfWeight"] = false,
                    ["MaxIterations"] = 90, ["MaxDegreeOfParallelism"] = 2
                }
            };
            var recon = new WorkflowStepConfig
            {
                Id = "recon", Type = WorkflowStepType.Transform, Transformer = SimpReconstructionTransformer.DefaultName,
                Options = new JsonObject { ["SmoothMm"] = 0.0, ["CutMinZMm"] = 0.0, ["PrintBedZ"] = 0.0, ["DetectFloatingStarts"] = true }
            };

            int evalCount = 0;
            CandidateRecord Evaluate(CandidateRecord design, bool full)
            {
                string dir = Sub(Inv($"e2e_fem_{++evalCount}_{(full ? "full" : "single")}"));
                FemOptions o = FemBenchmarkSuite.LoadPresetOptions("Fem:StaticLinear:Medium");
                o.Material = new FemMaterialOptions { Preset = FemBenchmarkSuite.Material };
                o.GravityMmS2 = null;
                o.Threads = 4;
                o.MeshConvergenceCheck = full;
                o.BoundaryConditions = bcs;
                var geo = new GeometryResult { StlPath = design.Artifacts["geometry.solid"], MeshUnit = "mm" };
                geo.BoundaryZones.AddRange(zones);
                var sim = SimulationConfig.CreateDefault();
                string meshInp = new GmshFemMesher(o).GenerateMesh(new MeshRequest(geo.StlPath, 1, evalCount, sim, 1.0f, dir, Geometry: geo));
                var record = new ModelRecord { Iteration = 1, Variant = evalCount };
                new CalculixSolver(o).Solve(meshInp, record, sim, dir);
                CandidateRecord c = design.Clone();
                foreach (var kv in record.PassiveParameters) c.Metrics[kv.Key] = kv.Value;
                return c;
            }

            var cfg = new TopologyFeedbackConfig { Enabled = true, RequiredSafetyFactor = 1.5, MaxCorrections = 2, MaxRepulsionForms = 0 };
            var loop = new TopologyFeedbackOrchestrator(cfg, new VoxelSimpTopologyOptimizer(femOptionsOverride: growerFem), topo, new SimpReconstructionTransformer(), recon, ctx, Evaluate, Sub("e2e_loop"))
            { Log = _output.WriteLine };
            var source = new CandidateRecord
            {
                CandidateId = "Beam",
                Artifacts =
                {
                    [VoxelSimpTopologyOptimizer.DesignEnvelopeArtifactKey] = envStl,
                    ["geometry.non_design"] = ndStl,
                    [OutputConventions.ZonesManifestArtifactKey] = zonesPath
                }
            };

            TopologyFeedbackResult r = null!;
            VascularVoxelBuilderTests.RunPicoGk(voxelSizeMm: 0.25f, () => r = loop.Run(source));
            foreach (TopologyFeedbackCycleRecord c in r.Journal)
                _output.WriteLine(Inv($"F{c.FormIndex} C{c.CycleIndex}: {c.Diagnosis} -> {c.Action}, material {c.MaterialPercent:F2} %, S {c.MinSafetyFactor:G4}, peak ({string.Join(", ", c.PeakStressLocationMm ?? Array.Empty<double>())})"));
            _output.WriteLine(r.Status);

            Assert.True(r.Feasible, r.Status);
            Assert.True(r.Journal[0].Diagnosis == TopologyFeedbackDiagnosis.Oversized, "the 2.5 x c_solid first design is heavily oversized for 200 N");
            Assert.Contains(r.Journal, c => c.Action == TopologyFeedbackAction.RelaxLimits);
            Assert.True(r.BestMaterialPercent < r.Journal[0].MaterialPercent, "the feedback loop must reduce the material");
            CandidateRecord best = r.BestCandidate!;
            Assert.True(best.Metrics["Fem_MinSafetyFactor"] >= 1.5f);
            Assert.True(best.Metrics.ContainsKey("Fem_MeshConverged"), "the accepted design carries the h vs. h/1.5 check");
            Assert.True(best.Metrics.ContainsKey("Fem_PeakStressX") && best.Metrics.ContainsKey("Fem_PeakStressZ"));
            Assert.InRange(best.Metrics["Fem_PeakStressX"], -0.5f, 20.5f);
            Assert.Equal(1.0f, best.Metrics["TopoOpt_WarmStart"]);
        }

        // ------------------------------------------------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------------------------------------------------

        private static (VoxelGrid, IncompatibleVoxelElement, VoxelLoadCase[]) Cantilever(int nx, int ny, int nz)
        {
            var active = new bool[nx * ny * nz];
            Array.Fill(active, true);
            VoxelGrid grid = VoxelGrid.FromMasks(nx, ny, nz, new[] { 0.0, 0.0, 0.0 }, 1.0, null, active);
            var zones = new List<BoundaryZoneSpec>
            {
                new("wall", BoundaryZoneRole.Mount, BoundaryZoneShape.Box, Origin: new Vector3(0, ny / 2f, nz / 2f), SizeMm: new Vector3(0, ny, nz)),
                new("tip", BoundaryZoneRole.Mount, BoundaryZoneShape.Box, Origin: new Vector3(nx, ny / 2f, nz / 2f), SizeMm: new Vector3(0, 4, 4))
            };
            var lc = new FemLoadCaseSpec
            {
                BoundaryConditions = new()
                {
                    new() { Zone = "wall", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -100.0 } }
                }
            };
            ResolvedFemMaterial mat = new FemMaterialOptions { Preset = FemBenchmarkSuite.Material, Model = FemMaterialModel.IsotropicLinear }.ResolveEffective();
            VoxelLoadCase load = VoxelBoundaryConditions.BuildLoadCase(grid, lc, zones, mat.DensityTonnePerMm3);
            return (grid, IncompatibleVoxelElement.ForMaterial(1.0, mat), new[] { load });
        }

        private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }
}
