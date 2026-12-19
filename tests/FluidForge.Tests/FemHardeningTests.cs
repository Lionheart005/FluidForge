using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 5.1 WP1/WP2/WP3 unit tests that need no external tools: relative sizing, wall-thickness estimation,
    /// element validity (two-sided), physics gates (two-sided), solver-log scan, stress aggregates.
    /// </summary>
    public sealed class FemHardeningTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fem_hardening_" + Guid.NewGuid().ToString("N"));

        public FemHardeningTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        // ---------------- WP1: wall thickness + relative sizing ----------------

        [Theory]
        [InlineData(100, 4, 2, 2.0)]
        [InlineData(100, 10, 10, 10.0)]
        [InlineData(10, 1, 1, 1.0)]
        [InlineData(1000, 100, 100, 100.0)]
        public void WallThicknessEstimator_Finds_The_Thin_Direction_Of_A_Box(double lx, double ly, double lz, double expected)
        {
            SurfaceGeometryStats stats = WallThicknessEstimator.Analyze(BenchmarkGeometry.Box(0, lx, 0, ly, 0, lz));
            Assert.Equal(expected, stats.MinWallThicknessMm, 2);
            Assert.Equal(lx * ly * lz, stats.VolumeMm3, 1);
            Assert.Equal(Math.Sqrt(lx * lx + ly * ly + lz * lz), stats.BBoxDiagonalMm, 2);
        }

        [Fact]
        public void WallThicknessEstimator_Finds_The_Wall_Of_A_Tube_And_Ignores_Inside_Out_Winding()
        {
            List<StlTriangle> tube = BenchmarkGeometry.QuarterAnnulus(30, 32, 0, 40, 72);
            Assert.Equal(2.0, WallThicknessEstimator.Analyze(tube).MinWallThicknessMm, 1);

            var flipped = tube.Select(t => new StlTriangle(t.A, t.C, t.B)).ToList();
            Assert.Equal(2.0, WallThicknessEstimator.Analyze(flipped).MinWallThicknessMm, 1);
        }

        [Fact]
        public void ResolveSizing_Is_Governed_By_Thickness_Or_Length_And_Scales_Linearly()
        {
            var options = new FemOptions { ElementsPerCharacteristicLength = 25, ElementsThroughThickness = 2 };
            var mesher = new GmshFemMesher(options);

            SurfaceGeometryStats strut = WallThicknessEstimator.Analyze(BenchmarkGeometry.Box(0, 100, 0, 4, 0, 2));
            FemSizing s1 = mesher.ResolveSizing(strut);
            Assert.Equal(1.0, s1.TargetMm, 3);              // t_min / n_t = 2 / 2
            Assert.Equal("wall thickness", s1.GovernedBy);
            Assert.Equal(0.25, s1.MinMm, 3);                // h / 4

            SurfaceGeometryStats block = WallThicknessEstimator.Analyze(BenchmarkGeometry.Box(0, 100, 0, 100, 0, 100));
            FemSizing s2 = mesher.ResolveSizing(block);
            Assert.Equal(Math.Sqrt(3) * 100 / 25, s2.TargetMm, 2); // L_ref / N_L
            Assert.Equal("characteristic length", s2.GovernedBy);

            // Scale invariance: the same part at x10 gets a 10x larger element size and the same element count
            SurfaceGeometryStats big = WallThicknessEstimator.Analyze(BenchmarkGeometry.Box(0, 1000, 0, 40, 0, 20));
            FemSizing s3 = mesher.ResolveSizing(big);
            Assert.Equal(10.0 * s1.TargetMm, s3.TargetMm, 2);
            Assert.InRange(s3.EstimatedElements, s1.EstimatedElements - 1, s1.EstimatedElements + 1);
        }

        [Fact]
        public void ResolveSizing_Absolute_Override_Is_Marked()
        {
            var mesher = new GmshFemMesher(new FemOptions { TargetElementSizeMm = 3.0 });
            FemSizing s = mesher.ResolveSizing(WallThicknessEstimator.Analyze(BenchmarkGeometry.Box(0, 100, 0, 10, 0, 10)));
            Assert.Equal(3.0, s.TargetMm, 6);
            Assert.Equal("Absolute", s.Mode);
        }

        [Theory]
        [InlineData(ElementBudgetPolicy.Fail, false)]
        [InlineData(ElementBudgetPolicy.ScaleToFit, false)]
        [InlineData(ElementBudgetPolicy.ScaleToFit, true)]
        public void GenerateMesh_Fails_Fast_With_Shell_Hint_When_The_Element_Budget_Is_Exceeded(ElementBudgetPolicy policy, bool convergenceCheck)
        {
            // 1 m x 1 m x 1 mm panel: 3 elements through 1 mm -> 270 M elements -> fail before Gmsh runs.
            // ScaleToFit would need h = 1.8 mm > t_min = 1 mm, so it must reject the panel as well.
            string stl = Path.Combine(_dir, "panel.stl");
            StlWriter.WriteBinary(stl, BenchmarkGeometry.Box(0, 1000, 0, 1000, 0, 1));
            var options = new FemOptions
            {
                ElementsThroughThickness = 3, ElementsPerCharacteristicLength = 50, MaxElements = 2_000_000,
                ElementBudgetPolicy = policy, MeshConvergenceCheck = convergenceCheck
            };
            var mesher = new GmshFemMesher(options, new ThrowingRunner());
            var ex = Assert.Throws<MeshGenerationException>(() =>
                mesher.GenerateMesh(new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1.0f, _dir)));
            Assert.Equal("FemTooManyElements", ex.ReasonCode);
            Assert.Contains("shell elements", ex.Message);
        }

        private sealed class ThrowingRunner : IFemCommandRunner
        {
            public FemCommandResult Run(string executable, string arguments, string workingDirectory,
                IReadOnlyDictionary<string, string>? environmentVariables = null, int timeoutSeconds = 600)
                => throw new InvalidOperationException("Gmsh must not be started when the element budget is exceeded.");
        }

        // ---------------- WP5.2.1: element budget ----------------

        /// <summary>Fake Gmsh: writes a mesh whose element count is a function of the requested target size.</summary>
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

        /// <summary>Meshes a 10 mm cube (V = 1000 mm³, estimate 10 000 / h³ elements, t_min = 10 mm unless overridden).</summary>
        private (GmshFemMesher Mesher, FemMeshMeta Meta) MeshCube(FemOptions options, IFemCommandRunner runner)
        {
            string stl = Path.Combine(_dir, "cube.stl");
            StlWriter.WriteBinary(stl, BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10));
            options.ElementOrder = 1;
            var mesher = new GmshFemMesher(options, runner);
            string inp = mesher.GenerateMesh(new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1.0f, _dir));
            string metaJson = File.ReadAllText(Path.Combine(Path.GetDirectoryName(inp)!, "mesh_meta.json"));
            return (mesher, JsonSerializer.Deserialize<FemMeshMeta>(metaJson)!);
        }

        private static CountingGmsh CubeGmsh(double inflation = 1.0) => new(h => (int)Math.Round(inflation * 10_000.0 / (h * h * h)));

        private static FemSizing Sizing(double h, double tMin, long elements)
            => new(h, h / 4, 100, tMin, "Relative", "characteristic length", elements);

        [Fact]
        public void ElementBudget_Default_Is_ScaleToFit()
            => Assert.Equal(ElementBudgetPolicy.ScaleToFit, new FemOptions().ElementBudgetPolicy);

        [Fact]
        public void ResolveBudgetScaledSizing_Keeps_A_Sizing_That_Fits()
        {
            FemSizing s = Sizing(2, 10, 100_000);
            FemBudgetSizing plain = GmshFemMesher.ResolveBudgetScaledSizing(s, 100_000, 337_500, convergenceCheck: false, maxElements: 100_000);
            Assert.Same(s, plain.Primary);
            Assert.Null(plain.Convergence);
            Assert.False(plain.ConvergenceSkipped);

            FemBudgetSizing checkedPlan = GmshFemMesher.ResolveBudgetScaledSizing(s, 100_000, 337_500, convergenceCheck: true, maxElements: 337_500);
            Assert.Same(s, checkedPlan.Primary);
            Assert.Equal(2 / 1.5, checkedPlan.Convergence!.TargetMm, 12);
            Assert.False(checkedPlan.ConvergenceSkipped);

            // A preset size above t_min is the user's choice, not a budget effect: no floor check while the budget fits
            FemSizing coarse = s with { MinWallThicknessMm = 1 };
            Assert.Same(coarse, GmshFemMesher.ResolveBudgetScaledSizing(coarse, 100_000, 337_500, false, 100_000).Primary);
        }

        [Theory]
        [InlineData(10.0)]
        [InlineData(0.0)] // unknown wall thickness: no floor
        public void ResolveBudgetScaledSizing_Scales_The_Primary_Mesh(double tMin)
        {
            FemBudgetSizing plan = GmshFemMesher.ResolveBudgetScaledSizing(Sizing(2, tMin, 800_000), 800_000, 2_700_000, convergenceCheck: false, maxElements: 100_000);
            double expected = 2 * Math.Pow(800_000 / 90_000.0, 1.0 / 3.0);
            Assert.Equal(expected, plan.Primary.TargetMm, 9);
            Assert.Equal(expected / 4, plan.Primary.MinMm, 9);
            Assert.InRange(plan.Primary.EstimatedElements, 89_999, 90_001);
            Assert.Null(plan.Convergence);
            Assert.False(plan.ConvergenceSkipped); // the check was not requested
        }

        [Fact]
        public void ResolveBudgetScaledSizing_Fits_The_Convergence_Mesh_First_And_Drops_The_Check_Only_At_The_Wall_Thickness_Floor()
        {
            // N = 800 k at h = 2, 2.7 M at h/1.5, budget 1 M: h_fit_conv = 2 * 3^(1/3) = 2.884 mm
            FemBudgetSizing kept = GmshFemMesher.ResolveBudgetScaledSizing(Sizing(2, 3, 800_000), 800_000, 2_700_000, true, 1_000_000);
            Assert.Equal(2 * Math.Pow(3, 1.0 / 3.0), kept.Primary.TargetMm, 9);
            Assert.Equal(kept.Primary.TargetMm / 1.5, kept.Convergence!.TargetMm, 9);
            Assert.InRange(kept.Convergence.EstimatedElements, 899_999, 900_001);
            Assert.False(kept.ConvergenceSkipped);

            // t_min = 2.5 < 2.884, but the primary mesh fits unscaled: only the check is dropped, h is never refined
            FemBudgetSizing unscaled = GmshFemMesher.ResolveBudgetScaledSizing(Sizing(2, 2.5, 800_000), 800_000, 2_700_000, true, 1_000_000);
            Assert.Equal(2.0, unscaled.Primary.TargetMm);
            Assert.Null(unscaled.Convergence);
            Assert.True(unscaled.ConvergenceSkipped);

            // Budget 600 k: h_fit_conv = 3.42 > t_min = 2.5 >= h_fit = 2.28 -> primary scaled, check dropped
            FemBudgetSizing dropped = GmshFemMesher.ResolveBudgetScaledSizing(Sizing(2, 2.5, 800_000), 800_000, 2_700_000, true, 600_000);
            Assert.Equal(2 * Math.Pow(800_000 / 540_000.0, 1.0 / 3.0), dropped.Primary.TargetMm, 9);
            Assert.Null(dropped.Convergence);
            Assert.True(dropped.ConvergenceSkipped);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ResolveBudgetScaledSizing_Rejects_Less_Than_One_Element_Through_The_Wall(bool convergenceCheck)
        {
            // h_fit = 2 * (800 k / 90 k)^(1/3) = 4.14 mm > t_min = 4 mm
            var ex = Assert.Throws<MeshGenerationException>(() =>
                GmshFemMesher.ResolveBudgetScaledSizing(Sizing(2, 4, 800_000), 800_000, 2_700_000, convergenceCheck, 100_000));
            Assert.Equal("FemTooManyElements", ex.ReasonCode);
            Assert.Contains("shell elements", ex.Message);
        }

        [Theory]
        [InlineData(50, false, "primary")]              // 80 elements at h = 5
        [InlineData(100, true, "mesh-convergence")]     // 270 elements at h / 1.5
        public void ElementBudget_Fail_Rejects_A_Block_That_ScaleToFit_Would_Scale(int maxElements, bool convergenceCheck, string label)
        {
            var options = new FemOptions
            {
                TargetElementSizeMm = 5, MaxElements = maxElements, MeshConvergenceCheck = convergenceCheck, ElementBudgetPolicy = ElementBudgetPolicy.Fail
            };
            var ex = Assert.Throws<MeshGenerationException>(() => MeshCube(options, new ThrowingRunner()));
            Assert.Equal("FemTooManyElements", ex.ReasonCode);
            Assert.Contains(label, ex.Message);

            options.ElementBudgetPolicy = ElementBudgetPolicy.ScaleToFit;
            Assert.Equal(1f, MeshCube(options, CubeGmsh()).Mesher.LastMeshMetrics["Fem_BudgetCapped"]);
        }

        [Fact]
        public void ElementBudget_ScaleToFit_Publishes_Metrics_And_Metadata()
        {
            var gmsh = CubeGmsh();
            var (mesher, meta) = MeshCube(new FemOptions { TargetElementSizeMm = 5, MaxElements = 50 }, gmsh);
            double factor = Math.Pow(80 / 45.0, 1.0 / 3.0);
            Assert.Equal(5 * factor, Assert.Single(gmsh.RequestedSizes), 6);
            Assert.InRange(mesher.LastMeshMetrics["Fem_Elements"], 1f, 50f);
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_BudgetCapped"]);
            Assert.Equal((float)factor, mesher.LastMeshMetrics["Fem_BudgetScaleFactor"], 5);
            Assert.True(meta.BudgetCapped);
            Assert.Equal(factor, meta.BudgetScaleFactor, 9);

            var (uncapped, _) = MeshCube(new FemOptions { TargetElementSizeMm = 5, MaxElements = 80 }, CubeGmsh());
            Assert.Equal(0f, uncapped.LastMeshMetrics["Fem_BudgetCapped"]);
            Assert.Equal(1f, uncapped.LastMeshMetrics["Fem_BudgetScaleFactor"]);
        }

        [Fact]
        public void ElementBudget_Remeshes_When_The_Real_Mesh_Exceeds_The_Estimate()
        {
            // Estimate 80 <= 100, real mesh 160 (curvature refinement): h = 5 -> 5 * (160 / 90)^(1/3)
            var gmsh = CubeGmsh(inflation: 2.0);
            var (mesher, _) = MeshCube(new FemOptions { TargetElementSizeMm = 5, MaxElements = 100 }, gmsh);
            Assert.Equal(new[] { 5.0, 5 * Math.Pow(160 / 90.0, 1.0 / 3.0) }, gmsh.RequestedSizes, (a, b) => Math.Abs(a - b) < 1e-6);
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_BudgetCapped"]);
            Assert.Equal(90f, mesher.LastMeshMetrics["Fem_Elements"]);

            var fail = CubeGmsh(inflation: 2.0);
            var ex = Assert.Throws<MeshGenerationException>(() => MeshCube(
                new FemOptions { TargetElementSizeMm = 5, MaxElements = 100, ElementBudgetPolicy = ElementBudgetPolicy.Fail }, fail));
            Assert.Equal("FemTooManyElements", ex.ReasonCode);
            Assert.Single(fail.RequestedSizes);
        }

        [Fact]
        public void ElementBudget_Remeshing_Is_Bounded_And_Respects_The_Wall_Thickness_Floor()
        {
            var stuck = new CountingGmsh(_ => 120); // never reacts to h
            var ex = Assert.Throws<MeshGenerationException>(() => MeshCube(new FemOptions { TargetElementSizeMm = 5, MaxElements = 100 }, stuck));
            Assert.Equal("FemTooManyElements", ex.ReasonCode);
            Assert.Equal(1 + GmshFemMesher.MaxBudgetRetries, stuck.RequestedSizes.Count);

            var thin = CubeGmsh(inflation: 2.0); // h_next = 6.06 mm > t_min = 5.5 mm
            ex = Assert.Throws<MeshGenerationException>(() => MeshCube(
                new FemOptions { TargetElementSizeMm = 5, MaxElements = 100, MinWallThicknessMm = 5.5 }, thin));
            Assert.Equal("FemTooManyElements", ex.ReasonCode);
            Assert.Contains("shell elements", ex.Message);
            Assert.Single(thin.RequestedSizes);
        }

        [Fact]
        public void ElementBudget_Overflow_Of_The_Real_Convergence_Mesh_Rescales_Both_Meshes_Or_Drops_The_Check()
        {
            // h = 4: 156 / 527 elements estimated, x 1.3 real = 203 / 686; budget 600 -> h_next = 4 * (686 / 540)^(1/3) = 4.33
            static FemOptions Options(double tMin) => new()
            {
                TargetElementSizeMm = 4, MaxElements = 600, MeshConvergenceCheck = true, MinWallThicknessMm = tMin
            };
            var both = CubeGmsh(inflation: 1.3);
            var (mesher, meta) = MeshCube(Options(tMin: 10), both);
            Assert.Equal(4, both.RequestedSizes.Count); // primary + fine, twice
            Assert.Equal(both.RequestedSizes[2] / 1.5, both.RequestedSizes[3], 6);
            Assert.InRange(mesher.LastMeshMetrics["Fem_BudgetScaleFactor"], 1.05f, 1.12f);
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_BudgetCapped"]);
            Assert.NotNull(meta.ConvergenceMeshInp);

            // t_min = 4.2 < 4.33: the primary mesh fits and is kept, only the check is dropped (still marked as capped)
            var drop = CubeGmsh(inflation: 1.3);
            (mesher, meta) = MeshCube(Options(tMin: 4.2), drop);
            Assert.Equal(2, drop.RequestedSizes.Count);
            Assert.Null(meta.ConvergenceMeshInp);
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_BudgetCapped"]);
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_BudgetScaleFactor"]);
        }

        // ---------------- WP2: element validity (two-sided) ----------------

        private static Dictionary<int, FemNode> TetNodes(double midOffset = 0.0) => new()
        {
            [1] = new(1, 0, 0, 0), [2] = new(2, 10, 0, 0), [3] = new(3, 0, 10, 0), [4] = new(4, 0, 0, 10),
            [5] = new(5, 5, 0, 0), [6] = new(6, 5, 5, 0), [7] = new(7, 0, 5, 0),
            [8] = new(8, 0, 0, 5), [9] = new(9, 5, 0, 5), [10] = new(10, 0 + midOffset, 5 + midOffset, 5 + midOffset)
        };

        [Fact]
        public void EvaluateAndRepair_Accepts_A_Valid_C3D10_And_Rejects_A_Curved_Inverted_One()
        {
            var valid = new List<FemTetElement> { new() { Id = 1, Order = 2, Nodes = Enumerable.Range(1, 10).ToArray() } };
            FemMeshQuality ok = GmshFemMesher.EvaluateAndRepair(TetNodes(), valid, FemOptions.DefaultMinJacobianThreshold);
            Assert.Equal(0, ok.InvalidElementCount);
            Assert.Equal(1.0, ok.MinGaussJacobianRatio, 6); // straight-sided: quadratic = linear Jacobian

            // Mid-edge node of edge 3-4 pushed far outside: corners are fine, but the Gauss-point Jacobian inverts.
            var curved = new List<FemTetElement> { new() { Id = 2, Order = 2, Nodes = Enumerable.Range(1, 10).ToArray() } };
            FemMeshQuality bad = GmshFemMesher.EvaluateAndRepair(TetNodes(-9.0), curved, FemOptions.DefaultMinJacobianThreshold);
            Assert.Equal(1, bad.InvalidElementCount);
            Assert.Contains("Gauss-point", bad.FirstInvalidReason);
        }

        [Fact]
        public void EvaluateAndRepair_Rejects_A_Flat_Sliver_But_Accepts_A_Thin_Valid_Element()
        {
            var nodes = new Dictionary<int, FemNode>
            {
                [1] = new(1, 0, 0, 0), [2] = new(2, 10, 0, 0), [3] = new(3, 0, 10, 0),
                [4] = new(4, 3, 3, 0.001),   // almost coplanar: scaled Jacobian ~1e-4 < 0.01 -> invalid
                [5] = new(5, 3, 3, 1.0)      // thin but valid: scaled Jacobian ~0.13 -> accepted
            };
            var sliver = new List<FemTetElement> { new() { Id = 1, Order = 1, Nodes = new[] { 1, 2, 3, 4 } } };
            Assert.Equal(1, GmshFemMesher.EvaluateAndRepair(nodes, sliver, 0.01).InvalidElementCount);

            var thin = new List<FemTetElement> { new() { Id = 2, Order = 1, Nodes = new[] { 1, 2, 3, 5 } } };
            FemMeshQuality q = GmshFemMesher.EvaluateAndRepair(nodes, thin, 0.01);
            Assert.Equal(0, q.InvalidElementCount);
            Assert.True(q.MinScaledJacobian > 0.01);
        }

        [Fact]
        public void FemOptions_Validate_Refuses_A_Lowered_Jacobian_Gate()
        {
            var options = new FemOptions { Material = new FemMaterialOptions { Preset = "PA12_SLS" }, MinJacobianThreshold = 0.001 };
            var ex = Assert.Throws<InvalidOperationException>(() => options.Validate());
            Assert.Contains("may not be lowered", ex.Message);

            options.MinJacobianThreshold = 0.02; // stricter is allowed
            options.Validate();
        }

        // ---------------- WP3: physics gates (two-sided) ----------------

        private static (FemOptions Options, FemMeshMeta Meta, Dictionary<int, FemNode> Nodes, List<FemTetElement> Elements) GateModel()
        {
            var options = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "Steel_316L_Wrought" },
                BoundaryConditions =
                {
                    new FemBoundaryConditionSpec { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new FemBoundaryConditionSpec { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -100.0 } }
                }
            };
            var meta = new FemMeshMeta
            {
                ZoneNodes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase) { ["root"] = new() { 1, 2, 3 }, ["tip"] = new() { 4 } },
                ZoneForceWeights = new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase) { ["tip"] = new() { [4] = 1.0 } },
                SupportNodeCount = 3
            };
            var nodes = new Dictionary<int, FemNode> { [1] = new(1, 0, 0, 0), [2] = new(2, 10, 0, 0), [3] = new(3, 0, 10, 0), [4] = new(4, 0, 0, 10) };
            var elements = new List<FemTetElement> { new() { Id = 1, Order = 1, Nodes = new[] { 1, 2, 3, 4 } } };
            return (options, meta, nodes, elements);
        }

        private static FemParseResult Parsed(double[]? reaction, double strainEnergyNmm) => new()
        {
            DisplacementsMm = new Dictionary<int, (double, double, double)> { [1] = (0, 0, 0), [2] = (0, 0, 0), [3] = (0, 0, 0), [4] = (0, 0, -0.5) },
            SupportReactionN = reaction,
            DatTotalEnergyNmm = strainEnergyNmm
        };

        [Fact]
        public void PhysicsGates_Accept_A_Balanced_Consistent_Solution()
        {
            var (o, m, n, e) = GateModel();
            // W = 1/2 * (-100 N) * (-0.5 mm) = 25 N·mm; reaction balances the 100 N load
            FemGateReport r = FemPhysicsGates.Evaluate(o, m, n, e, Parsed(new[] { 0.0, 0.0, 100.0 }, 25.0), solverWarnings: 0);
            Assert.True(r.EquilibriumError < 1e-12);
            Assert.True(r.EnergyError < 1e-12);
            Assert.Equal(100.0, r.LoadScaleN, 9);
        }

        [Fact]
        public void PhysicsGates_Reject_Missing_Or_Unbalanced_Reactions_And_Energy_Mismatch()
        {
            var (o, m, n, e) = GateModel();
            Assert.Equal("FemEquilibrium", Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.Evaluate(o, m, n, e, Parsed(new[] { 0.0, 0.0, 50.0 }, 25.0), 0)).ReasonCode);
            // 0.5 % imbalance: beyond the direct-solver tolerance, within the PCG tolerance (residual-norm stopping)
            Assert.Equal("FemEquilibrium", Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.Evaluate(o, m, n, e, Parsed(new[] { 0.0, 0.0, 99.5 }, 25.0), 0)).ReasonCode);
            FemPhysicsGates.Evaluate(o, m, n, e, Parsed(new[] { 0.0, 0.0, 99.5 }, 25.0), 0, iterativeSolver: true);
            // a half-lost load is rejected for the iterative solver too (tolerance 1 %, not a blanket pass)
            Assert.Equal("FemEquilibrium", Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.Evaluate(o, m, n, e, Parsed(new[] { 0.0, 0.0, 50.0 }, 25.0), 0, iterativeSolver: true)).ReasonCode);
            Assert.Equal("FemEquilibrium", Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.Evaluate(o, m, n, e, Parsed(null, 25.0), 0)).ReasonCode);
            Assert.Equal("FemEnergy", Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.Evaluate(o, m, n, e, Parsed(new[] { 0.0, 0.0, 100.0 }, 10.0), 0)).ReasonCode);
        }

        [Fact]
        public void PhysicsGates_Subtract_Loads_Applied_On_Support_Nodes()
        {
            // CalculiX RF = K·u includes loads applied directly on support nodes (verified with ccx 2.21: gravity case).
            var (o, m, n, e) = GateModel();
            o.BoundaryConditions.Add(new FemBoundaryConditionSpec { Zone = "rootLoad", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 0.0, -30.0 } });
            m.ZoneNodes["rootLoad"] = new() { 1 };
            m.ZoneForceWeights["rootLoad"] = new() { [1] = 1.0 };
            // RF on supports = reaction (+130) + load on support node (-30) = +100
            FemGateReport r = FemPhysicsGates.Evaluate(o, m, n, e, Parsed(new[] { 0.0, 0.0, 100.0 }, 25.0), 0);
            Assert.True(r.EquilibriumError < 1e-12);
            Assert.Equal(130.0, r.ReactionResultantN[2], 9);
        }

        [Fact]
        public void PhysicsGates_Gravity_Consistent_Nodal_Loads_Sum_To_The_Weight_For_C3D10()
        {
            var options = new FemOptions { Material = new FemMaterialOptions { Preset = "Steel_316L_Wrought" }, GravityMmS2 = new[] { 0.0, 0.0, -9810.0 } };
            var elements = new List<FemTetElement> { new() { Id = 1, Order = 2, Nodes = Enumerable.Range(1, 10).ToArray() } };
            Dictionary<int, double[]> f = FemPhysicsGates.AssembleNodalLoads(options, new FemMeshMeta(), TetNodes(), elements, out double scale);
            double volume = 1000.0 / 6.0;
            double weight = 8000e-12 * volume * 9810.0;
            Assert.Equal(-weight, f.Values.Sum(v => v[2]), 12);
            Assert.Equal(weight, scale, 12);
            Assert.True(f[1][2] > 0); // corner nodes of a quadratic tet carry -V/20 (opposite sign)
        }

        [Fact]
        public void ScanSolverLog_Fails_On_Errors_And_Counts_Warnings()
        {
            Assert.Equal(2, FemPhysicsGates.ScanSolverLog(" *WARNING in foo\n Job finished\n *WARNING in bar\n"));
            Assert.Equal("FemSolverError", Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.ScanSolverLog(" *ERROR in spooles: matrix is singular\n")).ReasonCode);
            Assert.Equal("FemSolverError", Assert.Throws<FemSolveException>(() =>
                FemPhysicsGates.ScanSolverLog(" *ERROR: zero pivot in row 12\n")).ReasonCode);
        }

        [Theory]
        [InlineData(5.0)]
        [InlineData(20.0)]
        public void QuarterPlateWithHole_Is_Closed_Oriented_Exact_And_Free_Of_Slivers(double r)
        {
            const double a = 400, b = 100, t = 10;
            List<StlTriangle> tris = BenchmarkGeometry.QuarterPlateWithHole(a, b, r, 0, t, 48);

            // every directed edge exactly once and its reverse exactly once: closed 2-manifold, consistent orientation
            var directed = new Dictionary<(Vector3, Vector3), int>();
            double volume = 0, minQuality = double.MaxValue;
            foreach (StlTriangle tri in tris)
            {
                foreach ((Vector3 p, Vector3 q) in new[] { (tri.A, tri.B), (tri.B, tri.C), (tri.C, tri.A) })
                    directed[(p, q)] = directed.GetValueOrDefault((p, q)) + 1;
                volume += Vector3.Dot(tri.A, Vector3.Cross(tri.B, tri.C)) / 6.0;
                double la = (tri.B - tri.C).Length(), lb = (tri.C - tri.A).Length(), lc = (tri.A - tri.B).Length();
                double area = 0.5 * Vector3.Cross(tri.B - tri.A, tri.C - tri.A).Length();
                minQuality = Math.Min(minQuality, 4 * Math.Sqrt(3) * area / (la * la + lb * lb + lc * lc)); // 1 = equilateral
            }
            Assert.All(directed, kv => Assert.Equal(1, kv.Value));
            Assert.All(directed.Keys, e => Assert.True(directed.ContainsKey((e.Item2, e.Item1)), "open edge"));

            double exact = (a * b - 0.25 * Math.PI * r * r) * t;
            Assert.InRange(volume, exact * (1 - 1e-4), exact * (1 + 1e-4)); // positive = outward orientation; faceting ~1e-6
            Assert.True(minQuality > 0.02, $"min triangle quality {minQuality:G3}: the plate STL must not contain slivers");
        }

        /// <summary>Nodes on a line x = 0..20 with spacing h and a nodal von Mises field σ(x, h).</summary>
        private static FemCaseResult LineField(double h, Func<double, double, double> sigma)
        {
            var nodes = new Dictionary<int, FemNode>();
            var vm = new Dictionary<int, double>();
            int id = 1;
            for (double x = 0; x <= 20 + 1e-9; x += h, id++)
            {
                nodes[id] = new FemNode(id, x, 0, 0);
                vm[id] = sigma(x, h);
            }
            var parsed = new FemParseResult { NodalVonMisesMPa = vm, MaxVonMisesRawMPa = vm.Values.Max() };
            var meta = new FemMeshMeta { EffectiveTargetElementSizeMm = h };
            return new FemCaseResult("", meta, nodes, new List<FemTetElement>(), parsed,
                new ResolvedFemMaterial("m", FemMaterialModel.IsotropicLinear, 1, 0.3, 1, 1), null);
        }

        [Fact]
        public void SingularityDetector_Flags_A_Growing_Local_Peak_But_Not_A_Resolved_Concentration()
        {
            // Re-entrant corner at x = 0: the nodal peak at the corner scales with h^(lambda - 1), lambda = 0.544
            static double Singular(double x, double h) => x < 1e-9 ? 100 * Math.Pow(h, -0.456) : 100 * Math.Pow(x, -0.456);
            FemSingularityReport sing = FemSingularityDetector.Detect(LineField(3.0, Singular), LineField(2.0, Singular), 0.10, converged: true);
            Assert.True(sing.Detected);
            Assert.Equal(0.0, sing.X, 9);
            Assert.InRange(sing.MaxGrowth, 0.19, 0.21); // 1.5^0.456 - 1 = 20.3 %

            // Resolved smooth concentration (Gaussian, half-width 6 = two coarse elements) whose peak lies between the
            // nodes of both meshes: the local peak changes by ~3 %, not flagged
            static double Smooth(double x, double h) => 100 + 200 * Math.Exp(-Math.Pow((x - 10.3) / 6.0, 2));
            FemSingularityReport smooth = FemSingularityDetector.Detect(LineField(3.0, Smooth), LineField(2.0, Smooth), 0.10, converged: true);
            Assert.False(smooth.Detected);

            // Not converged in compliance: never flagged (a coarse mesh is not a singularity)
            Assert.False(FemSingularityDetector.Detect(LineField(3.0, Singular), LineField(2.0, Singular), 0.10, converged: false).Detected);
        }

        [Fact]
        public void IterativeSolverFailed_Reads_The_Ccx_Error_Condition()
        {
            // Real ccx 2.21 PCG output lines ("error=" per iteration must not count as a failure).
            const string ok = " iteration= 163, error= 1.987838e-05, limit=2.038123e-05\n error condition (0=good, 1=bad) = 0\n # of iterations = 163\n";
            const string bad = " iteration= 5000, error= 3.1e-02, limit=2.0e-05\n error condition (0=good, 1=bad) = 1\n";
            Assert.False(FemPhysicsGates.IterativeSolverFailed(ok));
            Assert.True(FemPhysicsGates.IterativeSolverFailed(bad));
            Assert.Equal(0, FemPhysicsGates.ScanSolverLog(ok));
            Assert.Equal(FemEquationSolver.Auto, new FemOptions().EquationSolver);
            Assert.Equal(300_000, new FemOptions().IterativeSolverMinEquations);
        }

        [Fact]
        public void ParseDatTotalForce_Reads_The_Support_Set_Block()
        {
            string dat = Path.Combine(_dir, "job.dat");
            File.WriteAllText(dat, """
                 total force (fx,fy,fz) for set N_OTHER and time  0.1000000E+01

                        1.000000E+00  2.000000E+00  3.000000E+00

                 total force (fx,fy,fz) for set N_FF_SUPPORTS and time  0.1000000E+01

                       -9.541736E-10  4.023821E-10  2.608718E+02
                """);
            double[]? rf = CalculixResultParser.ParseDatTotalForce(dat, GmshFemMesher.SupportNodeSetName);
            Assert.NotNull(rf);
            Assert.Equal(260.8718, rf![2], 4);
        }

        [Fact]
        public void Volume_Weighted_P99_Is_Not_Biased_By_Refined_Regions()
        {
            // 100 tiny high-stress nodes (refined zone) vs. 10 large low-stress nodes: node-count P99 would be high,
            // the volume-weighted P99 reflects where the material actually is.
            var samples = new List<(double, double)>();
            for (int i = 0; i < 100; i++) samples.Add((300.0, 0.01));
            for (int i = 0; i < 10; i++) samples.Add((50.0, 100.0));
            Assert.Equal(50.0, CalculixResultParser.WeightedPercentile(samples, 0.99), 6);
        }

        /// <summary>SI-4.5: the Gmsh options listed as fixed really appear in the generated .geo.</summary>
        [Fact]
        public void BuildGmshGeo_Writes_Every_Listed_Fixed_Entry()
        {
            var attempt = new GmshAttempt("a", TargetMm: 4.0, MinMm: 1.0, SwapAlgorithm: false, OptimizeThreshold: 0.3, Smoothing: 5);
            string geo = new GmshFemMesher(new FemOptions()).BuildGmshGeo("part.stl", attempt, classifySurfaces: false, useNetgen: true);
            foreach (FixedNativeEntry e in GmshFemMesher.FixedEntries)
                Assert.Contains($"{e.Key} = {e.Value};", geo);
        }

        [Fact]
        public void BuildGmshGeo_Disables_Boundary_Size_Extension_Only_When_SizeField_Is_Active()
        {
            var mesher = new GmshFemMesher(new FemOptions());

            var withField = new GmshAttempt("a", TargetMm: 4.0, MinMm: 1.0, SwapAlgorithm: false, OptimizeThreshold: 0.3, Smoothing: 5)
            {
                SizeFieldPos = "size_field_a.pos"
            };
            string geoWithField = mesher.BuildGmshGeo("part.stl", withField, classifySurfaces: false, useNetgen: true);
            Assert.Contains("Mesh.MeshSizeExtendFromBoundary = 0;", geoWithField);
            Assert.Contains("Mesh.MeshSizeFromPoints = 0;", geoWithField);
            Assert.Contains("Background Field = 1;", geoWithField);

            var withoutField = new GmshAttempt("a", TargetMm: 4.0, MinMm: 1.0, SwapAlgorithm: false, OptimizeThreshold: 0.3, Smoothing: 5)
            {
                SizeFieldPos = null
            };
            string geoWithoutField = mesher.BuildGmshGeo("part.stl", withoutField, classifySurfaces: false, useNetgen: true);
            Assert.Contains("Mesh.MeshSizeExtendFromBoundary = 1;", geoWithoutField);
            Assert.DoesNotContain("Background Field = 1;", geoWithoutField);
        }

        [Fact]
        public void OutputIntegrationPointStress_Defaults_False_And_Emits_ElPrint_S_Per_Step_When_Enabled()
        {
            Assert.False(new FemOptions().OutputIntegrationPointStress);

            var meta = new FemMeshMeta
            {
                NodeCount = 4,
                ElementCount = 1,
                SupportNodeCount = 1,
                TotalVolumeMm3 = 1.0,
                BBoxDiagonalMm = 10.0,
                ZoneNodes = new Dictionary<string, List<int>>
                {
                    ["root"] = new() { 1 },
                    ["tip"] = new() { 2 }
                },
                ZoneForceWeights = new Dictionary<string, Dictionary<int, double>>
                {
                    ["tip"] = new() { [2] = 1.0 }
                }
            };

            FemOptions MakeOpts(bool ipStress) => new()
            {
                OutputIntegrationPointStress = ipStress,
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                LoadCases = new List<FemLoadCaseSpec>
                {
                    new()
                    {
                        Name = "LC1",
                        BoundaryConditions = new List<FemBoundaryConditionSpec>
                        {
                            new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                            new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 10.0, 0.0, 0.0 } }
                        }
                    },
                    new()
                    {
                        Name = "LC2",
                        BoundaryConditions = new List<FemBoundaryConditionSpec>
                        {
                            new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                            new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 20.0, 0.0 } }
                        }
                    }
                }
            };

            string dirOff = Path.Combine(_dir, "deck_ip_off");
            Directory.CreateDirectory(dirOff);
            string inpOff = File.ReadAllText(CalculixDeckGenerator.Generate(dirOff, "mesh.inp", MakeOpts(false), meta));
            Assert.DoesNotContain("*EL PRINT, ELSET=EALL\nS", inpOff.Replace("\r\n", "\n"));

            string dirOn = Path.Combine(_dir, "deck_ip_on");
            Directory.CreateDirectory(dirOn);
            string inpOn = File.ReadAllText(CalculixDeckGenerator.Generate(dirOn, "mesh.inp", MakeOpts(true), meta)).Replace("\r\n", "\n");
            int occurrences = inpOn.Split("*EL PRINT, ELSET=EALL\nS\n").Length - 1;
            Assert.Equal(2, occurrences);
            Assert.Contains("*EL PRINT, ELSET=EALL, TOTALS=ONLY\nELSE, EVOL", inpOn);

            // SI-5: what was written into job.inp is recorded in <run dir>/native-values/fem_<case>.json.
            string recorded = Path.Combine(_dir, "native-values", "fem_deck_ip_on.json");
            Assert.True(File.Exists(recorded), recorded);
            var values = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(recorded))!["Values"]!.AsArray();
            Assert.Contains(values, v => v!["Setting"]!.GetValue<string>() == "OutputIntegrationPointStress"
                                         && v["Written"]!.GetValue<string>().StartsWith("*EL PRINT, ELSET=EALL", StringComparison.Ordinal));
            Assert.Contains(values, v => v!["Setting"]!.GetValue<string>() == "EquationSolver"
                                         && v["Written"]!.GetValue<string>().StartsWith("*STATIC", StringComparison.Ordinal));
        }

        [Fact]
        public void ParseDatIntegrationPointMaxVonMises_Respects_Column_Order_Exclusions_And_MultiStep()
        {
            // No stress block -> null
            Assert.Null(CalculixResultParser.ParseDatIntegrationPointMaxVonMises(new[]
            {
                " total internal energy for set EALL and time  0.1000000E+01",
                "        1.234000E+01"
            }));

            // Single block with exact CalculiX order: elem, integ.pnt., sxx, syy, szz, sxy, sxz, syz
            // Element 1 IP 2 has sxz = 100, syz = 0 -> vm = sqrt(3) * 100 = 173.20508...
            // Element 2 IP 1 has sxx = 300 (excluded when element 2 is excluded)
            string[] lines =
            {
                " stresses (elem, integ.pnt.,sxx,syy,szz,sxy,sxz,syz) for set EALL and time  0.1000000E+01",
                "",
                "         1   1  1.000000E+02  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00",
                "         1   2  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00  1.000000E+02  0.000000E+00",
                "         2   1  3.000000E+02  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00",
                "",
                " total internal energy for set EALL and time  0.1000000E+01",
                "        5.000000E+00"
            };

            double? peakAll = CalculixResultParser.ParseDatIntegrationPointMaxVonMises(lines);
            Assert.NotNull(peakAll);
            Assert.Equal(300.0, peakAll!.Value, 6);

            double? peakExcl = CalculixResultParser.ParseDatIntegrationPointMaxVonMises(lines, new HashSet<int> { 2 });
            Assert.NotNull(peakExcl);
            Assert.Equal(Math.Sqrt(3.0) * 100.0, peakExcl!.Value, 6);

            // Multi-step ParseLoadCases + Envelope
            string frdPath = Path.Combine(_dir, "multi_ip.frd");
            File.WriteAllText(frdPath, """
                    1PSTEP                         1           1           1
                 -4  DISP        4    1
                 -1         1 0.00000E+00 0.00000E+00 0.00000E+00
                 -3
                 -4  STRESS      6    1
                 -1         1 2.00000E+02 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00
                 -3
                    1PSTEP                         2           1           2
                 -4  DISP        4    1
                 -1         1 0.00000E+00 0.00000E+00 0.00000E+00
                 -3
                 -4  STRESS      6    1
                 -1         1 2.50000E+02 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00 0.00000E+00
                 -3
                """);
            string datPath = Path.Combine(_dir, "multi_ip.dat");
            File.WriteAllText(datPath, """
                 S T E P  1
                 stresses (elem, integ.pnt.,sxx,syy,szz,sxy,sxz,syz) for set EALL and time  0.1000000E+01
                         1   1  1.800000E+02  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00
                 total internal energy for set EALL and time  0.1000000E+01
                        1.000000E+00
                 S T E P  2
                 stresses (elem, integ.pnt.,sxx,syy,szz,sxy,sxz,syz) for set EALL and time  0.1000000E+01
                         1   1  2.400000E+02  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00  0.000000E+00
                 total internal energy for set EALL and time  0.1000000E+01
                        2.000000E+00
                """);
            var nodes = new Dictionary<int, FemNode> { [1] = new(1, 0, 0, 0) };
            var meta = new FemMeshMeta { NodeCount = 1, ElementCount = 1, TotalVolumeMm3 = 1.0, BBoxDiagonalMm = 10.0 };
            var opts = new FemOptions
            {
                OutputIntegrationPointStress = true,
                Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" },
                LoadCases = new List<FemLoadCaseSpec>
                {
                    new() { Name = "LC1" },
                    new() { Name = "LC2" }
                }
            };
            IReadOnlyList<FemParseResult> steps = CalculixResultParser.ParseLoadCases(frdPath, datPath, nodes, opts, meta);
            Assert.Equal(2, steps.Count);
            Assert.Equal(180.0, steps[0].MaxVonMisesIpMPa!.Value, 6);
            Assert.Equal(240.0, steps[1].MaxVonMisesIpMPa!.Value, 6);
            Assert.Equal(200.0, steps[0].MaxVonMisesMPa, 6);
            Assert.Equal(250.0, steps[1].MaxVonMisesMPa, 6);

            FemParseResult env = FemParseResult.Envelope(steps[1], steps);
            Assert.Equal(240.0, env.MaxVonMisesIpMPa!.Value, 6);
            Assert.Equal(250.0, env.MaxVonMisesMPa, 6);
        }
    }
}
