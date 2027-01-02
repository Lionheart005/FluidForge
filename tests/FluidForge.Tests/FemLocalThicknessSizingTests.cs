using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FluidForge.Core;
using FluidForge.Kernels.PicoGk;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using PicoGK;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5-FEM.3B: local per-vertex wall thickness t(x), the combined graded size field
    /// h(x) = clamp(min(h_global, t(x)/n_t, 2πr(x)/N_c), h_min, h_global), the adaptive surface remesher and the
    /// multi-thickness ribbed PicoGK benchmark (GmshFemMesher + CalculixSolver).
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class FemLocalThicknessSizingTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fem_local_sizing_" + Guid.NewGuid().ToString("N"));

        public FemLocalThicknessSizingTests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        // ------------------------------------------------------------------ geometry helpers

        /// <summary>
        /// Closed, watertight boundary surface of a voxel set (cubes of edge <paramref name="h"/>), outward winding.
        /// Solid sets without diagonal-only contacts give a 2-manifold surface.
        /// </summary>
        internal static List<StlTriangle> VoxelSurface(Func<int, int, int, bool> solid, int nx, int ny, int nz, float h)
        {
            bool S(int i, int j, int k) => i >= 0 && j >= 0 && k >= 0 && i < nx && j < ny && k < nz && solid(i, j, k);
            var tris = new List<StlTriangle>();
            Vector3 P(int i, int j, int k) => new(i * h, j * h, k * h);
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d) { tris.Add(new StlTriangle(a, b, c)); tris.Add(new StlTriangle(a, c, d)); }
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < ny; j++)
                    for (int k = 0; k < nz; k++)
                    {
                        if (!S(i, j, k)) continue;
                        if (!S(i - 1, j, k)) Quad(P(i, j, k), P(i, j, k + 1), P(i, j + 1, k + 1), P(i, j + 1, k));
                        if (!S(i + 1, j, k)) Quad(P(i + 1, j, k), P(i + 1, j + 1, k), P(i + 1, j + 1, k + 1), P(i + 1, j, k + 1));
                        if (!S(i, j - 1, k)) Quad(P(i, j, k), P(i + 1, j, k), P(i + 1, j, k + 1), P(i, j, k + 1));
                        if (!S(i, j + 1, k)) Quad(P(i, j + 1, k), P(i, j + 1, k + 1), P(i + 1, j + 1, k + 1), P(i + 1, j + 1, k));
                        if (!S(i, j, k - 1)) Quad(P(i, j, k), P(i, j + 1, k), P(i + 1, j + 1, k), P(i + 1, j, k));
                        if (!S(i, j, k + 1)) Quad(P(i, j, k + 1), P(i + 1, j, k + 1), P(i + 1, j + 1, k + 1), P(i, j + 1, k + 1));
                    }
            return tris;
        }

        /// <summary>
        /// Multi-thickness part: block 40 x 40 x 20 mm (z 0..20) with a 2 mm rib (y 19..21, z 20..40) along x.
        /// Voxel size <paramref name="h"/> (1 mm -> coarse, 0.5 mm -> fine, &gt; 5,000 facets).
        /// </summary>
        internal static List<StlTriangle> BlockWithRib(float h)
        {
            int n = (int)Math.Round(1f / h);
            return VoxelSurface((i, j, k) =>
            {
                float y = (j + 0.5f) * h, z = (k + 0.5f) * h;
                return z < 20f || (y > 19f && y < 21f && z < 40f);
            }, 40 * n, 40 * n, 40 * n, h);
        }

        private static bool InRib(Vector3 p) => p.X > 0.5f && p.X < 39.5f && p.Z > 24f && p.Z < 39.5f && p.Y > 18.5f && p.Y < 21.5f;

        private static bool InBlockBottom(Vector3 p) => p.Z < 0.01f && p.X > 5f && p.X < 35f && (p.Y < 12f || p.Y > 28f);

        // ------------------------------------------------------------------ 1. per-vertex wall thickness

        [Fact]
        public void LocalThickness_Separates_Thin_Rib_From_Thick_Block_And_Is_Sliver_Safe()
        {
            List<StlTriangle> part = BlockWithRib(1f);
            SurfaceGeometryStats stats = WallThicknessEstimator.Analyze(part);
            LocalThicknessField field = WallThicknessEstimator.ComputeLocalThickness(part, stats);

            var rib = new List<double>();
            var block = new List<double>();
            for (int v = 0; v < field.Vertices.Count; v++)
            {
                if (InRib(field.Vertices[v])) rib.Add(field.VertexThicknessMm[v]);
                else if (InBlockBottom(field.Vertices[v])) block.Add(field.VertexThicknessMm[v]);
            }
            Assert.NotEmpty(rib);
            Assert.NotEmpty(block);
            double ribMedian = rib.OrderBy(x => x).ElementAt(rib.Count / 2);
            double blockMedian = block.OrderBy(x => x).ElementAt(block.Count / 2);
            _output.WriteLine($"t_min={stats.MinWallThicknessMm:G4} mm, rib median={ribMedian:G4} mm, block median={blockMedian:G4} mm");
            Assert.InRange(ribMedian, 1.8, 2.3);
            Assert.InRange(blockMedian, 18.0, 21.0);

            // Sliver-safe: nothing below the clamp floor max(t_min, 1e-4), nothing above the bbox diagonal.
            double floor = Math.Max(stats.MinWallThicknessMm, 1e-4);
            Assert.All(field.VertexThicknessMm, t => Assert.InRange(t, floor - 1e-9, stats.BBoxDiagonalMm + 1e-9));
            Assert.Equal(part.Count * 3, field.TriangleVertices.Count);

            // Deterministic
            LocalThicknessField again = WallThicknessEstimator.ComputeLocalThickness(part, stats);
            Assert.Equal(field.VertexThicknessMm, again.VertexThicknessMm);
        }

        // ------------------------------------------------------------------ 2. combined .pos field + gradation

        [Fact]
        public void Combined_Field_Is_Fine_In_The_Rib_Coarse_In_The_Block_And_Lipschitz_Graded()
        {
            List<StlTriangle> part = BlockWithRib(1f);
            SurfaceGeometryStats stats = WallThicknessEstimator.Analyze(part);
            LocalThicknessField thickness = WallThicknessEstimator.ComputeLocalThickness(part, stats);
            const double hGlobal = 4.0, g = 0.35;
            var options = new LocalSizeFieldOptions
            {
                GlobalMm = hGlobal, MinMm = 2.0 / 3.0 / 4.0, ElementsPerCircle = 48, ThicknessElements = 3,
                Gradation = g, VolumeMm3 = stats.VolumeMm3
            };
            LocalSizeField field = CurvatureSizeField.ComputeLocal(part, thickness, options);

            double ribMax = 0, blockMin = double.MaxValue;
            for (int v = 0; v < field.Vertices.Count; v++)
            {
                Vector3 p = field.Vertices[v];
                if (InRib(p)) ribMax = Math.Max(ribMax, field.VertexSizeMm[v]);
                else if (InBlockBottom(p)) blockMin = Math.Min(blockMin, field.VertexSizeMm[v]);
            }
            _output.WriteLine($"rib h_max={ribMax:G4} mm, block-bottom h_min={blockMin:G4} mm, estimate={field.EstimatedElements:N0}");
            Assert.InRange(ribMax, 0.6, 0.8);             // ≈ t_rib / n_t = 0.667
            Assert.InRange(blockMin, 0.99 * hGlobal, hGlobal); // massive block stays at h_global

            // Lipschitz gradation on every surface edge: |h_u - h_v| <= g |p_u - p_v|
            var pos = new PointLocator(field.Vertices);
            foreach (StlTriangle t in part)
            {
                Vector3[] c = { t.A, t.B, t.C };
                for (int k = 0; k < 3; k++)
                {
                    int a = pos.Nearest(c[k]), b = pos.Nearest(c[(k + 1) % 3]);
                    double dh = Math.Abs(field.VertexSizeMm[a] - field.VertexSizeMm[b]);
                    Assert.True(dh <= g * Vector3.Distance(c[k], c[(k + 1) % 3]) + 1e-6, $"jump {dh:G4} mm on an edge");
                }
            }

            // Volume extension: the whole rib cross-section keeps t/n_t, the block core grows back towards h_global.
            Assert.NotNull(field.Volume);
            Assert.InRange(field.Volume!.ValueAt(new Vector3(20f, 20f, 30f)), 0.6, 0.8);
            Assert.True(field.Volume.ValueAt(new Vector3(5f, 5f, 5f)) > 2.5);
            Assert.Equal(hGlobal, field.Volume.ValueAt(new Vector3(-50f, 0f, 0f)), 6);

            // Element estimate from the local field is far below the uniform V / (t_min/3)^3 estimate.
            long uniform = GmshFemMesher.EstimateElementCount(stats.VolumeMm3, 2.0 / 3.0);
            Assert.True(field.EstimatedElements < uniform / 3, $"local {field.EstimatedElements:N0} vs uniform {uniform:N0}");

            string pos1 = Path.Combine(_dir, "size_field_a.pos");
            string grid = Path.Combine(_dir, "size_grid_a.dat");
            CurvatureSizeField.WritePos(pos1, part, field.Surface);
            field.Volume.WriteStructured(grid);
            Assert.Contains("ST(", File.ReadAllText(pos1));
            string[] head = File.ReadLines(grid).Take(3).ToArray();
            Assert.Equal($"{field.Volume.Nx} {field.Volume.Ny} {field.Volume.Nz}", head[2]);
        }

        // ------------------------------------------------------------------ 3. adaptive remesher

        [Fact]
        public void Adaptive_Remesher_Keeps_The_Rib_Fine_Decimates_The_Block_And_Stays_Watertight()
        {
            List<StlTriangle> part = BlockWithRib(0.5f);
            SurfaceGeometryStats stats = WallThicknessEstimator.Analyze(part);
            LocalThicknessField thickness = WallThicknessEstimator.ComputeLocalThickness(part, stats);
            LocalSizeField field = CurvatureSizeField.ComputeLocal(part, thickness, new LocalSizeFieldOptions
            {
                GlobalMm = 4.0, MinMm = 1.0 / 6.0, ElementsPerCircle = 48, ThicknessElements = 3, BuildVolumeGrid = false,
                VolumeMm3 = stats.VolumeMm3
            });

            string outStl = Path.Combine(_dir, "ribbed_adaptive.stl");
            SurfaceRemeshResult r = StlSurfaceRemesher.RemeshAdaptive(part, outStl, p => 0.8 * field.SizeAt(p), maxErrorRatio: 0.25);
            _output.WriteLine($"{r.OriginalFacets:N0} -> {r.RemeshedFacets:N0} facets, volErr={r.VolumeRelError:P3}, maxDev={r.MaxDeviationMm:G4} mm");

            Assert.True(r.Succeeded, r.FailureReason);
            Assert.True(r.IsWatertight);
            Assert.True(r.VolumeRelError < 0.01);
            Assert.True(r.MaxDeviationMm >= 0.0 && r.MaxDeviationMm <= 0.25 * 0.8 * 4.0, $"maxDev={r.MaxDeviationMm}");
            Assert.True(r.RemeshedFacets < r.OriginalFacets / 3);

            IReadOnlyList<StlTriangle> remeshed = StlSurfaceRemesher.ReadStlTriangles(outStl);
            double MeanEdge(Func<Vector3, bool> where)
            {
                var e = remeshed.Where(t => where((t.A + t.B + t.C) / 3f))
                    .SelectMany(t => new[] { Vector3.Distance(t.A, t.B), Vector3.Distance(t.B, t.C), Vector3.Distance(t.C, t.A) }).ToList();
                Assert.NotEmpty(e);
                return e.Average();
            }
            double ribEdge = MeanEdge(p => p.Z > 24f && (Math.Abs(p.Y - 19f) < 0.01f || Math.Abs(p.Y - 21f) < 0.01f));
            double blockEdge = MeanEdge(p => p.Z < 0.01f);
            _output.WriteLine($"mean edge: rib side {ribEdge:G4} mm, block bottom {blockEdge:G4} mm");
            Assert.True(ribEdge * 2.0 < blockEdge, $"rib {ribEdge:G4} mm vs block {blockEdge:G4} mm");

            // The uniform overload is still a special case of the adaptive one (same result for a constant target).
            string u1 = Path.Combine(_dir, "u1.stl"), u2 = Path.Combine(_dir, "u2.stl");
            SurfaceRemeshResult ru = StlSurfaceRemesher.Remesh(part, u1, 3.2, 0.8);
            SurfaceRemeshResult ra = StlSurfaceRemesher.RemeshAdaptive(part, u2, _ => 3.2, 0.25);
            Assert.Equal(ru.RemeshedFacets, ra.RemeshedFacets);
            Assert.Equal(File.ReadAllBytes(u1), File.ReadAllBytes(u2));
        }

        // ------------------------------------------------------------------ 4. no skipCurvatureField exception

        [Fact]
        public void PreRemeshed_Stl_With_More_Than_5000_Facets_Keeps_The_Combined_Field()
        {
            // The former mesher switched the size field off for pre-remeshed STLs with > 5,000 facets.
            List<StlTriangle> part = BlockWithRib(0.5f);
            string outStl = Path.Combine(_dir, "pre_remeshed.stl");
            SurfaceRemeshResult r = StlSurfaceRemesher.Remesh(part, outStl, 0.5, 0.125);
            Assert.True(r.Succeeded, r.FailureReason);
            IReadOnlyList<StlTriangle> surface = StlSurfaceRemesher.ReadStlTriangles(outStl);
            Assert.True(surface.Count > 5_000, $"{surface.Count} facets");

            var options = new FemOptions { ElementsPerCharacteristicLength = 20, ElementsThroughThickness = 3, CurvatureElementsPerCircle = 48 };
            var mesher = new GmshFemMesher(options);
            SurfaceGeometryStats stats = WallThicknessEstimator.Analyze(part);
            FemSizing sizing = mesher.ResolveSizing(stats);
            Assert.True(sizing.LocalThickness);
            Assert.True(sizing.GlobalMm > 2.0 * sizing.TargetMm);

            LocalThicknessField thickness = WallThicknessEstimator.ComputeLocalThickness(part, stats);
            LocalSizeField field = CurvatureSizeField.ComputeLocal(surface, thickness,
                mesher.LocalFieldOptions(sizing, sizing.TargetMm, sizing.MinMm, stats.VolumeMm3, buildVolumeGrid: true));
            Assert.True(field.IsRefined);
            Assert.True(field.ThicknessRefinedVertexCount > 0);
            Assert.NotNull(field.Volume);

            var attempt = new GmshAttempt("a", sizing.TargetMm, sizing.MinMm, false, 0.5, 0)
            {
                SizeFieldPos = "size_field_a.pos", SizeGridFile = "size_grid_a.dat", MaxMm = field.GlobalMm
            };
            string geo = mesher.BuildGmshGeo("surface_remeshed.stl", attempt, classifySurfaces: false, useNetgen: false);
            Assert.Contains("Merge \"size_field_a.pos\";", geo);
            Assert.Contains("Field[2] = Structured;", geo);
            Assert.Contains("Background Field = 3;", geo);
            Assert.Contains($"Mesh.CharacteristicLengthMax = {field.GlobalMm.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)};", geo);
        }

        // ------------------------------------------------------------------ uniform-part detection

        [Fact]
        public void Uniformly_Thin_Strut_And_Plate_Use_Uniform_Sizing_While_Block_With_Rib_Stays_Local()
        {
            bool Uniform(List<StlTriangle> part, double nT = 3.0)
            {
                SurfaceGeometryStats stats = WallThicknessEstimator.Analyze(part);
                LocalThicknessField t = WallThicknessEstimator.ComputeLocalThickness(part, stats);
                double hT = stats.MinWallThicknessMm / nT;
                LocalSizeField f = CurvatureSizeField.ComputeLocal(part, t, new LocalSizeFieldOptions
                {
                    GlobalMm = stats.BBoxDiagonalMm / 25.0, MinMm = hT / 4, ThicknessElements = nT, BuildVolumeGrid = false,
                    VolumeMm3 = stats.VolumeMm3
                });
                long uniform = GmshFemMesher.EstimateElementCount(stats.VolumeMm3, hT);
                _output.WriteLine($"t_min={stats.MinWallThicknessMm:G4}, t_90={t.P90ThicknessMm:G4}, local={f.EstimatedElements:N0}, uniform={uniform:N0}");
                return GmshFemMesher.IsEssentiallyUniformThickness(t, stats.MinWallThicknessMm, f.EstimatedElements, uniform);
            }

            Assert.True(Uniform(BenchmarkGeometry.Box(0, 100, 0, 2, 0, 2)));     // ThinStrut-like 100 x 2 x 2
            Assert.True(Uniform(BenchmarkGeometry.Box(0, 400, 0, 400, 0, 10))); // Kirsch-like plate, t = 10
            Assert.False(Uniform(BlockWithRib(1f)));                              // block 20 mm + rib 2 mm
        }

        // ------------------------------------------------------------------ 5. multi-thickness ribbed PicoGK benchmark

        private sealed record RibRun(int Elements, double PeakMPa, double RibStressMPa, double MaxDevMm, double UsedRemesh, long Estimate);

        /// <summary>
        /// Real PicoGK part: massive block 60 x 30 x 15 mm with a loaded 4 mm rib (y 13..17, z 15..30) along x. The block
        /// bottom is fixed, 1 kN acts laterally (+y) on the rib top. The rib bending stress at mid-height
        /// σ = F · 7.5 · (t/2) / (60 t³/12) = 46.9 MPa is checked for the local field and the legacy uniform t_min/3 mesh.
        /// </summary>
        [Fact]
        [Trait("Category", "FemIntegration")]
        public void Ribbed_PicoGK_Part_Local_Sizing_Cuts_Elements_At_Equal_Stress()
        {
            string stlPath = Path.Combine(_dir, "ribbed_picogk.stl");
            new PicoGkKernel().RunHosted(0.25f, () =>
            {
                var msh = new Mesh();
                foreach (StlTriangle t in VoxelSurface((i, j, k) =>
                         {
                             float y = j + 0.5f, z = k + 0.5f;
                             return z < 15f || (y > 13f && y < 17f && z < 30f);
                         }, 60, 30, 30, 1f))
                {
                    msh.nAddTriangle(msh.nAddVertex(t.A), msh.nAddVertex(t.B), msh.nAddVertex(t.C));
                }
                using var vox = new Voxels(msh);
                using var outMesh = new Mesh(vox);
                outMesh.SaveToStlFile(stlPath);
            });
            Assert.True(File.Exists(stlPath));
            byte[] manufacturing = File.ReadAllBytes(stlPath);
            _output.WriteLine($"PicoGK STL: {StlSurfaceRemesher.ReadStlTriangles(stlPath).Count:N0} facets");

            RibRun local = SolveRib(stlPath, "local", localSizing: true);
            RibRun uniform = SolveRib(stlPath, "uniform", localSizing: false);
            Assert.Equal(manufacturing, File.ReadAllBytes(stlPath)); // the manufacturing STL is never changed

            const double theory = 1000.0 * 7.5 * 2.0 / (60.0 * 64.0 / 12.0);
            _output.WriteLine($"local:   {local.Elements,8:N0} elements (estimate {local.Estimate:N0}), rib σ_zz={local.RibStressMPa:G4} MPa, peak={local.PeakMPa:G4} MPa, maxDev={local.MaxDevMm:G4} mm");
            _output.WriteLine($"uniform: {uniform.Elements,8:N0} elements (estimate {uniform.Estimate:N0}), rib σ_zz={uniform.RibStressMPa:G4} MPa, peak={uniform.PeakMPa:G4} MPa, maxDev={uniform.MaxDevMm:G4} mm");
            _output.WriteLine($"theory rib σ_zz = {theory:G4} MPa; element reduction {(double)uniform.Elements / local.Elements:F2}x");

            Assert.True(local.Elements * 2.5 < uniform.Elements, $"local {local.Elements} vs uniform {uniform.Elements}");
            Assert.True(Math.Abs(local.RibStressMPa - uniform.RibStressMPa) <= 0.03 * Math.Abs(uniform.RibStressMPa));
            Assert.True(Math.Abs(local.RibStressMPa - theory) <= 0.08 * theory, $"local rib stress {local.RibStressMPa:G4} vs {theory:G4}");
            Assert.True(local.MaxDevMm >= 0.0 && local.MaxDevMm < 0.5);
        }

        private RibRun SolveRib(string stlPath, string name, bool localSizing)
        {
            string dir = Path.Combine(_dir, name);
            Directory.CreateDirectory(dir);
            var options = new FemOptions
            {
                ElementOrder = 2,
                ElementsPerCharacteristicLength = 20,
                ElementsThroughThickness = 3,
                CurvatureElementsPerCircle = 0,
                MeshConvergenceCheck = false,
                OptimizeNetgen = false,
                LocalThicknessSizing = localSizing,
                Threads = Math.Max(1, Environment.ProcessorCount / 2),
                GravityMmS2 = null,
                KeepRawFrd = false,
                KeepMeshIntermediates = false,
                Material = new FemMaterialOptions { Preset = FemBenchmarkSuite.Material },
                BoundaryConditions = new List<FemBoundaryConditionSpec>
                {
                    new() { Zone = "base", Type = FemBoundaryConditionType.Fixed },
                    new() { Zone = "ribtop", Type = FemBoundaryConditionType.TotalForce, ForceN = new[] { 0.0, 1000.0, 0.0 } }
                }
            };
            options.Validate();
            var geo = new GeometryResult { StlPath = stlPath, MeshUnit = "mm" };
            geo.BoundaryZones.Add(new BoundaryZoneSpec("base", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: 0.3f));
            geo.BoundaryZones.Add(new BoundaryZoneSpec("ribtop", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(0f, 0f, 30f), Axis: Vector3.UnitZ, LengthMm: 0.3f));

            var mesher = new GmshFemMesher(options);
            var solver = new CalculixSolver(options);
            SimulationConfig sim = SimulationConfig.CreateDefault();
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, sim, 1.0f, dir, Geometry: geo));
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, sim, dir);

            var sampler = new FemFieldSampler(solver.LastResult!);
            // rib outer face at mid-height (tension side of the +y bending is y = 13)
            double ribStress = sampler.Stress(30, 13.15, 22.5)[2];
            return new RibRun(
                (int)record.PassiveParameters["Fem_Elements"],
                record.PassiveParameters["Fem_MaxVonMisesMPa"],
                ribStress,
                record.PassiveParameters["Fem_SurfaceRemeshMaxDevMm"],
                record.PassiveParameters["Fem_UsedSurfaceRemesh"],
                (long)mesher.LastMeshMetrics["Fem_EstimatedElements"]);
        }
    }
}
