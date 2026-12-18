using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    public sealed class FemSurfaceRemesherTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "fem_remesh_" + Guid.NewGuid().ToString("N"));
        private readonly ITestOutputHelper _output;

        public FemSurfaceRemesherTests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        // ---------------- Pure Unit Tests (no external binaries) ----------------

        [Fact]
        public void Remesh_SubdividedBox_ReducesFacets_PreservesWatertightnessAndVolume_AndIsDeterministic()
        {
            // 60 x 20 x 20 mm box with 50x50 grid per face -> 6 * 50 * 50 * 2 = 30,000 watertight facets
            List<StlTriangle> box = BuildSubdividedBox(60f, 20f, 20f, 50, 50, 50);
            Assert.Equal(30_000, box.Count);

            string inStl = Path.Combine(_dir, "box_highres.stl");
            string out1 = Path.Combine(_dir, "box_remesh_1.stl");
            string out2 = Path.Combine(_dir, "box_remesh_2.stl");
            StlWriter.WriteBinary(inStl, box);

            SurfaceRemeshResult r1 = StlSurfaceRemesher.Remesh(inStl, out1, targetEdgeMm: 3.2, maxErrorMm: 1.0);
            SurfaceRemeshResult r2 = StlSurfaceRemesher.Remesh(inStl, out2, targetEdgeMm: 3.2, maxErrorMm: 1.0);

            Assert.True(r1.Succeeded, r1.FailureReason);
            Assert.True(r1.IsWatertight);
            Assert.Equal(30_000, r1.OriginalFacets);
            Assert.True(r1.RemeshedFacets < 4_000, $"Expected strong decimation, got {r1.RemeshedFacets} facets.");
            Assert.True(r1.VolumeRelError <= 0.01, $"Volume error {r1.VolumeRelError:P3} > 1%.");
            Assert.Equal(24_000.0, r1.RemeshedVolumeMm3, 1);
            Assert.True(r1.MaxDeviationMm <= 0.05, $"Box deviation should be tiny, got {r1.MaxDeviationMm:F4} mm.");

            // Bit-identical determinism across two runs
            Assert.Equal(r1.RemeshedFacets, r2.RemeshedFacets);
            Assert.Equal(File.ReadAllBytes(out1), File.ReadAllBytes(out2));
        }

        [Fact]
        public void Remesh_SubdividedHollowCylinder_PreservesCurvatureVolumeAndWatertightness()
        {
            // Hollow cylinder r_i=20, r_o=35, H=40 with high tessellation (~38,400 facets)
            List<StlTriangle> cyl = BuildSubdividedHollowCylinder(20f, 35f, 40f, radialSegs: 160, axialSegs: 50, capRings: 10);
            Assert.True(cyl.Count > 25_000, $"Expected > 25k facets, got {cyl.Count}");

            string inStl = Path.Combine(_dir, "cyl_highres.stl");
            string outStl = Path.Combine(_dir, "cyl_remesh.stl");
            StlWriter.WriteBinary(inStl, cyl);

            SurfaceRemeshResult r = StlSurfaceRemesher.Remesh(inStl, outStl, targetEdgeMm: 3.2, maxErrorMm: 0.8);

            Assert.True(r.Succeeded, r.FailureReason);
            Assert.True(r.IsWatertight);
            Assert.True(r.RemeshedFacets < r.OriginalFacets / 3,
                $"Expected >3x facet reduction, got {r.OriginalFacets} -> {r.RemeshedFacets}.");
            Assert.True(r.VolumeRelError <= 0.01, $"Volume error {r.VolumeRelError:P3} > 1%.");
            Assert.True(r.MaxDeviationMm <= 0.8, $"MaxDeviation {r.MaxDeviationMm:F4} mm exceeded 0.8 mm.");
        }

        [Fact]
        public void Remesh_OpenMesh_FailsWatertightGate()
        {
            List<StlTriangle> openBox = BuildSubdividedBox(20f, 20f, 20f, 4, 4, 4);
            openBox.RemoveAt(0); // punch a hole

            string outStl = Path.Combine(_dir, "open_remesh.stl");
            SurfaceRemeshResult r = StlSurfaceRemesher.Remesh(openBox, outStl, targetEdgeMm: 4.0);

            Assert.False(r.Succeeded);
            Assert.False(r.IsWatertight);
            Assert.False(File.Exists(outStl));
        }

        [Fact]
        public void PreRemeshTrigger_And_ModelRecordMetadataKeys_WorkAsSpecified()
        {
            // 12-facet box: never triggers
            Assert.False(GmshFemMesher.ShouldPreRemeshSurface(12, 10_000, 2.0));
            // 25k-facet analytical CAD STL stays native to Gmsh (below 100k pre-emptive threshold)
            Assert.False(GmshFemMesher.ShouldPreRemeshSurface(25_000, 10_000, 4.0));
            // 120k facets on a 10,000 mm^2 surface at h=4.0 mm: ideal ~ 10000/(0.433*16) = 1443 -> 4x = 5774 < 120000 -> triggers
            Assert.True(GmshFemMesher.ShouldPreRemeshSurface(120_000, 10_000, 4.0));
            // 120k facets on a 10,000 mm^2 surface at h=0.3 mm: ideal ~ 256,608 -> does NOT trigger
            Assert.False(GmshFemMesher.ShouldPreRemeshSurface(120_000, 10_000, 0.3));

            Assert.True(ModelRecord.IsMeshMetadataKey("Fem_UsedSurfaceRemesh"));
            Assert.True(ModelRecord.IsMeshMetadataKey("Fem_SurfaceRemeshMaxDevMm"));
            Assert.True(ModelRecord.IsMeshMetadataKey("FemValidate_UsedSurfaceRemesh"));
            Assert.True(ModelRecord.IsMeshMetadataKey("FemValidate_SurfaceRemeshMaxDevMm"));
        }

        // ---------------- Live Integration Tests (Gmsh + CalculiX) ----------------

        [Fact]
        [Trait("Category", "FemIntegration")]
        public void GmshFemMesher_PreRemeshesOverTessellatedSyntheticPart_AndKeepsElementCountConsistent()
        {
            // 80 x 20 x 20 mm box with 108,300 facets (> 100k pre-remesh threshold); h = 5.0 mm -> should trigger pre-Gmsh surface remeshing
            List<StlTriangle> box = BuildSubdividedBox(80f, 20f, 20f, 95, 95, 95);
            string stlPath = Path.Combine(_dir, "dense_box.stl");
            StlWriter.WriteBinary(stlPath, box);
            byte[] origBytes = File.ReadAllBytes(stlPath);

            var options = new FemOptions
            {
                TargetElementSizeMm = 5.0,
                ElementOrder = 2,
                CurvatureElementsPerCircle = 0,
                MaxElements = 100_000
            };
            var mesher = new GmshFemMesher(options);
            var req = new MeshRequest(stlPath, 1, 1, SimulationConfig.CreateDefault(), 1.0f, _dir);

            string meshInp = mesher.GenerateMesh(req);
            string caseDir = Path.GetDirectoryName(meshInp)!;

            // Original STL must never be modified
            Assert.Equal(origBytes, File.ReadAllBytes(stlPath));
            Assert.True(File.Exists(Path.Combine(caseDir, "surface_remeshed.stl")));
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_UsedSurfaceRemesh"]);
            Assert.Equal(0f, mesher.LastMeshMetrics["Fem_UsedResampleFallback"]);
            Assert.True(mesher.LastMeshMetrics["Fem_SurfaceRemeshMaxDevMm"] <= 0.1f);

            int elements = (int)mesher.LastMeshMetrics["Fem_Elements"];
            _output.WriteLine($"Synthetic dense box (30k facets) -> {elements} C3D10 elements at h=5.0 mm, maxDev={mesher.LastMeshMetrics["Fem_SurfaceRemeshMaxDevMm"]:F4} mm");
            Assert.InRange(elements, 100, 15_000);

            FemMeshMeta meta = JsonSerializer.Deserialize<FemMeshMeta>(File.ReadAllText(Path.Combine(caseDir, "mesh_meta.json")))!;
            Assert.True(meta.UsedSurfaceRemesh);
        }

        [RequiresRepositoryFilesFact(
            "results/TwoTierRing/workflow/reconstruct/Gen1_Var2/reconstructed_solid.stl",
            "results/TwoTierRing/workflow/prep_solid/Gen1_Var2/zones_manifest.json",
            "src/projects/TwoTierRing/solvers/fem.json")]
        [Trait("Category", "FemIntegration")]
        public void TwoTierRing_ReconstructedSolid_LiveRemesh_Gmsh_And_Calculix_PassPhysicsGates()
        {
            string repoRoot = ResolveRepoRoot()!;

            string stlPath = Path.Combine(repoRoot, "results", "TwoTierRing", "workflow", "reconstruct", "Gen1_Var2", "reconstructed_solid.stl");
            string zonesPath = Path.Combine(repoRoot, "results", "TwoTierRing", "workflow", "prep_solid", "Gen1_Var2", "zones_manifest.json");
            string femJsonPath = Path.Combine(repoRoot, "src", "projects", "TwoTierRing", "solvers", "fem.json");


            var jsonOpts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                IncludeFields = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                Converters = { new JsonStringEnumConverter() }
            };

            List<BoundaryZoneSpec> zones = JsonSerializer.Deserialize<List<BoundaryZoneSpec>>(File.ReadAllText(zonesPath), jsonOpts)!;
            FemOptions femOptions = JsonSerializer.Deserialize<FemOptions>(File.ReadAllText(femJsonPath), jsonOpts)!;

            // Apply Medium preset numerics (with ScaleToFit) to validate full remesh -> Gmsh -> CalculiX live
            femOptions.ElementsPerCharacteristicLength = 25;
            femOptions.ElementsThroughThickness = 2;
            femOptions.CurvatureElementsPerCircle = 24;
            femOptions.MaxElements = 1_000_000;
            femOptions.ElementOrder = 2;
            femOptions.MeshConvergenceCheck = false;
            femOptions.ElementBudgetPolicy = ElementBudgetPolicy.ScaleToFit;
            femOptions.EquationSolver = FemEquationSolver.Auto;
            femOptions.ExportVtu = false;
            femOptions.TimeoutSeconds = 600;
            femOptions.Threads = 4;

            var geom = new GeometryResult
            {
                StlPath = stlPath,
                MeshUnit = "mm",
                BoundaryZones = zones
            };
            var config = SimulationConfig.CreateDefault();
            config.GmshCores = 4;

            var swMesh = Stopwatch.StartNew();
            var mesher = new GmshFemMesher(femOptions);
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 2, config, 1.0f, _dir, Geometry: geom));
            swMesh.Stop();

            string caseDir = Path.GetDirectoryName(meshInp)!;
            string remeshedStl = Path.Combine(caseDir, "surface_remeshed.stl");
            Assert.True(File.Exists(remeshedStl));
            Assert.Equal(1f, mesher.LastMeshMetrics["Fem_UsedSurfaceRemesh"]);
            Assert.Equal(0f, mesher.LastMeshMetrics["Fem_UsedResampleFallback"]);

            int origFacets = StlSurfaceRemesher.ReadStlTriangles(stlPath).Count;
            int remeshedFacets = StlSurfaceRemesher.ReadStlTriangles(remeshedStl).Count;
            int elemCount = (int)mesher.LastMeshMetrics["Fem_Elements"];
            Assert.True(elemCount <= femOptions.MaxElements, $"Elements {elemCount} exceeded budget {femOptions.MaxElements}.");
            Assert.True(mesher.LastMeshMetrics["Fem_MinJacobian"] >= 0.01f);

            var swSolve = Stopwatch.StartNew();
            var solver = new CalculixSolver(femOptions);
            var record = new ModelRecord { Iteration = 1, Variant = 2 };
            record.PassiveParameters["CfdForward_PressureDrop"] = 73_824f;
            solver.Solve(meshInp, record, config, _dir);
            swSolve.Stop();

            Assert.NotNull(solver.LastResult);
            Assert.NotNull(solver.LastResult!.Gates);
            Assert.Equal(1f, record.PassiveParameters["Fem_UsedSurfaceRemesh"]);
            Assert.True(record.PassiveParameters["Fem_MaxVonMisesMPa"] > 0f);
            Assert.True(record.PassiveParameters["Fem_MinSafetyFactor"] > 0f);

            _output.WriteLine(
                $"TwoTierRing Live FEM (Medium): facets {origFacets:N0} -> {remeshedFacets:N0}, "
                + $"maxDev={record.PassiveParameters["Fem_SurfaceRemeshMaxDevMm"]:F3} mm, "
                + $"h={record.PassiveParameters["Fem_TargetElementSizeMm"]:F3} mm, "
                + $"elements={elemCount:N0}, nodes={(int)mesher.LastMeshMetrics["Fem_Nodes"]:N0}, "
                + $"minJac={mesher.LastMeshMetrics["Fem_MinJacobian"]:F3}, "
                + $"sigma_vM={record.PassiveParameters["Fem_MaxVonMisesMPa"]:F2} MPa, "
                + $"u_max={record.PassiveParameters["Fem_MaxDisplacementMm"]:F4} mm, "
                + $"SF={record.PassiveParameters["Fem_MinSafetyFactor"]:F2}, "
                + $"eqErr={solver.LastResult.Gates!.EquilibriumError:E2}, "
                + $"enErr={solver.LastResult.Gates.EnergyError:E2}, "
                + $"solver={solver.LastResult.EquationSolver}, "
                + $"meshTime={swMesh.Elapsed.TotalSeconds:F1}s, solveTime={swSolve.Elapsed.TotalSeconds:F1}s");
        }

        // ---------------- Synthetic High-Resolution Mesh Builders ----------------

        private static List<StlTriangle> BuildSubdividedBox(float lx, float ly, float lz, int nx, int ny, int nz)
        {
            var tris = new List<StlTriangle>(2 * (nx * ny + ny * nz + nz * nx) * 2);

            void AddQuadGrid(Vector3 origin, Vector3 du, Vector3 dv, int nu, int nv)
            {
                for (int j = 0; j < nv; j++)
                {
                    for (int i = 0; i < nu; i++)
                    {
                        Vector3 p00 = origin + du * i + dv * j;
                        Vector3 p10 = origin + du * (i + 1) + dv * j;
                        Vector3 p11 = origin + du * (i + 1) + dv * (j + 1);
                        Vector3 p01 = origin + du * i + dv * (j + 1);
                        tris.Add(new StlTriangle(p00, p10, p11));
                        tris.Add(new StlTriangle(p00, p11, p01));
                    }
                }
            }

            Vector3 dx = new(lx / nx, 0, 0);
            Vector3 dy = new(0, ly / ny, 0);
            Vector3 dz = new(0, 0, lz / nz);

            // -Z (outward normal -Z -> du=dy, dv=dx)
            AddQuadGrid(Vector3.Zero, dy, dx, ny, nx);
            // +Z (outward normal +Z -> du=dx, dv=dy)
            AddQuadGrid(new Vector3(0, 0, lz), dx, dy, nx, ny);
            // -Y (outward normal -Y -> du=dx, dv=dz)
            AddQuadGrid(Vector3.Zero, dx, dz, nx, nz);
            // +Y (outward normal +Y -> du=dz, dv=dx)
            AddQuadGrid(new Vector3(0, ly, 0), dz, dx, nz, nx);
            // -X (outward normal -X -> du=dz, dv=dy)
            AddQuadGrid(Vector3.Zero, dz, dy, nz, ny);
            // +X (outward normal +X -> du=dy, dv=dz)
            AddQuadGrid(new Vector3(lx, 0, 0), dy, dz, ny, nz);

            return tris;
        }

        private static List<StlTriangle> BuildSubdividedHollowCylinder(
            float rIn, float rOut, float height, int radialSegs, int axialSegs, int capRings)
        {
            var tris = new List<StlTriangle>();
            float dTheta = 2f * MathF.PI / radialSegs;
            float dz = height / axialSegs;
            float dr = (rOut - rIn) / capRings;

            static Vector3 Cyl(float r, float theta, float z) => new(r * MathF.Cos(theta), r * MathF.Sin(theta), z);

            // Outer cylindrical wall (outward normal +r)
            for (int iz = 0; iz < axialSegs; iz++)
            {
                float z0 = iz * dz, z1 = (iz + 1) * dz;
                for (int it = 0; it < radialSegs; it++)
                {
                    float t0 = it * dTheta, t1 = ((it + 1) % radialSegs) * dTheta;
                    Vector3 p00 = Cyl(rOut, t0, z0), p10 = Cyl(rOut, t1, z0);
                    Vector3 p11 = Cyl(rOut, t1, z1), p01 = Cyl(rOut, t0, z1);
                    tris.Add(new StlTriangle(p00, p10, p11));
                    tris.Add(new StlTriangle(p00, p11, p01));
                }
            }

            // Inner cylindrical wall (outward normal -r)
            for (int iz = 0; iz < axialSegs; iz++)
            {
                float z0 = iz * dz, z1 = (iz + 1) * dz;
                for (int it = 0; it < radialSegs; it++)
                {
                    float t0 = it * dTheta, t1 = ((it + 1) % radialSegs) * dTheta;
                    Vector3 p00 = Cyl(rIn, t0, z0), p10 = Cyl(rIn, t1, z0);
                    Vector3 p11 = Cyl(rIn, t1, z1), p01 = Cyl(rIn, t0, z1);
                    tris.Add(new StlTriangle(p00, p11, p10));
                    tris.Add(new StlTriangle(p00, p01, p11));
                }
            }

            // Top (+Z) and Bottom (-Z) annular caps
            for (int ir = 0; ir < capRings; ir++)
            {
                float r0 = rIn + ir * dr, r1 = rIn + (ir + 1) * dr;
                for (int it = 0; it < radialSegs; it++)
                {
                    float t0 = it * dTheta, t1 = ((it + 1) % radialSegs) * dTheta;
                    // Top (+Z)
                    Vector3 t00 = Cyl(r0, t0, height), t10 = Cyl(r1, t0, height);
                    Vector3 t11 = Cyl(r1, t1, height), t01 = Cyl(r0, t1, height);
                    tris.Add(new StlTriangle(t00, t10, t11));
                    tris.Add(new StlTriangle(t00, t11, t01));

                    // Bottom (-Z)
                    Vector3 b00 = Cyl(r0, t0, 0f), b10 = Cyl(r1, t0, 0f);
                    Vector3 b11 = Cyl(r1, t1, 0f), b01 = Cyl(r0, t1, 0f);
                    tris.Add(new StlTriangle(b00, b11, b10));
                    tris.Add(new StlTriangle(b00, b01, b11));
                }
            }

            return tris;
        }

        private static string? ResolveRepoRoot()
        {
            string? projectsRoot = ProjectPaths.ResolveProjectsRoot();
            return projectsRoot == null ? null : Path.GetDirectoryName(Path.GetDirectoryName(projectsRoot)!);
        }
    }
}
