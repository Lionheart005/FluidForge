using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Solvers.Fem;
using FluidForge.Solvers.OpenFoam;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Small-improvements plan SI-3..SI-5: every OpenFOAM and CalculiX/Gmsh setting states where it ends up in the native
    /// input (single source of truth: the [Setting]/[NativeKey] attributes), renamed keys keep loading under their former
    /// names, and the generated map in schemas/ is in sync.
    /// </summary>
    public sealed class NativeSettingsTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ff_native_" + Guid.NewGuid().ToString("N"));

        public NativeSettingsTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        [Theory]
        [InlineData(typeof(OpenFoamOptions))]
        [InlineData(typeof(FemOptions))]
        public void Every_Setting_Declares_Where_It_Ends_Up(Type type)
        {
            var problems = new List<string>();
            foreach (PropertyInfo p in NativeSettings.SettingProperties(type))
            {
                SettingAttribute? s = p.GetCustomAttribute<SettingAttribute>();
                int keys = p.GetCustomAttributes<NativeKeyAttribute>().Count();
                if (s == null) problems.Add($"{p.Name}: no [Setting]");
                else if (s.Kind is SettingKind.Native or SettingKind.Derived && keys == 0) problems.Add($"{p.Name}: {s.Kind} without [NativeKey]");
                else if (s.Kind is SettingKind.FluidForgeOnly or SettingKind.Machine && keys > 0) problems.Add($"{p.Name}: {s.Kind} must not list native keys");
                else if (s.Kind is SettingKind.Derived or SettingKind.FluidForgeOnly && string.IsNullOrWhiteSpace(s.Note)) problems.Add($"{p.Name}: {s.Kind} needs a note that explains it");
            }
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        [Fact]
        public void Generated_Native_Keyword_Map_In_Schemas_Is_Up_To_Date()
        {
            string path = Path.Combine(ProjectPaths.ResolveRepositoryRoot()!, "schemas", NativeSettings.MapFileName);
            Assert.True(File.Exists(path), "schemas/native-keywords.json is missing: run --export-schemas.");
            JsonNode committed = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.True(JsonNode.DeepEquals(committed, InfoCommands.BuildNativeKeywordMap()),
                "schemas/native-keywords.json is out of date: run `dotnet run --project src/FluidForge -- --export-schemas`.");

            JsonObject layers = committed["solvers/openfoam.json"]!["Keys"]!["NRelaxIter"]!.AsObject();
            Assert.Equal("Native", layers["Kind"]!.GetValue<string>());
            Assert.Equal("addLayersControls.nRelaxIter", layers["Native"]![0]!["Key"]!.GetValue<string>());
            Assert.Equal("LayerRelaxIterations", layers["FormerNames"]![0]!.GetValue<string>());
        }

        [Fact]
        public void Schema_Describes_The_Native_Keyword_And_Accepts_Former_Names_As_Deprecated()
        {
            JsonObject schema = JsonSchemaGenerator.Generate(typeof(OpenFoamOptions));
            JsonObject props = schema["properties"]!.AsObject();
            Assert.Contains("system/controlDict → application", props["Application"]!["description"]!.GetValue<string>());
            Assert.True(props["Solver"]!["deprecated"]!.GetValue<bool>());
            Assert.Contains("FluidForge only", props["MaxMassBalanceErrorPercent"]!["description"]!.GetValue<string>());
        }

        private string Write(string name, string json)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllText(path, json);
            return path;
        }

        [Fact]
        public void Former_Names_Still_Load_Into_The_Renamed_Settings()
        {
            OpenFoamOptions of = JsonConfigLoader.Load(new OpenFoamOptions(), Write("openfoam.json",
                "{ \"Solver\": \"pimpleFoam\", \"LayerRelaxIterations\": 8, \"LayerRelaxedIterations\": 20, \"LayerMedialAxisIterations\": 10, \"SlipFeatureAngleDeg\": 30, \"MinMedialAxisAngleDeg\": 120 }"));
            Assert.Equal("pimpleFoam", of.Application);
            Assert.Equal(8, of.NRelaxIter);
            Assert.Equal(20, of.NRelaxedIter);
            Assert.Equal(10, of.NMedialAxisIter);
            Assert.Equal(30f, of.SlipFeatureAngle);
            Assert.Equal(120f, of.MinMedialAxisAngle);

            FemOptions fem = JsonConfigLoader.Load(new FemOptions(), Write("fem.json", "{ \"MeshSizeFromCurvature\": 12 }"));
            Assert.Equal(12, fem.CurvatureElementsPerCircle);

            // New names load directly.
            Assert.Equal("pimpleFoam", JsonConfigLoader.Load(new OpenFoamOptions(), Write("new.json", "{ \"Application\": \"pimpleFoam\" }")).Application);
        }

        [Fact]
        public void Setting_Both_The_Former_And_The_New_Name_Is_An_Error()
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                JsonConfigLoader.Load(new OpenFoamOptions(), Write("both.json", "{ \"Solver\": \"simpleFoam\", \"Application\": \"pimpleFoam\" }")));
            Assert.Contains("former name", ex.Message);
        }
    }
}
