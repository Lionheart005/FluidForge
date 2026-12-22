using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using FluidForge.Core;
using FluidForge.Solvers.Common;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class OpenFoamThermalUnitTests : IDisposable
    {
        private readonly string _tempDir;

        public OpenFoamThermalUnitTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "of_thermal_unit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch { }
            }
        }

        // ------------------------------------------------------------------ ThermalMaterials

        [Fact]
        public void ThermalMaterials_Presets_Have_Consistent_Derived_Properties()
        {
            Assert.True(ThermalMaterials.Fluids.Count >= 4);
            Assert.True(ThermalMaterials.Solids.Count >= 5);

            foreach (FluidThermalProperties f in ThermalMaterials.Fluids.Values)
            {
                Assert.True(f.DensityKgM3 > 0);
                Assert.True(f.DynamicViscosityPaS > 0);
                Assert.True(f.ThermalConductivityWmK > 0);
                Assert.True(f.SpecificHeatJkgK > 0);
                Assert.Equal(f.DynamicViscosityPaS * f.SpecificHeatJkgK / f.ThermalConductivityWmK, f.PrandtlNumber, 10);
                Assert.Equal(f.DynamicViscosityPaS / f.DensityKgM3, f.KinematicViscosityM2S, 12);
                Assert.Equal(f.ThermalConductivityWmK / (f.DensityKgM3 * f.SpecificHeatJkgK), f.ThermalDiffusivityM2S, 12);
                Assert.Same(f, ThermalMaterials.GetFluid(f.Name));
            }

            foreach (SolidThermalProperties s in ThermalMaterials.Solids.Values)
            {
                Assert.Equal(s.ThermalConductivityWmK / (s.DensityKgM3 * s.SpecificHeatJkgK), s.ThermalDiffusivityM2S, 12);
                Assert.Same(s, ThermalMaterials.GetSolid(s.Name));
            }

            Assert.InRange(ThermalMaterials.Water20C.PrandtlNumber, 6.8, 7.2);
            Assert.InRange(ThermalMaterials.Air20C.PrandtlNumber, 0.70, 0.75);
            Assert.Throws<ArgumentException>(() => ThermalMaterials.GetFluid("NonExistentFluid"));
            Assert.Throws<ArgumentException>(() => ThermalMaterials.GetSolid("NonExistentSolid"));
        }

        // ------------------------------------------------------------------ Options & Attributes

        [Fact]
        public void OpenFoamThermalOptions_Every_Property_Declares_Setting_And_NativeKey_And_Clones_Deeply()
        {
            var problems = new List<string>();
            foreach (PropertyInfo p in NativeSettings.SettingProperties(typeof(OpenFoamThermalOptions)))
            {
                SettingAttribute? s = p.GetCustomAttribute<SettingAttribute>();
                int keys = p.GetCustomAttributes<NativeKeyAttribute>().Count();
                if (s == null) problems.Add($"{p.Name}: missing [Setting]");
                else if (s.Kind is SettingKind.Native or SettingKind.Derived && keys == 0)
                    problems.Add($"{p.Name}: {s.Kind} without [NativeKey]");
                else if (s.Kind is SettingKind.FluidForgeOnly or SettingKind.Machine && keys > 0)
                    problems.Add($"{p.Name}: {s.Kind} must not list [NativeKey]");
                else if (s.Kind is SettingKind.Derived or SettingKind.FluidForgeOnly && string.IsNullOrWhiteSpace(s.Note))
                    problems.Add($"{p.Name}: {s.Kind} needs explanatory note");
            }
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));

            var original = new OpenFoamThermalOptions
            {
                Enabled = true,
                Gravity = new[] { 0f, -9.81f, 0f },
                HeatedWallPatches = new[] { "hot_a", "hot_b" },
                AdiabaticWallPatches = new[] { "insul" }
            };
            OpenFoamThermalOptions clone = original.Clone();
            clone.Gravity[1] = 0f;
            clone.HeatedWallPatches[0] = "changed";
            clone.AdiabaticWallPatches[0] = "changed";

            Assert.Equal(-9.81f, original.Gravity[1]);
            Assert.Equal("hot_a", original.HeatedWallPatches[0]);
            Assert.Equal("insul", original.AdiabaticWallPatches[0]);
        }

        [Fact]
        public void Disabled_Thermal_Options_Leave_SimpleFoam_Unchanged()
        {
            var off1 = new OpenFoamOptions();
            var off2 = new OpenFoamOptions { Thermal = new OpenFoamThermalOptions { Enabled = false } };

            Assert.False(OpenFoamThermalCaseWriter.IsEnabled(off1));
            Assert.False(OpenFoamThermalCaseWriter.IsEnabled(off2));
            Assert.Same(off1, OpenFoamThermalCaseWriter.ResolveEffectiveOptions(off1));
            Assert.Same(off2, OpenFoamThermalCaseWriter.ResolveEffectiveOptions(off2));
            Assert.Equal("simpleFoam", off1.Application);
        }

        // ------------------------------------------------------------------ Case generation

        [Theory]
        [InlineData("Water_20C", "Auto", false, "rhoConst", "0 0 0")]
        [InlineData("Water_20C", "Auto", true, "Boussinesq", "0 0 -9.81")]
        [InlineData("Water_20C", "Boussinesq", false, "Boussinesq", "0 0 0")]
        [InlineData("Air_20C", "Auto", false, "perfectGas", "0 0 0")]
        public void Generated_Thermophysical_And_Gravity_Match_EquationOfState(
            string fluidPreset, string eosSetting, bool buoyancy, string expectedEos, string expectedGravity)
        {
            string caseDir = Path.Combine(_tempDir, $"eos_{fluidPreset}_{eosSetting}_{buoyancy}");
            var options = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                TurbulenceModel = "kOmegaSST",
                InletVelocity = 1.0f,
                InletDirection = new[] { 1f, 0f, 0f },
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    FluidPreset = fluidPreset,
                    EquationOfState = eosSetting,
                    EnableBuoyancy = buoyancy,
                    InletTemperatureK = 295.15f
                }
            };
            OpenFoamOptions effective = OpenFoamThermalCaseWriter.ResolveEffectiveOptions(options);
            Assert.Equal("buoyantSimpleFoam", effective.Application);

            OpenFoamThermalCaseWriter.WriteConstantDictionaries(caseDir, effective);
            string thermo = File.ReadAllText(Path.Combine(caseDir, "constant", "thermophysicalProperties"));
            string g = File.ReadAllText(Path.Combine(caseDir, "constant", "g"));
            string turb = File.ReadAllText(Path.Combine(caseDir, "constant", "turbulenceProperties"));

            Assert.Contains("type            heRhoThermo;", thermo);
            Assert.Contains("energy          sensibleEnthalpy;", thermo);
            Assert.Contains($"equationOfState {expectedEos};", thermo);
            if (expectedEos == "rhoConst")
                Assert.Contains("rho             998.2;", thermo);
            else if (expectedEos == "Boussinesq")
            {
                Assert.Contains("rho0            998.2;", thermo);
                Assert.Contains("T0              295.1", thermo);
                Assert.Contains("beta            ", thermo);
            }
            Assert.Contains($"value           ({expectedGravity}", g);
            Assert.Contains("Prt             0.85", turb);
        }

        [Fact]
        public void Custom_FluidPreset_Writes_User_Properties_And_Rejects_Invalid_Values()
        {
            string caseDir = Path.Combine(_tempDir, "custom_fluid");
            var options = new OpenFoamOptions
            {
                Density = 800f,
                DynamicViscosity = 0.002f,
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    FluidPreset = "Custom",
                    EquationOfState = "rhoConst",
                    CustomThermalConductivityWmK = 0.25f,
                    CustomSpecificHeatJkgK = 2000f,
                    CustomMolarMassKgKmol = 120f
                }
            };
            FluidThermalProperties fluid = OpenFoamThermalCaseWriter.ResolveFluid(options);
            Assert.Equal(800.0, fluid.DensityKgM3, 6);
            Assert.Equal(16.0, fluid.PrandtlNumber, 4); // 0.002f * 2000f / 0.25f

            OpenFoamThermalCaseWriter.WriteConstantDictionaries(caseDir, options);
            string thermo = File.ReadAllText(Path.Combine(caseDir, "constant", "thermophysicalProperties"));
            Assert.Contains("rho             800;", thermo);
            Assert.Contains("Cp              2000;", thermo);
            Assert.Contains("Pr              16", thermo);
            Assert.Contains("molWeight       120;", thermo);

            var bad = new OpenFoamOptions
            {
                Density = 0f,
                Thermal = new OpenFoamThermalOptions { Enabled = true, FluidPreset = "Custom" }
            };
            Assert.Throws<InvalidOperationException>(() => OpenFoamThermalCaseWriter.ResolveFluid(bad));
        }

        [Theory]
        [InlineData("Isothermal")]
        [InlineData("ConstantHeatFlux")]
        public void Generated_Fields_And_ControlDict_Handle_WallModes_And_MassFlux_BulkTemp(string wallMode)
        {
            string caseDir = Path.Combine(_tempDir, "fields_" + wallMode);
            var options = new OpenFoamOptions
            {
                DomainMode = "Internal3D",
                TurbulenceModel = "kOmegaSST",
                InletVelocity = 1.5f,
                InletDirection = new[] { 1f, 0f, 0f },
                HydraulicDiameter = 0.02f,
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    FluidPreset = "Water_20C",
                    WallThermalMode = wallMode,
                    InletTemperatureK = 293.15f,
                    WallTemperatureK = 353.15f,
                    WallHeatFluxWm2 = 15000f,
                    ReferencePressurePa = 101325f,
                    TurbulentPrandtl = 0.85f,
                    HeatedWallPatches = new[] { "heated_walls" },
                    AdiabaticWallPatches = new[] { "adiabatic_walls" }
                }
            };
            var patches = new[] { "inlet", "outlet", "heated_walls", "adiabatic_walls" };
            OpenFoamOptions effective = OpenFoamThermalCaseWriter.ResolveEffectiveOptions(options);

            OpenFoamThermalCaseWriter.WriteZeroFields(
                caseDir, effective, patches, "inlet", "outlet", Vector3.UnitX, inletAreaM2: 3.14e-4f, nominalInletAreaM2: 0f);
            OpenFoamThermalCaseWriter.WriteFvSchemes(caseDir, effective);
            OpenFoamThermalCaseWriter.WriteFvSolution(caseDir, effective);

            var sb = new StringBuilder();
            sb.AppendLine("functions {");
            OpenFoamThermalCaseWriter.AppendControlDictFunctions(sb, effective, patches, "inlet", "outlet", new[] { "outlet" });
            sb.AppendLine("}");
            string controlDict = sb.ToString();

            string tField = File.ReadAllText(Path.Combine(caseDir, "0", "T"));
            string prgh = File.ReadAllText(Path.Combine(caseDir, "0", "p_rgh"));
            string alphat = File.ReadAllText(Path.Combine(caseDir, "0", "alphat"));

            // p_rgh in Pa with fixedFluxPressure on walls and fixedValue on outlet.
            Assert.Contains("internalField   uniform 101325;", prgh);
            Assert.Contains("type            fixedFluxPressure;", prgh);
            Assert.Contains("type            fixedValue;", prgh);

            // alphat uses compressible::alphatJayatillekeWallFunction with Prt = 0.85.
            Assert.Contains(OpenFoamThermalCaseWriter.AlphatWallFunction, alphat);
            Assert.Contains("Prt             0.85", alphat);

            // T boundary conditions.
            Assert.Contains("type            zeroGradient;", tField);
            if (wallMode == "Isothermal")
            {
                Assert.Matches(@"value\s+uniform\s+353\.149\d*|value\s+uniform\s+353\.15", tField);
                Assert.DoesNotContain("externalWallHeatFluxTemperature", tField);
            }
            else
            {
                Assert.Contains("type            externalWallHeatFluxTemperature;", tField);
                Assert.Contains("mode            flux;", tField);
                Assert.Contains("q               uniform 15000;", tField);
                Assert.Contains("kappaMethod     fluidThermo;", tField);
                Assert.Contains("wallMaxTemp", controlDict);
                Assert.Contains("wallTemp_heated_walls", controlDict);
            }

            // Mixed-cup (mass-flux weighted) bulk temperatures must use weightField phi, never areaAverage.
            int inIdx = controlDict.IndexOf("inletBulkTemp", StringComparison.Ordinal);
            int outIdx = controlDict.IndexOf("outletBulkTemp", StringComparison.Ordinal);
            int mIdx = controlDict.IndexOf("massFlowInlet", StringComparison.Ordinal);
            Assert.True(inIdx >= 0 && outIdx > inIdx && mIdx > outIdx);
            string inBlock = controlDict.Substring(inIdx, outIdx - inIdx);
            string outBlock = controlDict.Substring(outIdx, mIdx - outIdx);
            Assert.Contains("operation       weightedAverage;", inBlock);
            Assert.Contains("weightField     phi;", inBlock);
            Assert.Contains("operation       weightedAverage;", outBlock);
            Assert.Contains("weightField     phi;", outBlock);
            Assert.Contains("wallHeatFlux", controlDict);
        }

        // ------------------------------------------------------------------ Post-processor

        [Theory]
        [InlineData(0.0, 293.15, 293.15, 353.15, 353.15)]   // zero heat transfer
        [InlineData(-5.0, 293.15, 292.0, 353.15, 353.15)]   // wrong-sign heat transfer vs hot wall
        [InlineData(100.0, 293.15, 300.0, 293.15, 293.15)]  // zero wall-to-inlet DeltaT
        [InlineData(double.NaN, 293.15, 300.0, 353.15, 353.15)]
        public void PostProcessor_Guards_NonPositive_Heat_Or_DeltaT_Without_Inf_Or_NaN(
            double qFluidW, double tInK, double tOutK, double wallRefK, double wallPeakK)
        {
            OpenFoamThermalPostProcessor.ThermalDerived d = OpenFoamThermalPostProcessor.ComputeDerived(
                qFluidW, tInK, tOutK, wallRefK, wallPeakK,
                heatedAreaM2: 0.01, lengthM: 0.02, ThermalMaterials.Water20C,
                massFlowKgS: 0.1, inletAreaM2: 3.14e-4, pressureDropPa: 50.0,
                referenceNusselt: 50.0, referenceFrictionFactor: 0.02);

            Assert.Null(d.HtcWm2K);
            Assert.Null(d.Nusselt);
            Assert.Null(d.ResistanceKW);
            Assert.Null(d.Stanton);
            Assert.Null(d.ColburnJ);
            Assert.Null(d.Pec);
        }

        [Fact]
        public void PostProcessor_Evaluates_Dat_Files_EnergyBalance_And_PEC()
        {
            string caseDir = Path.Combine(_tempDir, "post_case");
            Directory.CreateDirectory(caseDir);
            FluidThermalProperties water = ThermalMaterials.Water20C;
            double m = 0.01, tIn = 293.15, tOut = 298.15;
            double qFluid = m * water.SpecificHeatJkgK * (tOut - tIn); // ~209.1 W
            double qWall = qFluid * 1.01; // 0.99% error

            var meta = new ThermalCaseMetadata(
                water, "rhoConst", "Isothermal", 333.15, 0.0, tIn, 0.02, 3.14e-4,
                new[] { "heated_walls" }, Array.Empty<string>());
            OpenFoamThermalCaseWriter.WriteMetadata(caseDir, meta);

            void WriteDat(string fn, string file, string header, string[] lines)
            {
                string dir = Path.Combine(caseDir, "postProcessing", fn, "0");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, file), new[] { header }.Concat(lines));
            }

            WriteDat("inletBulkTemp", "surfaceFieldValue.dat", "# Time\tweightedAverage(inlet) of T",
                new[] { $"100\t{tIn:G9}", $"101\t{tIn:G9}" });
            WriteDat("outletBulkTemp", "surfaceFieldValue.dat", "# Time\tweightedAverage(outlet) of T",
                new[] { $"100\t{tOut:G9}", $"101\t{tOut:G9}" });
            WriteDat("massFlowInlet", "surfaceFieldValue.dat", "# Time\tsum(inlet) of phi",
                new[] { $"100\t{-m:G9}", $"101\t{-m:G9}" });
            WriteDat("heatedWallTemp", "surfaceFieldValue.dat", "# Time\tArea\tareaAverage(heated_walls) of T",
                new[] { "100\t0.02\t333.15", "101\t0.02\t333.15" });
            WriteDat("wallHeatFlux", "wallHeatFlux.dat", "# Time\tpatch\tmin\tmax\tintegral",
                new[] { $"100\theated_walls\t1000\t2000\t{qWall:G9}", $"101\theated_walls\t1000\t2000\t{qWall:G9}" });

            var options = new OpenFoamOptions
            {
                TrailingWindowIterations = 2,
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    FluidPreset = "Water_20C",
                    ReferenceNusselt = 40f,
                    ReferenceFrictionFactor = 0.03f
                }
            };
            var metrics = new Dictionary<string, float> { ["PressureDrop"] = 25f };
            var series = new Dictionary<string, IReadOnlyList<float>>();
            bool hasNonFinite = false;

            OpenFoamThermalPostProcessor.Evaluate(caseDir, options, metrics, series, ref hasNonFinite);

            Assert.False(hasNonFinite);
            Assert.InRange(metrics[OpenFoamThermalPostProcessor.HeatTransferKey], (float)(qFluid * 0.999), (float)(qFluid * 1.001));
            Assert.InRange(metrics[OpenFoamThermalPostProcessor.EnergyBalanceErrorKey], 0.9f, 1.1f);
            Assert.True(metrics[OpenFoamThermalPostProcessor.HtcKey] > 0f && float.IsFinite(metrics[OpenFoamThermalPostProcessor.HtcKey]));
            Assert.True(metrics[OpenFoamThermalPostProcessor.NusseltKey] > 0f && float.IsFinite(metrics[OpenFoamThermalPostProcessor.NusseltKey]));
            Assert.True(metrics[OpenFoamThermalPostProcessor.ColburnKey] > 0f && float.IsFinite(metrics[OpenFoamThermalPostProcessor.ColburnKey]));
            Assert.True(metrics[OpenFoamThermalPostProcessor.PecKey] > 0f && float.IsFinite(metrics[OpenFoamThermalPostProcessor.PecKey]));
        }

        // ------------------------------------------------------------------ Energy balance gate

        [Theory]
        [InlineData("Fail", 1.5f, 2.0f, true, true)]
        [InlineData("Fail", 2.5f, 2.0f, false, false)]
        [InlineData("Warn", 5.0f, 10.0f, true, true)]
        [InlineData("Warn", 12.0f, 10.0f, true, false)]
        [InlineData("Off", 25.0f, 2.0f, true, false)]
        public void ConvergenceJudge_Enforces_TwoSided_EnergyBalance_Gate(
            string gate, float errorPct, float limitPct, bool expectedOk, bool expectedWithinLimit)
        {
            var options = new OpenFoamOptions
            {
                ResidualTarget = 1e-4f,
                TrailingWindowIterations = 5,
                MaxMassBalanceErrorPercent = 1.0f,
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    EnergyBalanceGate = gate,
                    MaxEnergyBalanceErrorPercent = limitPct
                }
            };
            var metrics = new Dictionary<string, float>
            {
                ["PressureDrop"] = 100f,
                [OpenFoamThermalPostProcessor.HeatTransferKey] = 200f,
                [OpenFoamThermalPostProcessor.EnergyBalanceErrorKey] = errorPct
            };
            var series = new Dictionary<string, IReadOnlyList<float>>
            {
                ["PressureDrop"] = Enumerable.Repeat(100f, 10).ToArray(),
                [OpenFoamThermalPostProcessor.HeatTransferKey] = Enumerable.Repeat(200f, 10).ToArray()
            };
            var post = new OpenFoamPostProcessResult(
                metrics, series, 30f, 35f, 40f,
                MassBalanceErrorPercent: 0.05f, FlowImbalancePercent: 0.05f, InletSpeedMs: 1.0f, HasNonFiniteValues: false);
            string log =
                "Time = 500\n"
                + "smoothSolver:  Solving for Ux, Initial residual = 1e-5, Final residual = 1e-6, No Iterations 1\n"
                + "smoothSolver:  Solving for h, Initial residual = 1e-5, Final residual = 1e-6, No Iterations 1\n"
                + "GAMG:  Solving for p_rgh, Initial residual = 1e-5, Final residual = 1e-6, No Iterations 1\n";

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge(log, post, options);

            Assert.Equal(expectedOk, verdict.EnergyBalanceOk);
            Assert.Equal(expectedWithinLimit, verdict.EnergyBalanceWithinLimit);
            Assert.Equal(expectedOk, verdict.Converged);
            Assert.Equal(errorPct, verdict.EnergyBalanceErrorPercent!.Value, 3);
        }

        [Fact]
        public void ConvergenceJudge_Fails_When_EnergyBalance_Is_Missing_In_Fail_Mode()
        {
            var options = new OpenFoamOptions
            {
                ResidualTarget = 1e-4f,
                TrailingWindowIterations = 5,
                Thermal = new OpenFoamThermalOptions
                {
                    Enabled = true,
                    EnergyBalanceGate = "Fail",
                    MaxEnergyBalanceErrorPercent = 2.0f
                }
            };
            var post = new OpenFoamPostProcessResult(
                new Dictionary<string, float> { ["PressureDrop"] = 100f },
                new Dictionary<string, IReadOnlyList<float>> { ["PressureDrop"] = Enumerable.Repeat(100f, 10).ToArray() },
                null, null, null, 0.05f, 0.05f, 1.0f, false);
            string log = "Time = 100\nsmoothSolver:  Solving for Ux, Initial residual = 1e-5, Final residual = 1e-6, No Iterations 1\n";

            OpenFoamConvergenceVerdict verdict = OpenFoamConvergenceJudge.Judge(log, post, options);

            Assert.False(verdict.EnergyBalanceOk);
            Assert.False(verdict.EnergyBalanceWithinLimit);
            Assert.False(verdict.Converged);
            Assert.Contains("unavailable", verdict.Summary, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Thermal_Presets_Have_Expected_EnergyBalance_Gates_And_Prt()
        {
            foreach (string tier in new[] { "FastAndDirty", "Medium", "StandardFine" })
            {
                PresetDefinition preset = SimulationPresets.Resolve($"Thermal:Convection:{tier}")!;
                OpenFoamOptions opts = JsonConfigLoader.LoadWithPresetCore(
                    new OpenFoamOptions(), preset.Name, preset.GetSolverOverrides("solvers/openfoam.json"), printOrigins: false).Value;

                Assert.NotNull(opts.Thermal);
                Assert.True(opts.Thermal!.Enabled);
                Assert.Equal(0.85f, opts.Thermal.TurbulentPrandtl, 4);
                if (tier == "FastAndDirty")
                {
                    Assert.Equal("Warn", opts.Thermal.EnergyBalanceGate);
                    Assert.Equal(10.0f, opts.Thermal.MaxEnergyBalanceErrorPercent, 4);
                }
                else
                {
                    Assert.Equal("Fail", opts.Thermal.EnergyBalanceGate);
                    Assert.Equal(2.0f, opts.Thermal.MaxEnergyBalanceErrorPercent, 4);
                }
            }
        }
    }
}
