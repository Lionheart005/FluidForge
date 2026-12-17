using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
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

        [Fact]
        public void GenerateMesh_Fails_Fast_With_Shell_Hint_When_The_Element_Budget_Is_Exceeded()
        {
            // 1 m x 1 m x 1 mm panel: 3 elements through 1 mm -> billions of elements -> fail before Gmsh runs
            string stl = Path.Combine(_dir, "panel.stl");
            StlWriter.WriteBinary(stl, BenchmarkGeometry.Box(0, 1000, 0, 1000, 0, 1));
            var options = new FemOptions { ElementsThroughThickness = 3, ElementsPerCharacteristicLength = 50, MaxElements = 2_000_000 };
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
    }
}
