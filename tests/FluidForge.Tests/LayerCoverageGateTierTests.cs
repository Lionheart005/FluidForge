using System.Globalization;
using System.Text.Json;
using Xunit;

using FluidForge.Core;
using FluidForge.Solvers.OpenFoam;

namespace FluidForge.Tests
{
    /// <summary>
    /// E6 (2026-12-18): at <c>FastAndDirty</c> the 85 % layer coverage gate only warns, at <c>Medium</c> and
    /// <c>StandardFine</c> it still fails the mesh stage; the hard minimum <c>MinLayerCoveragePercent</c> applies at every
    /// tier. Two-sided, with the options each preset actually produces (docs/physics-presets.md §2.4).
    /// </summary>
    public class LayerCoverageGateTierTests
    {
        private const string CheckMeshOk = "    cells:            120000\nMesh OK.\n";

        private static string SnappyLog(float coverage) => $@"
patch faces        layers        overall thickness
              target   mesh     [m]       [%]
----- -----    -----    ----     ---       ---
wall 3075     21       12.4     0.0021    {coverage.ToString("0.0", CultureInfo.InvariantCulture)}
";

        /// <summary>OpenFOAM options as the preset sets them (code defaults for every key the preset leaves out).</summary>
        private static OpenFoamOptions FromPreset(string preset)
        {
            PresetDefinition definition = SimulationPresets.Resolve(preset)!;
            var options = JsonSerializer.Deserialize<OpenFoamOptions>(
                definition.SolverOverrides["solvers/openfoam.json"].ToJsonString(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            options.AddLayers = true;
            return options;
        }

        private static OpenFoamMeshGateResult Gate(string preset, float coverage)
            => OpenFoamMeshQualityParser.EvaluateGates(
                OpenFoamMeshQualityParser.Parse(CheckMeshOk, SnappyLog(coverage), "wall"), FromPreset(preset));

        [Theory]
        [InlineData("Internal3D:Turbulent:FastAndDirty")]
        [InlineData("External3D:Turbulent:FastAndDirty")]
        public void FastAndDirty_Accepts_Partial_Layer_Coverage_With_A_Warning(string preset)
        {
            OpenFoamMeshGateResult result = Gate(preset, 53f); // _TemplateInternal3D at FastAndDirty

            Assert.True(result.Passed, string.Join("; ", result.Violations));
            Assert.Contains(result.Warnings!, w => w.Contains("53.0%"));
        }

        [Theory]
        [InlineData("Internal3D:Turbulent:Medium")]
        [InlineData("Internal3D:Turbulent:StandardFine")]
        [InlineData("External3D:Turbulent:Medium")]
        [InlineData("External3D:Turbulent:StandardFine")]
        public void Medium_And_StandardFine_Still_Fail_Below_85_Percent(string preset)
        {
            OpenFoamMeshGateResult result = Gate(preset, 53f);

            Assert.False(result.Passed);
            Assert.Contains(OpenFoamMeshQualityParser.LayerCoverageReasonCode, result.ReasonCodes!);
        }

        [Theory]
        [InlineData("Internal3D:Turbulent:FastAndDirty")]
        [InlineData("External3D:Turbulent:FastAndDirty")]
        public void FastAndDirty_Keeps_The_Hard_Minimum(string preset)
        {
            OpenFoamMeshGateResult result = Gate(preset, 30f); // layers largely collapsed

            Assert.False(result.Passed);
            Assert.Contains(OpenFoamMeshQualityParser.LayerCoverageReasonCode, result.ReasonCodes!);
        }
    }
}
