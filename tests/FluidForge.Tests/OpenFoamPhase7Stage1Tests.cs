using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Solvers.Fem.Verification;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;
using Moq;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 7 stage 1: Thermal/Cht mutual exclusion, multi-wall addLayers + layer-coverage gates, CHT end-to-end case
    /// generation (seed, background cellZone, -cellZonesOnly, MaxSolverIterations, hydraulic function objects),
    /// strict Custom materials, CHT post-processing (trailing window, per-region hydraulics, Q_vol) and the compactor.
    /// Every gate is tested on both sides (passes / trips).
    /// </summary>
    public sealed class OpenFoamPhase7Stage1Tests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ff_p7s1_" + Guid.NewGuid().ToString("N"));

        public OpenFoamPhase7Stage1Tests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private string Sub(string name)
        {
            string p = Path.Combine(_dir, name);
            Directory.CreateDirectory(p);
            return p;
        }

        // ------------------------------------------------------------------ 1. Thermal / Cht mutual exclusion

        private static OpenFoamOptions BothEnabled() => new()
        {
            Thermal = new OpenFoamThermalOptions { Enabled = true },
            Cht = new OpenFoamChtOptions
            {
                Enabled = true,
                Regions = new List<ChtRegionSpec>
                {
                    new() { Name = "fluid", Kind = "Fluid", MaterialPreset = "Water_20C" },
                    new() { Name = "solid", Kind = "Solid", MaterialPreset = "AlSi10Mg" }
                }
            }
        };

        [Fact]
        public void Exclusion_Gate_Throws_With_Exact_Message_When_Both_Enabled_And_Passes_Otherwise()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => OpenFoamChtCaseWriter.EnsureThermalAndChtExclusive(BothEnabled()));
            Assert.Equal("Thermal (1-region) and Cht (multi-region) cannot be enabled simultaneously.", ex.Message);

            OpenFoamOptions thermalOnly = BothEnabled();
            thermalOnly.Cht!.Enabled = false;
            OpenFoamChtCaseWriter.EnsureThermalAndChtExclusive(thermalOnly);

            OpenFoamOptions chtOnly = BothEnabled();
            chtOnly.Thermal!.Enabled = false;
            OpenFoamChtCaseWriter.EnsureThermalAndChtExclusive(chtOnly);

            OpenFoamChtCaseWriter.EnsureThermalAndChtExclusive(new OpenFoamOptions());
        }

        [Fact]
        public void CaseWriter_WriteCase_Throws_When_Thermal_And_Cht_Are_Both_Enabled_Without_Writing_Files()
        {
            string caseDir = Sub("excl_writecase");
            Assert.Throws<InvalidOperationException>(() => OpenFoamChtCaseWriter.WriteCase(caseDir, BothEnabled()));
            Assert.False(File.Exists(Path.Combine(caseDir, "constant", "regionProperties")));

            OpenFoamOptions chtOnly = BothEnabled();
            chtOnly.Thermal!.Enabled = false;
            OpenFoamChtCaseWriter.WriteCase(caseDir, chtOnly);
            Assert.True(File.Exists(Path.Combine(caseDir, "constant", "regionProperties")));
        }

        [Fact]
        public void CaseGenerator_Generate_Throws_When_Thermal_And_Cht_Are_Both_Enabled()
        {
            string stl = Path.Combine(_dir, "excl.stl");
            StlWriter.WriteAsciiMultiSolid(stl, new Dictionary<string, IReadOnlyList<StlTriangle>> { ["wall"] = BenchmarkGeometry.Box(0, 10, 0, 10, 0, 10) });
            var request = new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir);
            Assert.Throws<InvalidOperationException>(() =>
                OpenFoamCaseGenerator.Generate(Sub("excl_generate"), request, BothEnabled()));
        }

        [Fact]
        public void SimpleSolver_Solve_Throws_When_Thermal_And_Cht_Are_Both_Enabled()
        {
            string caseDir = Sub("excl_solve");
            var solver = new OpenFoamSimpleSolver(BothEnabled(), new Mock<IOpenFoamCommandRunner>().Object);
            Assert.Throws<InvalidOperationException>(() =>
                solver.Solve(caseDir, new ModelRecord(), SimulationConfig.CreateDefault(), caseDir));
        }

        // ------------------------------------------------------------------ 2. 7B multi-wall addLayers + layer coverage

        [Fact]
        public void ResolveWallPatchNames_Returns_All_Walls_Except_Inlet_Outlets_And_Falls_Back_To_WallName()
        {
            IReadOnlyList<string> walls = OpenFoamCaseGenerator.ResolveWallPatchNames(
                new[] { "inlet", "outlet", "outlet2", "heated_walls", "adiabatic_walls" }, "inlet", "outlet", "wall", isExternal: false);
            Assert.Equal(new[] { "heated_walls", "adiabatic_walls" }, walls.ToArray());

            IReadOnlyList<string> fallback = OpenFoamCaseGenerator.ResolveWallPatchNames(
                new[] { "inlet", "outlet" }, "inlet", "outlet", "wall", isExternal: false);
            Assert.Equal(new[] { "wall" }, fallback.ToArray());

            IReadOnlyList<string> external = OpenFoamCaseGenerator.ResolveWallPatchNames(
                new[] { "inlet", "outlet", "heated_walls" }, "inlet", "outlet", "body", isExternal: true);
            Assert.Equal(new[] { "body" }, external.ToArray());
        }

        [Fact]
        public void Generate_Writes_AddLayers_For_Every_Wall_Patch_But_Not_For_Inlet_Or_Outlet()
        {
            string stl = Path.Combine(_dir, "multiwall.stl");
            List<StlTriangle> box = BenchmarkGeometry.Box(0, 100, -10, 10, -10, 10);
            bool OnPlane(StlTriangle t, Func<System.Numerics.Vector3, float> axis, float v)
                => axis(t.A) == v && axis(t.B) == v && axis(t.C) == v;
            var inlet = box.Where(t => OnPlane(t, p => p.X, 0f)).ToList();
            var outlet = box.Where(t => OnPlane(t, p => p.X, 100f)).ToList();
            var rest = box.Except(inlet).Except(outlet).ToList();
            var heated = rest.Where(t => OnPlane(t, p => p.Y, 10f)).ToList();
            var adiabatic = rest.Except(heated).ToList();
            StlWriter.WriteBinary(stl, box);
            var geometry = new GeometryResult { StlPath = stl, FluidSeedPoint = new System.Numerics.Vector3(50f, 0f, 0f) };
            foreach ((string name, List<StlTriangle> tris) in new[]
                     {
                         ("inlet", inlet), ("outlet", outlet), ("heated_walls", heated), ("adiabatic_walls", adiabatic)
                     })
            {
                string patchStl = Path.Combine(_dir, $"patch_{name}.stl");
                StlWriter.WriteBinary(patchStl, tris);
                geometry.AddSurfacePatch(name, patchStl);
            }

            var request = new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, Geometry: geometry);
            var options = new OpenFoamOptions { DomainMode = "Internal3D", AddLayers = true, BoundaryLayerLayers = 3 };
            string caseDir = Sub("multiwall_case");
            OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(caseDir, request, options);

            Assert.Equal(new[] { "heated_walls", "adiabatic_walls" }, info.ResolvedWallPatchNames.ToArray());
            string snappy = File.ReadAllText(Path.Combine(caseDir, "system", "snappyHexMeshDict"));
            int layersStart = snappy.IndexOf("layers", StringComparison.Ordinal);
            Assert.True(layersStart >= 0);
            string layersBlock = snappy.Substring(layersStart);
            Assert.Contains("\"heated_walls\"", layersBlock);
            Assert.Contains("\"adiabatic_walls\"", layersBlock);
            Assert.Contains("nSurfaceLayers", layersBlock);
            Assert.DoesNotContain("nSurfaceLayers", layersBlock.Substring(0, Math.Max(0, layersBlock.IndexOf("\"heated_walls\"", StringComparison.Ordinal))));
        }

        private const string TwoWallTable =
            "Layer addition statistics\n" +
            "patch                faces    layers   overall thickness\n" +
            "                              target   [m]\n" +
            "heated_walls         1000     5        0.001     90.0\n" +
            "adiabatic_walls      3000     5        0.002     50.0\n";

        private const string FiveColumnTable =
            "patch     faces    layers avg thickness[m]\n" +
            "heated_walls      1000     5      0.001   90.0\n" +
            "adiabatic_walls   3000     5      0.002   50.0\n";

        [Fact]
        public void ParseLayerCoverage_Aggregates_Face_Weighted_Over_All_Walls_And_Keeps_SingleName_Overload()
        {
            (float pct, float thick) = OpenFoamMeshQualityParser.ParseLayerCoverage(
                FiveColumnTable, new[] { "heated_walls", "adiabatic_walls" });
            Assert.Equal(60f, pct, 3);                 // (1000*90 + 3000*50) / 4000
            Assert.Equal(0.00175f, thick, 6);          // (1000*0.001 + 3000*0.002) / 4000

            // Single-name overload (unchanged behaviour): only the named patch.
            (float single, _) = OpenFoamMeshQualityParser.ParseLayerCoverage(FiveColumnTable, "heated_walls");
            Assert.Equal(90f, single, 3);

            // A missing patch in the list is ignored (only matched rows are weighted).
            (float partial, _) = OpenFoamMeshQualityParser.ParseLayerCoverage(
                FiveColumnTable, new[] { "adiabatic_walls", "does_not_exist" });
            Assert.Equal(50f, partial, 3);
        }

        [Fact]
        public void ParseLayerCoverage_Falls_Back_To_Overall_Row_And_Returns_NaN_Without_Match()
        {
            const string withOverall =
                "patch     faces    layers avg thickness[m]\n" +
                "other     100      3      0.001   10.0\n" +
                "overall   500      3      0.001   77.0\n";
            (float pct, _) = OpenFoamMeshQualityParser.ParseLayerCoverage(withOverall, new[] { "wall" });
            Assert.Equal(77f, pct, 3);

            const string noOverall =
                "patch     faces    layers avg thickness[m]\n" +
                "other     100      3      0.001   10.0\n";
            (float nan, _) = OpenFoamMeshQualityParser.ParseLayerCoverage(noOverall, new[] { "wall" });
            Assert.True(float.IsNaN(nan));

            (float emptyPct, _) = OpenFoamMeshQualityParser.ParseLayerCoverage(string.Empty, new[] { "wall" });
            Assert.True(float.IsNaN(emptyPct));
        }

        private const string MeshOkLog =
            "cells:            20000\nhexahedra:        18000\nprisms:           2000\n" +
            "Max non-orthogonality = 42.0\nMax skewness = 1.2\nMesh OK.\n";

        private static OpenFoamMeshGateResult Gate(string snappyLog, string mode, params string[] walls)
        {
            var options = new OpenFoamOptions { AddLayers = true, LayerCoverageGate = mode };
            OpenFoamMeshQualityReport report = OpenFoamMeshQualityParser.Parse(MeshOkLog, snappyLog, walls);
            return OpenFoamMeshQualityParser.EvaluateGates(report, options);
        }

        [Fact]
        public void LayerCoverage_Gate_Does_Not_Silently_Skip_When_Table_Exists_But_No_Wall_Matches()
        {
            const string tableWithoutWall =
                "patch     faces    layers avg thickness[m]\n" +
                "other     100      3      0.001   95.0\n";

            // Fail: violation with the layer coverage reason code.
            OpenFoamMeshGateResult fail = Gate(tableWithoutWall, "Fail", "wall");
            Assert.False(fail.Passed);
            Assert.Contains(fail.Violations, v => v.Contains("could not be determined", StringComparison.Ordinal));

            // Warn: passes with a warning.
            OpenFoamMeshGateResult warn = Gate(tableWithoutWall, "Warn", "wall");
            Assert.True(warn.Passed);
            Assert.Contains(warn.Warnings, w => w.Contains("could not be determined", StringComparison.Ordinal));

            // Off: nothing.
            OpenFoamMeshGateResult off = Gate(tableWithoutWall, "Off", "wall");
            Assert.True(off.Passed);
            Assert.DoesNotContain(off.Warnings, w => w.Contains("could not be determined", StringComparison.Ordinal));

            // Wall patch present with good coverage: no violation. No table at all (snappy ran without layers): old behaviour.
            const string goodTable =
                "patch     faces    layers avg thickness[m]\n" +
                "wall      100      3      0.001   95.0\n";
            Assert.True(Gate(goodTable, "Fail", "wall").Passed);
            OpenFoamMeshGateResult noTable = Gate("Reached refinement limit.\n", "Fail", "wall");
            Assert.True(noTable.Passed);
            Assert.DoesNotContain(noTable.Violations, v => v.Contains("could not be determined", StringComparison.Ordinal));

            // The multi-wall list finds the walls in the same table that the single default name misses.
            Assert.True(Gate(FiveColumnTable.Replace("50.0", "95.0"), "Fail", "heated_walls", "adiabatic_walls").Passed);
            Assert.False(Gate(FiveColumnTable.Replace("50.0", "95.0"), "Fail", "wall").Passed);
        }

        [Fact]
        public void LayerCoverage_Gate_Uses_Face_Weighted_Average_Of_All_Walls()
        {
            // 60 % weighted coverage is below the default minimum; a single 90 % wall would pass.
            OpenFoamMeshGateResult weighted = Gate(FiveColumnTable, "Fail", "heated_walls", "adiabatic_walls");
            Assert.False(weighted.Passed);
            Assert.True(Gate(FiveColumnTable, "Fail", "heated_walls").Passed);
        }

        [Fact]
        public void ThermalCaseWriter_HydraulicDiameter_Falls_Back_To_Geometry_Metric_Before_Port_Area()
        {
            var options = new OpenFoamOptions();
            var record = new ModelRecord();
            record.PassiveParameters[OpenFoamThermalCaseWriter.GeometryHydraulicDiameterKey] = 8.0f;

            // port area would give sqrt(4*1e-4/pi) = 11.28 mm
            Assert.Equal(0.008, OpenFoamThermalCaseWriter.ResolveCharacteristicLengthM(options, 1e-4f, record), 9);
            Assert.Equal(Math.Sqrt(4.0 * 1e-4 / Math.PI), OpenFoamThermalCaseWriter.ResolveCharacteristicLengthM(options, 1e-4f, null), 9);

            var metricRecord = new ModelRecord();
            metricRecord.PassiveParameters[OpenFoamThermalCaseWriter.GeometryMetricHydraulicDiameterKey] = 6.0f;
            Assert.Equal(0.006, OpenFoamThermalCaseWriter.ResolveCharacteristicLengthM(options, 1e-4f, metricRecord), 9);

            // Explicit options still win; non-positive record values are ignored.
            Assert.Equal(0.02, OpenFoamThermalCaseWriter.ResolveCharacteristicLengthM(
                new OpenFoamOptions { Thermal = new OpenFoamThermalOptions { CharacteristicLengthMm = 20f } }, 1e-4f, record), 9);
            var bad = new ModelRecord();
            bad.PassiveParameters[OpenFoamThermalCaseWriter.GeometryHydraulicDiameterKey] = -1f;
            Assert.Equal(Math.Sqrt(4.0 * 1e-4 / Math.PI), OpenFoamThermalCaseWriter.ResolveCharacteristicLengthM(options, 1e-4f, bad), 9);
        }

        // ------------------------------------------------------------------ 3./4. CHT case generation and writer

        private static OpenFoamOptions OneFluidOneSolid(Action<OpenFoamChtOptions>? tweak = null, Action<OpenFoamOptions>? tweakOptions = null)
        {
            var options = new OpenFoamOptions
            {
                TurbulenceModel = "kOmegaSST",
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    OuterIterations = 2000,
                    WriteInterval = 100,
                    Regions = new List<ChtRegionSpec>
                    {
                        new()
                        {
                            Name = "coolant", Kind = "Fluid", MaterialPreset = "Water_20C",
                            InletPatches = new[] { "in1" }, OutletPatches = new[] { "out1" },
                            InletVelocityMs = 1.0f, InletTemperatureK = 293.15f
                        },
                        new()
                        {
                            Name = "heatsink", Kind = "Solid", MaterialPreset = "AlSi10Mg",
                            BasePatches = new[] { "base" }, VolumetricHeatSourceWm3 = 1e6f
                        }
                    }
                }
            };
            tweak?.Invoke(options.Cht!);
            tweakOptions?.Invoke(options);
            return options;
        }

        [Fact]
        public void CaseWriter_MaxSolverIterations_Overrides_EndTime_And_Scales_Sampling_Interval()
        {
            OpenFoamOptions options = OneFluidOneSolid();

            string full = Sub("iter_full");
            OpenFoamChtCaseWriter.WriteCase(full, options);
            string fullCtl = File.ReadAllText(Path.Combine(full, "system", "controlDict"));
            Assert.Contains("endTime         2000;", fullCtl);
            Assert.Contains("executeInterval 10;", fullCtl);

            string capped = Sub("iter_capped");
            OpenFoamChtCaseWriter.WriteCase(capped, options, maxSolverIterations: 40);
            string cappedCtl = File.ReadAllText(Path.Combine(capped, "system", "controlDict"));
            Assert.Contains("endTime         40;", cappedCtl);
            Assert.DoesNotContain("endTime         2000;", cappedCtl);
            Assert.Contains("executeInterval 2;", cappedCtl);

            Assert.Equal(2000, OpenFoamChtCaseWriter.ResolveEndTime(options.Cht!, null));
            Assert.Equal(2000, OpenFoamChtCaseWriter.ResolveEndTime(options.Cht!, 0));
            Assert.Equal(40, OpenFoamChtCaseWriter.ResolveEndTime(options.Cht!, 40));
            Assert.Equal(1, OpenFoamChtCaseWriter.ResolveSampleInterval(5));
            Assert.Equal(2, OpenFoamChtCaseWriter.ResolveSampleInterval(40));
            Assert.Equal(10, OpenFoamChtCaseWriter.ResolveSampleInterval(2000));
        }

        [Fact]
        public void CaseWriter_Writes_Hydraulic_FunctionObjects_Per_Fluid_Region_Only()
        {
            string caseDir = Sub("hydraulics");
            OpenFoamChtCaseWriter.WriteCase(caseDir, OneFluidOneSolid());
            string ctl = File.ReadAllText(Path.Combine(caseDir, "system", "controlDict"));

            Assert.Contains("pressure_inlet_coolant", ctl);
            Assert.Contains("pressure_outlet_coolant", ctl);
            Assert.Contains("flow_inlet_coolant", ctl);
            Assert.Contains("flow_outlet_coolant", ctl);
            Assert.Contains("yPlus_coolant", ctl);
            Assert.Contains("areaAverage", ctl);
            Assert.Contains("p_rgh p", ctl);
            Assert.Contains("sum", ctl);

            Assert.DoesNotContain("pressure_inlet_heatsink", ctl);
            Assert.DoesNotContain("flow_inlet_heatsink", ctl);
            Assert.DoesNotContain("yPlus_heatsink", ctl);
        }

        [Fact]
        public void CaseWriter_Uses_Jayatilleke_Alphat_For_Turbulent_Fluid_But_Not_For_Laminar()
        {
            string turb = Sub("alphat_turb");
            OpenFoamChtCaseWriter.WriteCase(turb, OneFluidOneSolid());
            Assert.Contains("compressible::alphatJayatillekeWallFunction",
                File.ReadAllText(Path.Combine(turb, "0", "coolant", "alphat")));

            string lam = Sub("alphat_lam");
            OpenFoamChtCaseWriter.WriteCase(lam, OneFluidOneSolid(c => c.Regions[0].TurbulenceModel = "laminar"));
            Assert.DoesNotContain("alphatJayatillekeWallFunction",
                File.ReadAllText(Path.Combine(lam, "0", "coolant", "alphat")));
        }

        [Fact]
        public void CaseWriter_SecondOrderTurbulence_Switches_Turbulence_Convection_To_LinearUpwind()
        {
            string first = Sub("schemes_first");
            OpenFoamChtCaseWriter.WriteCase(first, OneFluidOneSolid(null, o => o.SecondOrderTurbulence = false));
            string firstSchemes = File.ReadAllText(Path.Combine(first, "system", "coolant", "fvSchemes"));
            Assert.DoesNotContain("linearUpwind grad(k)", firstSchemes);
            Assert.DoesNotContain("linearUpwind grad(omega)", firstSchemes);

            string second = Sub("schemes_second");
            OpenFoamChtCaseWriter.WriteCase(second, OneFluidOneSolid(null, o => o.SecondOrderTurbulence = true));
            string secondSchemes = File.ReadAllText(Path.Combine(second, "system", "coolant", "fvSchemes"));
            Assert.Contains("bounded Gauss linearUpwind grad(k)", secondSchemes);
            Assert.Contains("bounded Gauss linearUpwind grad(omega)", secondSchemes);
        }

        [Fact]
        public void CaseWriter_Custom_Materials_Are_Validated_Strictly_Before_Any_File_Is_Written()
        {
            // Fluid: all Custom* fields zero -> throw, nothing written.
            string badFluid = Sub("custom_bad_fluid");
            OpenFoamOptions fluidOpts = OneFluidOneSolid(c => c.Regions[0].MaterialPreset = "Custom");
            Assert.Throws<InvalidOperationException>(() => OpenFoamChtCaseWriter.WriteCase(badFluid, fluidOpts));
            Assert.False(File.Exists(Path.Combine(badFluid, "constant", "regionProperties")));

            // Fluid: a single missing field (viscosity) is also rejected - no silent fallback.
            OpenFoamOptions partial = OneFluidOneSolid(c =>
            {
                ChtRegionSpec r = c.Regions[0];
                r.MaterialPreset = "Custom";
                r.CustomDensityKgM3 = 800f;
                r.CustomThermalConductivityWmK = 0.25f;
                r.CustomSpecificHeatJkgK = 2000f;
            });
            Assert.Throws<InvalidOperationException>(() => OpenFoamChtCaseWriter.WriteCase(Sub("custom_partial"), partial));

            // Solid: Custom without values throws.
            OpenFoamOptions solidOpts = OneFluidOneSolid(c => c.Regions[1].MaterialPreset = "Custom");
            Assert.Throws<InvalidOperationException>(() => OpenFoamChtCaseWriter.WriteCase(Sub("custom_bad_solid"), solidOpts));

            // Complete Custom definitions are accepted and written verbatim.
            string good = Sub("custom_good");
            OpenFoamOptions goodOpts = OneFluidOneSolid(c =>
            {
                ChtRegionSpec f = c.Regions[0];
                f.MaterialPreset = "Custom";
                f.CustomDensityKgM3 = 800f;
                f.CustomDynamicViscosityPaS = 0.002f;
                f.CustomThermalConductivityWmK = 0.25f;
                f.CustomSpecificHeatJkgK = 2000f;
                f.CustomMolarMassKgKmol = 120f;
                ChtRegionSpec s = c.Regions[1];
                s.MaterialPreset = "Custom";
                s.CustomDensityKgM3 = 4000f;
                s.CustomThermalConductivityWmK = 42f;
                s.CustomSpecificHeatJkgK = 600f;
            });
            OpenFoamChtCaseWriter.WriteCase(good, goodOpts);
            Assert.Contains("kappa           42;", File.ReadAllText(Path.Combine(good, "constant", "heatsink", "thermophysicalProperties")));
        }

        [Fact]
        public void RegionHydraulicDiameter_Uses_Region_Value_Then_Default()
        {
            var options = new OpenFoamOptions();
            var withDh = new ChtRegionSpec { Name = "a", Kind = "Fluid", HydraulicDiameterM = 0.004f };
            var without = new ChtRegionSpec { Name = "b", Kind = "Fluid" };
            Assert.Equal(0.004, OpenFoamChtCaseWriter.ResolveRegionHydraulicDiameterM(withDh, options), 6);
            Assert.Equal(OpenFoamChtCaseWriter.DefaultHydraulicDiameterM, OpenFoamChtCaseWriter.ResolveRegionHydraulicDiameterM(without, options), 9);
        }

        [Fact]
        public void CaseWriter_Persists_Solid_Volume_And_Volumetric_Source_In_Metadata()
        {
            string caseDir = Sub("meta");
            ChtCaseMetadata meta = OpenFoamChtCaseWriter.WriteCase(caseDir, OneFluidOneSolid(),
                regionVolumesM3: new Dictionary<string, double> { ["heatsink"] = 2.5e-4 });
            ChtRegionMetadata solid = meta.Regions.Single(r => r.Name == "heatsink");
            Assert.Equal(2.5e-4, solid.VolumeM3, 12);
            Assert.Equal(1e6, solid.VolumetricHeatSourceWm3, 3);

            ChtCaseMetadata reread = OpenFoamChtCaseWriter.ReadMetadata(caseDir)!;
            Assert.Equal(2.5e-4, reread.Regions.Single(r => r.Name == "heatsink").VolumeM3, 12);

            // A second WriteCase without volumes (post-split rewrite) keeps the stored volume.
            ChtCaseMetadata rewritten = OpenFoamChtCaseWriter.WriteCase(caseDir, OneFluidOneSolid());
            Assert.Equal(2.5e-4, rewritten.Regions.Single(r => r.Name == "heatsink").VolumeM3, 12);
        }

        // ------------------------------------------------------------------ 3. CHT Generate end-to-end

        private string WriteFluidStl(bool withSeed)
        {
            string stl = Path.Combine(Sub("regions"), "coolant.stl");
            StlWriter.WriteAsciiMultiSolid(stl, new Dictionary<string, IReadOnlyList<StlTriangle>>
            {
                ["coolant"] = BenchmarkGeometry.Box(0, 100, 0, 20, 0, 20)
            });
            if (withSeed)
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(stl)!, "coolant.seed.json"), "{ \"FluidSeedPoint\": [50, 10, 10] }");
            return stl;
        }

        private static OpenFoamOptions GenerateOptions(string fluidStl, Action<OpenFoamChtOptions>? tweak = null)
        {
            var options = new OpenFoamOptions
            {
                TurbulenceModel = "kOmegaSST",
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    MeshingMode = "SnappyHexMesh",
                    OuterIterations = 1000,
                    Regions = new List<ChtRegionSpec>
                    {
                        new()
                        {
                            Name = "coolant", Kind = "Fluid", MaterialPreset = "Water_20C",
                            SurfaceFile = fluidStl, InletVelocityMs = 1.0f, InletTemperatureK = 293.15f,
                            InletDirection = new[] { 1f, 0f, 0f }
                        },
                        new() { Name = "block", Kind = "Solid", MaterialPreset = "AlSi10Mg", BaseTemperatureK = 350f }
                    }
                }
            };
            tweak?.Invoke(options.Cht!);
            return options;
        }

        [Fact]
        public void Generate_Cht_Builds_Complete_Case_With_Seed_InsidePoint_Background_Zone_And_MaxIterations()
        {
            string stl = WriteFluidStl(withSeed: true);
            // The solid block encloses the fluid channel: x -10..110, y/z -10..30 mm (the domain is the union of region STLs).
            string blockStl = Path.Combine(Path.GetDirectoryName(stl)!, "block.stl");
            StlWriter.WriteAsciiMultiSolid(blockStl, new Dictionary<string, IReadOnlyList<StlTriangle>>
            {
                ["block"] = BenchmarkGeometry.Box(-10, 110, -10, 30, -10, 30)
            });
            OpenFoamOptions options = GenerateOptions(stl, c => c.Regions[1].SurfaceFile = blockStl);
            var request = new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir, MaxSolverIterations: 60);
            string caseDir = Sub("cht_generate");

            OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(caseDir, request, options);

            // Region STL copied, multi-region case files present.
            Assert.True(File.Exists(Path.Combine(caseDir, "constant", "triSurface", "coolant.stl")));
            foreach (string rel in new[]
                     {
                         "system/blockMeshDict", "system/snappyHexMeshDict", "system/surfaceFeatureExtractDict",
                         "system/decomposeParDict", "system/topoSetDict.background", "system/controlDict", "constant/regionProperties"
                     })
                Assert.True(File.Exists(Path.Combine(caseDir, rel.Replace('/', Path.DirectorySeparatorChar))), rel);

            // InsidePoint comes from the .seed.json (mm -> m); the caller's options are not mutated.
            Assert.NotNull(info.EffectiveOptions);
            float[] inside = info.EffectiveOptions!.Cht!.Regions.Single(r => r.Name == "coolant").InsidePoint;
            Assert.Equal(0.05f, inside[0], 5);
            Assert.Equal(0.01f, inside[1], 5);
            Assert.Equal(0.01f, inside[2], 5);
            Assert.Empty(options.Cht!.Regions[0].InsidePoint ?? Array.Empty<float>());

            // Background region (block, no SurfaceFile) gets a locationInMesh strictly inside the domain bounds.
            string snappy = File.ReadAllText(Path.Combine(caseDir, "system", "snappyHexMeshDict"));
            Assert.Contains("coolant.stl", snappy);
            // v2506: with cellZoneInside a single background locationInMesh is used (locationsInMesh can leak cellZone 0).
            Assert.Contains("locationInMesh (", snappy);
            Assert.DoesNotContain("locationsInMesh", snappy);
            Assert.Contains("cellZoneInside", snappy);

            string bgTopo = File.ReadAllText(Path.Combine(caseDir, "system", "topoSetDict.background"));
            Assert.Contains("boxToCell", bgTopo);
            Assert.Contains("zoneToCell", bgTopo);
            Assert.Contains("setToCellZone", bgTopo);
            Assert.Contains("block", bgTopo);

            // blockMesh bounds flush with the union of the region STLs (-0.01..0.11 x -0.01..0.03 x -0.01..0.03 m).
            string blockMesh = File.ReadAllText(Path.Combine(caseDir, "system", "blockMeshDict"));
            Assert.Contains("0.11", blockMesh);
            Assert.Contains("-0.01", blockMesh);
            Assert.Contains("0.03", blockMesh);
            Assert.True(File.Exists(Path.Combine(caseDir, "constant", "triSurface", "block.stl")));

            // MaxSolverIterations -> endTime, hydraulic FOs are generated for the fluid with the box inlet/outlet patches.
            string ctl = File.ReadAllText(Path.Combine(caseDir, "system", "controlDict"));
            Assert.Contains("endTime         60;", ctl);
            Assert.Contains("pressure_inlet_coolant", ctl);
            Assert.Contains("flow_outlet_coolant", ctl);

            // Solid background volume was derived (box - fluid) and stored for the Q_vol balance.
            ChtCaseMetadata meta = OpenFoamChtCaseWriter.ReadMetadata(caseDir)!;
            // background = domain box (1.92e-4 m3) - fluid channel (4e-5 m3)
            Assert.Equal(1.52e-4, meta.Regions.Single(r => r.Name == "block").VolumeM3, 7);
            Assert.Equal(4e-5, meta.Regions.Single(r => r.Name == "coolant").VolumeM3, 7);
        }

        [Fact]
        public void Generate_Cht_Keeps_Explicit_InsidePoint_And_Fails_Loudly_On_Missing_Fluid_Stl()
        {
            string stl = WriteFluidStl(withSeed: true);
            OpenFoamOptions explicitPoint = GenerateOptions(stl, c => c.Regions[0].InsidePoint = new[] { 0.02f, 0.005f, 0.005f });
            var request = new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir);
            OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(Sub("cht_explicit"), request, explicitPoint);
            float[] inside = info.EffectiveOptions!.Cht!.Regions.Single(r => r.Name == "coolant").InsidePoint;
            Assert.Equal(0.02f, inside[0], 5);

            OpenFoamOptions missing = GenerateOptions(Path.Combine(_dir, "does_not_exist.stl"));
            Assert.Throws<FileNotFoundException>(() =>
                OpenFoamCaseGenerator.Generate(Sub("cht_missing"), request, missing));
        }

        private static (Mock<IOpenFoamCommandRunner> Runner, List<string> Commands) RecordingRunner()
        {
            var commands = new List<string>();
            var runner = new Mock<IOpenFoamCommandRunner>();
            runner.Setup(r => r.Run(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<OpenFoamOptions>(), It.IsAny<int>()))
                .Returns((string _, string cmd, OpenFoamOptions _, int _) =>
                {
                    commands.Add(cmd);
                    return new OpenFoamCommandResult(0, "cells: 1000\nMesh OK.\n", "");
                });
            return (runner, commands);
        }

        [Fact]
        public void Mesher_Run_Creates_Background_CellZone_And_Splits_With_CellZonesOnly_And_Honors_The_Opt_Out()
        {
            string stl = WriteFluidStl(withSeed: true);
            var request = new MeshRequest(stl, 1, 1, SimulationConfig.CreateDefault(), 1f, _dir);

            // Default (SplitCellZonesOnly = true)
            OpenFoamOptions options = GenerateOptions(stl);
            string caseDir = Sub("cht_run_default");
            OpenFoamCaseInfo info = OpenFoamCaseGenerator.Generate(caseDir, request, options);
            (Mock<IOpenFoamCommandRunner> runner, List<string> commands) = RecordingRunner();
            OpenFoamChtMesher.Run(caseDir, info.EffectiveOptions!, runner.Object);

            int snappyIdx = commands.FindIndex(c => c.StartsWith("snappyHexMesh", StringComparison.Ordinal));
            int topoIdx = commands.IndexOf("topoSet -dict system/topoSetDict.background");
            int splitIdx = commands.IndexOf("splitMeshRegions -cellZonesOnly -overwrite");
            Assert.True(commands.Contains("blockMesh"));
            Assert.True(snappyIdx >= 0, string.Join(" | ", commands));
            Assert.True(topoIdx > snappyIdx, string.Join(" | ", commands));
            Assert.True(splitIdx > topoIdx, string.Join(" | ", commands));
            Assert.Contains(commands, c => c.StartsWith("checkMesh", StringComparison.Ordinal) && c.Contains("-allRegions", StringComparison.Ordinal));

            // Opt-out: classic -cellZones split, no background topoSet.
            OpenFoamOptions optOut = GenerateOptions(stl, c => c.SplitCellZonesOnly = false);
            string optOutDir = Sub("cht_run_optout");
            OpenFoamCaseInfo optInfo = OpenFoamCaseGenerator.Generate(optOutDir, request, optOut);
            Assert.False(File.Exists(Path.Combine(optOutDir, "system", "topoSetDict.background")));
            (Mock<IOpenFoamCommandRunner> runner2, List<string> commands2) = RecordingRunner();
            OpenFoamChtMesher.Run(optOutDir, optInfo.EffectiveOptions!, runner2.Object);
            Assert.Contains("splitMeshRegions -cellZones -overwrite", commands2);
            Assert.DoesNotContain(commands2, c => c.StartsWith("topoSet", StringComparison.Ordinal));
            Assert.DoesNotContain(commands2, c => c.Contains("-cellZonesOnly", StringComparison.Ordinal));
        }

        [Fact]
        public void IsCoupledPatch_Uses_Type_Or_SampleRegion_And_Does_Not_Misclassify_Names_Containing_To()
        {
            var regions = new[] { "fluid", "solid" };

            Assert.True(OpenFoamChtMesher.IsCoupledPatch(
                new ChtBoundaryPatchInfo("fluid", "fluid_to_solid", "mappedWall", 10, "solid", "solid_to_fluid"), regions));
            Assert.True(OpenFoamChtMesher.IsCoupledPatch(
                new ChtBoundaryPatchInfo("fluid", "anyName", "patch", 10, "solid", null), regions));

            // Plain wall patches are not interfaces, even when the name looks like "<region>_to_<x>".
            Assert.False(OpenFoamChtMesher.IsCoupledPatch(
                new ChtBoundaryPatchInfo("fluid", "inlet_to_pipe", "patch", 10, null, null), regions));
            Assert.False(OpenFoamChtMesher.IsCoupledPatch(
                new ChtBoundaryPatchInfo("fluid", "fluid_to_unknown", "wall", 10, null, null), regions));

            // Fallback only when the type carries no information and the suffix is a known region.
            Assert.True(OpenFoamChtMesher.IsCoupledPatch(
                new ChtBoundaryPatchInfo("fluid", "fluid_to_solid", "", 10, null, null), regions));
            Assert.False(OpenFoamChtMesher.IsCoupledPatch(
                new ChtBoundaryPatchInfo("fluid", "fluid_to_unknown", "", 10, null, null), regions));
        }

        // ------------------------------------------------------------------ 4. Post-processor

        private void Dat(string region, string function, string file, string content)
        {
            string d = Path.Combine(_dir, "pp", "postProcessing", region, function, "0");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, file), content);
        }

        private string PpDir => Path.Combine(_dir, "pp");

        private static string Series(string header, IEnumerable<(int Time, string Value)> rows)
            => header + "\n" + string.Join("\n", rows.Select(r => $"{r.Time}\t{r.Value}")) + "\n";

        [Fact]
        public void TrailingWindow_Uses_Last_Twenty_Percent_With_Minimum_One_Sample()
        {
            Assert.Equal(0, OpenFoamChtPostProcessor.ResolveTrailingCount(0));
            Assert.Equal(1, OpenFoamChtPostProcessor.ResolveTrailingCount(1));
            Assert.Equal(1, OpenFoamChtPostProcessor.ResolveTrailingCount(3));
            Assert.Equal(2, OpenFoamChtPostProcessor.ResolveTrailingCount(10));
            Assert.Equal(20, OpenFoamChtPostProcessor.ResolveTrailingCount(100));

            Assert.Null(OpenFoamChtPostProcessor.TrailingMean(Array.Empty<double>()));
            Assert.Equal(7.0, OpenFoamChtPostProcessor.TrailingMean(new[] { 7.0 })!.Value, 9);
            double tenMean = OpenFoamChtPostProcessor.TrailingMean(new double[] { 9, 9, 9, 9, 9, 9, 9, 9, 1, 3 })!.Value;
            Assert.Equal(2.0, tenMean, 9);
        }

        [Fact]
        public void PostProcessor_Hydraulics_Use_Trailing_Window_And_Ignore_Early_Transients()
        {
            OpenFoamOptions options = OneFluidOneSolid(c => c.Regions[1].VolumetricHeatSourceWm3 = 0f);
            OpenFoamChtCaseWriter.WriteCase(PpDir, options);

            // 10 samples: 8 start-up samples with a large pressure drop, last 2 converged (dp = 120 - 100 = 20 Pa).
            var pIn = Enumerable.Range(1, 10).Select(i => (i * 10, i <= 8 ? "900 999" : "120 777"));
            var pOut = Enumerable.Range(1, 10).Select(i => (i * 10, "100 555"));
            Dat("coolant", "pressure_inlet_coolant", "surfaceFieldValue.dat", Series("# Time areaAverage(p_rgh) areaAverage(p)", pIn));
            Dat("coolant", "pressure_outlet_coolant", "surfaceFieldValue.dat", Series("# Time areaAverage(p_rgh) areaAverage(p)", pOut));
            Dat("coolant", "flow_inlet_coolant", "surfaceFieldValue.dat", Series("# Time sum(phi)", Enumerable.Range(1, 10).Select(i => (i * 10, "-0.1"))));
            Dat("coolant", "flow_outlet_coolant", "surfaceFieldValue.dat", Series("# Time sum(phi)", Enumerable.Range(1, 10).Select(i => (i * 10, i <= 8 ? "0.05" : "0.099"))));
            Dat("coolant", "yPlus_coolant", "yPlus.dat",
                "# Time patch min max average\n" + string.Join("\n", Enumerable.Range(1, 10).Select(i => $"{i * 10}\twall 1 {(i <= 8 ? 400 : 40)} {(i <= 8 ? 200 : 20)}")) + "\n");

            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool nonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(PpDir, options, metrics, ref nonFinite);

            Assert.False(nonFinite);
            Assert.Equal(20f, metrics[OpenFoamChtPostProcessor.FluidPressureDropKey("coolant")], 3);
            Assert.Equal(20f, metrics[OpenFoamChtPostProcessor.PressureDropKey], 3);
            // mass balance of the converged window: |-0.1 + 0.099| / 0.1 = 1 %
            Assert.Equal(1f, metrics[OpenFoamChtPostProcessor.FluidMassBalanceErrorKey("coolant")], 3);
            Assert.Equal(1f, metrics[OpenFoamChtPostProcessor.MassBalanceErrorKey], 3);
            // y+ of the converged window (avg 20, max 40): P95 = min(40, 20 + 0.65 * 20) = 33
            Assert.Equal(20f, metrics[OpenFoamChtPostProcessor.FluidYPlusMeanKey("coolant")], 3);
            Assert.Equal(33f, metrics[OpenFoamChtPostProcessor.FluidYPlusP95Key("coolant")], 3);
            Assert.Equal(33f, metrics[OpenFoamChtPostProcessor.YPlusP95Key], 3);
        }

        private static OpenFoamOptions TwoFluidOptions(float baseFluxSolid = 0f)
        {
            return new OpenFoamOptions
            {
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    CoupledEnergyBalanceGate = "Fail",
                    MaxCoupledEnergyBalanceErrorPercent = 2.0f,
                    Regions = new List<ChtRegionSpec>
                    {
                        new() { Name = "hot", Kind = "Fluid", MaterialPreset = "Water_20C" },
                        new() { Name = "cold", Kind = "Fluid", MaterialPreset = "Water_20C" },
                        new()
                        {
                            Name = "solid", Kind = "Solid", MaterialPreset = "AlSi10Mg",
                            BasePatches = baseFluxSolid != 0f ? new[] { "base" } : Array.Empty<string>()
                        }
                    }
                }
            };
        }

        private void WriteTwoFluidData(double hotQ, double coldQ, string solidRows)
        {
            const double cp = 4182.0;
            const double m = 0.01;
            Dat("hot", "cht_hot_inletBulkT", "surfaceFieldValue.dat", "# Time weightedAverage(T)\n100\t353.15\n");
            Dat("hot", "cht_hot_outletBulkT", "surfaceFieldValue.dat", $"# Time weightedAverage(T)\n100\t{353.15 - hotQ / (m * cp):G10}\n");
            Dat("hot", "cht_hot_massFlowIn", "surfaceFieldValue.dat", $"# Time sum(phi)\n100\t-{m}\n");
            Dat("hot", "cht_hot_wallHeatFlux", "wallHeatFlux.dat", $"# Time patch min max integral\n100\thot_to_solid\t0\t0\t{-hotQ:G10}\n");
            Dat("cold", "cht_cold_inletBulkT", "surfaceFieldValue.dat", "# Time weightedAverage(T)\n100\t293.15\n");
            Dat("cold", "cht_cold_outletBulkT", "surfaceFieldValue.dat", $"# Time weightedAverage(T)\n100\t{293.15 + coldQ / (m * cp):G10}\n");
            Dat("cold", "cht_cold_massFlowIn", "surfaceFieldValue.dat", $"# Time sum(phi)\n100\t-{m}\n");
            Dat("cold", "cht_cold_wallHeatFlux", "wallHeatFlux.dat", $"# Time patch min max integral\n100\tcold_to_solid\t0\t0\t{coldQ:G10}\n");
            Dat("solid", "cht_solid_wallHeatFlux", "wallHeatFlux.dat", "# Time patch min max integral\n" + solidRows);
        }

        [Fact]
        public void PostProcessor_TwoFluid_PressureDrop_And_MassBalance_Are_The_Maximum_Over_Regions()
        {
            OpenFoamOptions options = TwoFluidOptions();
            OpenFoamChtCaseWriter.WriteCase(PpDir, options);
            WriteTwoFluidData(100, 100, "100\tsolid_to_hot\t0\t0\t100\n100\tsolid_to_cold\t0\t0\t-100\n");

            // hot: dp = 30 Pa, balanced; cold: dp = 80 Pa, 2 % mass imbalance.
            Dat("hot", "pressure_inlet_hot", "surfaceFieldValue.dat", "# Time areaAverage(p_rgh) areaAverage(p)\n100\t130\t1\n");
            Dat("hot", "pressure_outlet_hot", "surfaceFieldValue.dat", "# Time areaAverage(p_rgh) areaAverage(p)\n100\t100\t1\n");
            Dat("hot", "flow_inlet_hot", "surfaceFieldValue.dat", "# Time sum(phi)\n100\t-0.01\n");
            Dat("hot", "flow_outlet_hot", "surfaceFieldValue.dat", "# Time sum(phi)\n100\t0.01\n");
            Dat("cold", "pressure_inlet_cold", "surfaceFieldValue.dat", "# Time areaAverage(p_rgh) areaAverage(p)\n100\t180\t1\n");
            Dat("cold", "pressure_outlet_cold", "surfaceFieldValue.dat", "# Time areaAverage(p_rgh) areaAverage(p)\n100\t100\t1\n");
            Dat("cold", "flow_inlet_cold", "surfaceFieldValue.dat", "# Time sum(phi)\n100\t-0.01\n");
            Dat("cold", "flow_outlet_cold", "surfaceFieldValue.dat", "# Time sum(phi)\n100\t0.0098\n");

            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool nonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(PpDir, options, metrics, ref nonFinite);

            Assert.Equal(30f, metrics[OpenFoamChtPostProcessor.FluidPressureDropKey("hot")], 3);
            Assert.Equal(80f, metrics[OpenFoamChtPostProcessor.FluidPressureDropKey("cold")], 3);
            Assert.Equal(80f, metrics[OpenFoamChtPostProcessor.PressureDropKey], 3);   // max, not sum (110) and not mean (55)
            Assert.Equal(0f, metrics[OpenFoamChtPostProcessor.FluidMassBalanceErrorKey("hot")], 3);
            Assert.Equal(2f, metrics[OpenFoamChtPostProcessor.FluidMassBalanceErrorKey("cold")], 3);
            Assert.Equal(2f, metrics[OpenFoamChtPostProcessor.MassBalanceErrorKey], 3);
        }

        [Fact]
        public void PostProcessor_Solid_Net_Balance_Includes_Volumetric_Heat_Source()
        {
            OpenFoamOptions options = OneFluidOneSolid(c =>
            {
                c.MaxCoupledEnergyBalanceErrorPercent = 2f;
                c.CoupledEnergyBalanceGate = "Fail";
                c.Regions[1].BasePatches = Array.Empty<string>();
            });
            // 1e6 W/m3 * 1e-4 m3 = 100 W generated inside the solid.
            OpenFoamChtCaseWriter.WriteCase(PpDir, options, regionVolumesM3: new Dictionary<string, double> { ["heatsink"] = 1e-4 });

            const double m = 0.01;
            const double cp = 4182.0;
            Dat("coolant", "cht_coolant_inletBulkT", "surfaceFieldValue.dat", "# Time weightedAverage(T)\n100\t293.15\n");
            Dat("coolant", "cht_coolant_outletBulkT", "surfaceFieldValue.dat", $"# Time weightedAverage(T)\n100\t{293.15 + 100.0 / (m * cp):G10}\n");
            Dat("coolant", "cht_coolant_massFlowIn", "surfaceFieldValue.dat", $"# Time sum(phi)\n100\t-{m}\n");
            Dat("coolant", "cht_coolant_wallHeatFlux", "wallHeatFlux.dat", "# Time patch min max integral\n100\tcoolant_to_heatsink\t0\t0\t100\n");
            Dat("heatsink", "cht_heatsink_wallHeatFlux", "wallHeatFlux.dat", "# Time patch min max integral\n100\theatsink_to_coolant\t0\t0\t-100\n");

            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool nonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(PpDir, options, metrics, ref nonFinite);

            Assert.Equal(100f, metrics[OpenFoamChtPostProcessor.SolidVolumetricQKey("heatsink")], 2);
            Assert.True(metrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey] < 1.0f,
                $"balance error {metrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey]}");
            Assert.True(OpenFoamChtPostProcessor.EvaluateGates(options, metrics, orphanFacesOverride: 0).Passed);

            // Same measurements, but the solid leaks 20 W (only -80 W reaches the fluid): the Q_vol-aware balance trips.
            Dat("heatsink", "cht_heatsink_wallHeatFlux", "wallHeatFlux.dat", "# Time patch min max integral\n100\theatsink_to_coolant\t0\t0\t-80\n");
            var leak = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            OpenFoamChtPostProcessor.Evaluate(PpDir, options, leak, ref nonFinite);
            Assert.True(leak[OpenFoamChtPostProcessor.EnergyBalanceErrorKey] > 10f);
            Assert.False(OpenFoamChtPostProcessor.EvaluateGates(options, leak, orphanFacesOverride: 0).Passed);
        }

        [Fact]
        public void PostProcessor_TwoFluid_CrossCheck_Is_Skipped_For_Externally_Loaded_Solid_And_Applied_When_Adiabatic()
        {
            // Solid loses 40 W through its base: hot gives 100 W, cold takes 60 W. Hot/cold mismatch is physical.
            OpenFoamOptions loaded = TwoFluidOptions(baseFluxSolid: -40f);
            OpenFoamChtCaseWriter.WriteCase(PpDir, loaded);
            WriteTwoFluidData(100, 60,
                "100\tsolid_to_hot\t0\t0\t100\n100\tsolid_to_cold\t0\t0\t-60\n100\tbase\t0\t0\t-40\n");

            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool nonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(PpDir, loaded, metrics, ref nonFinite);
            Assert.True(metrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey] < 2.0f,
                $"balance error {metrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey]}");
            Assert.True(OpenFoamChtPostProcessor.EvaluateGates(loaded, metrics, orphanFacesOverride: 0).Passed);

            // Adiabatic solid with the same 100 W vs 60 W mismatch: hot/cold cross-check applies and trips.
            string adiabaticDir = Sub("pp_adiabatic");
            OpenFoamOptions adiabatic = TwoFluidOptions();
            OpenFoamChtCaseWriter.WriteCase(adiabaticDir, adiabatic);
            void Dat2(string region, string function, string file, string content)
            {
                string d = Path.Combine(adiabaticDir, "postProcessing", region, function, "0");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, file), content);
            }
            const double m = 0.01, cp = 4182.0;
            Dat2("hot", "cht_hot_inletBulkT", "surfaceFieldValue.dat", "# Time weightedAverage(T)\n100\t353.15\n");
            Dat2("hot", "cht_hot_outletBulkT", "surfaceFieldValue.dat", $"# Time weightedAverage(T)\n100\t{353.15 - 100.0 / (m * cp):G10}\n");
            Dat2("hot", "cht_hot_massFlowIn", "surfaceFieldValue.dat", $"# Time sum(phi)\n100\t-{m}\n");
            Dat2("cold", "cht_cold_inletBulkT", "surfaceFieldValue.dat", "# Time weightedAverage(T)\n100\t293.15\n");
            Dat2("cold", "cht_cold_outletBulkT", "surfaceFieldValue.dat", $"# Time weightedAverage(T)\n100\t{293.15 + 60.0 / (m * cp):G10}\n");
            Dat2("cold", "cht_cold_massFlowIn", "surfaceFieldValue.dat", $"# Time sum(phi)\n100\t-{m}\n");

            var adiabaticMetrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            OpenFoamChtPostProcessor.Evaluate(adiabaticDir, adiabatic, adiabaticMetrics, ref nonFinite);
            Assert.True(adiabaticMetrics[OpenFoamChtPostProcessor.EnergyBalanceErrorKey] > 30f);
            Assert.False(OpenFoamChtPostProcessor.EvaluateGates(adiabatic, adiabaticMetrics, orphanFacesOverride: 0).Passed);
        }

        [Fact]
        public void PostProcessor_DetectDivergence_Flags_Nan_Inf_Fatal_And_Fpe_But_Not_Startup_Banner()
        {
            Assert.False(OpenFoamChtPostProcessor.DetectDivergence(null).DivergedOrNaN);
            Assert.False(OpenFoamChtPostProcessor.DetectDivergence(string.Empty).DivergedOrNaN);

            const string healthy =
                "sigFpe : Enabling floating point exception trapping (FOAM_SIGFPE).\n" +
                "trapFpe: Floating point exception trapping enabled (FOAM_SIGFPE).\n" +
                "setNaN : Initialising allocated memory to NaN (FOAM_SETNAN).\n" +
                "Solving for fluid region coolant\n" +
                "DILUPBiCGStab: Solving for Ux, Initial residual = 0.012, Final residual = 0.0005, No Iterations 3\n";
            Assert.False(OpenFoamChtPostProcessor.DetectDivergence(healthy).DivergedOrNaN);

            ChtDivergenceCheck nan = OpenFoamChtPostProcessor.DetectDivergence(
                "DILUPBiCGStab: Solving for h, Initial residual = nan, Final residual = nan, No Iterations 1000\n");
            Assert.True(nan.DivergedOrNaN);
            Assert.False(string.IsNullOrWhiteSpace(nan.Reason));

            Assert.True(OpenFoamChtPostProcessor.DetectDivergence("min/max(T) = -inf, 400\n").DivergedOrNaN);
            Assert.True(OpenFoamChtPostProcessor.DetectDivergence("--> FOAM FATAL ERROR: negative temperature\n").DivergedOrNaN);
            Assert.True(OpenFoamChtPostProcessor.DetectDivergence("#0  Foam::error::printStack\nFloating point exception (core dumped)\n").DivergedOrNaN);
        }

        [Fact]
        public void PostProcessor_Residual_Check_Is_TwoSided_Against_ResidualTarget()
        {
            Dictionary<string, Dictionary<string, List<double>>> Res(double last) => new(StringComparer.OrdinalIgnoreCase)
            {
                ["fluid"] = new(StringComparer.OrdinalIgnoreCase) { ["h"] = new List<double> { 1e-1, last } }
            };

            ChtResidualCheck ok = OpenFoamChtPostProcessor.EvaluateResiduals(Res(5e-4), 1e-3);
            Assert.True(ok.WithinTarget);
            Assert.False(ok.StronglyExceeded);

            ChtResidualCheck mild = OpenFoamChtPostProcessor.EvaluateResiduals(Res(5e-3), 1e-3);
            Assert.False(mild.WithinTarget);
            Assert.False(mild.StronglyExceeded);
            Assert.Equal("fluid/h", mild.WorstField);

            ChtResidualCheck strong = OpenFoamChtPostProcessor.EvaluateResiduals(Res(5.0), 1e-3);
            Assert.False(strong.WithinTarget);
            Assert.True(strong.StronglyExceeded);

            ChtResidualCheck nonFinite = OpenFoamChtPostProcessor.EvaluateResiduals(Res(double.NaN), 1e-3);
            Assert.False(nonFinite.WithinTarget);

            Assert.True(OpenFoamChtPostProcessor.EvaluateResiduals(
                new Dictionary<string, Dictionary<string, List<double>>>(), 1e-3).WithinTarget);
        }

        // ------------------------------------------------------------------ 5. Compactor

        [Fact]
        public void Compactor_HasReconstructedFieldFiles_Detects_Region_Subdirectory_Fields()
        {
            // Single-region layout: <time>/T
            string single = Sub("recon_single");
            File.WriteAllText(Path.Combine(single, "T"), "internalField uniform 300;");
            Assert.True(OpenFoamArtifactCompactor.HasReconstructedFieldFiles(single));

            // CHT layout: <time>/<region>/T
            string cht = Sub("recon_cht");
            Directory.CreateDirectory(Path.Combine(cht, "solid"));
            File.WriteAllText(Path.Combine(cht, "solid", "T"), "internalField uniform 300;");
            Assert.True(OpenFoamArtifactCompactor.HasReconstructedFieldFiles(cht));

            // Empty time dir, empty field files and mesh/uniform-only subdirs are not reconstructed results.
            string empty = Sub("recon_empty");
            Assert.False(OpenFoamArtifactCompactor.HasReconstructedFieldFiles(empty));

            string zeroByte = Sub("recon_zero");
            Directory.CreateDirectory(Path.Combine(zeroByte, "solid"));
            File.WriteAllText(Path.Combine(zeroByte, "solid", "T"), string.Empty);
            Assert.False(OpenFoamArtifactCompactor.HasReconstructedFieldFiles(zeroByte));

            string meshOnly = Sub("recon_mesh");
            Directory.CreateDirectory(Path.Combine(meshOnly, "polyMesh"));
            File.WriteAllText(Path.Combine(meshOnly, "polyMesh", "points"), "(0 0 0)");
            Directory.CreateDirectory(Path.Combine(meshOnly, "uniform"));
            File.WriteAllText(Path.Combine(meshOnly, "uniform", "time"), "value 1;");
            Assert.False(OpenFoamArtifactCompactor.HasReconstructedFieldFiles(meshOnly));

            Assert.False(OpenFoamArtifactCompactor.HasReconstructedFieldFiles(Path.Combine(_dir, "does_not_exist")));
        }

        // ------------------------------------------------------------------ 6. Presets

        [Fact]
        public void Cht_Presets_Use_Honest_Layers_And_Hydraulic_Result_Metrics()
        {
            foreach (string name in new[] { "Thermal:CHT:FastAndDirty", "Thermal:CHT:Medium", "Thermal:CHT:StandardFine" })
            {
                PresetDefinition? preset = SimulationPresets.Resolve(name);
                Assert.NotNull(preset);
                JsonObject of = preset!.GetSolverOverrides("solvers/openfoam.json")!;
                Assert.False(of["AddLayers"]!.GetValue<bool>(), name);
                JsonObject metrics = of["ResultMetrics"]!.AsObject();
                Assert.Equal("Cht_TotalFluidQ_W", metrics["TotalHeatTransfer"]!.GetValue<string>());
                Assert.Equal("PressureDrop", metrics["PressureDrop"]!.GetValue<string>());
            }

            JsonObject fast = SimulationPresets.Resolve("Thermal:CHT:FastAndDirty")!.GetSolverOverrides("solvers/openfoam.json")!;
            JsonObject fastCht = fast["Cht"]!.AsObject();
            Assert.Equal(500, fastCht["OuterIterations"]!.GetValue<int>());
            Assert.Equal(100, fastCht["WriteInterval"]!.GetValue<int>());
            Assert.Equal("Warn", fastCht["CoupledEnergyBalanceGate"]!.GetValue<string>());
        }
    }
}
