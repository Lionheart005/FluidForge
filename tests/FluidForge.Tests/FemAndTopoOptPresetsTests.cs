using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Core.Specification;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Fem.Topology;
using FluidForge.Solvers.Fem.Verification;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// WP 7.5-FEM.3C: generalized structural FEM presets (<c>Fem:Structural:*</c>, former <c>Fem:StaticLinear:*</c> as
    /// aliases with identical fingerprints) and the native grower accuracy presets (<c>TopoOpt:*</c>).
    /// </summary>
    public class FemAndTopoOptPresetsTests : TempDirectoryTest
    {
        private static readonly string[] Tiers = { "FastAndDirty", "Medium", "StandardFine" };

        private ProjectContext Load(string preset)
        {
            string project = Path.Combine(Root, "p_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "simulation.json"), "{ \"MaxIterations\": 3, \"Preset\": \"" + preset + "\" }");
            var simulation = JsonConfigLoader.LoadForProject(SimulationConfig.CreateDefault(), "simulation.json", project);
            var context = new ProjectContext("Test", project, null, simulation.Value, new ProjectConfig
            {
                BaseParameters = new Dictionary<string, float> { ["L"] = 100f }
            });
            context.Record("simulation.json", simulation);
            return context;
        }

        [Fact]
        public void Structural_Presets_Are_Canonical_Without_Hardware_Limits()
        {
            foreach (string tier in Tiers)
            {
                PresetDefinition preset = SimulationPresets.Resolve($"Fem:Structural:{tier}")!;
                Assert.Equal($"Fem:Structural:{tier}", preset.Name);
                Assert.Equal("Structural", preset.FlowRegime);
                Assert.Equal($"Fem:StaticLinear:{tier}", preset.FormerName);
                Assert.Equal($"Fem:StaticLinear:{tier}", preset.FingerprintName);
                Assert.False(preset.IsStepPreset);
                Assert.Null(preset.GetSolverOverrides("solvers/fem.json")!["MaxElements"]);
                Assert.False(preset.SimulationOverrides.ContainsKey("MaxElements"));

                // Former names resolve to the same instance; so does the old tier spelling.
                Assert.Same(preset, SimulationPresets.Resolve($"Fem:StaticLinear:{tier}"));
                Assert.Same(preset, SimulationPresets.Resolve($"fem:staticlinear:{tier.ToLowerInvariant()}"));
                Assert.Equal($"Fem:Structural:{tier}", SimulationPresets.CanonicalName($"Fem:StaticLinear:{tier}"));
            }
            Assert.Same(SimulationPresets.Resolve("Fem:Structural:StandardFine"), SimulationPresets.Resolve("Fem"));
            Assert.Same(SimulationPresets.Resolve("Fem:Structural:Medium"), SimulationPresets.Resolve("Fem:StaticLinear:Standard"));
            Assert.Same(SimulationPresets.Resolve("Fem:Structural:FastAndDirty"), SimulationPresets.Resolve("Fem:StaticLinear:FastConcept"));
            Assert.Same(SimulationPresets.Resolve("Fem:Structural:StandardFine"), SimulationPresets.Resolve("Fem:StaticLinear:VerificationFine"));
            Assert.True(SimulationPresets.IsProduction("Fem:StaticLinear:StandardFine"));
            Assert.False(SimulationPresets.IsProduction("Fem:StaticLinear:Medium"));
        }

        [Fact]
        public void Former_Fem_Names_Print_A_Single_Notice()
        {
            TextWriter original = Console.Out;
            var buffer = new StringWriter();
            try
            {
                Console.SetOut(buffer);
                SimulationPresets.Resolve("Fem:StaticLinear:FastAndDirty");
                SimulationPresets.Resolve("Fem:StaticLinear:FastAndDirty");
                SimulationPresets.Resolve("TopoOpt:Medium"); // documented short form: no notice
            }
            finally
            {
                Console.SetOut(original);
            }
            string output = buffer.ToString();
            Assert.InRange(output.Split("is now called 'Fem:Structural:FastAndDirty'").Length - 1, 0, 1);
            Assert.DoesNotContain("TopoOpt:Native:Medium", output);
        }

        [Theory]
        [InlineData("FastAndDirty")]
        [InlineData("Medium")]
        [InlineData("StandardFine")]
        public void Old_And_New_Fem_Names_Hash_Identically(string tier)
        {
            ProjectContext oldCtx = Load($"Fem:StaticLinear:{tier}");
            ProjectContext newCtx = Load($"Fem:Structural:{tier}");

            Assert.Equal(ConfigFingerprint.Sections(oldCtx), ConfigFingerprint.Sections(newCtx));
            Assert.Equal(ConfigFingerprint.LegacySections(oldCtx), ConfigFingerprint.LegacySections(newCtx));
            Assert.Equal(ConfigFingerprint.SimulationHashWithoutMaxIterations(oldCtx), ConfigFingerprint.SimulationHashWithoutMaxIterations(newCtx));
            Assert.Equal(MeshCalibration.ComputeFingerprint(oldCtx), MeshCalibration.ComputeFingerprint(newCtx));
            Assert.Equal(SimulationPresets.FingerprintName($"Fem:StaticLinear:{tier}"), SimulationPresets.FingerprintName($"Fem:Structural:{tier}"));
            Assert.Equal(FluidForge.Cli.FineReference.ResolvePresetName($"Fem:StaticLinear:{tier}"), FluidForge.Cli.FineReference.ResolvePresetName($"Fem:Structural:{tier}"));
            Assert.Equal("Fem:Structural:StandardFine", FluidForge.Cli.FineReference.ResolvePresetName($"Fem:StaticLinear:{tier}"));
            Assert.Equal(PresetAccuracy.DocumentedRelativeAccuracy($"Fem:StaticLinear:{tier}"), PresetAccuracy.DocumentedRelativeAccuracy($"Fem:Structural:{tier}"));
            Assert.Equal(FemBenchmarkSuite.ToleranceFor($"Fem:StaticLinear:{tier}"), FemBenchmarkSuite.ToleranceFor($"Fem:Structural:{tier}"));
        }

        [Fact]
        public void FingerprintName_Leaves_Every_Other_Preset_Unchanged()
        {
            Assert.Equal("Fem", SimulationPresets.FingerprintName("Fem"));
            Assert.Equal("Internal3D:Turbulent:StandardFine", SimulationPresets.FingerprintName("Internal3D:Turbulent:StandardFine"));
            Assert.Equal("Custom", SimulationPresets.FingerprintName("Custom"));
            Assert.Null(SimulationPresets.FingerprintName(null));
            foreach (PresetDefinition p in SimulationPresets.All.Where(p => p.FormerName == null))
                Assert.Equal(p.Name, p.FingerprintName);
        }

        [Fact]
        public void Shorthand_Fem_Documents_2_Percent_Accuracy()
            => Assert.Equal(0.02, PresetAccuracy.DocumentedRelativeAccuracy("Fem"));

        [Theory]
        [InlineData("TopoOpt:FastAndDirty", "TopoOpt:Native:FastAndDirty")]
        [InlineData("TopoOpt:Medium", "TopoOpt:Native:Medium")]
        [InlineData("TopoOpt:StandardFine", "TopoOpt:Native:StandardFine")]
        [InlineData("TopoOpt:Native:Medium", "TopoOpt:Native:Medium")]
        [InlineData("TopoOpt", "TopoOpt:Native:StandardFine")]
        [InlineData("topoopt:fastanddirty", "TopoOpt:Native:FastAndDirty")]
        public void TopoOpt_Names_Resolve(string input, string expected)
        {
            PresetDefinition preset = SimulationPresets.ResolveStepPreset(input)!;
            Assert.Equal(expected, preset.Name);
            Assert.True(preset.IsStepPreset);
        }

        [Fact]
        public void TopoOpt_Presets_Define_Only_Accuracy()
        {
            var allowed = new HashSet<string>(VoxelSimpTopologyOptimizer.PresetOptionKeys, StringComparer.Ordinal);
            foreach (string tier in Tiers)
            {
                PresetDefinition preset = SimulationPresets.Resolve($"TopoOpt:Native:{tier}")!;
                Assert.Equal("TopoOpt", preset.Domain);
                Assert.Equal("Native", preset.FlowRegime);
                Assert.Equal(tier, preset.Accuracy);
                Assert.Empty(preset.SimulationOverrides);
                Assert.Empty(preset.SolverOverrides);
                JsonObject options = preset.StepOptions!;
                Assert.Equal(allowed, options.Select(o => o.Key).ToHashSet(StringComparer.Ordinal));
                Assert.DoesNotContain("MaxRamGb", options.Select(o => o.Key));
                Assert.DoesNotContain("MaxElements", options.Select(o => o.Key));
                Assert.DoesNotContain("MinMemberSizeMm", options.Select(o => o.Key));
                Assert.Equal(tier == "StandardFine", SimulationPresets.IsProduction(preset.Name));
            }

            double Vpm(string t) => SimulationPresets.Resolve($"TopoOpt:{t}")!.StepOptions!["VoxelsPerMinMember"]!.GetValue<double>();
            int Iter(string t) => SimulationPresets.Resolve($"TopoOpt:{t}")!.StepOptions!["MaxIterations"]!.GetValue<int>();
            double Tol(string t) => SimulationPresets.Resolve($"TopoOpt:{t}")!.StepOptions!["SolverTolerance"]!.GetValue<double>();
            Assert.Equal(2.0, Vpm("FastAndDirty"));
            Assert.Equal(3.0, Vpm("Medium"));
            Assert.Equal(3.0, Vpm("StandardFine"));
            Assert.True(Iter("FastAndDirty") < Iter("Medium") && Iter("Medium") < Iter("StandardFine"));
            Assert.True(Tol("StandardFine") < Tol("Medium"));
        }

        [Fact]
        public void TopoOpt_And_Simulation_Presets_Stay_In_Their_Place()
        {
            Assert.Throws<InvalidOperationException>(() => SimulationPresets.ResolveSimulationPreset("TopoOpt:StandardFine"));
            Assert.Throws<InvalidOperationException>(() => SimulationPresets.ResolveStepPreset("Fem:Structural:StandardFine"));
            Assert.Null(SimulationPresets.ResolveStepPreset(null));
            Assert.NotNull(SimulationPresets.ResolveSimulationPreset("Fem:StaticLinear:StandardFine"));
        }

        [Fact]
        public void Grower_Takes_Preset_Values_And_Explicit_Options_Win()
        {
            var step = new WorkflowStepConfig
            {
                Id = "Topo",
                Type = WorkflowStepType.TopologyOptimize,
                Preset = "TopoOpt:FastAndDirty",
                Options = new JsonObject { ["MaxIterations"] = 33, ["LineWidthMm"] = 0.4 }
            };
            JsonObject merged = VoxelSimpTopologyOptimizer.ApplyStepPreset(step)!;
            Assert.Equal(2.0, merged["VoxelsPerMinMember"]!.GetValue<double>());
            Assert.Equal(1e-4, merged["SolverTolerance"]!.GetValue<double>());
            Assert.Equal(33, merged["MaxIterations"]!.GetValue<int>());
            Assert.Equal(0.4, merged["LineWidthMm"]!.GetValue<double>());
            Assert.Equal(33, step.Options!["MaxIterations"]!.GetValue<int>()); // step options untouched

            var viaOptions = new WorkflowStepConfig { Options = new JsonObject { ["Preset"] = "TopoOpt" } };
            JsonObject fine = VoxelSimpTopologyOptimizer.ApplyStepPreset(viaOptions)!;
            Assert.Equal(200, fine["MaxIterations"]!.GetValue<int>());
            Assert.Equal(1e-6, fine["FinalSolverTolerance"]!.GetValue<double>());
            Assert.False(fine.ContainsKey("Preset"));

            var none = new WorkflowStepConfig { Options = new JsonObject { ["MaxIterations"] = 5 } };
            Assert.Same(none.Options, VoxelSimpTopologyOptimizer.ApplyStepPreset(none));

            Assert.Throws<InvalidOperationException>(() => VoxelSimpTopologyOptimizer.ApplyStepPreset(
                new WorkflowStepConfig { Preset = "Fem:Structural:Medium" }));
        }

        [Fact]
        public void VoxelsPerMinMember_Drives_The_Derived_Voxel_Size()
        {
            double[] box = { 100.0, 100.0, 100.0 };
            GrowerDerivedSettings three = GrowerDerivedDefaults.Derive(new GrowerConfig { MinMemberSizeMm = 3.0 }, box);
            GrowerDerivedSettings two = GrowerDerivedDefaults.Derive(new GrowerConfig { MinMemberSizeMm = 3.0, VoxelsPerMinMember = 2.0 }, box);
            Assert.Equal(1.0, three.VoxelSizeMm, 9);
            Assert.Equal(1.5, two.VoxelSizeMm, 9);
            Assert.Equal(GrowerDerivedDefaults.Propose(3.0, null), three.VoxelSizeMm, 9);
        }
    }
}
