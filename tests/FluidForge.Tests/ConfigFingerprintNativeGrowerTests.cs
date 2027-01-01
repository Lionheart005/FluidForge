using System;
using System.Collections.Generic;
using System.IO;
using FluidForge.Core;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Peer review WP 7.5-FEM.2b/2c: a workflow with a native grower topology step carries a formulation salt in the config
    /// fingerprint, so <c>--resume</c> never mixes old Python fixed-volume results with native grower results.
    /// </summary>
    public class ConfigFingerprintNativeGrowerTests : TempDirectoryTest
    {
        private ProjectContext Load(string? workflowJson)
        {
            string project = Path.Combine(Root, "p_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "simulation.json"), "{ \"MaxIterations\": 3 }");
            if (workflowJson != null) File.WriteAllText(Path.Combine(project, "workflow.json"), workflowJson);
            var simulation = JsonConfigLoader.LoadForProject(SimulationConfig.CreateDefault(), "simulation.json", project);
            var context = new ProjectContext("Test", project, null, simulation.Value, new ProjectConfig());
            context.Record("simulation.json", simulation);
            return context;
        }

        private static string Workflow(string topologyStepExtra, string backend = "NativeAmGrower") =>
            "{ \"WorkflowName\": \"w\", \"Steps\": [ { \"Id\": \"Opt\", \"Type\": \"Optimize\" }, "
            + "{ \"Id\": \"Topo\", \"Type\": \"TopologyOptimize\", \"InputStep\": \"Opt\", \"Backend\": \"" + backend + "\"" + topologyStepExtra + " } ] }";

        [Fact]
        public void Topology_Workflow_Carries_The_Native_Grower_Formulation_Salt()
        {
            ProjectContext ctx = Load(Workflow(""));
            Assert.Equal("Topo=" + ConfigFingerprint.NativeGrowerLeastMaterialSalt, ConfigFingerprint.NativeGrowerSalt(ctx));
            Assert.Contains(ConfigFingerprint.NativeGrowerSection, ConfigFingerprint.Sections(ctx).Keys);
            Assert.Contains(ConfigFingerprint.NativeGrowerSection, ConfigFingerprint.LegacySections(ctx).Keys);

            ProjectContext legacyBackend = Load(Workflow("", backend: "VoxelSimpLangelaar"));
            Assert.Equal(ConfigFingerprint.NativeGrowerSalt(ctx), ConfigFingerprint.NativeGrowerSalt(legacyBackend));
        }

        [Fact]
        public void Least_Material_And_Fixed_Volume_Yield_Different_Fingerprints()
        {
            SortedDictionary<string, string> least = ConfigFingerprint.Sections(Load(Workflow("")));
            ProjectContext fixedCtx = Load(Workflow(", \"TargetVolumeFraction\": 0.3"));
            SortedDictionary<string, string> fixedVol = ConfigFingerprint.Sections(fixedCtx);
            ProjectContext optionsCtx = Load(Workflow(", \"Options\": { \"TargetVolumeFraction\": 0.3 }"));

            Assert.Equal("Topo=" + ConfigFingerprint.NativeGrowerFixedVolumeSalt, ConfigFingerprint.NativeGrowerSalt(fixedCtx));
            Assert.Equal("Topo=" + ConfigFingerprint.NativeGrowerFixedVolumeSalt, ConfigFingerprint.NativeGrowerSalt(optionsCtx));
            Assert.NotEqual(ConfigFingerprint.Combine(least), ConfigFingerprint.Combine(fixedVol));
            Assert.Equal(new[] { ConfigFingerprint.NativeGrowerSection }, ConfigFingerprint.Differences(least, fixedVol));
        }

        [Fact]
        public void Explicit_Workflow_Path_With_Custom_File_Name_Carries_The_Salt()
        {
            // --workflow <path>: a project without workflow.json but with a custom-named workflow file
            ProjectContext ctx = Load(null);
            string custom = Path.Combine(ctx.ProjectDirectory!, "workflow_feedback_variant.json");
            File.WriteAllText(custom, Workflow(", \"TargetVolumeFraction\": 0.3"));

            Assert.Null(ConfigFingerprint.NativeGrowerSalt(ctx));
            Assert.Equal("Topo=" + ConfigFingerprint.NativeGrowerFixedVolumeSalt, ConfigFingerprint.NativeGrowerSalt(ctx, custom));
            // relative to the project directory as well
            Assert.Equal("Topo=" + ConfigFingerprint.NativeGrowerFixedVolumeSalt, ConfigFingerprint.NativeGrowerSalt(ctx, "workflow_feedback_variant.json"));
            Assert.Contains(ConfigFingerprint.NativeGrowerSection, ConfigFingerprint.Sections(ctx, custom).Keys);
            Assert.Contains(ConfigFingerprint.NativeGrowerSection, ConfigFingerprint.LegacySections(ctx, custom).Keys);
            Assert.DoesNotContain(ConfigFingerprint.NativeGrowerSection, ConfigFingerprint.Sections(ctx).Keys);

            // an explicit path wins over <ProjectDirectory>/workflow.json
            File.WriteAllText(Path.Combine(ctx.ProjectDirectory!, "workflow.json"), Workflow(""));
            Assert.Equal("Topo=" + ConfigFingerprint.NativeGrowerLeastMaterialSalt, ConfigFingerprint.NativeGrowerSalt(ctx));
            Assert.Equal("Topo=" + ConfigFingerprint.NativeGrowerFixedVolumeSalt, ConfigFingerprint.NativeGrowerSalt(ctx, custom));
        }

        [Fact]
        public void Unparseable_Workflow_File_Logs_A_Warning_Instead_Of_Skipping_Silently()
        {
            ProjectContext ctx = Load(null);
            string broken = Path.Combine(ctx.ProjectDirectory!, "broken_workflow.json");
            File.WriteAllText(broken, "{ \"Steps\": [ { \"Id\": \"Topo\", ");

            var previous = Console.Out;
            using var sw = new StringWriter();
            Console.SetOut(sw);
            try
            {
                Assert.Null(ConfigFingerprint.NativeGrowerSalt(ctx, broken));
            }
            finally
            {
                Console.SetOut(previous);
            }
            string log = sw.ToString();
            Assert.Contains("broken_workflow.json", log);
            Assert.Contains(ConfigFingerprint.NativeGrowerSection, log);
        }

        [Fact]
        public void Workflows_Without_Topology_Step_Keep_Their_Fingerprint()
        {
            ProjectContext none = Load(null);
            ProjectContext noTopo = Load("{ \"WorkflowName\": \"w\", \"Steps\": [ { \"Id\": \"Opt\", \"Type\": \"Optimize\" } ] }");
            ProjectContext otherBackend = Load(Workflow("", backend: "SomeOtherBackend"));

            foreach (ProjectContext ctx in new[] { none, noTopo, otherBackend })
            {
                Assert.Null(ConfigFingerprint.NativeGrowerSalt(ctx));
                Assert.DoesNotContain(ConfigFingerprint.NativeGrowerSection, ConfigFingerprint.Sections(ctx).Keys);
            }
            Assert.Equal(ConfigFingerprint.Combine(ConfigFingerprint.Sections(none)), ConfigFingerprint.Combine(ConfigFingerprint.Sections(noTopo)));
            Assert.Equal(ConfigFingerprint.Combine(ConfigFingerprint.Sections(none)), ConfigFingerprint.Combine(ConfigFingerprint.Sections(otherBackend)));
        }
    }
}
