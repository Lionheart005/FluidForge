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
using FluidForge.Solvers.Su2;
using FluidForge.Solvers.Common;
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
        [InlineData(typeof(Su2SolverOptions))]
        [InlineData(typeof(GmshMesherOptions))]
        [InlineData(typeof(Gmsh2DMesherOptions))]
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

        /// <summary>K4: the Control Room flags machine overrides of gates from this generated list.</summary>
        [Fact]
        public void Generated_Gate_Key_List_In_Schemas_Is_Up_To_Date()
        {
            string path = Path.Combine(ProjectPaths.ResolveRepositoryRoot()!, "schemas", InfoCommands.GateKeysFileName);
            Assert.True(File.Exists(path), "schemas/gate-keys.json is missing: run --export-schemas.");
            JsonNode committed = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.True(JsonNode.DeepEquals(committed, InfoCommands.BuildGateKeys()),
                "schemas/gate-keys.json is out of date: run `dotnet run --project src/FluidForge -- --export-schemas`.");
            Assert.Contains("MinLayerCoveragePercent", committed["GateKeys"]!.AsArray().Select(n => n!.GetValue<string>()));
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

        // ------------------------------------------------------------------ written values (native-values/*.json)

        [Fact]
        public void Su2_Config_Records_The_Written_Values_And_Every_Fixed_Line()
        {
            string runDir = Path.Combine(_dir, "run");
            Directory.CreateDirectory(runDir);
            string cfg = Path.Combine(runDir, "current_config.cfg");
            var options = new Su2SolverOptions { Dimensions = 2, FreestreamVelocity = 40f, CflNumber = 7.5f };
            Su2ConfigGenerator.Generate(cfg, "/tmp/Mesh_Gen1_Var2.su2", 0.05f, new SimulationConfig(), options);

            string text = File.ReadAllText(cfg);
            foreach (FixedNativeEntry e in Su2ConfigGenerator.FixedEntries)
                Assert.Matches($@"(?m)^\s*{e.Key}\s*=\s*{System.Text.RegularExpressions.Regex.Escape(e.Value)}\s*$", text);

            string recorded = Path.Combine(runDir, NativeValuesWriter.FolderName, "su2_Mesh_Gen1_Var2.json");
            Assert.True(File.Exists(recorded));
            JsonObject record = JsonNode.Parse(File.ReadAllText(recorded))!.AsObject();
            Assert.Equal("SU2", record["Tool"]!.GetValue<string>());
            JsonNode cfl = record["Values"]!.AsArray().First(v => v!["Setting"]!.GetValue<string>() == "CflNumber")!;
            Assert.Equal("7.5", cfl["Written"]!.GetValue<string>());
            Assert.All(record["Fixed"]!.AsArray(), f => Assert.Equal(f!["Expected"]!.GetValue<string>(), f["Written"]!.GetValue<string>()));
        }

        [Fact]
        public void Foam_Dictionary_Reader_Resolves_Nested_Paths_Placeholders_And_Lists()
        {
            const string dict = @"/* header */
FoamFile { version 2.0; format ascii; }
castellatedMeshControls
{
    refinementSurfaces { geometry.stl { level (1 3); } }
    maxLocalCells 4000000; // comment
}
addLayersControls
{
    layers { ""wall"" { nSurfaceLayers 7; } }
    expansionRatio  1.15;
}
#include ""other""
solvers { ""(U|k)"" { solver smoothSolver; } p { $p; } }
";
            Dictionary<string, object> root = NativeValuesWriter.FoamDictionary.Parse(dict);
            var ph = new Dictionary<string, string> { ["<wall>"] = "wall" };
            Assert.Equal("7", NativeValuesWriter.FoamDictionary.Lookup(root, "addLayersControls.layers.<wall>.nSurfaceLayers", ph));
            Assert.Equal("1.15", NativeValuesWriter.FoamDictionary.Lookup(root, "addLayersControls.expansionRatio", ph));
            Assert.Equal("4000000", NativeValuesWriter.FoamDictionary.Lookup(root, "castellatedMeshControls.maxLocalCells", ph));
            Assert.Equal("smoothSolver", NativeValuesWriter.FoamDictionary.Lookup(root, "solvers.\"(U|k)\".solver", ph));
            Assert.Null(NativeValuesWriter.FoamDictionary.Lookup(root, "addLayersControls.layers", ph)); // a dictionary, not a value
            Assert.Null(NativeValuesWriter.FoamDictionary.Lookup(root, "blocks (cell counts)", ph));    // descriptive key
            Assert.Equal("0.25", NativeValuesWriter.ExtractGeo("Mesh.MeshSizeMin = 0.5;\nMesh.MeshSizeMin = 0.25;\n", "Mesh.MeshSizeMin"));
            Assert.Equal("*STATIC, SOLVER=PASTIX", NativeValuesWriter.ExtractInp("*STEP\n*STATIC, SOLVER=PASTIX\n1., 1.\n", "*STATIC, SOLVER="));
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
