using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Core;
using Xunit;

namespace FluidForge.Tests
{
    public class WorkerManifestTests
    {
        private static string RepoRoot
        {
            get
            {
                string? root = ProjectPaths.ResolveRepositoryRoot();
                Assert.NotNull(root);
                return root!;
            }
        }

        [Fact]
        public void Schema_Is_Valid_Draft202012_And_Declares_All_Required_Fields()
        {
            string schemaPath = Path.Combine(RepoRoot, "schemas", "worker-manifest.schema.json");
            Assert.True(File.Exists(schemaPath), $"Missing schema file: {schemaPath}");

            JsonObject? schema = JsonNode.Parse(File.ReadAllText(schemaPath)) as JsonObject;
            Assert.NotNull(schema);
            Assert.Equal(JsonSchemaGenerator.SchemaDraft202012, schema!["$schema"]?.GetValue<string>());
            Assert.False(schema["additionalProperties"]?.GetValue<bool>());

            string[] expectedRequired =
            {
                "schemaVersion",
                "name",
                "kind",
                "protocolVersion",
                "entrypoint",
                "cli",
                "capabilities",
                "inputs",
                "outputs",
                "hardware",
                "dependencies",
                "license",
                "execution"
            };

            HashSet<string> actualRequired = schema["required"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal);

            foreach (string key in expectedRequired)
                Assert.Contains(key, actualRequired);

            JsonObject properties = schema["properties"]!.AsObject();
            foreach (string key in expectedRequired)
                Assert.True(properties.ContainsKey(key), $"Schema properties missing required key '{key}'.");
            Assert.True(properties.ContainsKey("description"), "Schema properties should allow optional 'description'.");

            HashSet<string> kindEnum = properties["kind"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal);
            Assert.Equal(new[] { "optimizer", "topology", "solver", "surrogate" }.ToHashSet(StringComparer.Ordinal), kindEnum);

            HashSet<string> checkStyleEnum = properties["cli"]!["properties"]!["checkResponseStyle"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal);
            Assert.Equal(new[] { "status_ok", "bool_ok" }.ToHashSet(StringComparer.Ordinal), checkStyleEnum);

            HashSet<string> execDefaultEnum = properties["execution"]!["properties"]!["default"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToHashSet(StringComparer.Ordinal);
            Assert.Equal(new[] { "native", "docker", "apptainer" }.ToHashSet(StringComparer.Ordinal), execDefaultEnum);
        }

        [Fact]
        public void DiscoverAll_Finds_Exactly_The_Three_Worker_Manifests()
        {
            IReadOnlyList<WorkerManifest> manifests = WorkerManifest.DiscoverAll(RepoRoot);

            Assert.Equal(3, manifests.Count);
            HashSet<string> names = manifests.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(
                new[] { "botorch_worker", "pymoo_worker", "voxel_simp_langelaar" }.ToHashSet(StringComparer.Ordinal),
                names);
        }

        [Fact]
        public void All_Discovered_Manifests_Pass_Validation_With_Existing_Entrypoints()
        {
            IReadOnlyList<WorkerManifest> manifests = WorkerManifest.DiscoverAll(RepoRoot);
            Assert.NotEmpty(manifests);

            var byName = manifests.ToDictionary(m => m.Name, StringComparer.Ordinal);

            foreach (WorkerManifest manifest in manifests)
            {
                IReadOnlyList<string> errors = WorkerManifest.Validate(manifest, RepoRoot);
                Assert.True(
                    errors.Count == 0,
                    $"Manifest '{manifest.Name}' failed validation:\n  - " + string.Join("\n  - ", errors));
            }

            Assert.Equal("optimizer", byName["botorch_worker"].Kind);
            Assert.Equal("status_ok", byName["botorch_worker"].Cli.CheckResponseStyle);
            Assert.Equal("scripts/optimizers/botorch_worker.py", byName["botorch_worker"].Entrypoint);
            Assert.Equal("scripts/optimizers/environment_opt.yml", byName["botorch_worker"].Dependencies.CondaEnv);

            Assert.Equal("optimizer", byName["pymoo_worker"].Kind);
            Assert.Equal("status_ok", byName["pymoo_worker"].Cli.CheckResponseStyle);
            Assert.Equal("scripts/optimizers/pymoo_worker.py", byName["pymoo_worker"].Entrypoint);

            Assert.Equal("topology", byName["voxel_simp_langelaar"].Kind);
            Assert.Equal("bool_ok", byName["voxel_simp_langelaar"].Cli.CheckResponseStyle);
            Assert.Equal("scripts/topology/voxel_simp_langelaar.py", byName["voxel_simp_langelaar"].Entrypoint);
        }

        [Fact]
        public void Validate_Reports_Missing_Name_Unknown_Kind_Invalid_Execution_And_Missing_Entrypoint()
        {
            WorkerManifest validBase = WorkerManifest.LoadFromFile(
                Path.Combine(RepoRoot, "scripts", "optimizers", "botorch_worker.manifest.json"));

            // Missing name
            validBase.Name = "   ";
            Assert.Contains(WorkerManifest.Validate(validBase), e => e.Contains("name", StringComparison.OrdinalIgnoreCase));

            // Unknown kind
            validBase.Name = "botorch_worker";
            validBase.Kind = "invalid_kind";
            Assert.Contains(WorkerManifest.Validate(validBase), e => e.Contains("kind", StringComparison.OrdinalIgnoreCase));

            // Missing entrypoint on disk
            validBase.Kind = "optimizer";
            validBase.Entrypoint = "scripts/optimizers/does_not_exist.py";
            Assert.Contains(WorkerManifest.Validate(validBase, RepoRoot), e => e.Contains("does not exist", StringComparison.OrdinalIgnoreCase));

            // default not in supported
            validBase.Entrypoint = "scripts/optimizers/botorch_worker.py";
            validBase.Execution = new WorkerExecutionSpec
            {
                Default = "docker",
                Supported = new List<string> { "native" }
            };
            Assert.Contains(WorkerManifest.Validate(validBase), e => e.Contains("execution.default", StringComparison.OrdinalIgnoreCase));

            // Invalid checkResponseStyle
            validBase.Execution = new WorkerExecutionSpec
            {
                Default = "native",
                Supported = new List<string> { "native" }
            };
            validBase.Cli.CheckResponseStyle = "exit_only";
            Assert.Contains(WorkerManifest.Validate(validBase), e => e.Contains("checkResponseStyle", StringComparison.OrdinalIgnoreCase));

            // Non-positive minRamGb and empty lists
            validBase.Cli.CheckResponseStyle = "status_ok";
            validBase.Hardware.MinRamGb = 0;
            validBase.Capabilities.Clear();
            IReadOnlyList<string> multiErrors = WorkerManifest.Validate(validBase);
            Assert.Contains(multiErrors, e => e.Contains("minRamGb", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(multiErrors, e => e.Contains("capabilities", StringComparison.OrdinalIgnoreCase));
        }
    }
}
