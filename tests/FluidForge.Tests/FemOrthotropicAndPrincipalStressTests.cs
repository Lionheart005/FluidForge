using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Xml.Linq;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Verification;
using Xunit;
using Xunit.Abstractions;

namespace FluidForge.Tests
{
    public sealed class FemOrthotropicAndPrincipalStressTests : IDisposable
    {
        private readonly string _tempRoot;

        public FemOrthotropicAndPrincipalStressTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_wp525_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        // ---------------- 1. 3x3 Symmetric Eigenvalue Solver & Build-Direction Stress ----------------

        [Theory]
        [InlineData(0.0)]
        [InlineData(42.5)]
        [InlineData(-125.0)]
        public void ComputePrincipalStresses_Hydrostatic_Is_Exact(double p)
        {
            (double s1, double s2, double s3) = CalculixResultParser.ComputePrincipalStresses(p, p, p, 0.0, 0.0, 0.0);
            Assert.InRange(Math.Abs(s1 - p), 0.0, 1e-12);
            Assert.InRange(Math.Abs(s2 - p), 0.0, 1e-12);
            Assert.InRange(Math.Abs(s3 - p), 0.0, 1e-12);
        }

        [Fact]
        public void ComputePrincipalStresses_Uniaxial_And_PureShear_Are_Exact()
        {
            // Uniaxial tension along Z
            var (t1, t2, t3) = CalculixResultParser.ComputePrincipalStresses(0.0, 0.0, 80.0, 0.0, 0.0, 0.0);
            Assert.Equal(80.0, t1, 12);
            Assert.Equal(0.0, t2, 12);
            Assert.Equal(0.0, t3, 12);

            // Uniaxial compression along Y
            var (c1, c2, c3) = CalculixResultParser.ComputePrincipalStresses(0.0, -55.0, 0.0, 0.0, 0.0, 0.0);
            Assert.Equal(0.0, c1, 12);
            Assert.Equal(0.0, c2, 12);
            Assert.Equal(-55.0, c3, 12);

            // Pure shear in XY plane: eigenvalues (+tau, 0, -tau)
            const double tau = 37.5;
            var (p1, p2, p3) = CalculixResultParser.ComputePrincipalStresses(0.0, 0.0, 0.0, tau, 0.0, 0.0);
            Assert.InRange(Math.Abs(p1 - tau), 0.0, 1e-12);
            Assert.InRange(Math.Abs(p2), 0.0, 1e-12);
            Assert.InRange(Math.Abs(p3 + tau), 0.0, 1e-12);
        }

        [Fact]
        public void ComputePrincipalStresses_Rotated3DTensor_Recovers_Eigenvalues_Within_1e10()
        {
            // Construct an orthonormal rotation Q via Euler angles (alpha, beta, gamma)
            double a = 0.73, b = -1.12, g = 0.41;
            double ca = Math.Cos(a), sa = Math.Sin(a);
            double cb = Math.Cos(b), sb = Math.Sin(b);
            double cg = Math.Cos(g), sg = Math.Sin(g);

            double[,] q =
            {
                { ca * cb, ca * sb * sg - sa * cg, ca * sb * cg + sa * sg },
                { sa * cb, sa * sb * sg + ca * cg, sa * sb * cg - ca * sg },
                { -sb,     cb * sg,                cb * cg                }
            };

            double[] diag = { 123.456, 17.89, -64.321 };
            double[,] s = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    s[i, j] = q[i, 0] * diag[0] * q[j, 0] + q[i, 1] * diag[1] * q[j, 1] + q[i, 2] * diag[2] * q[j, 2];

            var (e1, e2, e3) = CalculixResultParser.ComputePrincipalStresses(s[0, 0], s[1, 1], s[2, 2], s[0, 1], s[1, 2], s[0, 2]);
            Assert.True(Math.Abs(e1 - diag[0]) < 1e-10, $"e1 error: {Math.Abs(e1 - diag[0])}");
            Assert.True(Math.Abs(e2 - diag[1]) < 1e-10, $"e2 error: {Math.Abs(e2 - diag[1])}");
            Assert.True(Math.Abs(e3 - diag[2]) < 1e-10, $"e3 error: {Math.Abs(e3 - diag[2])}");

            // Build-direction stress along eigenvector 0 equals diag[0]
            double[] v0 = { q[0, 0], q[1, 0], q[2, 0] };
            double sb0 = CalculixResultParser.ComputeBuildDirStress(s[0, 0], s[1, 1], s[2, 2], s[0, 1], s[1, 2], s[0, 2], v0);
            Assert.True(Math.Abs(sb0 - diag[0]) < 1e-10);
        }

        // ---------------- 2. Positive-Definiteness & Material Validation ----------------

        [Fact]
        public void OrthotropicFdm_Valid_Custom_And_Preset_Resolve_Correctly()
        {
            var custom = new FemMaterialOptions
            {
                Name = "CustomFdm",
                Model = FemMaterialModel.OrthotropicFdm,
                YoungsModulusMPa = 3000.0,
                YoungsModulusZMPa = 1500.0,
                PoissonsRatio = 0.35,
                PoissonsRatioXZ = 0.25,
                ShearModulusXZMPa = 600.0,
                DensityKgM3 = 1240.0,
                YieldStrengthMPa = 50.0,
                YieldStrengthZMPa = 25.0,
                BuildDirection = new[] { 0.0, 0.0, 5.0 }
            };
            ResolvedFemMaterial r = custom.ResolveEffective();
            Assert.Equal(FemMaterialModel.OrthotropicFdm, r.Model);
            Assert.Equal(3000.0, r.YoungsModulusMPa, 9);
            Assert.Equal(1500.0, r.YoungsModulusZMPa!.Value, 9);
            Assert.Equal(600.0, r.ShearModulusXZMPa!.Value, 9);
            Assert.Equal(0.25, r.PoissonsRatioXZ!.Value, 9);
            Assert.Equal(3000.0 / (2.0 * 1.35), r.ShearModulusXYMPa!.Value, 9);
            Assert.Equal(25.0, r.YieldStrengthZMPa!.Value, 9);
            Assert.Equal(0.0, r.BuildDirection[0], 12);
            Assert.Equal(0.0, r.BuildDirection[1], 12);
            Assert.Equal(1.0, r.BuildDirection[2], 12);

            // FDM preset with OrthotropicFdm model resolves using curated orthotropic constants
            ResolvedFemMaterial presetOrtho = new FemMaterialOptions
            {
                Preset = "PLA_FDM_XY",
                Model = FemMaterialModel.OrthotropicFdm
            }.ResolveEffective();
            Assert.Equal(3250.0, presetOrtho.YoungsModulusMPa, 6);
            Assert.Equal(3071.0, presetOrtho.YoungsModulusZMPa!.Value, 6);
            Assert.Equal(33.1, presetOrtho.YieldStrengthZMPa!.Value, 6);
        }

        [Fact]
        public void OrthotropicFdm_Rejects_NonPositiveDefinite_And_Invalid_Parameters()
        {
            FemMaterialOptions ValidBase() => new()
            {
                Name = "TestOrtho",
                Model = FemMaterialModel.OrthotropicFdm,
                YoungsModulusMPa = 3000.0,
                YoungsModulusZMPa = 1500.0,
                PoissonsRatio = 0.35,
                PoissonsRatioXZ = 0.25,
                ShearModulusXZMPa = 600.0,
                DensityKgM3 = 1240.0,
                YieldStrengthMPa = 50.0,
                YieldStrengthZMPa = 25.0
            };

            // Violates 1 - nu12 - 2 * nu13 * nu31 > 0:
            // nu31 = 0.9 * (1500 / 3000) = 0.45 => 1 - 0.35 - 2 * 0.9 * 0.45 = -0.16 <= 0
            var nonPd = ValidBase();
            nonPd.PoissonsRatioXZ = 0.9;
            var exPd = Assert.Throws<InvalidOperationException>(() => nonPd.ResolveEffective());
            Assert.Contains("[CONFIG]", exPd.Message);
            Assert.Contains("positive-definiteness", exPd.Message, StringComparison.OrdinalIgnoreCase);

            // Exact boundary 1 - nu12 - 2 * nu13^2 * (E3/E1) == 0 must also be rejected
            var boundary = ValidBase();
            boundary.PoissonsRatioXZ = Math.Sqrt((1.0 - 0.35) / (2.0 * (1500.0 / 3000.0)));
            Assert.Throws<InvalidOperationException>(() => boundary.ResolveEffective());

            // |nu12| >= 1
            var badNu12 = ValidBase();
            badNu12.PoissonsRatio = 1.0;
            Assert.Contains("[CONFIG]", Assert.Throws<InvalidOperationException>(() => badNu12.ResolveEffective()).Message);

            // Missing required orthotropic property
            var missingEz = ValidBase();
            missingEz.YoungsModulusZMPa = null;
            Assert.Contains("YoungsModulusZMPa", Assert.Throws<InvalidOperationException>(() => missingEz.ResolveEffective()).Message);

            // Non-positive G_xz
            var badG = ValidBase();
            badG.ShearModulusXZMPa = 0.0;
            Assert.Contains("[CONFIG]", Assert.Throws<InvalidOperationException>(() => badG.ResolveEffective()).Message);

            // Zero BuildDirection
            var zeroDir = ValidBase();
            zeroDir.BuildDirection = new[] { 0.0, 0.0, 0.0 };
            Assert.Contains("[CONFIG]", Assert.Throws<InvalidOperationException>(() => zeroDir.ResolveEffective()).Message);

            // Invalid YieldStrengthZMPa
            var badYieldZ = ValidBase();
            badYieldZ.YieldStrengthZMPa = -5.0;
            Assert.Contains("[CONFIG]", Assert.Throws<InvalidOperationException>(() => badYieldZ.ResolveEffective()).Message);
        }

        // ---------------- 3. CalculiX Deck Generation (*ORIENTATION + ENGINEERING CONSTANTS) ----------------

        [Fact]
        public void DeckGenerator_Emits_Orientation_And_EngineeringConstants_For_OrthotropicFdm_And_Leaves_Isotropic_Unchanged()
        {
            var meta = new FemMeshMeta
            {
                NodeCount = 10,
                ElementCount = 1,
                SupportNodeCount = 3,
                TotalVolumeMm3 = 100.0,
                BBoxDiagonalMm = 17.32
            };

            // Default Z build direction
            var orthoOptsZ = new FemOptions
            {
                Material = new FemMaterialOptions
                {
                    Name = "FdmZ",
                    Model = FemMaterialModel.OrthotropicFdm,
                    YoungsModulusMPa = 3000.0,
                    YoungsModulusZMPa = 1500.0,
                    PoissonsRatio = 0.35,
                    PoissonsRatioXZ = 0.25,
                    ShearModulusXZMPa = 600.0,
                    DensityKgM3 = 1240.0,
                    YieldStrengthMPa = 50.0
                }
            };
            string dirZ = Path.Combine(_tempRoot, "deck_z");
            Directory.CreateDirectory(dirZ);
            string inpZ = CalculixDeckGenerator.Generate(dirZ, "mesh.inp", orthoOptsZ, meta);
            string textZ = File.ReadAllText(inpZ);

            Assert.Contains("*ORIENTATION, NAME=ORI_BUILD", textZ);
            Assert.Contains("1, 0, 0, 0, 1, 0", textZ);
            Assert.Contains("*ELASTIC, TYPE=ENGINEERING CONSTANTS", textZ);
            Assert.Contains("3000, 3000, 1500, 0.35, 0.25, 0.25,", textZ);
            Assert.Contains("*SOLID SECTION, ELSET=EALL, MATERIAL=FDMZ, ORIENTATION=ORI_BUILD", textZ);

            // Rotated oblique build direction [1, 2, 3] -> verify right-handed orthonormal basis
            var (e1, e2, e3) = CalculixDeckGenerator.BuildMaterialOrientationBasis(new[] { 1.0, 2.0, 3.0 });
            double dot12 = e1[0] * e2[0] + e1[1] * e2[1] + e1[2] * e2[2];
            double dot13 = e1[0] * e3[0] + e1[1] * e3[1] + e1[2] * e3[2];
            double dot23 = e2[0] * e3[0] + e2[1] * e3[1] + e2[2] * e3[2];
            Assert.InRange(Math.Abs(dot12), 0.0, 1e-12);
            Assert.InRange(Math.Abs(dot13), 0.0, 1e-12);
            Assert.InRange(Math.Abs(dot23), 0.0, 1e-12);
            // Cross product e1 x e2 == e3
            double cx = e1[1] * e2[2] - e1[2] * e2[1];
            double cy = e1[2] * e2[0] - e1[0] * e2[2];
            double cz = e1[0] * e2[1] - e1[1] * e2[0];
            Assert.InRange(Math.Abs(cx - e3[0]), 0.0, 1e-12);
            Assert.InRange(Math.Abs(cy - e3[1]), 0.0, 1e-12);
            Assert.InRange(Math.Abs(cz - e3[2]), 0.0, 1e-12);

            // IsotropicLinear must remain completely unchanged
            var isoOpts = new FemOptions { Material = new FemMaterialOptions { Preset = "AlSi10Mg_LPBF_StressRelieved" } };
            string dirIso = Path.Combine(_tempRoot, "deck_iso");
            Directory.CreateDirectory(dirIso);
            string textIso = File.ReadAllText(CalculixDeckGenerator.Generate(dirIso, "mesh.inp", isoOpts, meta));
            Assert.DoesNotContain("*ORIENTATION", textIso);
            Assert.DoesNotContain("ENGINEERING CONSTANTS", textIso);
            Assert.Contains("*SOLID SECTION, ELSET=EALL, MATERIAL=ALSI10MG_LPBF_STRESSRELIEVED", textIso);
        }

        // ---------------- 4. VTU Export & Multi-Load Envelope ----------------

        [Fact]
        public void VtuWriter_Exports_MaxPrincipal_And_BuildDirStress_Fields()
        {
            var nodes = new Dictionary<int, FemNode>
            {
                [1] = new(1, 0, 0, 0),
                [2] = new(2, 10, 0, 0),
                [3] = new(3, 0, 10, 0),
                [4] = new(4, 0, 0, 10)
            };
            var elements = new List<FemTetElement>
            {
                new() { Id = 1, Order = 1, Nodes = new[] { 1, 2, 3, 4 } }
            };
            var parsed = new FemParseResult
            {
                DisplacementsMm = new Dictionary<int, (double, double, double)>
                {
                    [1] = (0, 0, 0), [2] = (0.01, 0, 0), [3] = (0, 0, 0), [4] = (0, 0, 0.02)
                },
                NodalVonMisesMPa = new Dictionary<int, double> { [1] = 10, [2] = 12, [3] = 14, [4] = 16 },
                NodalMaxPrincipalMPa = new Dictionary<int, double> { [1] = 11.5, [2] = 13.5, [3] = 15.5, [4] = 17.5 },
                NodalBuildDirStressMPa = new Dictionary<int, double> { [1] = 5.25, [2] = 6.25, [3] = 7.25, [4] = 8.25 }
            };

            string vtuPath = Path.Combine(_tempRoot, "test.vtu");
            CalculixVtuWriter.Write(vtuPath, nodes, elements, parsed);

            XDocument doc = XDocument.Load(vtuPath);
            var arrays = doc.Descendants("DataArray").ToDictionary(e => (string?)e.Attribute("Name") ?? "", e => e);
            Assert.True(arrays.ContainsKey("MaxPrincipal_MPa"));
            Assert.True(arrays.ContainsKey("BuildDirStress_MPa"));
            Assert.Equal("Float64", (string?)arrays["MaxPrincipal_MPa"].Attribute("type"));
            Assert.Equal("1", (string?)arrays["MaxPrincipal_MPa"].Attribute("NumberOfComponents"));
            Assert.Equal("Float64", (string?)arrays["BuildDirStress_MPa"].Attribute("type"));
            Assert.Equal("1", (string?)arrays["BuildDirStress_MPa"].Attribute("NumberOfComponents"));
            Assert.Contains("17.5", arrays["MaxPrincipal_MPa"].Value);
            Assert.Contains("8.25", arrays["BuildDirStress_MPa"].Value);
        }

        [Fact]
        public void ParseResult_Envelope_Aggregates_Principal_And_Interlayer_Metrics_Across_LoadCases()
        {
            var lc1 = new FemParseResult
            {
                MaxVonMisesMPa = 20.0,
                MaxPrincipalStressMPa = 15.0,
                MinPrincipalStressMPa = -5.0,
                MaxBuildDirStressMPa = 10.0,
                MinInterlayerSafetyFactor = 2.5
            };
            var lc2 = new FemParseResult
            {
                MaxVonMisesMPa = 30.0,
                MaxPrincipalStressMPa = 28.0,
                MinPrincipalStressMPa = -18.0,
                MaxBuildDirStressMPa = 12.5,
                MinInterlayerSafetyFactor = 2.0
            };

            FemParseResult env = FemParseResult.Envelope(lc2, new[] { lc1, lc2 });
            Assert.Equal(28.0, env.MaxPrincipalStressMPa, 9);
            Assert.Equal(-18.0, env.MinPrincipalStressMPa, 9);
            Assert.Equal(12.5, env.MaxBuildDirStressMPa, 9);
            Assert.Equal(2.0, env.MinInterlayerSafetyFactor!.Value, 9);

            // Compression in build direction -> capped analogously to MinSafetyFactor
            double? sfComp = CalculixResultParser.ComputeInterlayerSafetyFactor(25.0, -10.0);
            Assert.Equal(25.0 / 1e-6, sfComp!.Value, 6);
            Assert.Null(CalculixResultParser.ComputeInterlayerSafetyFactor(null, 10.0));
        }
    }

    /// <summary>
    /// Live Gmsh + CalculiX integration tests for WP5.2.5:
    /// orthotropic FDM tensile bar along X (in-plane E_xy) vs. Z (build-direction E_z) and rotated BuildDirection = [1, 0, 0].
    /// </summary>
    [Trait("Category", "FemIntegration")]
    public sealed class FemOrthotropicLiveIntegrationTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _tempRoot;

        public FemOrthotropicLiveIntegrationTests(ITestOutputHelper output)
        {
            _output = output;
            _tempRoot = Path.Combine(Path.GetTempPath(), "fem_wp525_live_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        private static FemMaterialOptions CreateOrthotropicFdmMaterial(double[] buildDirection) => new()
        {
            Name = "OrthoFdmTest",
            Model = FemMaterialModel.OrthotropicFdm,
            YoungsModulusMPa = 3000.0,
            YoungsModulusZMPa = 1500.0,
            ShearModulusXZMPa = 600.0,
            PoissonsRatio = 0.35,
            PoissonsRatioXZ = 0.25,
            DensityKgM3 = 1240.0,
            YieldStrengthMPa = 50.0,
            YieldStrengthZMPa = 25.0,
            BuildDirection = buildDirection
        };

        private static (ModelRecord Record, FemCaseResult Result) RunLiveUniaxialBar(
            string dir,
            double lx, double ly, double lz,
            int loadAxis, // 0 = X, 2 = Z
            double tensileStressMPa,
            double[] buildDirection)
        {
            Directory.CreateDirectory(dir);
            List<StlTriangle> stl = BenchmarkGeometry.Box(0, lx, 0, ly, 0, lz);
            const float tol = 0.1f;

            var zones = new List<BoundaryZoneSpec>
            {
                new("x0", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitX, LengthMm: tol),
                new("y0", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitY, LengthMm: tol),
                new("z0", BoundaryZoneRole.Mount, BoundaryZoneShape.Plane, Origin: Vector3.Zero, Axis: Vector3.UnitZ, LengthMm: tol),
                loadAxis == 0
                    ? new("load", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3((float)lx, 0f, 0f), Axis: Vector3.UnitX, LengthMm: tol)
                    : new("load", BoundaryZoneRole.Load, BoundaryZoneShape.Plane, Origin: new Vector3(0f, 0f, (float)lz), Axis: Vector3.UnitZ, LengthMm: tol)
            };

            FemOptions options = FemBenchmarkSuite.LoadPresetOptions("Fem:StaticLinear:Standard");
            options.Material = CreateOrthotropicFdmMaterial(buildDirection);
            options.GravityMmS2 = null;
            options.Threads = 4;
            options.KeepRawFrd = true;
            options.ExportVtu = true;
            options.BoundaryConditions = new List<FemBoundaryConditionSpec>
            {
                new() { Zone = "x0", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 1.0, 0.0, 0.0 } },
                new() { Zone = "y0", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 1.0, 0.0 } },
                new() { Zone = "z0", Type = FemBoundaryConditionType.Sliding, SlideNormal = new[] { 0.0, 0.0, 1.0 } },
                // Negative *DSLOAD pressure pulls outward (uniform uniaxial tension)
                new() { Zone = "load", Type = FemBoundaryConditionType.Pressure, PressureMPa = -tensileStressMPa }
            };
            options.Validate();

            string stlPath = Path.Combine(dir, "bar.stl");
            StlWriter.WriteBinary(stlPath, stl);
            var geo = new GeometryResult { StlPath = stlPath, MeshUnit = "mm" };
            geo.BoundaryZones.AddRange(zones);

            var mesher = new GmshFemMesher(options);
            var solver = new CalculixSolver(options);
            var sim = SimulationConfig.CreateDefault();
            string meshInp = mesher.GenerateMesh(new MeshRequest(stlPath, 1, 1, sim, 1.0f, dir, Geometry: geo));
            var record = new ModelRecord { Iteration = 1, Variant = 1 };
            solver.Solve(meshInp, record, sim, dir);
            return (record, solver.LastResult!);
        }

        [Fact]
        public void OrthotropicFdm_UniaxialTension_XY_vs_Z_And_RotatedBuildDirection_Matches_Analytical_Within_1Percent()
        {
            const double length = 40.0;
            const double width = 10.0;
            const double sigma = 10.0; // MPa
            const double eXy = 3000.0;
            const double eZ = 1500.0;
            const double yieldZ = 25.0;

            double expectedStrainXy = sigma / eXy;
            double expectedStrainZ = sigma / eZ;
            double expectedSfZ = yieldZ / sigma; // 2.5

            // Case 1: Tension along X (in-plane XY) with BuildDirection = [0, 0, 1]
            var (recX, resX) = RunLiveUniaxialBar(
                Path.Combine(_tempRoot, "bar_x_build_z"),
                lx: length, ly: width, lz: width,
                loadAxis: 0,
                tensileStressMPa: sigma,
                buildDirection: new[] { 0.0, 0.0, 1.0 });

            double uxEndX = resX.Nodes.Values
                .Where(n => Math.Abs(n.X - length) < 0.1)
                .Average(n => resX.Parsed.DisplacementsMm[n.Id].Ux);
            double strainX = uxEndX / length;
            double errStrainX = Math.Abs(strainX - expectedStrainXy) / expectedStrainXy;

            _output.WriteLine($"Case 1 (Pull X, Build Z): strain={strainX:G6} vs ref={expectedStrainXy:G6} (err={errStrainX * 100:F4}%), "
                + $"s1={recX.PassiveParameters["Fem_MaxPrincipalStressMPa"]:G6}, sBuild={recX.PassiveParameters["Fem_MaxBuildDirStressMPa"]:G6}");

            Assert.True(errStrainX <= 0.01, $"XY strain error {errStrainX:P3} exceeded 1%.");
            Assert.True(Math.Abs(recX.PassiveParameters["Fem_MaxPrincipalStressMPa"] - sigma) / sigma <= 0.01);
            Assert.InRange(Math.Abs(recX.PassiveParameters["Fem_MaxBuildDirStressMPa"]), 0.0, 0.1);
            Assert.True(resX.Gates!.EquilibriumError < FemPhysicsGates.EquilibriumTolerance);
            Assert.True(resX.Gates!.EnergyError < FemPhysicsGates.EnergyTolerance);

            // Case 2: Tension along Z (build direction) with BuildDirection = [0, 0, 1]
            var (recZ, resZ) = RunLiveUniaxialBar(
                Path.Combine(_tempRoot, "bar_z_build_z"),
                lx: width, ly: width, lz: length,
                loadAxis: 2,
                tensileStressMPa: sigma,
                buildDirection: new[] { 0.0, 0.0, 1.0 });

            double uzEndZ = resZ.Nodes.Values
                .Where(n => Math.Abs(n.Z - length) < 0.1)
                .Average(n => resZ.Parsed.DisplacementsMm[n.Id].Uz);
            double strainZ = uzEndZ / length;
            double errStrainZ = Math.Abs(strainZ - expectedStrainZ) / expectedStrainZ;

            _output.WriteLine($"Case 2 (Pull Z, Build Z): strain={strainZ:G6} vs ref={expectedStrainZ:G6} (err={errStrainZ * 100:F4}%), "
                + $"s1={recZ.PassiveParameters["Fem_MaxPrincipalStressMPa"]:G6}, sBuild={recZ.PassiveParameters["Fem_MaxBuildDirStressMPa"]:G6}, "
                + $"sfInterlayer={recZ.PassiveParameters["Fem_MinInterlayerSafetyFactor"]:G6}");

            Assert.True(errStrainZ <= 0.01, $"Z strain error {errStrainZ:P3} exceeded 1%.");
            Assert.True(Math.Abs(recZ.PassiveParameters["Fem_MaxBuildDirStressMPa"] - sigma) / sigma <= 0.01);
            Assert.True(Math.Abs(recZ.PassiveParameters["Fem_MinInterlayerSafetyFactor"] - expectedSfZ) / expectedSfZ <= 0.01);
            Assert.True(resZ.Gates!.EquilibriumError < FemPhysicsGates.EquilibriumTolerance);
            Assert.True(resZ.Gates!.EnergyError < FemPhysicsGates.EnergyTolerance);

            // Case 3: Tension along X with rotated BuildDirection = [1, 0, 0] -> must exhibit E_z strain and full interlayer stress!
            var (recRot, resRot) = RunLiveUniaxialBar(
                Path.Combine(_tempRoot, "bar_x_build_x"),
                lx: length, ly: width, lz: width,
                loadAxis: 0,
                tensileStressMPa: sigma,
                buildDirection: new[] { 1.0, 0.0, 0.0 });

            double uxEndRot = resRot.Nodes.Values
                .Where(n => Math.Abs(n.X - length) < 0.1)
                .Average(n => resRot.Parsed.DisplacementsMm[n.Id].Ux);
            double strainRot = uxEndRot / length;
            double errStrainRot = Math.Abs(strainRot - expectedStrainZ) / expectedStrainZ;

            _output.WriteLine($"Case 3 (Pull X, Build X): strain={strainRot:G6} vs ref={expectedStrainZ:G6} (err={errStrainRot * 100:F4}%), "
                + $"s1={recRot.PassiveParameters["Fem_MaxPrincipalStressMPa"]:G6}, sBuild={recRot.PassiveParameters["Fem_MaxBuildDirStressMPa"]:G6}, "
                + $"sfInterlayer={recRot.PassiveParameters["Fem_MinInterlayerSafetyFactor"]:G6}");

            Assert.True(errStrainRot <= 0.01, $"Rotated build-direction strain error {errStrainRot:P3} exceeded 1%.");
            Assert.True(Math.Abs(recRot.PassiveParameters["Fem_MaxBuildDirStressMPa"] - sigma) / sigma <= 0.01);
            Assert.True(Math.Abs(recRot.PassiveParameters["Fem_MinInterlayerSafetyFactor"] - expectedSfZ) / expectedSfZ <= 0.01);
            Assert.True(resRot.Gates!.EquilibriumError < FemPhysicsGates.EquilibriumTolerance);
            Assert.True(resRot.Gates!.EnergyError < FemPhysicsGates.EnergyTolerance);

            // Verify fem_summary.json and job.vtu contain the new metrics & fields
            using var summaryDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(resRot.CaseDirectory, "fem_summary.json")));
            Assert.True(summaryDoc.RootElement.TryGetProperty("Fem_MaxPrincipalStressMPa", out JsonElement s1Prop));
            Assert.True(summaryDoc.RootElement.TryGetProperty("Fem_MinPrincipalStressMPa", out _));
            Assert.True(summaryDoc.RootElement.TryGetProperty("Fem_MaxBuildDirStressMPa", out JsonElement sbProp));
            Assert.True(summaryDoc.RootElement.TryGetProperty("Fem_MinInterlayerSafetyFactor", out JsonElement sfProp));
            Assert.True(Math.Abs(s1Prop.GetDouble() - sigma) / sigma <= 0.01);
            Assert.True(Math.Abs(sbProp.GetDouble() - sigma) / sigma <= 0.01);
            Assert.True(Math.Abs(sfProp.GetDouble() - expectedSfZ) / expectedSfZ <= 0.01);

            string vtuContent = File.ReadAllText(resRot.VtuPath!);
            Assert.Contains("MaxPrincipal_MPa", vtuContent);
            Assert.Contains("BuildDirStress_MPa", vtuContent);
        }
    }
}
