using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluidForge.Cli;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.Su2;
using FluidForge.Solvers.OpenFoam;
using Xunit;

namespace FluidForge.Tests
{
    [Collection(ProcessWideStateCollection.Name)]
    public class PresetAndSchemaTests : IDisposable
    {
        /// <summary>
        /// Tier rename 2026-12-18: VerificationFine -> StandardFine, StandardRans/Standard -> Medium, FastConcept -> FastAndDirty.
        /// Old preset names in existing project files and results keep resolving to the renamed presets.
        /// </summary>
        [Theory]
        [InlineData("Internal3D:Turbulent:VerificationFine", "Internal3D:Turbulent:StandardFine")]
        [InlineData("External3D:Turbulent:StandardRans", "External3D:Turbulent:Medium")]
        [InlineData("External2D:Turbulent:FastConcept", "External2D:Turbulent:FastAndDirty")]
        [InlineData("Fem:StaticLinear:VerificationFine", "Fem:Structural:StandardFine")]
        [InlineData("Fem:StaticLinear:Standard", "Fem:Structural:Medium")]
        [InlineData("Fem:StaticLinear:FastConcept", "Fem:Structural:FastAndDirty")]
        [InlineData("Fem:StaticLinear:StandardFine", "Fem:Structural:StandardFine")]
        [InlineData("Fem:StaticLinear:Medium", "Fem:Structural:Medium")]
        [InlineData("Fem:StaticLinear:FastAndDirty", "Fem:Structural:FastAndDirty")]
        [InlineData("External3D:StandardRans", "External3D:Turbulent:Medium")]
        public void Former_Tier_Names_Resolve_To_The_Renamed_Presets(string former, string current)
        {
            PresetDefinition? preset = SimulationPresets.Resolve(former);
            Assert.NotNull(preset);
            Assert.Equal(current, preset!.Name);
            Assert.Equal(SimulationPresets.IsProduction(current), SimulationPresets.IsProduction(former));
            Assert.Equal(SimulationPresets.AccuracyRank(current), SimulationPresets.AccuracyRank(former));
        }

        [Fact]
        public void Accuracy_Tiers_Are_Ordered_Coarse_To_Fine_And_Only_StandardFine_Is_Production()
        {
            Assert.Equal(new[] { "FastAndDirty", "Medium", "StandardFine" }, SimulationPresets.AccuracyTiers);
            Assert.Equal("StandardFine", SimulationPresets.ProductionAccuracy);
            Assert.True(SimulationPresets.IsProduction("Fem"));
            Assert.False(SimulationPresets.IsProduction("Fem:StaticLinear:Medium"));
            Assert.Equal(0, SimulationPresets.AccuracyRank("Fem:StaticLinear:FastConcept"));
            Assert.Equal(2, SimulationPresets.AccuracyRank("Internal3D:Turbulent:VerificationFine"));
            Assert.All(SimulationPresets.All, p => Assert.Contains(p.Accuracy, SimulationPresets.AccuracyTiers));
        }

        private readonly string _tempRoot;

        public PresetAndSchemaTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "preset_schema_tests_" + Guid.NewGuid().ToString("N"));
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
        public void Defaults_And_Internal3D_Presets_Disable_Scaler_And_StlSmoothing()
        {
            SimulationConfig defaults = SimulationConfig.CreateDefault();
            Assert.False(defaults.UseRubberBandScaler);
            Assert.False(defaults.UseStlSmoothing);

            foreach (string accuracy in new[] { "FastAndDirty", "Medium", "StandardFine" })
            {
                PresetDefinition preset = SimulationPresets.Resolve($"Internal3D:Turbulent:{accuracy}")!;
                Assert.False(preset.SimulationOverrides["UseRubberBandScaler"]?.GetValue<bool>());
                Assert.False(preset.SimulationOverrides["UseStlSmoothing"]?.GetValue<bool>());
            }
        }

        [Fact]
        public void Preset_Matrix_Is_Complete_And_Validates_Against_Real_Types()
        {
            Assert.Equal(24, SimulationPresets.All.Count); // 21 simulation presets + 3 TopoOpt:Native:* step presets (WP 7.5-FEM.3C)
            foreach (string accuracy in new[] { "FastAndDirty", "Medium", "StandardFine" })
            {
                Assert.True(SimulationPresets.TryGet($"Thermal:CHTLaminar:{accuracy}", out PresetDefinition? laminar), $"Missing preset Thermal:CHTLaminar:{accuracy}");
                Assert.Equal("CHTLaminar", laminar!.FlowRegime);
                Assert.Equal(accuracy, laminar.Accuracy);
            }

            var expectedDomains = new[] { "External2D", "External3D", "Internal3D" };
            var expectedAccuracies = new[] { "FastAndDirty", "Medium", "StandardFine" };

            foreach (string domain in expectedDomains)
            {
                foreach (string accuracy in expectedAccuracies)
                {
                    string name = $"{domain}:Turbulent:{accuracy}";
                    Assert.True(SimulationPresets.TryGet(name, out PresetDefinition? preset), $"Missing preset {name}");
                    Assert.NotNull(preset);
                    Assert.Equal(domain, preset!.Domain);
                    Assert.Equal("Turbulent", preset.FlowRegime);
                    Assert.Equal(accuracy, preset.Accuracy);
                    Assert.False(preset.IsPlaceholder);

                    // Validate SimulationOverrides against SimulationConfig
                    ConfigSchema.Validate(typeof(SimulationConfig), preset.SimulationOverrides, $"preset:{preset.Name}");

                    // Presets in Auto calibration mode must NOT set MeshRefinementFactor;
                    // presets in Manual calibration mode must set MeshRefinementFactor explicitly.
                    string? calMode = preset.SimulationOverrides["MeshCalibration"]?["Mode"]?.GetValue<string>();
                    if (string.Equals(calMode, "Auto", StringComparison.OrdinalIgnoreCase))
                    {
                        Assert.Null(preset.SimulationOverrides["MeshRefinementFactor"]);
                    }
                    else if (string.Equals(calMode, "Manual", StringComparison.OrdinalIgnoreCase))
                    {
                        Assert.NotNull(preset.SimulationOverrides["MeshRefinementFactor"]);
                    }

                    // Validate solver overrides
                    if (domain == "Internal3D")
                    {
                        JsonObject? openFoam = preset.GetSolverOverrides("solvers/openfoam.json");
                        Assert.NotNull(openFoam);
                        ConfigSchema.Validate(typeof(OpenFoamOptions), openFoam!, $"preset:{preset.Name}/openfoam");
                    }
                    else
                    {
                        JsonObject? su2 = preset.GetSolverOverrides("solvers/su2.json");
                        JsonObject? gmsh = preset.GetSolverOverrides("solvers/gmsh.json");
                        Assert.NotNull(su2);
                        Assert.NotNull(gmsh);

                        ConfigSchema.Validate(typeof(Su2SolverOptions), su2!, $"preset:{preset.Name}/su2");
                        Type gmshType = domain == "External2D" ? typeof(Gmsh2DMesherOptions) : typeof(GmshMesherOptions);
                        ConfigSchema.Validate(gmshType, gmsh!, $"preset:{preset.Name}/gmsh");

                        if (domain == "External3D")
                        {
                            JsonObject? openFoam = preset.GetSolverOverrides("solvers/openfoam.json");
                            Assert.NotNull(openFoam);
                            ConfigSchema.Validate(typeof(OpenFoamOptions), openFoam!, $"preset:{preset.Name}/openfoam");
                        }
                    }
                }
            }

            foreach (string accuracy in new[] { "FastAndDirty", "Medium", "StandardFine" })
            {
                string name = $"Fem:Structural:{accuracy}";
                Assert.True(SimulationPresets.TryGet(name, out PresetDefinition? preset), $"Missing preset {name}");
                Assert.NotNull(preset);
                Assert.Equal("Fem", preset!.Domain);
                Assert.Equal("Structural", preset.FlowRegime);
                Assert.Equal($"Fem:StaticLinear:{accuracy}", preset.FormerName);
                Assert.Equal(accuracy, preset.Accuracy);
                Assert.False(preset.IsPlaceholder);

                ConfigSchema.Validate(typeof(SimulationConfig), preset.SimulationOverrides, $"preset:{preset.Name}");

                string? calMode = preset.SimulationOverrides["MeshCalibration"]?["Mode"]?.GetValue<string>();
                if (string.Equals(calMode, "Auto", StringComparison.OrdinalIgnoreCase))
                    Assert.Null(preset.SimulationOverrides["MeshRefinementFactor"]);
                else if (string.Equals(calMode, "Manual", StringComparison.OrdinalIgnoreCase))
                    Assert.NotNull(preset.SimulationOverrides["MeshRefinementFactor"]);

                JsonObject? fem = preset.GetSolverOverrides("solvers/fem.json");
                Assert.NotNull(fem);
                ConfigSchema.Validate(typeof(FemOptions), fem!, $"preset:{preset.Name}/fem");
            }

            foreach (string accuracy in new[] { "FastAndDirty", "Medium", "StandardFine" })
            {
                string name = $"Thermal:Convection:{accuracy}";
                Assert.True(SimulationPresets.TryGet(name, out PresetDefinition? preset), $"Missing preset {name}");
                Assert.NotNull(preset);
                Assert.Equal("Thermal", preset!.Domain);
                Assert.Equal("Convection", preset.FlowRegime);
                Assert.Equal(accuracy, preset.Accuracy);
                Assert.False(preset.IsPlaceholder);

                ConfigSchema.Validate(typeof(SimulationConfig), preset.SimulationOverrides, $"preset:{preset.Name}");

                string? calMode = preset.SimulationOverrides["MeshCalibration"]?["Mode"]?.GetValue<string>();
                if (string.Equals(calMode, "Auto", StringComparison.OrdinalIgnoreCase))
                    Assert.Null(preset.SimulationOverrides["MeshRefinementFactor"]);
                else if (string.Equals(calMode, "Manual", StringComparison.OrdinalIgnoreCase))
                    Assert.NotNull(preset.SimulationOverrides["MeshRefinementFactor"]);

                JsonObject? openFoam = preset.GetSolverOverrides("solvers/openfoam.json");
                Assert.NotNull(openFoam);
                ConfigSchema.Validate(typeof(OpenFoamOptions), openFoam!, $"preset:{preset.Name}/openfoam");
            }

            foreach (string accuracy in new[] { "FastAndDirty", "Medium", "StandardFine" })
            {
                string name = $"Thermal:CHT:{accuracy}";
                Assert.True(SimulationPresets.TryGet(name, out PresetDefinition? preset), $"Missing preset {name}");
                Assert.NotNull(preset);
                Assert.Equal("Thermal", preset!.Domain);
                Assert.Equal("CHT", preset.FlowRegime);
                Assert.Equal(accuracy, preset.Accuracy);
                Assert.False(preset.IsPlaceholder);

                ConfigSchema.Validate(typeof(SimulationConfig), preset.SimulationOverrides, $"preset:{preset.Name}");

                string? calMode = preset.SimulationOverrides["MeshCalibration"]?["Mode"]?.GetValue<string>();
                if (string.Equals(calMode, "Auto", StringComparison.OrdinalIgnoreCase))
                    Assert.Null(preset.SimulationOverrides["MeshRefinementFactor"]);
                else if (string.Equals(calMode, "Manual", StringComparison.OrdinalIgnoreCase))
                    Assert.NotNull(preset.SimulationOverrides["MeshRefinementFactor"]);

                JsonObject? openFoam = preset.GetSolverOverrides("solvers/openfoam.json");
                Assert.NotNull(openFoam);
                ConfigSchema.Validate(typeof(OpenFoamOptions), openFoam!, $"preset:{preset.Name}/openfoam");
            }
        }

        [Fact]
        public void MixedPrecision_Is_On_For_Lower_OpenFoam_Tiers_And_Off_For_StandardFine_And_Cht()
        {
            foreach (string family in new[] { "External3D:Turbulent", "Internal3D:Turbulent", "Thermal:Convection" })
            {
                foreach (string accuracy in new[] { "FastAndDirty", "Medium" })
                {
                    PresetDefinition preset = SimulationPresets.Resolve($"{family}:{accuracy}")!;
                    Assert.True(preset.GetSolverOverrides("solvers/openfoam.json")?["MixedPrecision"]?.GetValue<bool>(), preset.Name);
                }
            }

            foreach (PresetDefinition preset in SimulationPresets.All)
            {
                bool lowerOpenFoamTier = preset.Accuracy != "StandardFine"
                    && (preset.Name.StartsWith("External3D:Turbulent:", StringComparison.Ordinal)
                        || preset.Name.StartsWith("Internal3D:Turbulent:", StringComparison.Ordinal)
                        || preset.Name.StartsWith("Thermal:Convection:", StringComparison.Ordinal));
                if (lowerOpenFoamTier)
                    continue;
                JsonObject? openFoam = preset.GetSolverOverrides("solvers/openfoam.json");
                Assert.Null(openFoam?["MixedPrecision"]);
            }

            Assert.False(new OpenFoamOptions().MixedPrecision);
        }

        [Fact]
        public void Presets_Separate_Accuracy_From_Budget_And_Label_Exploration()
        {
            // Phase 5.1 WP10: optimizer budget belongs to the project, not to an accuracy preset.
            foreach (PresetDefinition preset in SimulationPresets.All)
            {
                JsonObject sim = preset.SimulationOverrides;
                Assert.False(sim.ContainsKey("MaxIterations"), $"{preset.Name} must not set MaxIterations.");
                Assert.False(sim.ContainsKey("VariantsPerIteration"), $"{preset.Name} must not set VariantsPerIteration.");
                Assert.False(sim.ContainsKey("AutoStop"), $"{preset.Name} must not set AutoStop.");

                bool production = SimulationPresets.IsProduction(preset.Name);
                Assert.Equal(preset.Accuracy == "StandardFine", production);
                Assert.StartsWith(production ? "PRODUCTION DEFAULT" : "EXPLORATION ONLY", preset.Description);
            }
        }

        [Fact]
        public void Preset_Overrides_Return_Fresh_DeepClones()
        {
            PresetDefinition preset = SimulationPresets.Resolve("External3D:Turbulent:Medium")!;
            JsonObject sim1 = preset.SimulationOverrides;
            sim1["Su2MaxIterations"] = 999;
            JsonObject sim2 = preset.SimulationOverrides;
            Assert.Equal(3000, sim2["Su2MaxIterations"]!.GetValue<int>());

            JsonObject su2_1 = preset.GetSolverOverrides("SOLVERS\\SU2.JSON")!;
            su2_1["TargetYPlus"] = 99.0f;
            JsonObject su2_2 = preset.GetSolverOverrides("solvers/su2.json")!;
            Assert.Equal(1.5f, su2_2["TargetYPlus"]!.GetValue<float>());
        }

        [Theory]
        [InlineData("External2D", "External2D:Turbulent:StandardFine")]
        [InlineData("External3D", "External3D:Turbulent:StandardFine")]
        [InlineData("Internal3D", "Internal3D:Turbulent:StandardFine")]
        [InlineData("Fem", "Fem:Structural:StandardFine")]
        [InlineData("TopoOpt", "TopoOpt:Native:StandardFine")]
        [InlineData("TopoOpt:Medium", "TopoOpt:Native:Medium")]
        [InlineData("external3d:turbulent:fastconcept", "External3D:Turbulent:FastAndDirty")]
        [InlineData("External3D:FastAndDirty", "External3D:Turbulent:FastAndDirty")]
        public void Shorthands_And_CaseInsensitive_Names_Resolve_Correctly(string input, string expectedCanonical)
        {
            PresetDefinition? resolved = SimulationPresets.Resolve(input);
            Assert.NotNull(resolved);
            Assert.Equal(expectedCanonical, resolved!.Name);
        }

        [Fact]
        public void Former_Two_Part_Names_Are_Aliases_With_A_Single_Notice()
        {
            var originalOut = Console.Out;
            var buffer = new StringWriter();
            try
            {
                Console.SetOut(buffer);
                var seenLegacy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (PresetDefinition preset in SimulationPresets.All)
                {
                    Assert.Equal($"{preset.Domain}:{preset.FlowRegime}:{preset.Accuracy}", preset.Name);
                    Assert.Same(preset, SimulationPresets.Resolve(preset.Name));
                    // New multi-regime presets (e.g. Thermal:CHT:*) share Domain:Accuracy with the original preset.
                    if (seenLegacy.Add(preset.LegacyName))
                    {
                        Assert.Same(preset, SimulationPresets.Resolve(preset.LegacyName));
                        Assert.Same(preset, SimulationPresets.Resolve(preset.LegacyName.ToLowerInvariant()));
                    }
                }
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            // At most one notice per name; another test may have triggered it already in this process.
            foreach (PresetDefinition preset in SimulationPresets.All)
                Assert.InRange(buffer.ToString().Split($"is now called '{preset.Name}'").Length - 1, 0, 1);
        }

        [Fact]
        public void Old_And_New_Preset_Name_Yield_The_Same_Effective_Configuration()
        {
            foreach (string project in new[] { "BenchmarkPipeFriction", "BenchmarkSuboffSu2", "Naca2D" })
            {
                string sourceDir = ArchiveProjectPaths.ResolveBenchmarkDirectory(project);
                IProjectDefinition definition = ArchiveProjectPaths.ResolveArchivedDefinition(project);
                string newName = SimulationPresets.Resolve(
                    JsonConfigLoader.PeekProjectStringKey("Preset", "simulation.json", sourceDir))!.Name;
                string oldName = SimulationPresets.Resolve(newName)!.LegacyName;

                var results = new[] { newName, oldName }.Select(name =>
                {
                    // Same project folder, only the preset name in simulation.json differs.
                    string root = Path.Combine(_tempRoot, project + name.Replace(':', '_'));
                    string dir = Path.Combine(root, project);
                    foreach (string file in Directory.EnumerateFiles(sourceDir, "*.json", SearchOption.AllDirectories))
                    {
                        string target = Path.Combine(dir, Path.GetRelativePath(sourceDir, file));
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.WriteAllText(target, File.ReadAllText(file).Replace($"\"Preset\": \"{newName}\"", $"\"Preset\": \"{name}\""));
                    }
                    Assert.Contains($"\"Preset\": \"{name}\"", File.ReadAllText(Path.Combine(dir, "simulation.json")));

                    ProjectContext context = OptimizeCommand.LoadConfiguration(definition, root);
                    definition.CreateStages(context);
                    return (
                        Values: ConfigFingerprint.Sections(context).ToDictionary(s => s.Key, s => s.Value),
                        context.Simulation.Preset,
                        Fine: FineReference.ResolvePresetName(context.Simulation.Preset));
                }).ToArray();

                Assert.Equal(newName, results[1].Preset);
                Assert.True(results[0].Values.Count >= 3);
                Assert.Equal(results[0].Values, results[1].Values);
                Assert.Equal(results[0].Fine, results[1].Fine);
            }
        }

        [Fact]
        public void Renaming_The_Presets_Keeps_Existing_Calibrations_Valid()
        {
            var project = new ProjectConfig { BaseParameters = new Dictionary<string, float> { ["L"] = 100f } };
            string Print(string preset) => MeshCalibration.ComputeFingerprint(
                new ProjectContext("A", null, null, new SimulationConfig { Preset = preset }, project));

            foreach (PresetDefinition preset in SimulationPresets.All)
                Assert.Equal(Print(preset.LegacyName), Print(preset.Name));
            // 15 simulation fingerprints + 3 TopoOpt step presets; Fem:Structural:* keeps the Fem:<tier> key of Fem:StaticLinear:*
            Assert.Equal(18, SimulationPresets.All.Select(p => Print(p.Name)).Distinct().Count());
            foreach (PresetDefinition preset in SimulationPresets.All.Where(p => p.FormerName != null))
                Assert.Equal(Print(preset.FormerName!), Print(preset.Name));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("Custom")]
        [InlineData("custom")]
        [InlineData(null)]
        public void Empty_Or_Custom_Preset_Resolves_To_Null(string? input)
        {
            Assert.Null(SimulationPresets.Resolve(input));
            Assert.False(SimulationPresets.TryGet(input, out _));
        }

        [Fact]
        public void Unknown_Preset_Throws_Config_Error_Listing_Valid_Presets()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => SimulationPresets.Resolve("External3D:SuperFine"));
            Assert.StartsWith(OutputConventions.ConfigTag, ex.Message);
            Assert.Contains("External3D:Turbulent:Medium", ex.Message);
            Assert.Contains("External2D:Turbulent:FastAndDirty", ex.Message);
        }

        [Fact]
        public void Layer_Priority_Respects_Default_Preset_Project_GlobalLocal_ProjectLocal()
        {
            string projectDir = Path.Combine(_tempRoot, "src", "projects", "Demo");
            string configDir = Path.Combine(_tempRoot, "config");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(configDir);

            string projSim = Path.Combine(projectDir, "simulation.json");
            string globalLocal = Path.Combine(configDir, "simulation.local.json");
            string projLocal = Path.Combine(projectDir, "simulation.local.json");

            // Preset sets: MaxIterations=10, VariantsPerIteration=8, Su2MaxIterations=3000, CauchyTolerance="5e-5"
            File.WriteAllText(projSim, @"{
                ""$schema"": ""../../../schemas/simulation.schema.json"",
                ""Preset"": ""External3D:Turbulent:Medium"",
                ""VariantsPerIteration"": 4,
                ""MpiCores"": 8
            }");
            File.WriteAllText(globalLocal, @"{ ""MpiCores"": 6, ""GmshCores"": 6 }");
            File.WriteAllText(projLocal, @"{ ""GmshCores"": 2 }");

            string? peeked = JsonConfigLoader.PeekProjectStringKey("Preset", "simulation.json", projectDir, configDir);
            PresetDefinition preset = SimulationPresets.Resolve(peeked)!;

            var loaded = JsonConfigLoader.LoadForProjectWithPreset(
                SimulationConfig.CreateDefault(),
                "simulation.json",
                projectDir,
                preset.Name,
                preset.SimulationOverrides,
                configDir);

            // Code default: BouncerJitter = 0.01 (not in Origins)
            Assert.Equal(0.01f, loaded.Value.BouncerJitter);
            Assert.False(loaded.Report.Origins.ContainsKey("BouncerJitter"));

            // $schema must not fail validation and must not appear in Origins
            Assert.False(loaded.Report.Origins.ContainsKey("$schema"));

            // Preset (Layer 1.5)
            Assert.Equal("5e-5", loaded.Value.CauchyTolerance);
            Assert.Equal($"preset:{preset.Name}", loaded.Report.Origins["CauchyTolerance"]);

            // Project (Layer 2) beats Preset
            Assert.Equal(4, loaded.Value.VariantsPerIteration);
            Assert.Equal(JsonConfigLoader.Label(projSim), loaded.Report.Origins["VariantsPerIteration"]);

            // config/*.local.json (Layer 3) beats Project
            Assert.Equal(6, loaded.Value.MpiCores);
            Assert.Equal(JsonConfigLoader.Label(globalLocal), loaded.Report.Origins["MpiCores"]);

            // project/*.local.json (Layer 4) beats Layer 3
            Assert.Equal(2, loaded.Value.GmshCores);
            Assert.Equal(JsonConfigLoader.Label(projLocal), loaded.Report.Origins["GmshCores"]);
        }

        [Fact]
        public void ProjectContext_LoadSolverOptions_Applies_Preset_Even_Without_ProjectDirectory()
        {
            var sim = new SimulationConfig { Preset = "External2D:Turbulent:StandardFine" };
            var context = new ProjectContext("Standalone", null, null, sim, new ProjectConfig());

            var su2 = context.LoadSolverOptions<Su2SolverOptions>("su2");
            var gmsh2d = context.LoadSolverOptions<Gmsh2DMesherOptions>("gmsh");

            Assert.Equal(2, su2.Dimensions);
            Assert.Equal(0.8f, su2.TargetYPlus);
            Assert.Equal("VAN_ALBADA_EDGE", su2.SlopeLimiterFlow);
            Assert.Equal(3.0f, su2.FreestreamNuFactor);
            Assert.Equal(0.8f, gmsh2d.TargetYPlus);
            Assert.Equal(500.0f, gmsh2d.FarfieldRadiusFactor);
            Assert.Equal(1.15f, gmsh2d.BoundaryLayerGrowthRate);
        }

        [Fact]
        public void External2D_StandardFine_Applies_Literature_Hardened_Settings()
        {
            PresetDefinition preset = SimulationPresets.Resolve("External2D:Turbulent:StandardFine")!;
            SimulationConfig sim = JsonConfigLoader.LoadWithPresetCore(
                SimulationConfig.CreateDefault(), preset.Name, preset.SimulationOverrides, printOrigins: false).Value;

            Assert.Equal("5e-6", sim.CauchyTolerance);
            Assert.Equal("2e-6", sim.CauchyToleranceFloor);
            Assert.Equal(500, sim.CauchyElements);
            Assert.Equal(10000, sim.Su2MaxIterations);
            Assert.Equal("Manual", sim.MeshCalibration.Mode);
            Assert.Equal(0.5f, sim.MeshRefinementFactor);
            Assert.Equal("Off", sim.ChampionVerification.Mode);

            Su2SolverOptions su2 = JsonConfigLoader.LoadWithPresetCore(
                new Su2SolverOptions(), preset.Name, preset.GetSolverOverrides("solvers/su2.json"), printOrigins: false).Value;
            Assert.Equal("VAN_ALBADA_EDGE", su2.SlopeLimiterFlow);
            Assert.Equal(3.0f, su2.FreestreamNuFactor);

            Su2SolverOptions cloned = su2.Clone();
            Assert.Equal("VAN_ALBADA_EDGE", cloned.SlopeLimiterFlow);
            Assert.Equal(3.0f, cloned.FreestreamNuFactor);

            Gmsh2DMesherOptions gmsh2d = JsonConfigLoader.LoadWithPresetCore(
                new Gmsh2DMesherOptions(), preset.Name, preset.GetSolverOverrides("solvers/gmsh.json"), printOrigins: false).Value;
            Assert.Equal(1.15f, gmsh2d.BoundaryLayerGrowthRate);
            Assert.Equal(0.003f, gmsh2d.SurfaceCellSizeFactor);
            Assert.Equal(0.015f, gmsh2d.NearfieldCellSizeFactor);
            Assert.Equal(0.015f, gmsh2d.WakeCellSizeFactor);
            Assert.Equal(5.0f, gmsh2d.WakeLengthFactor);
            Assert.Equal(0.008f, gmsh2d.DetailBoxCellSizeFactor);
            Assert.Equal(0.2f, gmsh2d.EdgeRefinementFactor);
        }

        [Fact]
        public void External3D_StandardFine_Uses_Edge_Limiter_And_Smooth_Volume_Growth()
        {
            PresetDefinition preset = SimulationPresets.Resolve("External3D:Turbulent:StandardFine")!;
            Su2SolverOptions su2 = JsonConfigLoader.LoadWithPresetCore(
                new Su2SolverOptions(), preset.Name, preset.GetSolverOverrides("solvers/su2.json"), printOrigins: false).Value;
            GmshMesherOptions gmsh = JsonConfigLoader.LoadWithPresetCore(
                new GmshMesherOptions(), preset.Name, preset.GetSolverOverrides("solvers/gmsh.json"), printOrigins: false).Value;

            Assert.Equal("VAN_ALBADA_EDGE", su2.SlopeLimiterFlow);
            Assert.Equal(0.15f, gmsh.VolumeGrowthRate);
            Assert.Equal(1.2f, gmsh.BoundaryLayerGrowthRate);
            Assert.Equal(1.5f, gmsh.BoundaryLayerCoverage);

            // Coarser tiers keep the legacy volume sizing.
            PresetDefinition standard = SimulationPresets.Resolve("External3D:Turbulent:Medium")!;
            Assert.Equal(0f, JsonConfigLoader.LoadWithPresetCore(
                new GmshMesherOptions(), standard.Name, standard.GetSolverOverrides("solvers/gmsh.json"), printOrigins: false).Value.VolumeGrowthRate);
        }

        [Theory]
        [InlineData("External2D:Turbulent:StandardFine", 0.5f, "2e-6")]
        [InlineData("External3D:Turbulent:StandardFine", 0.8f, "1e-6")]
        [InlineData("Internal3D:Turbulent:StandardFine", 1.0f, null)]
        public void All_StandardFine_Presets_Use_Manual_Fine_Mesh_Without_Calibration_Or_Verification(
            string presetName,
            float expectedFactor,
            string? expectedCauchyFloor)
        {
            PresetDefinition preset = SimulationPresets.Resolve(presetName)!;
            SimulationConfig sim = JsonConfigLoader.LoadWithPresetCore(
                SimulationConfig.CreateDefault(), preset.Name, preset.SimulationOverrides, printOrigins: false).Value;

            Assert.Equal("Manual", sim.MeshCalibration.Mode);
            Assert.Equal(expectedFactor, sim.MeshRefinementFactor);
            Assert.Equal("Off", sim.ChampionVerification.Mode);
            if (expectedCauchyFloor != null)
            {
                Assert.Equal(expectedCauchyFloor, sim.CauchyToleranceFloor);
            }
        }

        [Fact]
        public void StandardFine_Overridden_To_Auto_Calibration_Does_Not_Abort_On_Preset_MeshRefinementFactor()
        {
            string projectDir = Path.Combine(_tempRoot, "VerificationPlusAuto");
            Directory.CreateDirectory(projectDir);
            File.WriteAllText(Path.Combine(projectDir, "simulation.json"), @"{
                ""Preset"": ""External2D:Turbulent:StandardFine"",
                ""MeshCalibration"": { ""Mode"": ""Auto"" }
            }");

            PresetDefinition preset = SimulationPresets.Resolve("External2D:Turbulent:StandardFine")!;
            var result = JsonConfigLoader.LoadForProjectWithPreset(
                SimulationConfig.CreateDefault(), "simulation.json", projectDir, preset.Name, preset.SimulationOverrides);

            Assert.Equal("Auto", result.Value.MeshCalibration.Mode);
            Assert.Equal($"preset:{preset.Name}", result.Report.Origins["MeshRefinementFactor"]);

            // Must NOT throw when MeshRefinementFactor comes solely from the preset
            MeshCalibration.ValidateConfig(result.Value, result.Report, "VerificationPlusAuto");
        }

        [Fact]
        public void FastAndDirty_Overridden_To_Auto_Calibration_Does_Not_Abort_On_Preset_MeshRefinementFactor()
        {
            string projectDir = Path.Combine(_tempRoot, "FastPlusAuto");
            Directory.CreateDirectory(projectDir);
            File.WriteAllText(Path.Combine(projectDir, "simulation.json"), @"{
                ""Preset"": ""External3D:Turbulent:FastAndDirty"",
                ""MeshCalibration"": { ""Mode"": ""Auto"" }
            }");

            PresetDefinition preset = SimulationPresets.Resolve("External3D:Turbulent:FastAndDirty")!;
            var result = JsonConfigLoader.LoadForProjectWithPreset(
                SimulationConfig.CreateDefault(), "simulation.json", projectDir, preset.Name, preset.SimulationOverrides);

            Assert.Equal("Auto", result.Value.MeshCalibration.Mode);
            Assert.Equal($"preset:{preset.Name}", result.Report.Origins["MeshRefinementFactor"]);

            // Must NOT throw
            MeshCalibration.ValidateConfig(result.Value, result.Report, "FastPlusAuto");

            // Now add explicit MeshRefinementFactor in project JSON -> MUST throw
            File.WriteAllText(Path.Combine(projectDir, "simulation.json"), @"{
                ""Preset"": ""External3D:Turbulent:FastAndDirty"",
                ""MeshCalibration"": { ""Mode"": ""Auto"" },
                ""MeshRefinementFactor"": 1.2
            }");

            var invalid = JsonConfigLoader.LoadForProjectWithPreset(
                SimulationConfig.CreateDefault(), "simulation.json", projectDir, preset.Name, preset.SimulationOverrides);

            var ex = Assert.Throws<InvalidOperationException>(
                () => MeshCalibration.ValidateConfig(invalid.Value, invalid.Report, "FastPlusAuto"));
            Assert.Contains("MeshRefinementFactor", ex.Message);
        }

        [Fact]
        public void Calibration_Fingerprint_Includes_Preset()
        {
            var project = new ProjectConfig { BaseParameters = new Dictionary<string, float> { ["L"] = 100f } };
            var ctx1 = new ProjectContext("A", null, null, new SimulationConfig { Preset = "External3D:Turbulent:FastAndDirty" }, project);
            var ctx2 = new ProjectContext("A", null, null, new SimulationConfig { Preset = "External3D:Turbulent:Medium" }, project);

            Assert.NotEqual(MeshCalibration.ComputeFingerprint(ctx1), MeshCalibration.ComputeFingerprint(ctx2));
        }

        [Fact]
        public void ProjectConfigDto_AutoDerives_Missing_MaxDeviations_From_Bounds()
        {
            var dto = new ProjectConfigDto
            {
                BaseParameters = new Dictionary<string, float> { ["Length"] = 50f, ["Fixed"] = 10f },
                ParameterBounds = new Dictionary<string, ParameterBoundsDto>
                {
                    ["Length"] = new() { Min = 20f, Max = 100f },
                    ["Fixed"] = new() { Min = 10f, Max = 10f }
                }
            };

            ProjectConfig config = dto.ToProjectConfig();

            Assert.Equal(8.0f, config.MaxDeviations["Length"], 4);
            Assert.Equal(1e-4f, config.MaxDeviations["Fixed"], 6);
        }

        [Fact]
        public void DumpPreset_Lists_And_Writes_Files_With_Out_Directory()
        {
            // 1. List stdout
            var originalOut = Console.Out;
            var listBuffer = new StringWriter();
            try
            {
                Console.SetOut(listBuffer);
                InfoCommands.DumpPreset(null, null);
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            string listOutput = listBuffer.ToString();
            foreach (PresetDefinition preset in SimulationPresets.All)
                Assert.Contains(preset.Name, listOutput);

            // 2. Dump 2D preset to directory
            string out2d = Path.Combine(_tempRoot, "dump2d");
            InfoCommands.DumpPreset("External2D:Turbulent:Medium", out2d);
            Assert.True(File.Exists(Path.Combine(out2d, "simulation.json")));
            Assert.True(File.Exists(Path.Combine(out2d, "solvers", "su2.json")));
            Assert.True(File.Exists(Path.Combine(out2d, "solvers", "gmsh.json")));

            // 3. Dump Internal3D preset -> simulation.json + solvers/openfoam.json
            string outInternal = Path.Combine(_tempRoot, "dumpInternal");
            InfoCommands.DumpPreset("Internal3D:Turbulent:Medium", outInternal);
            Assert.True(File.Exists(Path.Combine(outInternal, "simulation.json")));
            Assert.True(File.Exists(Path.Combine(outInternal, "solvers", "openfoam.json")));
            Assert.False(File.Exists(Path.Combine(outInternal, "solvers", "su2.json")));

            // 4. Dump External3D preset -> includes solvers/openfoam.json alongside su2/gmsh
            string out3d = Path.Combine(_tempRoot, "dump3d");
            InfoCommands.DumpPreset("External3D:Turbulent:Medium", out3d);
            Assert.True(File.Exists(Path.Combine(out3d, "solvers", "su2.json")));
            Assert.True(File.Exists(Path.Combine(out3d, "solvers", "gmsh.json")));
            Assert.True(File.Exists(Path.Combine(out3d, "solvers", "openfoam.json")));

            // 5. Dump Fem preset -> simulation.json + solvers/fem.json
            string outFem = Path.Combine(_tempRoot, "dumpFem");
            InfoCommands.DumpPreset("Fem:StaticLinear:Medium", outFem);
            Assert.True(File.Exists(Path.Combine(outFem, "simulation.json")));
            Assert.True(File.Exists(Path.Combine(outFem, "solvers", "fem.json")));
            Assert.False(File.Exists(Path.Combine(outFem, "solvers", "openfoam.json")));
        }

        [Fact]
        public void PrintConfig_Preserves_KeyValue_Contract_And_Includes_Provenance_And_Solver_Options()
        {
            string nacaDir = ArchiveProjectPaths.ResolveBenchmarkDirectory("Naca2D");
            Assert.True(Directory.Exists(nacaDir));

            IProjectDefinition definition = ArchiveProjectPaths.ResolveArchivedDefinition("Naca2D");
            ProjectContext context = OptimizeCommand.LoadConfiguration(definition, ArchiveProjectPaths.ResolveBenchmarksRoot());
            definition.CreateStages(context);

            var originalOut = Console.Out;
            var buffer = new StringWriter();
            try
            {
                Console.SetOut(buffer);
                InfoCommands.PrintConfiguration(context);
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            string output = buffer.ToString();
            Assert.Contains("MpiRunPath=", output);
            Assert.Contains("Preset=", output);
            Assert.Contains("# --- Provenance & Solver Options ---", output);
            Assert.Contains("# [simulation.json]", output);
            Assert.Contains("# [solvers/su2.json]", output);
            Assert.Contains("# [solvers/gmsh.json]", output);
        }

        [Fact]
        public void Committed_Schemas_Are_Valid_And_Cover_All_Target_Properties()
        {
            string? repoRoot = ProjectPaths.ResolveRepositoryRoot();
            Assert.NotNull(repoRoot);
            string schemasDir = Path.Combine(repoRoot!, "schemas");
            Assert.True(Directory.Exists(schemasDir), "schemas/ directory is missing.");

            var expected = new (string File, Type Type)[]
            {
                ("simulation.schema.json", typeof(SimulationConfig)),
                ("project.schema.json", typeof(ProjectConfigDto)),
                ("su2.schema.json", typeof(Su2SolverOptions)),
                ("gmsh.schema.json", typeof(GmshMesherOptions)),
                ("gmsh2d.schema.json", typeof(Gmsh2DMesherOptions)),
                ("openfoam.schema.json", typeof(OpenFoamOptions)),
                ("fem.schema.json", typeof(FemOptions))
            };

            foreach (var (file, type) in expected)
            {
                string path = Path.Combine(schemasDir, file);
                Assert.True(File.Exists(path), $"Schema file missing: schemas/{file}");

                JsonObject? schema = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                Assert.NotNull(schema);
                Assert.Equal(JsonSchemaGenerator.SchemaDraft202012, schema!["$schema"]?.GetValue<string>());

                JsonObject? properties = schema["properties"] as JsonObject;
                Assert.NotNull(properties);
                Assert.True(properties!.ContainsKey("$schema"), $"schemas/{file} should allow $schema.");

                foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
                {
                    string jsonName = prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? prop.Name;
                    Assert.True(properties.ContainsKey(jsonName), $"schemas/{file} is missing property {jsonName}.");
                }
            }

            // Check SimulationConfig.Preset enum coverage
            var simSchema = JsonNode.Parse(File.ReadAllText(Path.Combine(schemasDir, "simulation.schema.json")))!.AsObject();
            var presetEnum = simSchema["properties"]!["Preset"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal);

            Assert.Contains("", presetEnum);
            Assert.Contains("Custom", presetEnum);
            foreach (PresetDefinition p in SimulationPresets.All)
            {
                // WP 7.5-FEM.3C: TopoOpt:* presets belong on a TopologyOptimize step; former names (Fem:StaticLinear:*) stay valid
                if (p.IsStepPreset) Assert.DoesNotContain(p.Name, presetEnum);
                else Assert.Contains(p.Name, presetEnum);
                if (p.FormerName != null) Assert.Contains(p.FormerName, presetEnum);
            }

            // Also verify --export-schemas writes cleanly to a temp directory
            string tempSchemas = Path.Combine(_tempRoot, "exported-schemas");
            InfoCommands.ExportSchemas(tempSchemas);
            foreach (var (file, _) in expected)
                Assert.True(File.Exists(Path.Combine(tempSchemas, file)));
        }

        [Fact]
        public void Default_Cell_Limits_Are_15M_Global_And_4M_Local()
        {
            SimulationConfig simDefaults = SimulationConfig.CreateDefault();
            Assert.Equal(15_000_000L, simDefaults.MeshCalibration.MaxCells3D);

            var ofDefaults = new OpenFoamOptions();
            Assert.Equal(15_000_000, ofDefaults.MaxGlobalCells);
            Assert.Equal(4_000_000, ofDefaults.MaxLocalCells);
        }

        [Theory]
        [InlineData("Internal3D:Turbulent:FastAndDirty", 10f, 50f, false)]
        [InlineData("Internal3D:Turbulent:Medium", 20f, 50f, false)]
        [InlineData("Internal3D:Turbulent:StandardFine", 32f, 30f, true)]
        [InlineData("External3D:Turbulent:FastAndDirty", 60f, 50f, false)]
        [InlineData("External3D:Turbulent:Medium", 120f, 50f, false)]
        [InlineData("External3D:Turbulent:StandardFine", 200f, 30f, true)]
        public void All_OpenFoam_Presets_Enforce_ScaleInvariant_AutoSizing_And_YPlus_Defaults(
            string presetName,
            float expectedCellsPerCharLen,
            float expectedTargetYPlus,
            bool expectedSecondOrderTurb)
        {
            PresetDefinition preset = SimulationPresets.Resolve(presetName)!;
            OpenFoamOptions opts = JsonConfigLoader.LoadWithPresetCore(
                new OpenFoamOptions(), preset.Name, preset.GetSolverOverrides("solvers/openfoam.json"), printOrigins: false).Value;

            Assert.Equal(0f, opts.BaseCellSizeMm, 3);
            Assert.Equal(0, opts.BoundaryLayerLayers);
            Assert.Equal(expectedCellsPerCharLen, opts.CellsPerCharacteristicLength, 3);
            Assert.Equal(expectedTargetYPlus, opts.TargetYPlus, 3);
            Assert.Equal(expectedSecondOrderTurb, opts.SecondOrderTurbulence);
            Assert.True(opts.AutoRestartOnDrift);
        }

        [Theory]
        [InlineData("External3D:Turbulent:FastAndDirty", 2000, 200, 500, 0.30f)]
        [InlineData("External3D:Turbulent:Medium", 4000, 200, 1000, 0.30f)]
        [InlineData("External3D:Turbulent:StandardFine", 10000, 500, 1000, 0.30f)]
        [InlineData("Internal3D:Turbulent:FastAndDirty", 2000, 200, 500, 0.30f)]
        [InlineData("Internal3D:Turbulent:Medium", 4000, 200, 1000, 0.30f)]
        [InlineData("Internal3D:Turbulent:StandardFine", 10000, 500, 1000, 0.30f)]
        public void All_OpenFoam_3D_Presets_Use_Blockwise_Convergence_And_30Percent_Trailing_Window(
            string presetName,
            int expectedEndTime,
            int expectedWriteInterval,
            int expectedCheckInterval,
            float expectedTrailingFraction)
        {
            PresetDefinition preset = SimulationPresets.Resolve(presetName)!;
            OpenFoamOptions opts = JsonConfigLoader.LoadWithPresetCore(
                new OpenFoamOptions(), preset.Name, preset.GetSolverOverrides("solvers/openfoam.json"), printOrigins: false).Value;

            Assert.Equal(expectedEndTime, opts.EndTime);
            Assert.Equal(expectedWriteInterval, opts.WriteInterval);
            Assert.Equal(expectedCheckInterval, opts.ConvergenceCheckInterval);
            Assert.True(opts.ConvergenceCheckInterval > 0);
            Assert.Equal(expectedTrailingFraction, opts.TrailingWindowFraction, 4);
            Assert.True(opts.AutoRestartOnDrift);
        }

        [Fact]
        public void Bare_OpenFoamOptions_Layer1_Defaults_Remain_BackwardCompatible()
        {
            var bare = new OpenFoamOptions();
            Assert.Equal(0, bare.ConvergenceCheckInterval);
            Assert.Equal(0.0f, bare.TrailingWindowFraction, 4);
            Assert.Equal(100, bare.TrailingWindowIterations);
        }

        [Fact]
        public void VenkatLimiterCoeff_Resolves_Per_Preset_And_Rejects_Invalid_Values()
        {
            PresetDefinition ext2dFine = SimulationPresets.Resolve("External2D:Turbulent:StandardFine")!;
            Su2SolverOptions su2_2d = JsonConfigLoader.LoadWithPresetCore(
                new Su2SolverOptions(), ext2dFine.Name, ext2dFine.GetSolverOverrides("solvers/su2.json"), printOrigins: false).Value;
            Assert.Equal(0.5f, su2_2d.VenkatLimiterCoeff, 3);

            PresetDefinition ext3dFine = SimulationPresets.Resolve("External3D:Turbulent:StandardFine")!;
            Su2SolverOptions su2_3d = JsonConfigLoader.LoadWithPresetCore(
                new Su2SolverOptions(), ext3dFine.Name, ext3dFine.GetSolverOverrides("solvers/su2.json"), printOrigins: false).Value;
            Assert.Equal(0.05f, su2_3d.VenkatLimiterCoeff, 3);

            SimulationConfig sim = SimulationConfig.CreateDefault();
            foreach (float badCoeff in new[] { 0f, -0.1f, float.NaN })
            {
                var badOpts = new Su2SolverOptions { VenkatLimiterCoeff = badCoeff };
                string cfgPath = Path.Combine(_tempRoot, $"bad_venkat_{Guid.NewGuid():N}.cfg");
                var ex = Assert.Throws<InvalidOperationException>(
                    () => Su2ConfigGenerator.Generate(cfgPath, "/tmp/mesh.su2", 0.01f, sim, badOpts));
                Assert.StartsWith(OutputConventions.ConfigTag, ex.Message);
            }
        }
    }
}
