using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluidForge.Solvers.Common;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;
using Xunit;

namespace FluidForge.Tests
{
    public sealed class ThermalMaterialsAndRecoveryTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ff_recovery_" + Guid.NewGuid().ToString("N"));

        public ThermalMaterialsAndRecoveryTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { /* best effort */ }
        }

        [Fact]
        public void Air5C_And_PA12_Are_Registered_With_Expected_Values()
        {
            FluidThermalProperties air = ThermalMaterials.GetFluid("Air_5C");
            Assert.Same(ThermalMaterials.Air5C, air);
            Assert.InRange(air.PrandtlNumber, 0.69, 0.74);

            SolidThermalProperties pa12 = ThermalMaterials.GetSolid("PA12");
            Assert.Equal(930.0, pa12.DensityKgM3);
        }

        private static OpenFoamOptions Options(params string[] fluids)
            => new()
            {
                Cht = new OpenFoamChtOptions
                {
                    Enabled = true,
                    Regions = fluids.Select(n => new ChtRegionSpec { Name = n, Kind = "Fluid", MaterialPreset = "Air_20C" }).ToList()
                }
            };

        private void Dat(string region, string func, string file, string value)
        {
            string d = Path.Combine(_dir, "postProcessing", region, func, "0");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, file), "# Time value\n100 " + value + "\n");
        }

        private void Stream(string region, double tIn, double tOut, double m, double pIn = 10, double pOut = 4)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            Dat(region, $"cht_{region}_inletBulkT", "surfaceFieldValue.dat", tIn.ToString(inv));
            Dat(region, $"cht_{region}_outletBulkT", "surfaceFieldValue.dat", tOut.ToString(inv));
            Dat(region, $"cht_{region}_massFlowIn", "surfaceFieldValue.dat", (-m).ToString(inv));
            Dat(region, OpenFoamChtCaseWriter.PressureInletFunction(region), "surfaceFieldValue.dat", pIn.ToString(inv));
            Dat(region, OpenFoamChtCaseWriter.PressureOutletFunction(region), "surfaceFieldValue.dat", pOut.ToString(inv));
        }

        private Dictionary<string, float> Run(OpenFoamOptions options)
        {
            var metrics = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            bool nonFinite = false;
            OpenFoamChtPostProcessor.Evaluate(_dir, options, metrics, ref nonFinite);
            Assert.False(nonFinite);
            return metrics;
        }

        [Fact]
        public void HeatRecovery_TwoFluids_And_PressureDrop_Metrics()
        {
            Stream("regionA", 293.15, 273.15, 0.01, 10, 4);   // dp 6
            Stream("regionB", 268.15, 288.15, 0.01, 9, 2);    // dp 7
            var m = Run(Options("regionA", "regionB"));

            Assert.Equal(0.80, m[OpenFoamChtPostProcessor.HeatRecoveryKey], 1e-4);
            Assert.Equal(0.80, m[OpenFoamChtPostProcessor.HeatRecoveryHotKey], 1e-4);
            Assert.Equal(6.0, m["Cht_regionA_PressureDrop"], 1e-4);
            Assert.Equal(7.0, m["Cht_regionB_PressureDrop"], 1e-4);
            Assert.Equal(7.0, m[OpenFoamChtPostProcessor.PressureDropKey], 1e-4);
        }

        [Fact]
        public void HeatRecovery_Weights_ColdSubstreams_By_MassFlow()
        {
            Stream("hot", 300.0, 290.0, 0.03);
            Stream("cold1", 280.0, 290.0, 0.01);
            Stream("cold2", 270.0, 290.0, 0.03);
            var m = Run(Options("hot", "cold1", "cold2"));

            // cold in = (0.01*280 + 0.03*270)/0.04 = 272.5; out = 290; hot in 300 out 290
            Assert.Equal((290.0 - 272.5) / (300.0 - 272.5), m[OpenFoamChtPostProcessor.HeatRecoveryKey], 1e-4);
            Assert.Equal(10.0 / (300.0 - 272.5), m[OpenFoamChtPostProcessor.HeatRecoveryHotKey], 1e-4);
        }

        [Fact]
        public void HeatRecovery_Not_Set_For_Equal_Inlet_Temperatures()
        {
            Stream("a", 293.15, 295.0, 0.01);
            Stream("b", 293.15, 291.0, 0.01);
            var m = Run(Options("a", "b"));
            Assert.DoesNotContain(OpenFoamChtPostProcessor.HeatRecoveryKey, m.Keys);
            Assert.DoesNotContain(OpenFoamChtPostProcessor.HeatRecoveryHotKey, m.Keys);
        }

        [Fact]
        public void HeatRecovery_Not_Set_For_Single_Fluid()
        {
            Stream("a", 293.15, 295.0, 0.01);
            var m = Run(Options("a"));
            Assert.DoesNotContain(OpenFoamChtPostProcessor.HeatRecoveryKey, m.Keys);
        }
    }
}
