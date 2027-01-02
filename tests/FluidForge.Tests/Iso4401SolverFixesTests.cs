using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk.SolidPart;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.Su2;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Unit tests for the ISO4401-run solver fixes (#1, #3, #5, #10, #14, #15, #17, #18) and SI-11.
    /// </summary>
    public sealed class Iso4401SolverFixesTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "iso4401_fixes_" + Guid.NewGuid().ToString("N"));

        public Iso4401SolverFixesTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
        }

        private string Sub(string name)
        {
            string p = Path.Combine(_dir, name);
            Directory.CreateDirectory(p);
            return p;
        }

        // ------------------------------------------------------------------ #17 CalculiX eigen solver

        [Theory]
        [InlineData(FemEquationSolver.Spooles, ", SOLVER=SPOOLES")]
        [InlineData(FemEquationSolver.IterativeCholesky, ", SOLVER=SPOOLES")]
        [InlineData(FemEquationSolver.Auto, ", SOLVER=SPOOLES")]
        [InlineData(FemEquationSolver.Pastix, ", SOLVER=PASTIX")]
        [InlineData(FemEquationSolver.Pardiso, ", SOLVER=PARDISO")]
        public void EigenSolverSuffix_Is_Always_Explicit(FemEquationSolver solver, string expected)
            => Assert.Equal(expected, CalculixDeckGenerator.EigenSolverSuffix(solver));

        [Fact]
        public void Deck_Static_IterativeCholesky_Plus_Frequency_Uses_Spooles_For_Frequency()
        {
            var opts = new FemOptions
            {
                AnalysisType = FemAnalysisType.StaticLinear,
                Material = new FemMaterialOptions { Name = "Steel", YoungsModulusMPa = 210_000.0, PoissonsRatio = 0.3, DensityKgM3 = 7850.0, YieldStrengthMPa = 250.0 },
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "root", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "tip", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { -1000.0, 0.0, 0.0 } }
                },
                ComputeModalModes = 4
            };
            var meta = new FemMeshMeta
            {
                NodeCount = 10,
                ElementCount = 2,
                SupportNodeCount = 3,
                BBoxDiagonalMm = 200.0,
                TotalVolumeMm3 = 20_000.0,
                ZoneNodes = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["root"] = new() { 1, 2, 3 },
                    ["tip"] = new() { 8, 9, 10 }
                },
                ZoneForceWeights = new Dictionary<string, Dictionary<int, double>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tip"] = new() { [8] = 1.0 / 3.0, [9] = 1.0 / 3.0, [10] = 1.0 / 3.0 }
                }
            };

            string inp = CalculixDeckGenerator.Generate(Sub("deck"), "mesh.inp", opts, meta, FemEquationSolver.IterativeCholesky);
            string text = File.ReadAllText(inp).Replace("\r\n", "\n");

            Assert.Contains("*STATIC, SOLVER=ITERATIVE CHOLESKY\n", text);
            Assert.Contains("*FREQUENCY, SOLVER=SPOOLES\n4\n", text);
            Assert.DoesNotContain("*FREQUENCY\n", text);
        }

        // ------------------------------------------------------------------ SI-11 Gmsh threshold curvature

        [Theory]
        [InlineData(0, 20)]
        [InlineData(32, 32)]
        public void ThresholdGeo_Writes_CurvatureElements_Not_One(int curvatureElements, int expected)
        {
            var options = new GmshMesherOptions
            {
                BoundaryLayerMode = "Threshold",
                BoundaryLayerSizeMin = 1.6f,
                BoundaryLayerSizeMax = 100.0f,
                MeshSizeFromCurvature = true,
                CurvatureElements = curvatureElements
            };
            string geo = Path.Combine(_dir, $"Meshing_Threshold_{curvatureElements}.geo");
            new GmshCfdMesher(options, new FlowConditions(2.0f, 1025f, 0.001001f, "test"))
                .WriteGeoScript(geo, "model.stl", "tunnel.stl", SimulationConfig.CreateDefault(), 1.0f, 1.0f);

            string[] lines = File.ReadAllLines(geo);
            Assert.Contains(lines, l => l.Trim() == $"Mesh.MeshSizeFromCurvature = {expected};");
            Assert.DoesNotContain(lines, l => l.Trim() == "Mesh.MeshSizeFromCurvature = 1;");
        }

        // ------------------------------------------------------------------ #3 SIMP unsupported loads

        [Fact]
        public void Simp_Rejects_Moment_With_Actionable_Equivalent_Load_Hint()
        {
            var opts = new FemOptions
            {
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "mount", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "flange", Type = FemBoundaryConditionType.Moment, MomentNm = new[] { 0.0, 0.0, 50.0 } }
                }
            };

            var ex = Assert.Throws<InvalidOperationException>(() => VoxelSimpTopologyOptimizer.RejectUnsupportedLoads(opts));
            Assert.Contains("'Moment'", ex.Message);
            Assert.Contains("flange", ex.Message);
            Assert.Contains("LoadCaseRef", ex.Message);
            Assert.Contains("TotalForce", ex.Message);
            Assert.Contains("F = M / d", ex.Message);
        }

        [Fact]
        public void Simp_Rejects_RemoteForce_And_Centrifugal_With_Specific_Messages()
        {
            var remote = new FemOptions
            {
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "mount", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "lug", Type = FemBoundaryConditionType.RemoteForce, ForceN = new[] { 1000.0, 0, 0 }, ReferencePointMm = new[] { 0.0, 0, 30 } }
                }
            };
            var exRemote = Assert.Throws<InvalidOperationException>(() => VoxelSimpTopologyOptimizer.RejectUnsupportedLoads(remote));
            Assert.Contains("'RemoteForce'", exRemote.Message);
            Assert.Contains("F = M / d", exRemote.Message);
            Assert.Contains("LoadCaseRef", exRemote.Message);

            string centrifugal = VoxelSimpTopologyOptimizer.BuildUnsupportedLoadMessage("spin", null, centrifugal: true);
            Assert.Contains("'Centrifugal'", centrifugal);
            Assert.Contains("'spin'", centrifugal);
            Assert.Contains("LoadCaseRef", centrifugal);
            Assert.Contains("GravityMmS2", centrifugal);
        }

        // ------------------------------------------------------------------ #10 remesher adaptive weld

        /// <summary>
        /// Closed triangular bipyramid whose equator edge X-Y is 5.7e-6 mm long. With the default 1e-5 mm weld, X and Y fall
        /// into the same quantization cell and merge; X, Y also share the far equator vertex Z, so the merge creates
        /// duplicate (non-manifold) edges. At 1e-6 mm the surface stays a closed 2-manifold.
        /// </summary>
        private static List<StlTriangle> BipyramidWithMicroEdge()
        {
            var x = new Vector3(0.999996f, 0f, 0f);
            var y = new Vector3(0.999996f + 5.7e-6f, 0f, 0f);
            var z = new Vector3(1f, 10f, 0f);
            var n = new Vector3(1f, 3f, 10f);
            var s = new Vector3(1f, 3f, -10f);
            return new List<StlTriangle>
            {
                new(x, y, n), new(y, z, n), new(z, x, n),
                new(y, x, s), new(z, y, s), new(x, z, s)
            };
        }

        [Fact]
        public void Remesher_MicroEdge_Fixture_Is_A_Closed_Manifold_With_5_7e6_Edge()
        {
            List<StlTriangle> tris = BipyramidWithMicroEdge();
            Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(tris));
            Assert.InRange(Vector3.Distance(tris[0].A, tris[0].B), 5.0e-6f, 6.5e-6f);
        }

        [Fact]
        public void Remesher_Uses_Finer_Weld_Tolerance_When_Default_Creates_NonManifold_Edges()
        {
            double used = StlSurfaceRemesher.ResolveWeldToleranceMm(BipyramidWithMicroEdge(), StlSurfaceRemesher.DefaultWeldToleranceMm);
            Assert.Equal(1e-6, used);
            Assert.Equal(1e-5, StlSurfaceRemesher.DefaultWeldToleranceMm);
        }

        [Fact]
        public void Remesher_Keeps_Default_Weld_Tolerance_For_Clean_Mesh()
        {
            List<StlTriangle> box = BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10);
            Assert.Equal(StlSurfaceRemesher.DefaultWeldToleranceMm,
                StlSurfaceRemesher.ResolveWeldToleranceMm(box, StlSurfaceRemesher.DefaultWeldToleranceMm));
        }

        // ------------------------------------------------------------------ #18 SIMP reconstruction seam weld ladder

        private static List<StlTriangle> BoxWithOpenSeam(float offsetMm)
        {
            List<StlTriangle> box = BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10);
            var corner = new Vector3(10f, 10f, 10f);
            int idx = box.FindIndex(t => t.A == corner || t.B == corner || t.C == corner);
            StlTriangle t0 = box[idx];
            Vector3 Shift(Vector3 p) => p == corner ? p + new Vector3(offsetMm, 0f, 0f) : p;
            box[idx] = new StlTriangle(Shift(t0.A), Shift(t0.B), Shift(t0.C));
            return box;
        }

        [Fact]
        public void SeamWeld_Picks_Smallest_Ladder_Tolerance_That_Closes_The_Seam()
        {
            List<StlTriangle> open = BoxWithOpenSeam(7e-5f);
            Assert.True(MeshMetrics.CountBoundaryAndNonManifoldEdges(open).OpenEdges > 0);

            SimpReconstructionTransformer.SeamWeldResult result = SimpReconstructionTransformer.TryCloseSeams(open);

            Assert.True(result.Changed);
            Assert.True(result.IsClosed);
            Assert.Equal(1e-4, result.ToleranceMm);
            Assert.True(result.OpenEdgesBefore > 0);
            Assert.Equal((0, 0), MeshMetrics.CountBoundaryAndNonManifoldEdges(result.Triangles));
        }

        [Fact]
        public void SeamWeld_Leaves_Closed_Mesh_Unchanged_And_Reports_Unclosable_Holes()
        {
            List<StlTriangle> box = BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10);
            SimpReconstructionTransformer.SeamWeldResult closed = SimpReconstructionTransformer.TryCloseSeams(box);
            Assert.False(closed.Changed);
            Assert.True(closed.IsClosed);
            Assert.Same(box, closed.Triangles);

            List<StlTriangle> holed = box.Skip(1).ToList();
            SimpReconstructionTransformer.SeamWeldResult unclosable = SimpReconstructionTransformer.TryCloseSeams(holed);
            Assert.False(unclosable.Changed);
            Assert.False(unclosable.IsClosed);
            Assert.True(unclosable.OpenEdgesAfter > 0);
        }

        // ------------------------------------------------------------------ #14 Netgen probe

        private sealed class ProbeRunner : IFemCommandRunner
        {
            private readonly FemCommandResult _result;
            public int Calls;
            public string? LastArgs;
            public bool GeoExisted;

            public ProbeRunner(FemCommandResult result) => _result = result;

            public FemCommandResult Run(string executable, string arguments, string workingDirectory,
                IReadOnlyDictionary<string, string>? environmentVariables = null, int timeoutSeconds = 600)
            {
                Calls++;
                LastArgs = arguments;
                GeoExisted = File.Exists(Path.Combine(workingDirectory, "probe.geo"));
                return _result;
            }
        }

        [Fact]
        public void NetgenProbe_Detects_Missing_Netgen_Once_And_Caches_Per_Gmsh_Path()
        {
            string exe = "/fake/gmsh-" + Guid.NewGuid().ToString("N");
            var runner = new ProbeRunner(new FemCommandResult(1, "", "Error   : Netgen is not compiled in this version of Gmsh", false, TimeSpan.Zero));

            Assert.False(GmshFemMesher.IsNetgenSupported(exe, runner));
            Assert.False(GmshFemMesher.IsNetgenSupported(exe, runner));
            Assert.Equal(1, runner.Calls);
            Assert.True(runner.GeoExisted);
            Assert.Contains("-optimize_netgen", runner.LastArgs);
        }

        [Fact]
        public void NetgenProbe_Caches_Supported_And_Does_Not_Cache_Inconclusive_Results()
        {
            string okExe = "/fake/gmsh-ok-" + Guid.NewGuid().ToString("N");
            var ok = new ProbeRunner(new FemCommandResult(0, "Info    : Done meshing 3D", "", false, TimeSpan.Zero));
            Assert.True(GmshFemMesher.IsNetgenSupported(okExe, ok));
            Assert.True(GmshFemMesher.IsNetgenSupported(okExe, ok));
            Assert.Equal(1, ok.Calls);

            string flakyExe = "/fake/gmsh-flaky-" + Guid.NewGuid().ToString("N");
            var flaky = new ProbeRunner(new FemCommandResult(-1, "", "", true, TimeSpan.FromSeconds(30)));
            Assert.True(GmshFemMesher.IsNetgenSupported(flakyExe, flaky));
            Assert.True(GmshFemMesher.IsNetgenSupported(flakyExe, flaky));
            Assert.Equal(2, flaky.Calls);
        }

        // ------------------------------------------------------------------ #15 curvature throttle

        private static (List<StlTriangle> Surface, double VolumeMm3) CurvedPart()
        {
            // Closed cylinder r = 5 mm, length 20 mm (48 x 10 side facets): 2πr/48 = 0.65 mm < h = 2 mm is refined,
            // 2πr/12 = 2.6 mm > h is not.
            const float r = 5f, length = 20f;
            const int nCirc = 48, nAx = 10;
            var tris = new List<StlTriangle>();
            Vector3 P(int i, int j) => new(r * MathF.Cos(2f * MathF.PI * i / nCirc), r * MathF.Sin(2f * MathF.PI * i / nCirc), length * j / nAx);
            for (int i = 0; i < nCirc; i++)
                for (int j = 0; j < nAx; j++)
                {
                    tris.Add(new StlTriangle(P(i, j), P(i + 1, j), P(i + 1, j + 1)));
                    tris.Add(new StlTriangle(P(i, j), P(i + 1, j + 1), P(i, j + 1)));
                }
            for (int i = 0; i < nCirc; i++)
            {
                tris.Add(new StlTriangle(Vector3.Zero, P(i + 1, 0), P(i, 0)));
                tris.Add(new StlTriangle(new Vector3(0, 0, length), P(i, nAx), P(i + 1, nAx)));
            }
            return (tris, Math.PI * r * r * length);
        }

        /// <summary>
        /// WP 7.5-FEM.3B: the silent 48 -> 12 curvature throttle is gone. The local-field estimate includes the curvature
        /// refinement transparently (more elements per circle -> higher estimate, never below the bulk estimate); budget
        /// limits are handled only by ElementBudgetPolicy on that estimate.
        /// </summary>
        [Fact]
        public void LocalField_Estimate_Includes_Curvature_Refinement_Without_Throttling()
        {
            (List<StlTriangle> surface, double volume) = CurvedPart();
            long bulk = GmshFemMesher.EstimateElementCount(volume, 2.0);
            LocalSizeField Field(int n) => CurvatureSizeField.ComputeLocal(surface, null, new LocalSizeFieldOptions
            {
                GlobalMm = 2.0, MinMm = 0.5, ElementsPerCircle = n, VolumeMm3 = volume, BuildVolumeGrid = false
            });
            LocalSizeField f48 = Field(48), f12 = Field(12);
            Assert.True(f48.CurvatureRefinedVertexCount > 0);
            Assert.Equal(0, f12.CurvatureRefinedVertexCount);        // 2πr/12 = 2.6 mm > h
            Assert.True(f48.EstimatedElements > f12.EstimatedElements, $"est48={f48.EstimatedElements}, est12={f12.EstimatedElements}");
            Assert.InRange(f12.EstimatedElements, bulk - 1, bulk + 1);
            Assert.True(f48.MinSizeMm < 0.7);                        // 2πr/48 = 0.65 mm kept, not throttled

            // Fail policy rejects transparently on the local estimate instead of lowering the curvature resolution.
            var options = new FemOptions { CurvatureElementsPerCircle = 48, ElementBudgetPolicy = ElementBudgetPolicy.Fail };
            Assert.Equal(48, options.CurvatureElementsPerCircle);
            Assert.DoesNotContain(typeof(GmshFemMesher).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public),
                m => m.Name == "ResolveCurvatureElementsPerCircle");
        }

        // ------------------------------------------------------------------ #5 smallest port area per component

        private static List<StlTriangle> Disc(Vector3 center, float radius, int segments = 64)
        {
            var tris = new List<StlTriangle>(segments);
            for (int i = 0; i < segments; i++)
            {
                float a0 = 2f * MathF.PI * i / segments, a1 = 2f * MathF.PI * (i + 1) / segments;
                tris.Add(new StlTriangle(center,
                    center + new Vector3(0f, radius * MathF.Cos(a0), radius * MathF.Sin(a0)),
                    center + new Vector3(0f, radius * MathF.Cos(a1), radius * MathF.Sin(a1))));
            }
            return tris;
        }

        private static double DiscArea(float r, int segments = 64) => 0.5 * segments * r * r * Math.Sin(2 * Math.PI / segments);

        [Fact]
        public void SmallestPortArea_Uses_Smallest_Component_Of_A_Merged_Inlet()
        {
            List<StlTriangle> merged = Disc(new Vector3(0f, 0f, 0f), 0.005f).Concat(Disc(new Vector3(0f, 0.05f, 0f), 0.003f)).ToList();
            var patches = new Dictionary<string, IReadOnlyList<StlTriangle>>(StringComparer.OrdinalIgnoreCase)
            {
                ["inlet"] = merged,
                ["outlet"] = Disc(new Vector3(0.2f, 0f, 0f), 0.01f)
            };

            IReadOnlyList<double> comps = OpenFoamCaseGenerator.ComputeConnectedComponentAreas(merged);
            Assert.Equal(2, comps.Count);

            float smallest = OpenFoamCaseGenerator.ResolveSmallestPortArea(null, "inlet", new[] { "outlet" }, patches, 1f);
            Assert.Equal(DiscArea(0.003f), smallest, 7);
        }

        [Fact]
        public void SmallestPortArea_Single_Component_Inlet_Uses_Whole_Patch()
        {
            var patches = new Dictionary<string, IReadOnlyList<StlTriangle>>(StringComparer.OrdinalIgnoreCase)
            {
                ["inlet"] = Disc(Vector3.Zero, 0.005f),
                ["outlet"] = Disc(new Vector3(0.2f, 0f, 0f), 0.01f)
            };

            Assert.Single(OpenFoamCaseGenerator.ComputeConnectedComponentAreas(patches["inlet"]));
            float smallest = OpenFoamCaseGenerator.ResolveSmallestPortArea(null, "inlet", new[] { "outlet" }, patches, 1f);
            Assert.Equal(DiscArea(0.005f), smallest, 7);
        }

        // ------------------------------------------------------------------ #1 stage InputGeometry

        private (GeometryResult Primary, string StageStl) PrimaryAndStage(string dir)
        {
            string primaryStl = Path.Combine(dir, "fluid.stl");
            StlWriter.WriteBinary(primaryStl, BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10));
            var primary = new GeometryResult { StlPath = primaryStl, FluidSeedPoint = new Vector3(5f, 5f, 5f) };
            foreach (string patch in new[] { "inlet", "outlet", "wall" })
            {
                string p = Path.Combine(dir, $"primary_{patch}.stl");
                StlWriter.WriteBinary(p, BenchmarkGeometry.Box(0, 1, 0, 1, 0, 1));
                primary.AddSurfacePatch(patch, p);
            }

            string stageStl = Path.Combine(dir, "stage_fluid.stl");
            StlWriter.WriteBinary(stageStl, BenchmarkGeometry.Box(0, 20, 0, 20, 0, 20));
            return (primary, stageStl);
        }

        [Fact]
        public void StageGeometry_Same_Path_Keeps_Primary_Patches_And_Seed()
        {
            (GeometryResult primary, _) = PrimaryAndStage(Sub("same"));
            var request = new MeshRequest(primary.StlPath, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, Geometry: primary);

            OpenFoamCaseGenerator.StageGeometrySource src = OpenFoamCaseGenerator.ResolveStageGeometrySource(request, isExternal: false);

            Assert.False(src.IsStageOverride);
            Assert.Same(primary.SurfacePatches, src.SurfacePatches);
            Assert.Equal(new Vector3(5f, 5f, 5f), src.FluidSeedPoint);
        }

        [Fact]
        public void StageGeometry_With_Sidecars_Overrides_Primary_Patches_And_Seed()
        {
            string dir = Sub("sidecar");
            (GeometryResult primary, string stageStl) = PrimaryAndStage(dir);
            foreach (string patch in new[] { "inlet", "outlet_A", "wall" })
                StlWriter.WriteBinary(Path.Combine(dir, $"stage_{patch}.stl"), BenchmarkGeometry.Box(0, 2, 0, 2, 0, 2));
            File.WriteAllText(Path.Combine(dir, "stage_fluid.patches.json"),
                "{ \"inlet\": \"stage_inlet.stl\", \"outlet_A\": \"stage_outlet_A.stl\", \"wall\": \"stage_wall.stl\" }");
            File.WriteAllText(Path.Combine(dir, "stage_fluid.seed.json"), "[12.5, 7, 3]");

            var request = new MeshRequest(stageStl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, Geometry: primary);
            OpenFoamCaseGenerator.StageGeometrySource src = OpenFoamCaseGenerator.ResolveStageGeometrySource(request, isExternal: false);

            Assert.True(src.IsStageOverride);
            Assert.Equal(stageStl, src.StlPath);
            Assert.NotNull(src.SurfacePatches);
            Assert.Equal(3, src.SurfacePatches!.Count);
            Assert.Equal(Path.Combine(dir, "stage_outlet_A.stl"), src.SurfacePatches["outlet_A"]);
            Assert.Equal(new Vector3(12.5f, 7f, 3f), src.FluidSeedPoint);
        }

        [Fact]
        public void StageGeometry_PatchesSidecar_May_Carry_Seed_And_Nested_Patches()
        {
            string dir = Sub("nested");
            (GeometryResult primary, string stageStl) = PrimaryAndStage(dir);
            File.WriteAllText(Path.Combine(dir, "stage_fluid.patches.json"),
                "{ \"Patches\": { \"inlet\": \"a.stl\", \"outlet\": \"b.stl\" }, \"FluidSeedPoint\": [1, 2, 3] }");

            var request = new MeshRequest(stageStl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, Geometry: primary);
            OpenFoamCaseGenerator.StageGeometrySource src = OpenFoamCaseGenerator.ResolveStageGeometrySource(request, isExternal: false);

            Assert.True(src.IsStageOverride);
            Assert.Equal(2, src.SurfacePatches!.Count);
            Assert.Equal(new Vector3(1f, 2f, 3f), src.FluidSeedPoint);
        }

        [Fact]
        public void StageGeometry_Without_Patch_Info_Falls_Back_To_Primary_Patches()
        {
            (GeometryResult primary, string stageStl) = PrimaryAndStage(Sub("fallback"));
            var request = new MeshRequest(stageStl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, Geometry: primary);

            OpenFoamCaseGenerator.StageGeometrySource src = OpenFoamCaseGenerator.ResolveStageGeometrySource(request, isExternal: false);

            Assert.False(src.IsStageOverride);
            Assert.Equal(primary.StlPath, src.StlPath);
            Assert.Same(primary.SurfacePatches, src.SurfacePatches);
        }

        [Fact]
        public void StageGeometry_Without_Primary_Patches_Is_Meshed_As_Single_Surface()
        {
            string dir = Sub("nopatch");
            (GeometryResult primary, string stageStl) = PrimaryAndStage(dir);
            primary.SurfacePatches.Clear();
            var request = new MeshRequest(stageStl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, Geometry: primary);

            OpenFoamCaseGenerator.StageGeometrySource src = OpenFoamCaseGenerator.ResolveStageGeometrySource(request, isExternal: true);

            Assert.True(src.IsStageOverride);
            Assert.Equal(stageStl, src.StlPath);
            Assert.Null(src.SurfacePatches);
        }

        [Fact]
        public void Generate_Uses_MultiSolid_Stage_Stl_Patches_And_Seed_Sidecar()
        {
            string dir = Sub("multisolid");
            (GeometryResult primary, _) = PrimaryAndStage(dir);
            string stageStl = Path.Combine(dir, "stage_ports.stl");
            List<StlTriangle> box = BenchmarkGeometry.Box(0, 100, -10, 10, -10, 10);
            var solids = new Dictionary<string, IReadOnlyList<StlTriangle>>(StringComparer.OrdinalIgnoreCase)
            {
                ["inlet"] = box.Where(t => t.A.X == 0f && t.B.X == 0f && t.C.X == 0f).ToList(),
                ["outlet"] = box.Where(t => t.A.X == 100f && t.B.X == 100f && t.C.X == 100f).ToList(),
            };
            solids["wall"] = box.Except(solids["inlet"]).Except(solids["outlet"]).ToList();
            StlWriter.WriteAsciiMultiSolid(stageStl, solids);
            File.WriteAllText(Path.Combine(dir, "stage_ports.seed.json"), "{ \"FluidSeedPoint\": [50, 1, 2] }");

            var request = new MeshRequest(stageStl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, Geometry: primary);
            OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(Sub("case_multisolid"), request,
                new OpenFoamOptions { DomainMode = "Internal3D" });

            Assert.Contains("inlet", info.PatchNames, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("outlet", info.OutletPatchNames, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(0.05f, info.LocationInMeshMeters.X, 5);
            Assert.Equal(0.001f, info.LocationInMeshMeters.Y, 5);
            Assert.Equal(0.002f, info.LocationInMeshMeters.Z, 5);
            // The stage inlet (20 x 20 mm cap), not the primary 1 mm patch boxes, defines the inlet.
            Assert.Equal(4e-4f, info.InletAreaM2, 6);
            Assert.Equal(1f, MathF.Abs(info.InletDirection.X), 3);
        }
    }
}
