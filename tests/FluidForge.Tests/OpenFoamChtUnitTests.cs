using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class OpenFoamChtUnitTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ff_cht_unit_" + Guid.NewGuid().ToString("N"));

        public OpenFoamChtUnitTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        [Fact]
        public void Options_And_RegionSpec_Declare_Setting_Attributes_And_Clone_Deeply()
        {
            foreach (Type type in new[] { typeof(OpenFoamChtOptions), typeof(ChtRegionSpec) })
            {
                var problems = new List<string>();
                foreach (PropertyInfo p in NativeSettings.SettingProperties(type))
                {
                    SettingAttribute? s = p.GetCustomAttribute<SettingAttribute>();
                    int keys = p.GetCustomAttributes<NativeKeyAttribute>().Count();
                    if (s == null) problems.Add($"{type.Name}.{p.Name}: missing [Setting]");
                    else if (s.Kind is SettingKind.Native or SettingKind.Derived && keys == 0)
                        problems.Add($"{type.Name}.{p.Name}: {s.Kind} without [NativeKey]");
                    else if (s.Kind is SettingKind.FluidForgeOnly or SettingKind.Machine && keys > 0)
                        problems.Add($"{type.Name}.{p.Name}: {s.Kind} must not declare [NativeKey]");
                    else if (s.Kind is SettingKind.Derived or SettingKind.FluidForgeOnly && string.IsNullOrWhiteSpace(s.Note))
                        problems.Add($"{type.Name}.{p.Name}: {s.Kind} requires a Note");
                }
                Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
            }

            var original = new OpenFoamChtOptions
            {
                Enabled = true,
                Gravity = new[] { 0f, -9.81f, 0f },
                Regions = new List<ChtRegionSpec>
                {
                    new()
                    {
                        Name = "fluid",
                        Kind = "Fluid",
                        MaterialPreset = "Water_20C",
                        InletPatches = new[] { "in1", "in2" },
                        InletDirection = new[] { 0f, 1f, 0f }
                    }
                }
            };

            OpenFoamChtOptions clone = original.Clone();
            clone.Gravity[1] = 0f;
            clone.Regions[0].InletPatches[0] = "changed";
            clone.Regions[0].InletDirection[1] = 0f;

            Assert.Equal(-9.81f, original.Gravity[1]);
            Assert.Equal("in1", original.Regions[0].InletPatches[0]);
            Assert.Equal(1f, original.Regions[0].InletDirection[1]);
        }

        [Fact]
        public void IsEnabled_Is_False_When_Null_Or_Disabled()
        {
            Assert.False(OpenFoamChtCaseWriter.IsEnabled(null));
            Assert.False(OpenFoamChtCaseWriter.IsEnabled(new OpenFoamOptions()));
            Assert.False(OpenFoamChtCaseWriter.IsEnabled(new OpenFoamOptions { Cht = new OpenFoamChtOptions { Enabled = false } }));
            Assert.True(OpenFoamChtCaseWriter.IsEnabled(new OpenFoamOptions { Cht = new OpenFoamChtOptions { Enabled = true } }));
        }

        [Fact]
        public void CaseWriter_OneFluidOneSolid_Writes_Complete_V2506_Cht_Case()
        {
            var options = new OpenFoamOptions
            {
                TurbulenceModel = "kOmegaSST",
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    OuterIterations = 2000,
                    WriteInterval = 100,
                    ReferencePressurePa = 101325f,
                    InitialTemperatureK = 293.15f,
                    Regions = new List<ChtRegionSpec>
                    {
                        new()
                        {
                            Name = "coolant",
                            Kind = "Fluid",
                            MaterialPreset = "Water_20C",
                            InletPatches = new[] { "in1", "in2" },
                            OutletPatches = new[] { "out1", "out2" },
                            InletTemperatureK = 293.15f,
                            InletVelocityMs = 1.5f
                        },
                        new()
                        {
                            Name = "heatsink",
                            Kind = "Solid",
                            MaterialPreset = "AlSi10Mg",
                            BasePatches = new[] { "base" },
                            BaseHeatFluxWm2 = 25000f,
                            VolumetricHeatSourceWm3 = 100000f
                        }
                    }
                }
            };

            ChtCaseMetadata meta = OpenFoamChtCaseWriter.WriteCase(_dir, options);
            Assert.Equal(2, meta.Regions.Count);

            string regionProps = File.ReadAllText(Path.Combine(_dir, "constant", "regionProperties"));
            Assert.Contains("fluid (coolant)", regionProps);
            Assert.Contains("solid (heatsink)", regionProps);

            string solidThermo = File.ReadAllText(Path.Combine(_dir, "constant", "heatsink", "thermophysicalProperties"));
            Assert.Contains("heSolidThermo", solidThermo);
            Assert.Contains("pureMixture", solidThermo);
            Assert.Contains("constIso", solidThermo);
            Assert.Contains("hConst", solidThermo);
            Assert.Contains("rhoConst", solidThermo);
            Assert.Contains("kappa           130;", solidThermo);
            Assert.Contains("rho             2670;", solidThermo);

            Assert.True(File.Exists(Path.Combine(_dir, "constant", "heatsink", "fvOptions")));

            string fluidT = File.ReadAllText(Path.Combine(_dir, "0", "coolant", "T"));
            Assert.Contains("compressible::turbulentTemperatureCoupledBaffleMixed", fluidT);
            Assert.Contains("Tnbr            T;", fluidT);
            Assert.Contains("kappaMethod     fluidThermo;", fluidT);

            string solidT = File.ReadAllText(Path.Combine(_dir, "0", "heatsink", "T"));
            Assert.Contains("compressible::turbulentTemperatureCoupledBaffleMixed", solidT);
            Assert.Contains("kappaMethod     solidThermo;", solidT);
            Assert.Contains("externalWallHeatFluxTemperature", solidT);
            Assert.Contains("25000", solidT);

            string fluidPrgh = File.ReadAllText(Path.Combine(_dir, "0", "coolant", "p_rgh"));
            Assert.Contains("uniform 101325", fluidPrgh);

            string fluidFvSol = File.ReadAllText(Path.Combine(_dir, "system", "coolant", "fvSolution"));
            Assert.Contains("solver          PCG;", fluidFvSol);
            Assert.Contains("preconditioner  DIC;", fluidFvSol);
            Assert.Contains("maxIter         500;", fluidFvSol);
            Assert.Contains("PBiCGStab", fluidFvSol);
            Assert.Contains("DILU", fluidFvSol);
            Assert.DoesNotContain("GAMG", fluidFvSol);

            string solidFvSol = File.ReadAllText(Path.Combine(_dir, "system", "heatsink", "fvSolution"));
            Assert.Contains("solver          PCG;", solidFvSol);
            Assert.Contains("preconditioner  DIC;", solidFvSol);
            Assert.DoesNotContain("GAMG", solidFvSol);

            string controlDict = File.ReadAllText(Path.Combine(_dir, "system", "controlDict"));
            Assert.Contains("application     chtMultiRegionSimpleFoam;", controlDict);
            Assert.Contains("region          coolant;", controlDict);
            Assert.Contains("weightField     phi;", controlDict);
            Assert.Contains("name            in1;", controlDict);
            Assert.Contains("names           (in1 in2);", controlDict);
            Assert.Contains("name            out1;", controlDict);
            Assert.Contains("names           (out1 out2);", controlDict);
            Assert.Contains("wallHeatFlux", controlDict);
        }

        [Theory]
        [InlineData("AlSi10Mg", 130.0)]
        [InlineData("CuCrZr", 320.0)]
        [InlineData("Steel_316L", 15.0)]
        [InlineData("Ti6Al4V", 6.7)]
        [InlineData("GraphitePolymer", 12.0)]
        public void CaseWriter_Supports_All_Solid_ThermalMaterials_Presets(string preset, double expectedKappa)
        {
            var options = new OpenFoamOptions
            {
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    Regions = new List<ChtRegionSpec>
                    {
                        new() { Name = "air", Kind = "Fluid", MaterialPreset = "Air_20C", TurbulenceModel = "laminar", InletVelocityMs = 1f },
                        new() { Name = "solid", Kind = "Solid", MaterialPreset = preset, BaseTemperatureK = 350f }
                    }
                }
            };
            string caseDir = Path.Combine(_dir, preset);
            OpenFoamChtCaseWriter.WriteCase(caseDir, options);

            string solidThermo = File.ReadAllText(Path.Combine(caseDir, "constant", "solid", "thermophysicalProperties"));
            Assert.Contains($"kappa           {expectedKappa};", solidThermo);
            Assert.False(File.Exists(Path.Combine(caseDir, "0", "air", "k")));
        }

        private static OpenFoamOptions K2bOptions(bool gamg = false) => new()
        {
            Cht = new OpenFoamChtOptions
            {
                Enabled = true,
                UseGamgPressureSolver = gamg,
                Regions = new List<ChtRegionSpec>
                {
                    new() { Name = "hot", Kind = "Fluid", MaterialPreset = "Water_20C", SurfaceFile = "hot.stl", InsidePoint = new[] { 0f, 0f, 0f }, InletPatches = new[] { "zmin" }, OutletPatches = new[] { "zmax" }, InletVelocityMs = 0.1f, InletDirection = new[] { 0f, 0f, 1f } },
                    new() { Name = "solid", Kind = "Solid", MaterialPreset = "Steel_316L" }
                }
            }
        };

        private static string FoamHeader(string cls, string obj) =>
            "FoamFile\n{\n    version 2.0;\n    format ascii;\n    class " + cls + ";\n    location \"constant/polyMesh\";\n    object " + obj + ";\n}\n// ***** //\n";

        [Fact]
        public void PruneDisconnectedFluidCellZones_Moves_Isolated_Pocket_Into_Background_Solid()
        {
            // hot: chain 0-1-2-3 (zmin at 0, zmax at 3) + isolated pocket 4-5; solid: cell 6 touching 3 and 5.
            string mesh = Path.Combine(_dir, "constant", "polyMesh");
            Directory.CreateDirectory(mesh);
            File.WriteAllText(Path.Combine(mesh, "owner"), FoamHeader("labelList", "owner") + "10\n(\n0 1 2 4 3 5\n0 3 4 5\n)\n");
            File.WriteAllText(Path.Combine(mesh, "neighbour"), FoamHeader("labelList", "neighbour") + "6\n(\n1 2 3 5 6 6\n)\n");
            File.WriteAllText(Path.Combine(mesh, "boundary"), FoamHeader("polyBoundaryMesh", "boundary") +
                "3\n(\n    zmin\n    {\n        type patch;\n        nFaces 1;\n        startFace 6;\n    }\n" +
                "    zmax\n    {\n        type patch;\n        nFaces 1;\n        startFace 7;\n    }\n" +
                "    walls\n    {\n        type wall;\n        inGroups List<word> 1(wall);\n        nFaces 2;\n        startFace 8;\n    }\n)\n");
            File.WriteAllText(Path.Combine(mesh, "cellZones"), FoamHeader("regIOobject", "cellZones") +
                "2\n(\nhot\n{\n    type cellZone;\n    cellLabels List<label> 6(0 1 2 3 4 5);\n}\nsolid\n{\n    type cellZone;\ncellLabels List<label> 1\n(\n6\n)\n;\n}\n)\n");

            IReadOnlyDictionary<string, int> moved = OpenFoamChtMesher.PruneDisconnectedFluidCellZones(_dir, K2bOptions());

            Assert.Equal(2, moved["hot"]);
            string zones = File.ReadAllText(Path.Combine(mesh, "cellZones"));
            Assert.Contains("FoamFile", zones);
            Assert.Contains("object      cellZones;", zones, StringComparison.Ordinal);
            string Body(string name)
            {
                int i = zones.IndexOf("\n" + name + "\n{", StringComparison.Ordinal);
                Assert.True(i >= 0, $"zone {name} missing");
                int e = zones.IndexOf('}', i);
                return zones.Substring(i, e - i);
            }
            Assert.Contains("List<label> 4\n(\n0\n1\n2\n3\n)", Body("hot"));
            Assert.Contains("List<label> 3\n(\n4\n5\n6\n)", Body("solid"));

            // Idempotent: second pass moves nothing.
            Assert.Empty(OpenFoamChtMesher.PruneDisconnectedFluidCellZones(_dir, K2bOptions()));
        }

        [Fact]
        public void PruneDisconnectedFluidCellZones_Is_NoOp_Without_PolyMesh()
            => Assert.Empty(OpenFoamChtMesher.PruneDisconnectedFluidCellZones(_dir, K2bOptions()));

        [Fact]
        public void UseGamgPressureSolver_Writes_Gamg_GaussSeidel_For_Fluid_PRgh()
        {
            OpenFoamChtCaseWriter.WriteCase(_dir, K2bOptions(gamg: true));
            string sol = File.ReadAllText(Path.Combine(_dir, "system", "hot", "fvSolution"));
            Assert.Contains("solver          GAMG;", sol);
            Assert.Contains("smoother        GaussSeidel;", sol);
            Assert.Contains("maxIter         100;", sol);

            string dir2 = Path.Combine(_dir, "pcg");
            OpenFoamChtCaseWriter.WriteCase(dir2, K2bOptions(gamg: false));
            Assert.DoesNotContain("GAMG", File.ReadAllText(Path.Combine(dir2, "system", "hot", "fvSolution")));
        }

        [Fact]
        public void CaseWriter_And_Mesher_Support_TwoFluid_OneSolid_Counterflow_Hx()
        {
            var options = new OpenFoamOptions
            {
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MeshingMode = "SnappyHexMesh",
                    Regions = new List<ChtRegionSpec>
                    {
                        new() { Name = "hotFluid", Kind = "Fluid", MaterialPreset = "Water_20C", SurfaceFile = "hot.stl", InsidePoint = new[] { 0.01f, 0.01f, 0.01f }, InletTemperatureK = 353.15f, InletVelocityMs = 1.0f, InletDirection = new[] { 1f, 0f, 0f } },
                        new() { Name = "coldFluid", Kind = "Fluid", MaterialPreset = "WaterGlycol_50_50", SurfaceFile = "cold.stl", InsidePoint = new[] { 0.01f, 0.01f, -0.01f }, InletTemperatureK = 293.15f, InletVelocityMs = 1.0f, InletDirection = new[] { -1f, 0f, 0f } },
                        new() { Name = "wallSolid", Kind = "Solid", MaterialPreset = "Steel_316L", SurfaceFile = "wall.stl", InsidePoint = new[] { 0.01f, 0.01f, 0f } }
                    }
                }
            };

            OpenFoamChtCaseWriter.WriteCase(_dir, options);
            string snappyPath = OpenFoamChtMesher.WriteSnappyHexMeshDict(_dir, options);
            string snappy = File.ReadAllText(snappyPath);

            Assert.Contains("hot.stl", snappy);
            Assert.Contains("cold.stl", snappy);
            Assert.Contains("wall.stl", snappy);
            Assert.Equal(3, CountOccurrences(snappy, "cellZoneInside  inside;"));
            Assert.Contains("multiRegionFeatureSnap  true;", snappy);
            Assert.Contains("allowFreeStandingZoneFaces true;", snappy);
            Assert.Contains("locationsInMesh", snappy);

            string regionProps = File.ReadAllText(Path.Combine(_dir, "constant", "regionProperties"));
            Assert.Contains("fluid (hotFluid coldFluid)", regionProps);
            Assert.Contains("solid (wallSolid)", regionProps);

            string topoPath = OpenFoamChtMesher.WriteTopoSetDict(_dir, options, new[]
            {
                new ChtTopoSetBox("hotFluid", new[] { 0.0, 0.0, 0.002 }, new[] { 0.1, 0.02, 0.01 }),
                new ChtTopoSetBox("wallSolid", new[] { 0.0, 0.0, 0.0 }, new[] { 0.1, 0.02, 0.002 })
            });
            string topo = File.ReadAllText(topoPath);
            Assert.Contains("boxToCell", topo);
            Assert.Contains("setToCellZone", topo);
        }

        [Fact]
        public void Mesher_VerifyInterfaces_Gate_Passes_On_Conformal_And_Fails_On_Orphans()
        {
            var options = new OpenFoamOptions
            {
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MaxInterfaceOrphanFaces = 0,
                    Regions = new List<ChtRegionSpec>
                    {
                        new() { Name = "fluid", Kind = "Fluid" },
                        new() { Name = "solid", Kind = "Solid" }
                    }
                }
            };

            void WriteBoundary(string region, string content)
            {
                string p = Path.Combine(_dir, "constant", region, "polyMesh");
                Directory.CreateDirectory(p);
                File.WriteAllText(Path.Combine(p, "boundary"), content);
            }

            // Conformal: 40 == 40 faces
            WriteBoundary("fluid", @"FoamFile { version 2.0; }
2
(
    inlet { type patch; nFaces 10; startFace 0; }
    fluid_to_solid { type mappedWall; sampleRegion solid; samplePatch solid_to_fluid; nFaces 40; startFace 10; }
)");
            WriteBoundary("solid", @"FoamFile { version 2.0; }
1
(
    solid_to_fluid { type mappedWall; sampleRegion fluid; samplePatch fluid_to_solid; nFaces 40; startFace 0; }
)");
            ChtInterfaceAudit pass = OpenFoamChtMesher.VerifyInterfaces(_dir, options);
            Assert.True(pass.Passed);
            Assert.Equal(0, pass.OrphanFaces);
            Assert.Single(pass.Pairs);

            // Non-conformal mismatch: 40 vs 38 -> 2 orphan faces -> FAIL
            WriteBoundary("solid", @"FoamFile { version 2.0; }
1
(
    solid_to_fluid { type mappedWall; sampleRegion fluid; samplePatch fluid_to_solid; nFaces 38; startFace 0; }
)");
            ChtInterfaceAudit failMismatch = OpenFoamChtMesher.VerifyInterfaces(_dir, options);
            Assert.False(failMismatch.Passed);
            Assert.Equal(2, failMismatch.OrphanFaces);

            // One-sided missing reciprocal patch -> 40 orphan faces -> FAIL
            WriteBoundary("solid", @"FoamFile { version 2.0; }
1
(
    base { type wall; nFaces 10; startFace 0; }
)");
            ChtInterfaceAudit failMissing = OpenFoamChtMesher.VerifyInterfaces(_dir, options);
            Assert.False(failMissing.Passed);
            Assert.Equal(40, failMissing.OrphanFaces);
        }

        [Fact]
        public void PostProcessor_Evaluates_Metrics_Coupled_Energy_Gate_And_PerRegion_Residuals()
        {
            var options = new OpenFoamOptions
            {
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MaxCoupledEnergyBalanceErrorPercent = 2.0f,
                    CoupledEnergyBalanceGate = "Fail",
                    MaxInterfaceOrphanFaces = 0,
                    Regions = new List<ChtRegionSpec>
                    {
                        new() { Name = "fluid", Kind = "Fluid", MaterialPreset = "Water_20C" },
                        new() { Name = "solid", Kind = "Solid", MaterialPreset = "AlSi10Mg", BasePatches = new[] { "base" } }
                    }
                }
            };

            OpenFoamChtCaseWriter.WriteCase(_dir, options);

            void WritePost(string region, string func, string file, string content)
            {
                string d = Path.Combine(_dir, "postProcessing", region, func, "0");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, file), content);
            }

            // m = 0.01 kg/s, cp = 4182, dT = 2.3912 K -> Q_fluid = 100.0 W
            WritePost("fluid", "cht_fluid_inletBulkT", "surfaceFieldValue.dat", "# Time weightedAverage(T)\n100 293.15\n");
            WritePost("fluid", "cht_fluid_outletBulkT", "surfaceFieldValue.dat", "# Time weightedAverage(T)\n100 295.5412\n");
            WritePost("fluid", "cht_fluid_massFlowIn", "surfaceFieldValue.dat", "# Time sum(phi)\n100 -0.01\n");
            WritePost("fluid", "cht_fluid_wallHeatFlux", "wallHeatFlux.dat", "# Time patch min max integral\n100 fluid_to_solid 0 0 99.5\n");
            WritePost("solid", "cht_solid_tempMax", "volFieldValue.dat", "# Time max(T)\n100 340.5\n");
            WritePost("solid", "cht_solid_tempMin", "volFieldValue.dat", "# Time min(T)\n100 301.2\n");
            WritePost("solid", "cht_solid_wallHeatFlux", "wallHeatFlux.dat", "# Time patch min max integral\n100 solid_to_fluid 0 0 -99.8\n100 base 0 0 100.2\n");

            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool hasNonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(_dir, options, metrics, ref hasNonFinite);

            Assert.False(hasNonFinite);
            Assert.InRange(metrics[OpenFoamChtPostProcessor.FluidQKey("fluid")], 99.5f, 100.5f);
            Assert.Equal(340.5f, metrics[OpenFoamChtPostProcessor.SolidMaxTempKey("solid")]);
            Assert.Equal(301.2f, metrics[OpenFoamChtPostProcessor.SolidMinTempKey("solid")]);
            Assert.True(metrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey] < 2.0f);

            ChtGateVerdict ok = OpenFoamChtPostProcessor.EvaluateGates(options, metrics, orphanFacesOverride: 0);
            Assert.True(ok.Passed);

            // Exceeding balance limit fails in Fail mode, passes in Warn mode, fails on orphan > 0
            var badMetrics = new Dictionary<string, float>(metrics)
            {
                [OpenFoamChtPostProcessor.EnergyBalanceErrorKey] = 5.0f
            };
            Assert.False(OpenFoamChtPostProcessor.EvaluateGates(options, badMetrics, orphanFacesOverride: 0).Passed);
            Assert.False(OpenFoamChtPostProcessor.EvaluateGates(options, metrics, orphanFacesOverride: 1).Passed);

            options.Cht.CoupledEnergyBalanceGate = "Warn";
            ChtGateVerdict warn = OpenFoamChtPostProcessor.EvaluateGates(options, badMetrics, orphanFacesOverride: 0);
            Assert.True(warn.Passed);
            Assert.False(warn.EnergyBalanceWithinLimit);

            // Negative Q guard
            var negQ = new Dictionary<string, float>(metrics)
            {
                [OpenFoamChtPostProcessor.TotalFluidQKey] = -5f
            };
            options.Cht.CoupledEnergyBalanceGate = "Fail";
            Assert.False(OpenFoamChtPostProcessor.EvaluateGates(options, negQ, orphanFacesOverride: 0).Passed);

            // Multi-region residual log parsing
            const string log = @"
Time = 100
Solving for fluid region fluid
DILUPBiCGStab: Solving for Ux, Initial residual = 0.012, Final residual = 0.0005, No Iterations 3
DILUPBiCGStab: Solving for h, Initial residual = 0.004, Final residual = 0.0001, No Iterations 2
Solving for solid region solid
DICPCG: Solving for h, Initial residual = 0.0008, Final residual = 1e-6, No Iterations 4
";
            var res = OpenFoamChtPostProcessor.ParseMultiRegionResiduals(log);
            Assert.Equal(0.012, res["fluid"]["Ux"][0], 6);
            Assert.Equal(0.004, res["fluid"]["h"][0], 6);
            Assert.Equal(0.0008, res["solid"]["h"][0], 6);
        }

        [Fact]
        public void TwoFluid_Counterflow_Solid_Signed_Cancellation_Passes_When_Balanced_And_Fails_When_Leaking()
        {
            var cht = new OpenFoamChtOptions
            {
                Enabled = true,
                CoupledEnergyBalanceGate = "Fail",
                MaxCoupledEnergyBalanceErrorPercent = 2.0f,
                Regions = new List<ChtRegionSpec>
                {
                    new() { Name = "hot", Kind = "Fluid", MaterialPreset = "Water_20C" },
                    new() { Name = "cold", Kind = "Fluid", MaterialPreset = "Water_20C" },
                    new() { Name = "solid", Kind = "Solid", MaterialPreset = "AlSi10Mg" }
                }
            };
            var options = new OpenFoamOptions { Cht = cht };
            double m = 100.0 / (4182.0 * 10.0); // exactly Q = 100 W at |dT| = 10 K
            void Dat(string region, string obj, string file, string body)
            {
                string d = Path.Combine(_dir, "postProcessing", region, obj, "0");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, file), "# header\n" + body + "\n");
            }
            string qHeader = "# Time patch min max integral\n";
            Dat("hot", "cht_hot_inletBulkT", "surfaceFieldValue.dat", "100\t343.15");
            Dat("hot", "cht_hot_outletBulkT", "surfaceFieldValue.dat", "100\t333.15");
            Dat("hot", "cht_hot_massFlowIn", "surfaceFieldValue.dat", $"100\t-{m:G10}");
            Dat("hot", "cht_hot_wallHeatFlux", "wallHeatFlux.dat", qHeader + "100\thot_to_solid\t0\t0\t-100.0");
            Dat("cold", "cht_cold_inletBulkT", "surfaceFieldValue.dat", "100\t293.15");
            Dat("cold", "cht_cold_outletBulkT", "surfaceFieldValue.dat", "100\t303.15");
            Dat("cold", "cht_cold_massFlowIn", "surfaceFieldValue.dat", $"100\t-{m:G10}");
            Dat("cold", "cht_cold_wallHeatFlux", "wallHeatFlux.dat", qHeader + "100\tcold_to_solid\t0\t0\t100.0");
            // Solid sees +100 W from hot and -100 W to cold (signed sum = 0, magnitude sum = 200 W).
            Dat("solid", "cht_solid_wallHeatFlux", "wallHeatFlux.dat", qHeader + "100\tsolid_to_hot\t0\t0\t100.0\n100\tsolid_to_cold\t0\t0\t-100.0");

            var metrics = new Dictionary<string, float>();
            bool nonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(_dir, options, metrics, ref nonFinite);
            Assert.False(nonFinite);
            Assert.InRange(metrics[OpenFoamChtPostProcessor.TotalFluidQKey], 99.5f, 100.5f);
            Assert.True(metrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey] < 0.5f);
            Assert.True(OpenFoamChtPostProcessor.EvaluateGates(options, metrics, orphanFacesOverride: 0).Passed);

            // Solid leaking 10 W out of 100 W must fail the coupled balance gate.
            Dat("solid", "cht_solid_wallHeatFlux", "wallHeatFlux.dat", qHeader + "100\tsolid_to_hot\t0\t0\t100.0\n100\tsolid_to_cold\t0\t0\t-90.0");
            var leakMetrics = new Dictionary<string, float>();
            OpenFoamChtPostProcessor.Evaluate(_dir, options, leakMetrics, ref nonFinite);
            Assert.True(leakMetrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey] > 4.0f);
            Assert.False(OpenFoamChtPostProcessor.EvaluateGates(options, leakMetrics, orphanFacesOverride: 0).Passed);
        }

        // ---------------------------------------------------------------- K2: stabilized numerics, B9, B7

        private static OpenFoamOptions FluidSolidOptions(Action<OpenFoamChtOptions>? configure = null)
        {
            var cht = new OpenFoamChtOptions
            {
                Enabled = true,
                Regions = new List<ChtRegionSpec>
                {
                    new() { Name = "fluid", Kind = "Fluid", MaterialPreset = "Water_20C", TurbulenceModel = "laminar", InletVelocityMs = 0.1f, SurfaceFile = "fluid.stl", InsidePoint = new[] { 0.01f, 0.01f, 0.01f } },
                    new() { Name = "solid", Kind = "Solid", MaterialPreset = "AlSi10Mg", BaseTemperatureK = 350f }
                }
            };
            configure?.Invoke(cht);
            return new OpenFoamOptions { Cht = cht };
        }

        private string Read(string caseDir, params string[] parts)
            => File.ReadAllText(Path.Combine(new[] { caseDir }.Concat(parts).ToArray()));

        [Fact]
        public void K2_Defaults_Keep_Previous_Numerics_And_Snappy_Quality()
        {
            string caseDir = Path.Combine(_dir, "k2_defaults");
            OpenFoamOptions options = FluidSolidOptions();
            OpenFoamChtCaseWriter.WriteCase(caseDir, options);
            string snappy = File.ReadAllText(OpenFoamChtMesher.WriteSnappyHexMeshDict(caseDir, options));

            string fSch = Read(caseDir, "system", "fluid", "fvSchemes");
            string sSch = Read(caseDir, "system", "solid", "fvSchemes");
            string fSol = Read(caseDir, "system", "fluid", "fvSolution");
            string sSol = Read(caseDir, "system", "solid", "fvSolution");
            foreach (string sch in new[] { fSch, sSch })
            {
                Assert.Contains("default         Gauss linear;", sch);
                Assert.Contains("default         Gauss linear limited 0.5;", sch);
                Assert.Contains("default         limited 0.5;", sch);
                Assert.DoesNotContain("cellLimited", sch);
            }
            Assert.Contains("div(phi,U)      bounded Gauss linearUpwind grad(U);", fSch);
            Assert.Contains("div(phi,h)      bounded Gauss linearUpwind grad(h);", fSch);
            Assert.Contains("div(phi,K)      bounded Gauss linearUpwind default;", fSch);
            Assert.Contains("nNonOrthogonalCorrectors 1;", fSol);
            Assert.Contains("nNonOrthogonalCorrectors 1;", sSol);
            Assert.Contains("p_rgh           0.3;", fSol);
            Assert.Contains("U               0.7;", fSol);
            Assert.Contains("\"(h|e)\"         0.95;", fSol); // rhoConst water, no buoyancy
            Assert.Contains("h               1;", sSol);
            Assert.Contains("maxNonOrtho         65;", snappy);
            Assert.Contains("maxInternalSkewness 4;", snappy);
            Assert.Contains("nSmoothPatch            3;", snappy);
        }

        [Fact]
        public void K2_Stabilized_Options_Are_Written_To_Fluid_And_Solid_Dicts_And_Snappy()
        {
            string caseDir = Path.Combine(_dir, "k2_stab");
            OpenFoamOptions options = FluidSolidOptions(c =>
            {
                c.NonOrthogonalCorrectors = 3;
                c.UseCellLimitedGrad = true;
                c.LaplacianLimiter = 0.333f;
                c.UseFirstOrderConvection = true;
                c.RelaxationP = 0.2f;
                c.RelaxationU = 0.5f;
                c.RelaxationH = 0.8f;
                c.SnappyMaxNonOrtho = 70;
                c.SnappyMaxInternalSkewness = 2.5f;
                c.SnappyNSmoothPatch = 5;
            });
            OpenFoamChtCaseWriter.WriteCase(caseDir, options);
            string snappy = File.ReadAllText(OpenFoamChtMesher.WriteSnappyHexMeshDict(caseDir, options));

            string fSch = Read(caseDir, "system", "fluid", "fvSchemes");
            string sSch = Read(caseDir, "system", "solid", "fvSchemes");
            string fSol = Read(caseDir, "system", "fluid", "fvSolution");
            string sSol = Read(caseDir, "system", "solid", "fvSolution");
            foreach (string sch in new[] { fSch, sSch })
            {
                Assert.Contains("default         cellLimited Gauss linear 1;", sch);
                Assert.Contains("default         Gauss linear limited 0.333;", sch);
                Assert.Contains("default         limited 0.333;", sch);
            }
            Assert.Contains("div(phi,U)      bounded Gauss upwind;", fSch);
            Assert.Contains("div(phi,h)      bounded Gauss upwind;", fSch);
            Assert.Contains("div(phi,K)      bounded Gauss upwind;", fSch);
            Assert.Contains("nNonOrthogonalCorrectors 3;", fSol);
            Assert.Contains("nNonOrthogonalCorrectors 3;", sSol);
            Assert.Contains("p_rgh           0.2;", fSol);
            Assert.Contains("U               0.5;", fSol);
            Assert.Contains("\"(h|e)\"         0.8;", fSol);
            Assert.Contains("h               1;", sSol); // solid conduction never relaxed by RelaxationH
            Assert.Contains("maxNonOrtho         70;", snappy);
            Assert.Contains("maxInternalSkewness 2.5;", snappy);
            Assert.Contains("nSmoothPatch            5;", snappy);
        }

        [Fact]
        public void K2_Stabilized_Options_Are_Clamped()
        {
            string caseDir = Path.Combine(_dir, "k2_clamp");
            OpenFoamOptions options = FluidSolidOptions(c =>
            {
                c.NonOrthogonalCorrectors = -4;
                c.LaplacianLimiter = 7f;
                c.RelaxationP = 0.001f;
                c.RelaxationU = 3f;
                c.RelaxationH = 0.01f;
            });
            OpenFoamChtCaseWriter.WriteCase(caseDir, options);
            string fSol = Read(caseDir, "system", "fluid", "fvSolution");
            string sSol = Read(caseDir, "system", "solid", "fvSolution");
            Assert.Contains("nNonOrthogonalCorrectors 0;", fSol);
            Assert.Contains("nNonOrthogonalCorrectors 0;", sSol);
            Assert.Contains("Gauss linear limited 1;", Read(caseDir, "system", "solid", "fvSchemes"));
            Assert.Contains("p_rgh           0.05;", fSol);
            Assert.Contains("U               1;", fSol);
            Assert.Contains("\"(h|e)\"         0.05;", fSol);
            Assert.Contains("h               1;", sSol);

            options.Cht!.LaplacianLimiter = -1f;
            OpenFoamChtCaseWriter.WriteCase(caseDir, options);
            Assert.Contains("Gauss linear limited 0;", Read(caseDir, "system", "fluid", "fvSchemes"));
        }

        private const string CheckMeshTwoRegionsLog = @"
Create time

Create mesh fluid for time = 0

Time = 0

Mesh stats
    points:           1331
    faces:            3300
    internal faces:   3000
    cells:            1000
    faces per cell:   6

Checking topology...
Mesh OK.

Create mesh solid for time = 0

Time = 0

Mesh stats
    points:           0
    faces:            0
    cells:            0

Mesh OK.
End
";

        [Fact]
        public void K2_ParseRegionCellCounts_Reads_Per_Region_Mesh_Stats()
        {
            IReadOnlyDictionary<string, int> cells = OpenFoamChtMesher.ParseRegionCellCounts(CheckMeshTwoRegionsLog);
            Assert.Equal(2, cells.Count);
            Assert.Equal(1000, cells["fluid"]);
            Assert.Equal(0, cells["solid"]);

            IReadOnlyDictionary<string, int> alt = OpenFoamChtMesher.ParseRegionCellCounts(
                "Create mesh for time = 0, regionName = hot\n    cells:  42\nCreate mesh for time = 0, regionName = wall\n    cells:  7\n");
            Assert.Equal(42, alt["hot"]);
            Assert.Equal(7, alt["wall"]);

            // Plain mock logs without region headers yield no per-region data (no false 0-cell failures).
            Assert.Empty(OpenFoamChtMesher.ParseRegionCellCounts("cells: 100\nMesh OK.\n"));
            Assert.Empty(OpenFoamChtMesher.ParseRegionCellCounts(null));
            Assert.Empty(OpenFoamChtMesher.ParseRegionCellCounts("Create mesh for time = 0\n    cells: 5\n"));
        }

        private sealed class FakeRunner : IOpenFoamCommandRunner
        {
            private readonly Func<string, string, string> _onCommand;
            public List<string> Commands { get; } = new();
            public FakeRunner(Func<string, string, string> onCommand) => _onCommand = onCommand;

            public OpenFoamCommandResult Run(string workingDirectory, string command, OpenFoamOptions options, int mpiCores = 1)
            {
                Commands.Add(command);
                return new OpenFoamCommandResult(0, _onCommand(workingDirectory, command), string.Empty);
            }
        }

        private static void WriteSplitBoundaries(string caseDir)
        {
            void Write(string region, string content)
            {
                string p = Path.Combine(caseDir, "constant", region, "polyMesh");
                Directory.CreateDirectory(p);
                File.WriteAllText(Path.Combine(p, "boundary"), content);
            }
            Write("fluid", @"FoamFile { version 2.0; class polyBoundaryMesh; object boundary; }
3
(
    inlet { type patch; nFaces 4; startFace 0; }
    outlet { type patch; nFaces 4; startFace 4; }
    fluid_to_solid { type mappedWall; inGroups 1(wall); sampleMode nearestPatchFace; sampleRegion solid; samplePatch solid_to_fluid; nFaces 40; startFace 8; }
)");
            Write("solid", @"FoamFile { version 2.0; class polyBoundaryMesh; object boundary; }
3
(
    xmin { type patch; nFaces 10; startFace 0; }
    xmax { type patch; nFaces 10; startFace 10; }
    solid_to_fluid { type mappedWall; inGroups 1(wall); sampleMode nearestPatchFace; sampleRegion fluid; samplePatch fluid_to_solid; nFaces 40; startFace 20; }
)");
        }

        [Fact]
        public void K2_Mesher_Run_Fails_Clearly_On_Zero_Cell_Region()
        {
            string caseDir = Path.Combine(_dir, "k2_zero");
            OpenFoamOptions options = FluidSolidOptions();
            OpenFoamChtCaseWriter.WriteCase(caseDir, options);
            var runner = new FakeRunner((dir, cmd) =>
            {
                if (cmd.StartsWith("splitMeshRegions", StringComparison.Ordinal)) WriteSplitBoundaries(dir);
                return cmd.StartsWith("checkMesh", StringComparison.Ordinal) ? CheckMeshTwoRegionsLog : "Mesh OK.\n";
            });

            ChtMeshResult result = OpenFoamChtMesher.Run(caseDir, options, runner);
            Assert.False(result.Success);
            Assert.Equal("Region 'solid' has 0 cells after splitMeshRegions (would crash decomposePar).", result.FailureReason);
            Assert.Equal(1000, result.RegionCells["fluid"]);
            Assert.Equal(0, result.RegionCells["solid"]);
        }

        [Fact]
        public void K2_Mesher_Run_Refreshes_Zero_Fields_With_Real_PostSplit_Patches_And_Keeps_EndTime()
        {
            string caseDir = Path.Combine(_dir, "k2_refresh");
            OpenFoamOptions options = FluidSolidOptions();
            OpenFoamChtCaseWriter.WriteCase(caseDir, options, maxSolverIterations: 37);
            Assert.DoesNotContain("xmin", Read(caseDir, "0", "solid", "T"));

            string okLog = CheckMeshTwoRegionsLog.Replace("cells:            0", "cells:            500", StringComparison.Ordinal);
            var runner = new FakeRunner((dir, cmd) =>
            {
                if (cmd.StartsWith("splitMeshRegions", StringComparison.Ordinal)) WriteSplitBoundaries(dir);
                return cmd.StartsWith("checkMesh", StringComparison.Ordinal) ? okLog : "Mesh OK.\n";
            });

            ChtMeshResult result = OpenFoamChtMesher.Run(caseDir, options, runner);
            Assert.True(result.Success, result.FailureReason);
            Assert.Equal(500, result.RegionCells["solid"]);

            string solidT = Read(caseDir, "0", "solid", "T");
            Assert.Contains("xmin", solidT);
            Assert.Contains("xmax", solidT);
            Assert.Contains("solid_to_fluid", solidT);
            Assert.Contains("endTime         37;", Read(caseDir, "system", "controlDict"));

            // Opt-out leaves the pre-split fields untouched.
            string optOutDir = Path.Combine(_dir, "k2_refresh_off");
            OpenFoamChtCaseWriter.WriteCase(optOutDir, options);
            ChtMeshResult off = OpenFoamChtMesher.Run(optOutDir, options, runner, refreshCaseFieldsAfterSplit: false);
            Assert.True(off.Success, off.FailureReason);
            Assert.DoesNotContain("xmin", Read(optOutDir, "0", "solid", "T"));
        }

        private static void WriteOwner(string caseDir, string region, int nCells)
        {
            string p = Path.Combine(caseDir, "constant", region, "polyMesh");
            Directory.CreateDirectory(p);
            File.WriteAllText(Path.Combine(p, "owner"),
                "FoamFile\n{\n    version     2.0;\n    format      ascii;\n    arch        \"LSB;label=32;scalar=64\";\n"
                + "    class       labelList;\n"
                + $"    note        \"nPoints:2000  nCells:{nCells}  nFaces:5000  nInternalFaces:4000\";\n"
                + "    location    \"constant/" + region + "/polyMesh\";\n    object      owner;\n}\n\n5000\n(\n0\n)\n");
        }

        private FakeRunner SplitRunner(string checkLog = "cells: 100\nMesh OK.\n") => new((dir, cmd) =>
        {
            if (cmd.StartsWith("splitMeshRegions", StringComparison.Ordinal)) WriteSplitBoundaries(dir);
            return cmd.StartsWith("checkMesh", StringComparison.Ordinal) ? checkLog : "Mesh OK.\n";
        });

        [Fact]
        public void K2_Mesher_Run_Reads_Region_Cells_From_PolyMesh_Owner()
        {
            string caseDir = Path.Combine(_dir, "k2_owner_ok");
            OpenFoamOptions options = FluidSolidOptions();
            OpenFoamChtCaseWriter.WriteCase(caseDir, options);
            WriteOwner(caseDir, "fluid", 1234);
            WriteOwner(caseDir, "solid", 1234);

            Assert.True(OpenFoamChtMesher.TryReadRegionCellCountFromOwner(caseDir, "fluid", out int n));
            Assert.Equal(1234, n);

            // Log without region headers is ignored: owner files are authoritative.
            ChtMeshResult result = OpenFoamChtMesher.Run(caseDir, options, SplitRunner(), mpiCores: 8);
            Assert.True(result.Success, result.FailureReason);
            Assert.Equal(1234, result.RegionCells["fluid"]);
            Assert.Equal(1234, result.RegionCells["solid"]);
        }

        [Fact]
        public void K2_Mesher_Run_Fails_On_Missing_Owner_Or_Fewer_Cells_Than_MpiCores()
        {
            OpenFoamOptions options = FluidSolidOptions();

            string missingDir = Path.Combine(_dir, "k2_owner_missing");
            OpenFoamChtCaseWriter.WriteCase(missingDir, options);
            WriteOwner(missingDir, "fluid", 1234);
            ChtMeshResult missing = OpenFoamChtMesher.Run(missingDir, options, SplitRunner());
            Assert.False(missing.Success);
            Assert.StartsWith("Region 'solid' is missing or has 0 cells after splitMeshRegions", missing.FailureReason);

            string fewDir = Path.Combine(_dir, "k2_owner_few");
            OpenFoamChtCaseWriter.WriteCase(fewDir, options);
            WriteOwner(fewDir, "fluid", 1234);
            WriteOwner(fewDir, "solid", 4);
            ChtMeshResult few = OpenFoamChtMesher.Run(fewDir, options, SplitRunner(), mpiCores: 8);
            Assert.False(few.Success);
            Assert.Equal("Region 'solid' has only 4 cells, fewer than mpiCores=8; would fail decomposePar.", few.FailureReason);

            // Same mesh on a single core is fine.
            Assert.True(OpenFoamChtMesher.Run(fewDir, options, SplitRunner(), mpiCores: 1).Success);
        }

        private static int CountOccurrences(string text, string pattern)
        {
            int count = 0, idx = 0;
            while ((idx = text.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
            {
                count++;
                idx += pattern.Length;
            }
            return count;
        }
    }
}
