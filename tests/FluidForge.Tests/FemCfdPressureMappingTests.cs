using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.Su2;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    public sealed class FemCfdPressureMappingTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _tempRoot;

        public FemCfdPressureMappingTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_cfd_pmap_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void SurfacePressureField_CsvRoundtrip_And_ResultantForceMoment()
        {
            var original = new SurfacePressureField(
                sourceSolver: "OpenFOAM",
                patchName: "wall_top",
                referencePressurePa: 101325.0,
                isGaugePressure: true,
                faces: new[]
                {
                    new SurfacePressureFace(10.0, 5.0, 10.0, 0.0, 0.0, 1.0, 100.0, 20000.0),
                    new SurfacePressureFace(30.0, 5.0, 10.0, 0.0, 0.0, 1.0, 100.0, 40000.0)
                });

            string csvPath = Path.Combine(_tempRoot, "roundtrip.csv");
            original.WriteCsv(csvPath);
            SurfacePressureField loaded = SurfacePressureField.ReadCsv(csvPath);

            Assert.Equal("OpenFOAM", loaded.SourceSolver);
            Assert.Equal("wall_top", loaded.PatchName);
            Assert.Equal(101325.0, loaded.ReferencePressurePa, 6);
            Assert.True(loaded.IsGaugePressure);
            Assert.Equal(2, loaded.Faces.Count);
            Assert.Equal(20000.0, loaded.Faces[0].PressurePa, 9);
            Assert.Equal(40000.0, loaded.Faces[1].PressurePa, 9);

            // Force = Σ -p * 1e-6 * A * n = -(0.02*100 + 0.04*100) * (0,0,1) = (0, 0, -6) N
            double[] f = loaded.ComputeResultantForceN();
            Assert.Equal(0.0, f[0], 9);
            Assert.Equal(0.0, f[1], 9);
            Assert.Equal(-6.0, f[2], 9);

            // Moment about (20, 5, 10):
            // face 0: r = (-10, 0, 0), f = (0, 0, -2) => r x f = (0, -20, 0)
            // face 1: r = (+10, 0, 0), f = (0, 0, -4) => r x f = (0, +40, 0)
            // total M = (0, +20, 0) N*mm
            double[] m = loaded.ComputeResultantMomentNmm(20.0, 5.0, 10.0);
            Assert.Equal(0.0, m[0], 9);
            Assert.Equal(20.0, m[1], 9);
            Assert.Equal(0.0, m[2], 9);
        }

        [Fact]
        public void OpenFoamExporter_Distinguishes_Kinematic_Vs_Static_Pressure_And_Converts_Units()
        {
            // Fluid box above solid top face z = 0.01 m (10 mm):
            // Face wound outward from fluid cell (fluid -> solid = -Z): (0,0,0.01)-(0,0.02,0.01)-(0.05,0.02,0.01)-(0.05,0,0.01)
            // Area = 0.05 * 0.02 = 0.001 m² = 1000 mm², centroid = (25, 10, 10) mm, solid->fluid normal = (0, 0, +1).
            string kinCase = CreateSyntheticOpenFoamCase(
                Path.Combine(_tempRoot, "of_kin"),
                dimensions: "[0 2 -2 0 0 0 0]",
                pBoundaryEntry: "type zeroGradient;",
                internalFieldValue: "2.5");

            SurfacePressureField? kinField = OpenFoamWallPressureExporter.ExtractFromCase(kinCase, fluidDensityKgM3: 1000.0);
            Assert.NotNull(kinField);
            Assert.Single(kinField!.Faces);
            SurfacePressureFace kf = kinField.Faces[0];
            Assert.Equal(25.0, kf.XMm, 6);
            Assert.Equal(10.0, kf.YMm, 6);
            Assert.Equal(10.0, kf.ZMm, 6);
            Assert.Equal(0.0, kf.Nx, 6);
            Assert.Equal(0.0, kf.Ny, 6);
            Assert.Equal(1.0, kf.Nz, 6);
            Assert.Equal(1000.0, kf.AreaMm2, 6);
            // Kinematic p = 2.5 m²/s² * rho(1000) = 2500 Pa
            Assert.Equal(2500.0, kf.PressurePa, 6);

            // Static compressible pressure [1 -1 -2 0 0 0 0]: NOT multiplied by rho!
            string statCase = CreateSyntheticOpenFoamCase(
                Path.Combine(_tempRoot, "of_stat"),
                dimensions: "[1 -1 -2 0 0 0 0]",
                pBoundaryEntry: "type fixedValue;\n        value nonuniform List<scalar> 1 ( 104325.0 );",
                internalFieldValue: "101325.0");

            SurfacePressureField? statField = OpenFoamWallPressureExporter.ExtractFromCase(
                statCase, fluidDensityKgM3: 1.225, referencePressurePa: 101325.0);
            Assert.NotNull(statField);
            Assert.Single(statField!.Faces);
            Assert.Equal(3000.0, statField.Faces[0].PressurePa, 6);
        }

        [Fact]
        public void Su2Exporter_Extracts_GaugePressure_From_Cp_And_AbsolutePressure()
        {
            // Single quad at z = 0.01 m (10 mm), x in [0, 0.05], y in [0, 0.02], CCW winding -> +Z normal
            string vtuCp = Path.Combine(_tempRoot, "su2_cp.vtu");
            File.WriteAllText(vtuCp, BuildSyntheticSu2Vtu(includeCp: true, cpValue: 0.5, absPressurePa: 101325.0 + 9999.0));

            // qInf = 0.5 * 1.225 * 40^2 = 980 Pa => p_gauge = 980 * 0.5 = 490 Pa (prefers Cp)
            SurfacePressureField? cpField = Su2WallPressureExporter.ExtractFromVtu(
                vtuCp, dynamicPressurePa: 980.0, referencePressurePa: 101325.0);
            Assert.NotNull(cpField);
            Assert.Equal(2, cpField!.Faces.Count); // 1 quad split into 2 triangles
            Assert.All(cpField.Faces, f => Assert.Equal(490.0, f.PressurePa, 6));
            Assert.Equal(1000.0, cpField.Faces.Sum(f => f.AreaMm2), 6);

            // Fallback to Pressure - pRef when Pressure_Coefficient is absent (no atmospheric offset!)
            string vtuAbs = Path.Combine(_tempRoot, "su2_abs.vtu");
            File.WriteAllText(vtuAbs, BuildSyntheticSu2Vtu(includeCp: false, cpValue: 0.0, absPressurePa: 102825.0));

            SurfacePressureField? absField = Su2WallPressureExporter.ExtractFromVtu(
                vtuAbs, dynamicPressurePa: 980.0, referencePressurePa: 101325.0);
            Assert.NotNull(absField);
            Assert.Equal(2, absField!.Faces.Count);
            Assert.All(absField.Faces, f => Assert.Equal(1500.0, f.PressurePa, 6));
        }

        [Fact]
        public void Mapper_NormalFilter_Prevents_ThinPlate_CrossBleed()
        {
            // Thin plate of thickness 0.2 mm: top surface at z = 0.2 (+Z, +50 kPa), bottom at z = 0.0 (-Z, -80 kPa)
            var cfdFaces = new List<SurfacePressureFace>();
            int nx = 10, ny = 4;
            double dx = 100.0 / nx, dy = 20.0 / ny;
            for (int ix = 0; ix < nx; ix++)
            {
                for (int iy = 0; iy < ny; iy++)
                {
                    double cx = (ix + 0.5) * dx, cy = (iy + 0.5) * dy;
                    double area = dx * dy;
                    cfdFaces.Add(new SurfacePressureFace(cx, cy, 0.2, 0.0, 0.0, 1.0, area, 50_000.0));
                    cfdFaces.Add(new SurfacePressureFace(cx, cy, 0.0, 0.0, 0.0, -1.0, area, -80_000.0));
                }
            }
            var field = new SurfacePressureField("Test", "plate", 0.0, true, cfdFaces);

            // Build FEM top-surface triangles at z = 0.2 (+Z normal)
            (Dictionary<int, FemNode> nodes, List<FemSurfaceFace> topFaces) = BuildPlanarPlateFemFaces(100.0, 20.0, 0.2, 8, 3);

            CfdPressureMappingResult result = CfdSurfacePressureMapper.MapZone(field, "Top", topFaces, nodes);

            Assert.All(result.MappedFaces, mf => Assert.Equal(0.05, mf.PressureMPa, 9));
            Assert.True(result.ForceError < 1e-6, $"Expected ForceError < 1e-6, got {result.ForceError}");
            Assert.True(result.MomentError < 1e-6, $"Expected MomentError < 1e-6, got {result.MomentError}");
            Assert.Equal(nx * ny, result.MatchedCfdFaceCount);
        }

        [Fact]
        public void Mapper_ConservationGate_Passes_LinearField_And_Rejects_Mismatched_Field()
        {
            // Linear field p(x) = 1000 * x Pa over [0, 100] x [0, 20] at z = 10
            var cfdFaces = new List<SurfacePressureFace>();
            int nx = 40, ny = 8;
            double dx = 100.0 / nx, dy = 20.0 / ny;
            for (int ix = 0; ix < nx; ix++)
            {
                for (int iy = 0; iy < ny; iy++)
                {
                    double cx = (ix + 0.5) * dx, cy = (iy + 0.5) * dy;
                    cfdFaces.Add(new SurfacePressureFace(cx, cy, 10.0, 0.0, 0.0, 1.0, dx * dy, 1000.0 * cx));
                }
            }
            var matchingField = new SurfacePressureField("Test", "top", 0.0, true, cfdFaces);
            (Dictionary<int, FemNode> nodes, List<FemSurfaceFace> femFaces) = BuildPlanarPlateFemFaces(100.0, 20.0, 10.0, 20, 4);

            CfdPressureMappingResult ok = CfdSurfacePressureMapper.MapZone(matchingField, "Top", femFaces, nodes, maxForceError: 0.01);
            Assert.True(ok.ForceError < 0.01, $"ForceError={ok.ForceError}");
            Assert.True(ok.MomentError < 0.01, $"MomentError={ok.MomentError}");

            // Partial CFD coverage (only half of plate x in [0, 50]): FEM integrates full plate, CFD only half -> must fail!
            var halfField = new SurfacePressureField(
                "Test", "half", 0.0, true, cfdFaces.Where(f => f.XMm <= 50.0).ToList());
            var exHalf = Assert.Throws<FemSolveException>(() =>
                CfdSurfacePressureMapper.MapZone(halfField, "Top", femFaces, nodes, maxForceError: 0.01));
            Assert.Equal("FemPressureMappingMismatch", exHalf.ReasonCode);

            // Opposite normals only (-Z CFD on +Z FEM): must fail with FemPressureMappingMismatch!
            var flippedField = new SurfacePressureField(
                "Test", "flipped", 0.0, true,
                cfdFaces.Select(f => f with { Nz = -1.0 }).ToList());
            var exFlip = Assert.Throws<FemSolveException>(() =>
                CfdSurfacePressureMapper.MapZone(flippedField, "Top", femFaces, nodes, maxForceError: 0.01));
            Assert.Equal("FemPressureMappingMismatch", exFlip.ReasonCode);
        }

        [Fact]
        [Trait("Category", "FemIntegration")]
        public void LiveCalculix_Cantilever_LinearCfdPressure_Matches_Analytical_Within_2Percent()
        {
            // Clamped cantilever: L = 200 mm, b = 20 mm, h = 10 mm, Steel_316L_Wrought (E = 193,000 MPa, nu = 0.30)
            // Top surface (+Z at z = 10 mm) loaded by linear gauge pressure p(x) = p0 * (x / L), p0 = 500,000 Pa (0.5 MPa)
            // Triangular line load q(x) = q0 * (x / L), q0 = p0_MPa * b = 10 N/mm.
            // Analytical Euler-Bernoulli tip deflection: u_tip = 11 * q0 * L^4 / (120 * E * I)
            const double L = 200.0;
            const double b = 20.0;
            const double h = 10.0;
            const double p0Pa = 500_000.0;
            const double E = 193_000.0;
            double I = b * h * h * h / 12.0;
            double q0 = (p0Pa * 1e-6) * b;
            double analyticalTipMm = 11.0 * q0 * Math.Pow(L, 4) / (120.0 * E * I);

            string stlPath = Path.Combine(_tempRoot, "cantilever.stl");
            WriteBoxStl(stlPath, 0f, (float)L, 0f, (float)b, 0f, (float)h);

            // Write synthetic CFD surface pressure CSV with linear pressure on top (+Z) + bogus high pressure on bottom (-Z)
            var cfdFaces = new List<SurfacePressureFace>();
            int nx = 80, ny = 8;
            double dx = L / nx, dy = b / ny;
            for (int ix = 0; ix < nx; ix++)
            {
                for (int iy = 0; iy < ny; iy++)
                {
                    double cx = (ix + 0.5) * dx, cy = (iy + 0.5) * dy;
                    double pPa = p0Pa * (cx / L);
                    cfdFaces.Add(new SurfacePressureFace(cx, cy, h, 0.0, 0.0, 1.0, dx * dy, pPa));
                    // Opposite side (-Z) with huge bogus pressure to verify normal filter in live 3D run
                    cfdFaces.Add(new SurfacePressureFace(cx, cy, 0.0, 0.0, 0.0, -1.0, dx * dy, 2_000_000.0));
                }
            }
            string pressureCsv = Path.Combine(_tempRoot, "cfd_wall_pressure.csv");
            new SurfacePressureField("OpenFOAM", "wall", 0.0, true, cfdFaces).WriteCsv(pressureCsv);

            // Configure VerificationFine preset options
            var options = new FemOptions
            {
                Material = new FemMaterialOptions { Preset = "Steel_316L_Wrought" },
                ElementsPerCharacteristicLength = 50.0,
                ElementsThroughThickness = 3.0,
                CurvatureElementsPerCircle = 48,
                MaxElements = 2_000_000,
                MeshConvergenceCheck = true,
                Threads = 4,
                BoundaryConditions =
                {
                    new FemBoundaryConditionSpec { Zone = "Clamp", Type = FemBoundaryConditionType.Fixed },
                    new FemBoundaryConditionSpec
                    {
                        Zone = "Top",
                        Type = FemBoundaryConditionType.Pressure,
                        LoadSource = FemLoadSource.CfdSurfacePressureField,
                        PressureFieldArtifactKey = ModelRecord.CfdWallPressureField,
                        PressureFieldScale = 1.0,
                        PressureFieldMaxForceError = 0.01
                    }
                }
            };
            Assert.Empty(options.Validate());

            var zones = new List<BoundaryZoneSpec>
            {
                new(
                    Name: "Clamp",
                    Role: BoundaryZoneRole.Mount,
                    Shape: BoundaryZoneShape.Plane,
                    Origin: new Vector3(0f, (float)(b * 0.5), (float)(h * 0.5)),
                    Axis: new Vector3(-1f, 0f, 0f),
                    LengthMm: 0.05f),
                new(
                    Name: "Top",
                    Role: BoundaryZoneRole.Load,
                    Shape: BoundaryZoneShape.Plane,
                    Origin: new Vector3((float)(L * 0.5), (float)(b * 0.5), (float)h),
                    Axis: new Vector3(0f, 0f, 1f),
                    LengthMm: 0.05f)
            };

            var geom = new GeometryResult { StlPath = stlPath, BoundaryZones = zones };
            var config = SimulationConfig.CreateDefault();
            var request = new MeshRequest(stlPath, 0, 0, config, 1.0f, _tempRoot, Geometry: geom);

            var mesher = new GmshFemMesher(options);
            string meshInp = mesher.GenerateMesh(request);

            var record = new ModelRecord { StlPath = stlPath, MeshPath = meshInp };
            record.Artifacts[ModelRecord.CfdWallPressureField] = pressureCsv;

            var solver = new CalculixSolver(options);
            solver.Solve(meshInp, record, config, _tempRoot);

            Assert.NotNull(solver.LastResult);
            Assert.NotNull(solver.LastResult!.Gates);

            double forceErr = record.PassiveParameters["Fem_PressureMapForceErr"];
            double momentErr = record.PassiveParameters["Fem_PressureMapMomentErr"];
            double eqErr = record.PassiveParameters["Fem_EquilibriumError"];
            double enErr = record.PassiveParameters["Fem_EnergyError"];

            // Tip deflection: mean |Uz| at tip end (x >= L - 0.05 mm)
            FemCaseResult res = solver.LastResult!;
            double tipUz = res.Nodes.Values
                .Where(n => n.X >= L - 0.05)
                .Average(n => Math.Abs(res.Parsed.DisplacementsMm[n.Id].Uz));
            double relDeflErr = Math.Abs(tipUz - analyticalTipMm) / analyticalTipMm;

            _output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Cantilever linear CFD pressure: u_tip={tipUz:F4} mm vs analytical={analyticalTipMm:F4} mm (relErr={relDeflErr:P3}); forceErr={forceErr:P4}, momentErr={momentErr:P4}, eqErr={eqErr:G3}, energyErr={enErr:G3}, elements={res.Meta.ElementCount}, converged={record.PassiveParameters.GetValueOrDefault("Fem_MeshConverged")}"));

            Assert.True(forceErr < 0.01, $"Fem_PressureMapForceErr={forceErr:P4} >= 1%");
            Assert.True(momentErr < 0.01, $"Fem_PressureMapMomentErr={momentErr:P4} >= 1%");
            Assert.True(eqErr <= FemPhysicsGates.EquilibriumTolerance, $"EquilibriumError={eqErr}");
            Assert.True(enErr <= FemPhysicsGates.EnergyTolerance, $"EnergyError={enErr}");
            Assert.True(relDeflErr <= 0.02, $"Tip deflection error {relDeflErr:P3} exceeded 2% (got {tipUz:F4} vs {analyticalTipMm:F4} mm)");

            // Verify fem_summary.json contains the new mapping error fields
            string summaryPath = Path.Combine(Path.GetDirectoryName(meshInp)!, "fem_summary.json");
            using JsonDocument summaryDoc = JsonDocument.Parse(File.ReadAllText(summaryPath));
            Assert.True(summaryDoc.RootElement.TryGetProperty("Fem_PressureMapForceErr", out _));
            Assert.True(summaryDoc.RootElement.TryGetProperty("Fem_PressureMapMomentErr", out _));
        }

        private static string CreateSyntheticOpenFoamCase(
            string caseDir, string dimensions, string pBoundaryEntry, string internalFieldValue)
        {
            string polyMesh = Path.Combine(caseDir, "constant", "polyMesh");
            string timeDir = Path.Combine(caseDir, "100");
            Directory.CreateDirectory(polyMesh);
            Directory.CreateDirectory(timeDir);

            File.WriteAllText(Path.Combine(polyMesh, "points"), """
FoamFile { version 2.0; format ascii; class vectorField; object points; }
4
(
(0 0 0.01)
(0 0.02 0.01)
(0.05 0.02 0.01)
(0.05 0 0.01)
)
""");
            File.WriteAllText(Path.Combine(polyMesh, "faces"), """
FoamFile { version 2.0; format ascii; class faceList; object faces; }
1
(
4(0 1 2 3)
)
""");
            File.WriteAllText(Path.Combine(polyMesh, "owner"), """
FoamFile { version 2.0; format ascii; class labelList; object owner; }
1
(
0
)
""");
            File.WriteAllText(Path.Combine(polyMesh, "boundary"), """
FoamFile { version 2.0; format ascii; class polyBoundaryMesh; object boundary; }
1
(
    wall
    {
        type            wall;
        nFaces          1;
        startFace       0;
    }
)
""");
            File.WriteAllText(Path.Combine(timeDir, "p"), $@"
FoamFile {{ version 2.0; format ascii; class volScalarField; object p; }}
dimensions      {dimensions};
internalField   uniform {internalFieldValue};
boundaryField
{{
    wall
    {{
        {pBoundaryEntry}
    }}
}}
");
            return caseDir;
        }

        private static string BuildSyntheticSu2Vtu(bool includeCp, double cpValue, double absPressurePa)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\"?>");
            sb.AppendLine("<VTKFile type=\"UnstructuredGrid\" version=\"0.1\" byte_order=\"LittleEndian\">");
            sb.AppendLine("<UnstructuredGrid><Piece NumberOfPoints=\"4\" NumberOfCells=\"1\">");
            sb.AppendLine("<Points><DataArray type=\"Float64\" NumberOfComponents=\"3\" format=\"ascii\">");
            sb.AppendLine("0.0 0.0 0.01  0.05 0.0 0.01  0.05 0.02 0.01  0.0 0.02 0.01");
            sb.AppendLine("</DataArray></Points>");
            sb.AppendLine("<Cells>");
            sb.AppendLine("<DataArray type=\"Int32\" Name=\"connectivity\" format=\"ascii\">0 1 2 3</DataArray>");
            sb.AppendLine("<DataArray type=\"Int32\" Name=\"offsets\" format=\"ascii\">4</DataArray>");
            sb.AppendLine("<DataArray type=\"UInt8\" Name=\"types\" format=\"ascii\">9</DataArray>");
            sb.AppendLine("</Cells>");
            sb.AppendLine("<PointData>");
            if (includeCp)
            {
                sb.AppendLine(FormattableString.Invariant(
                    $"<DataArray type=\"Float64\" Name=\"Pressure_Coefficient\" format=\"ascii\">{cpValue} {cpValue} {cpValue} {cpValue}</DataArray>"));
            }
            sb.AppendLine(FormattableString.Invariant(
                $"<DataArray type=\"Float64\" Name=\"Pressure\" format=\"ascii\">{absPressurePa} {absPressurePa} {absPressurePa} {absPressurePa}</DataArray>"));
            sb.AppendLine("</PointData>");
            sb.AppendLine("</Piece></UnstructuredGrid></VTKFile>");
            return sb.ToString();
        }

        private static (Dictionary<int, FemNode> Nodes, List<FemSurfaceFace> Faces) BuildPlanarPlateFemFaces(
            double lx, double ly, double z, int nx, int ny)
        {
            var nodes = new Dictionary<int, FemNode>();
            int[,] grid = new int[nx + 1, ny + 1];
            int nextId = 1;
            for (int ix = 0; ix <= nx; ix++)
            {
                for (int iy = 0; iy <= ny; iy++)
                {
                    int id = nextId++;
                    grid[ix, iy] = id;
                    nodes[id] = new FemNode(id, lx * ix / nx, ly * iy / ny, z);
                }
            }

            var faces = new List<FemSurfaceFace>(nx * ny * 2);
            double cellArea = (lx / nx) * (ly / ny);
            int elemId = 1;
            for (int ix = 0; ix < nx; ix++)
            {
                for (int iy = 0; iy < ny; iy++)
                {
                    int n00 = grid[ix, iy];
                    int n10 = grid[ix + 1, iy];
                    int n11 = grid[ix + 1, iy + 1];
                    int n01 = grid[ix, iy + 1];
                    faces.Add(new FemSurfaceFace(elemId++, "S1", n00, n10, n11, Array.Empty<int>(), 0.5 * cellArea)
                    {
                        OutwardNormal = new[] { 0.0, 0.0, 1.0 }
                    });
                    faces.Add(new FemSurfaceFace(elemId++, "S1", n00, n11, n01, Array.Empty<int>(), 0.5 * cellArea)
                    {
                        OutwardNormal = new[] { 0.0, 0.0, 1.0 }
                    });
                }
            }
            return (nodes, faces);
        }

        private static void WriteBoxStl(string path, float x0, float x1, float y0, float y1, float z0, float z1)
        {
            var v000 = new Vector3(x0, y0, z0);
            var v100 = new Vector3(x1, y0, z0);
            var v110 = new Vector3(x1, y1, z0);
            var v010 = new Vector3(x0, y1, z0);
            var v001 = new Vector3(x0, y0, z1);
            var v101 = new Vector3(x1, y0, z1);
            var v111 = new Vector3(x1, y1, z1);
            var v011 = new Vector3(x0, y1, z1);

            var tris = new List<StlTriangle>
            {
                // -Z (bottom)
                new(v000, v010, v110), new(v000, v110, v100),
                // +Z (top)
                new(v001, v101, v111), new(v001, v111, v011),
                // -Y (front)
                new(v000, v100, v101), new(v000, v101, v001),
                // +Y (back)
                new(v010, v011, v111), new(v010, v111, v110),
                // -X (left / clamp)
                new(v000, v001, v011), new(v000, v011, v010),
                // +X (right / free tip)
                new(v100, v110, v111), new(v100, v111, v101)
            };
            StlWriter.WriteBinary(path, tris);
        }
    }
}
