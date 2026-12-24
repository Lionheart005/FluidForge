using System.Collections.Generic;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.OpenFoam.Thermal;
using Xunit;

namespace FluidForge.Tests
{
    public class OpenFoamChtLaminarPresetTests
    {
        [Theory]
        [InlineData("FastAndDirty", false)]
        [InlineData("Medium", false)]
        [InlineData("StandardFine", true)]
        public void Laminar_Cht_Presets_Resolve_With_Laminar_Cht_Settings(string accuracy, bool production)
        {
            string name = $"Thermal:CHTLaminar:{accuracy}";
            PresetDefinition preset = SimulationPresets.Resolve(name)!;
            Assert.NotNull(preset);
            Assert.Equal(name, preset.Name);

            JsonObject of = preset.GetSolverOverrides("solvers/openfoam.json")!;
            Assert.Equal("laminar", of["TurbulenceModel"]!.GetValue<string>());
            Assert.Equal("chtMultiRegionSimpleFoam", of["Application"]!.GetValue<string>());
            Assert.True(of["Cht"]!["Enabled"]!.GetValue<bool>());
            Assert.Equal("Fail", of["Cht"]!["CoupledEnergyBalanceGate"]!.GetValue<string>());
            Assert.False(of["AddLayers"]!.GetValue<bool>());
            Assert.Equal("Cht_HeatRecovery", of["ResultMetrics"]!["HeatRecovery"]!.GetValue<string>());

            Assert.Equal(production, SimulationPresets.IsProduction(name));
        }

        private static OpenFoamOptions Options(string turbulenceModel) => new() { TurbulenceModel = turbulenceModel };

        private static Dictionary<string, float> MaxRe(float re) => new() { [OpenFoamChtPostProcessor.MaxReynoldsKey] = re };

        [Fact]
        public void IsLaminarRegimeExceeded_Uses_The_Re_2000_Limit_Only_For_Laminar()
        {
            Assert.False(OpenFoamChtPostProcessor.IsLaminarRegimeExceeded(Options("laminar"), MaxRe(800f)));
            Assert.True(OpenFoamChtPostProcessor.IsLaminarRegimeExceeded(Options("laminar"), MaxRe(2500f)));
            Assert.False(OpenFoamChtPostProcessor.IsLaminarRegimeExceeded(Options("kOmegaSST"), MaxRe(2500f)));
        }

        [Fact]
        public void EstimateRegionReynolds_Needs_Velocity_And_Hydraulic_Diameter()
        {
            var options = Options("laminar");
            var region = new ChtRegionSpec { Name = "hot", Kind = "Fluid", MaterialPreset = "Water_20C", InletVelocityMs = 0.1f, HydraulicDiameterM = 0.004f };
            double? re = OpenFoamChtPostProcessor.EstimateRegionReynolds(region, options);
            Assert.NotNull(re);
            Assert.InRange(re!.Value, 350.0, 450.0); // 998 * 0.1 * 0.004 / 1.002e-3 ≈ 398

            region.InletVelocityMs = 0f;
            Assert.Null(OpenFoamChtPostProcessor.EstimateRegionReynolds(region, options));
            region.InletVelocityMs = 0.1f;
            region.HydraulicDiameterM = 0f;
            Assert.Null(OpenFoamChtPostProcessor.EstimateRegionReynolds(region, options)); // no default D_h guessed
        }

        private static (Dictionary<string, float> Metrics, bool HasNonFinite) EvaluateFlowRateRegion(float areaM2)
        {
            var options = Options("laminar");
            options.Cht = new OpenFoamChtOptions { Enabled = true };
            options.Cht.Regions.Add(new ChtRegionSpec
            {
                Name = "hot", Kind = "Fluid", MaterialPreset = "Water_20C",
                VolumetricFlowRate = 1e-5f, ReynoldsReferenceAreaM2 = areaM2, HydraulicDiameterM = 0.004f
            });
            var metrics = new Dictionary<string, float>();
            bool hasNonFinite = false;
            OpenFoamChtPostProcessor.EvaluateReynoldsEstimates(options, metrics, ref hasNonFinite);
            return (metrics, hasNonFinite);
        }

        [Fact]
        public void EstimateRegionReynolds_Uses_VolumetricFlowRate_Over_Reference_Area()
        {
            var options = Options("laminar");
            // Q = 1e-5 m³/s, A_ref = 1e-4 m² → u = 0.1 m/s → Re ≈ 998 * 0.1 * 0.004 / 1.002e-3 ≈ 398
            var region = new ChtRegionSpec
            {
                Name = "hot", Kind = "Fluid", MaterialPreset = "Water_20C",
                VolumetricFlowRate = 1e-5f, ReynoldsReferenceAreaM2 = 1e-4f, HydraulicDiameterM = 0.004f
            };
            double? re = OpenFoamChtPostProcessor.EstimateRegionReynolds(region, options);
            Assert.NotNull(re);
            Assert.InRange(re!.Value, 350.0, 450.0);
            Assert.Equal(1e-4f, region.Clone().ReynoldsReferenceAreaM2);

            var (laminar, nf1) = EvaluateFlowRateRegion(1e-4f);
            Assert.False(nf1);
            Assert.False(laminar.ContainsKey(OpenFoamChtPostProcessor.ReynoldsUnknownKey));
            Assert.False(laminar.ContainsKey(OpenFoamChtPostProcessor.LaminarRegimeExceededKey));
            Assert.InRange(laminar[OpenFoamChtPostProcessor.MaxReynoldsKey], 350f, 450f);

            // Without A_ref the estimate stays honestly unknown.
            region.ReynoldsReferenceAreaM2 = 0f;
            Assert.Null(OpenFoamChtPostProcessor.EstimateRegionReynolds(region, options));
            var (unknown, nf2) = EvaluateFlowRateRegion(0f);
            Assert.False(nf2);
            Assert.Equal(1f, unknown[OpenFoamChtPostProcessor.ReynoldsUnknownKey]);
            Assert.False(unknown.ContainsKey(OpenFoamChtPostProcessor.MaxReynoldsKey));

            // Small A_ref → u = 10 m/s → Re ≈ 39800 > 2000 → laminar regime exceeded.
            var (exceeded, nf3) = EvaluateFlowRateRegion(1e-6f);
            Assert.False(nf3);
            Assert.True(exceeded[OpenFoamChtPostProcessor.MaxReynoldsKey] > 2000f);
            Assert.Equal(1f, exceeded[OpenFoamChtPostProcessor.LaminarRegimeExceededKey]);
            Assert.False(exceeded.ContainsKey(OpenFoamChtPostProcessor.ReynoldsUnknownKey));
        }

        [Fact]
        public void Laminar_Run_Without_Velocity_Or_Hydraulic_Diameter_Is_Reynolds_Unknown_And_Exploration()
        {
            var options = Options("laminar");
            options.Cht = new OpenFoamChtOptions { Enabled = true };
            options.Cht.Regions.Add(new ChtRegionSpec { Name = "air", Kind = "Fluid", MaterialPreset = "Water_20C" });

            var metrics = new Dictionary<string, float>();
            bool hasNonFinite = false;
            OpenFoamChtPostProcessor.EvaluateReynoldsEstimates(options, metrics, ref hasNonFinite);

            Assert.False(hasNonFinite);
            Assert.Equal(1f, metrics[OpenFoamChtPostProcessor.ReynoldsUnknownKey]);
            Assert.False(metrics.ContainsKey(OpenFoamChtPostProcessor.MaxReynoldsKey));

            var grade = ResultGrading.ForResult(new ResultGradeReport(ResultGrading.Final, new List<string>()), metrics, true, true);
            Assert.False(grade.IsFinal);
            Assert.Equal(ResultGrading.Exploration, grade.Grade);

            // A turbulent region without Re estimate is not flagged.
            var turbulent = Options("kOmegaSST");
            turbulent.Cht = new OpenFoamChtOptions { Enabled = true };
            turbulent.Cht.Regions.Add(new ChtRegionSpec { Name = "air", Kind = "Fluid" });
            var tMetrics = new Dictionary<string, float>();
            OpenFoamChtPostProcessor.EvaluateReynoldsEstimates(turbulent, tMetrics, ref hasNonFinite);
            Assert.False(tMetrics.ContainsKey(OpenFoamChtPostProcessor.ReynoldsUnknownKey));
        }

        [Fact]
        public void Laminar_Regime_Flag_Downgrades_The_Result_To_Exploration()
        {
            var config = new ResultGradeReport(ResultGrading.Final, new List<string>());
            var ok = ResultGrading.ForResult(config, new Dictionary<string, float> { ["Cht_MaxRe_Est"] = 800f }, true, true);
            var exceeded = ResultGrading.ForResult(config,
                new Dictionary<string, float> { [OpenFoamChtPostProcessor.LaminarRegimeExceededKey] = 1f }, true, true);
            Assert.True(ok.IsFinal);
            Assert.False(exceeded.IsFinal);
        }
    }
}
