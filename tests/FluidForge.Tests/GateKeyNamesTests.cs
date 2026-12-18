using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.OpenFoam;
using FluidForge.Solvers.Su2;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Small-improvements plan SI-2: the core's quality-gate and preset-owned key lists must name options that exist.
    /// Until 2026-12-18 they held <c>MaxMassBalanceError</c>, <c>MinBoundaryLayerCoverage</c>, <c>MaxAspectRatio</c> and
    /// <c>ConvergenceTolerance</c>, which exist nowhere, so loosening the real gate (<c>MaxMassBalanceErrorPercent</c>,
    /// <c>MinLayerCoveragePercent</c>, <c>LayerCoverageGate</c>) was neither reported nor graded <c>Exploration</c>.
    /// </summary>
    [Collection(ProcessWideStateCollection.Name)]
    public sealed class GateKeyNamesTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_gatekeys_" + Guid.NewGuid().ToString("N"));

        public GateKeyNamesTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private static readonly Dictionary<string, Type> SectionTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["solvers/openfoam.json"] = typeof(OpenFoamOptions),
            ["solvers/fem.json"] = typeof(FemOptions),
            ["simulation.json"] = typeof(SimulationConfig)
        };

        private static IEnumerable<string> MemberNames(Type type)
            => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name)
                .Concat(type.GetFields(BindingFlags.Public | BindingFlags.Instance).Select(f => f.Name));

        /// <summary>All public member names of the option types, including nested FluidForge option classes.</summary>
        private static HashSet<string> AllOptionMemberNames()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<Type>();
            var queue = new Queue<Type>(new[]
            {
                typeof(OpenFoamOptions), typeof(FemOptions), typeof(SimulationConfig),
                typeof(Su2SolverOptions), typeof(GmshMesherOptions), typeof(Gmsh2DMesherOptions)
            });
            while (queue.Count > 0)
            {
                Type t = queue.Dequeue();
                if (!seen.Add(t)) continue;
                foreach (MemberInfo m in t.GetMembers(BindingFlags.Public | BindingFlags.Instance))
                {
                    Type? mt = m switch { PropertyInfo p => p.PropertyType, FieldInfo f => f.FieldType, _ => null };
                    if (mt == null) continue;
                    names.Add(m.Name);
                    IEnumerable<Type> candidates = mt.IsGenericType ? mt.GetGenericArguments() : new[] { mt };
                    foreach (Type c in candidates.Select(c => Nullable.GetUnderlyingType(c) ?? c))
                        if (c.IsClass && c.Namespace?.StartsWith("FluidForge", StringComparison.Ordinal) == true) queue.Enqueue(c);
                }
            }
            return names;
        }

        [Fact]
        public void Every_Quality_Gate_Key_Names_An_Existing_Option()
        {
            HashSet<string> options = AllOptionMemberNames();
            List<string> unknown = WorkflowValidator.QualityGateKeyNames.Where(k => !options.Contains(k)).ToList();
            Assert.True(unknown.Count == 0, "Quality gate keys without an option of that name: " + string.Join(", ", unknown));
        }

        [Fact]
        public void Every_Preset_Owned_Key_Names_An_Option_Of_Its_File()
        {
            var unknown = new List<string>();
            foreach (var (file, keys) in WorkflowValidator.PresetOwnedKeys)
            {
                Assert.True(SectionTypes.TryGetValue(file, out Type? type), $"No option type mapped for {file}.");
                var members = new HashSet<string>(MemberNames(type!), StringComparer.OrdinalIgnoreCase);
                unknown.AddRange(keys.Where(k => !members.Contains(k)).Select(k => $"{file}: {k}"));
            }
            Assert.True(unknown.Count == 0, "Preset-owned keys without an option of that name: " + string.Join(", ", unknown));
        }

        // ------------------------------------------------------------------ behaviour (two-sided)

        private const string Fixture = FluidForge.Tests.Fixtures.SpecFixture.SpecFixtureProject.ProjectName;

        /// <summary>Copies the test-only fixture project (K11 criterion 7) into a temporary projects root.</summary>
        private string CopyFixture()
        {
            string source = Path.Combine(ProjectPaths.ResolveRepositoryRoot()!, "tests", "FluidForge.Tests", "Fixtures", Fixture);
            string target = Path.Combine(_root, "projects", Fixture);
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(source, file);
                if (rel.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" or ".control-room")) continue;
                string dest = Path.Combine(target, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
            return target;
        }

        private ProjectContext Load()
        {
            IProjectDefinition definition = ProjectRegistry.FromDefinitions(new IProjectDefinition[] { new FluidForge.Tests.Fixtures.SpecFixture.SpecFixtureProject() }).Resolve(Fixture);
            ProjectContext context = OptimizeCommand.LoadConfiguration(definition, Path.Combine(_root, "projects"));
            definition.CreateStages(context);
            return context;
        }

        private static ResultGradeReport Grade(ProjectContext context, List<PresetOverrideSummary> overrides)
            => ResultGrading.ForConfiguration(context.Simulation, context.Simulation.Stages, overrides);

        [Fact]
        public void Untouched_Project_Has_No_Gate_Override_And_Stays_Final()
        {
            CopyFixture();
            ProjectContext context = Load();
            List<PresetOverrideSummary> overrides = WorkflowValidator.CollectPresetOverrides(context);
            Assert.DoesNotContain(overrides, o => o.IsQualityGateOverride);
            Assert.Equal(ResultGrading.Final, Grade(context, overrides).Grade);
        }

        [Theory]
        [InlineData("\"MaxMassBalanceErrorPercent\": 50.0", "MaxMassBalanceErrorPercent")]
        [InlineData("\"MinLayerCoveragePercent\": 10.0", "MinLayerCoveragePercent")]
        [InlineData("\"LayerCoverageGate\": \"Warn\"", "LayerCoverageGate")]
        [InlineData("\"TreatUnconvergedAsFailed\": false", "TreatUnconvergedAsFailed")]
        public void Loosening_An_OpenFoam_Gate_Is_Reported_And_Graded_Exploration(string setting, string key)
        {
            string dir = CopyFixture();
            string of = Path.Combine(dir, "solvers", "openfoam.json");
            string text = File.ReadAllText(of);
            Assert.Contains("\"Density\"", text);
            File.WriteAllText(of, text.Replace("\"Density\"", setting + ",\n  \"Density\""));

            ProjectContext context = Load();
            List<PresetOverrideSummary> overrides = WorkflowValidator.CollectPresetOverrides(context);
            PresetOverrideSummary ov = Assert.Single(overrides, o => o.Key == key);
            Assert.True(ov.IsQualityGateOverride);
            ResultGradeReport grade = Grade(context, overrides);
            Assert.Equal(ResultGrading.Exploration, grade.Grade);
            Assert.Contains(grade.Reasons, r => r.Contains(key, StringComparison.Ordinal));
        }
    }
}
