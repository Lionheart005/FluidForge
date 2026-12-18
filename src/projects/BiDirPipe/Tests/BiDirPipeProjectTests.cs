using System;
using System.IO;
using System.Text.Json;
using FluidForge.Cli;
using FluidForge.Composition;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Projects.BiDirPipe;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Project test for the local (non-public) <c>BiDirPipe</c> project. Lives in the project folder so that a clone
    /// without the project still builds; compiled into the test assembly via the <c>src/projects/*/Tests/</c> glob.
    /// </summary>
    public sealed class BiDirPipeProjectTests : IDisposable
    {
        private readonly string _tempRoot;

        public BiDirPipeProjectTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "fluidforge_bidir_" + Guid.NewGuid().ToString("N"));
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
        public void BiDirPipe_Is_Discovered_In_The_Assembly()
        {
            IProjectDefinition biDir = ProjectRegistry.Discover(typeof(Program).Assembly).Resolve("BiDirPipe");
            Assert.IsType<BiDirPipeDefinition>(biDir);
            Assert.Equal("BiDirPipe", biDir.Name);
        }

        // ===================================================================
        // 12. WorkflowGraphExporter (ascii, mermaid, json + file) & --check
        // ===================================================================

        [Fact]
        public void WorkflowGraphExporter_And_CheckProject_Validate_And_Render_BiDirPipe()
        {
            string? biDirPath = ProjectPaths.ResolveProjectDirectory("BiDirPipe");
            Assert.NotNull(biDirPath);

            var definition = new BiDirPipeDefinition();
            var simConfig = JsonConfigLoader.Load(
                SimulationConfig.CreateDefault(),
                Path.Combine(biDirPath!, "simulation.json"));
            var projectConfig = JsonConfigLoader.Load(
                ProjectConfigDto.FromProjectConfig(definition.CreateDefaults()),
                Path.Combine(biDirPath!, ProjectPaths.ManifestFileName)).ToProjectConfig();

            var context = new ProjectContext("BiDirPipe", biDirPath, null, simConfig, projectConfig);

            // --check must pass (exit code 0 -> true) on BiDirPipe
            bool checkOk = WorkflowCommand.CheckProject(definition, context, explicitWorkflowPath: null);
            Assert.True(checkOk);

            // Load BiDirPipe workflow.json & build graph manifest
            Assert.True(WorkflowCommand.TryLoadWorkflow(context, null, out WorkflowConfig? workflow, out _));
            Assert.NotNull(workflow);

            WorkflowValidationResult validation = WorkflowValidator.Validate(
                workflow!, context, definition, SolverStageFactory.Default);
            Assert.True(validation.IsValid);

            WorkflowGraphManifest manifest = WorkflowGraphExporter.BuildManifest(workflow!, context, validation);
            Assert.Equal(2, manifest.Nodes.Count);
            Assert.Single(manifest.Edges);
            Assert.Equal(2, manifest.Nodes[0].Stages.Count); // CfdForward + CfdReverse

            // ASCII rendering
            string ascii = WorkflowGraphExporter.RenderAscii(manifest);
            Assert.Contains("bidir_opt", ascii);
            Assert.Contains("pick_best", ascii);
            Assert.Contains("CfdForward", ascii);
            Assert.Contains("CfdReverse", ascii);

            // Mermaid rendering with stage subgraph
            string mermaid = WorkflowGraphExporter.RenderMermaid(manifest);
            Assert.Contains("flowchart LR", mermaid);
            Assert.Contains("subgraph bidir_opt", mermaid);
            Assert.Contains("CfdForward", mermaid);
            Assert.Contains("CfdReverse", mermaid);
            Assert.Contains("bidir_opt -->", mermaid);

            // JSON rendering & workflow-graph.json file export
            string json = WorkflowGraphExporter.RenderJson(manifest);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                Assert.Equal("BiDirPipe", doc.RootElement.GetProperty("ProjectName").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("Nodes").GetArrayLength());
            }

            string graphFile = Path.Combine(_tempRoot, WorkflowGraphManifest.DefaultFileName);
            WorkflowGraphExporter.WriteGraphFile(graphFile, manifest);
            Assert.True(File.Exists(graphFile));

            // Invalid workflow must fail --check (return false -> exit code 1)
            string invalidWorkflowPath = Path.Combine(_tempRoot, "invalid_workflow.json");
            File.WriteAllText(invalidWorkflowPath, """
                {
                  "WorkflowName": "Broken",
                  "Steps": [
                    { "Id": "a", "Type": "Select", "InputStep": "b" },
                    { "Id": "b", "Type": "Select", "InputStep": "a" }
                  ]
                }
                """);
            bool invalidCheck = WorkflowCommand.CheckProject(definition, context, invalidWorkflowPath);
            Assert.False(invalidCheck);

            // BiDirPipeFitness GetRequiredMetrics stage awareness -- called through the interface, as the CLI does
            // (Phase 5.1: before re-declaring IFitnessCalculator the default interface method silently won)
            IFitnessCalculator fitness = new BiDirPipeFitness(projectConfig);
            Assert.Equal(
                new[] { "CfdForward_PressureDrop", "CfdReverse_PressureDrop" },
                fitness.GetRequiredMetrics(new[] { "CfdForward", "CfdReverse" }));
            Assert.Equal(
                new[] { "CfdForward_PressureDrop" },
                fitness.GetRequiredMetrics(new[] { "CfdForward" }));
        }
    }
}
