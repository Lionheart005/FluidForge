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
