using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Core;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 6 (6A.3): C# side of the Engineering Inspection Sheet (request building, parameter ranking, thumbnail jobs,
    /// CLI flags). Does not need Python: the renderer itself is tested by
    /// <c>scripts/visualization/test_render_inspection_sheet.py</c> in the opt-py environment.
    /// </summary>
    public sealed class InspectionCommandTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_inspect_" + Guid.NewGuid().ToString("N"));

        public InspectionCommandTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        [Fact]
        public void Cli_Parses_Render_Inspect_And_Thumbnail_Flags()
        {
            CliArguments a = CliArguments.Parse(new[] { "TwoTierRing", "--smoke-test", "--render" });
            Assert.True(a.SmokeTest && a.Render && !a.Inspect);
            Assert.True(CliArguments.Parse(new[] { "--inspect", "TwoTierRing" }).Inspect);
            Assert.True(CliArguments.Parse(new[] { "TwoTierRing", "--thumbnails" }).Thumbnails);
            Assert.True(CliArguments.Parse(new[] { "TwoTierRing", "--diagnose" }).Diagnose);
        }

        [Fact]
        public void Strip_Parameters_Are_Ranked_By_Smoke_Test_Sensitivity()
        {
            var report = new SmokeTestReport
            {
                Sensitivities = new List<SmokeTestSensitivityResult>
                {
                    new() { ParameterName = "B", MaxMetricRelativeDelta = 0.02 },
                    new() { ParameterName = "A", MaxMetricRelativeDelta = 0.20 },
                    new() { ParameterName = "Fixed", MaxMetricRelativeDelta = 0.90 },
                    new() { ParameterName = "C", MaxMetricRelativeDelta = 0.02, MaxBBoxDelta = 3 },
                    new() { ParameterName = "D", MaxMetricRelativeDelta = double.NaN }
                }
            };
            var project = new ProjectConfig
            {
                ParameterBounds = new Dictionary<string, (float Min, float Max)>
                {
                    ["A"] = (0, 1), ["B"] = (0, 1), ["C"] = (0, 1), ["D"] = (0, 1), ["Fixed"] = (2, 2)
                }
            };
            Assert.Equal(new[] { "A", "C", "B", "D" }, InspectionCommand.RankParameters(report, project).ToArray());
        }

        [Fact]
        public void Geometry_Json_Carries_Patches_Zones_Solid_And_Scale()
        {
            string stl = Path.Combine(_root, "m.stl");
            string inlet = Path.Combine(_root, "m_inlet.stl");
            string solid = Path.Combine(_root, "m_solid.stl");
            File.WriteAllText(stl, "solid x\nendsolid x\n");
            File.WriteAllText(inlet, "solid x\nendsolid x\n");
            File.WriteAllText(solid, "solid x\nendsolid x\n");
            var probe = new SmokeTestProbeResult
            {
                Label = "Base",
                GeometryPath = stl,
                Parameters = new Dictionary<string, float> { ["WallMm"] = 2f },
                Patches = new Dictionary<string, string> { ["inlet"] = inlet, ["missing"] = Path.Combine(_root, "nope.stl") },
                NamedGeometries = new Dictionary<string, string> { ["geometry.solid"] = solid },
                Zones = new List<BoundaryZoneSpec>
                {
                    new("clamp", BoundaryZoneRole.Mount, BoundaryZoneShape.Cylinder, new Vector3(1, 2, 3), Vector3.UnitZ, RadiusMm: 5f, LengthMm: 2f)
                },
                ScaleToMm = 2f
            };
            JsonObject g = InspectionCommand.Geometry(probe);
            Assert.Equal(Path.GetFullPath(stl), g["stl"]!.GetValue<string>());
            Assert.Equal(Path.GetFullPath(solid), g["solid"]!.GetValue<string>());
            Assert.Single((JsonObject)g["patches"]!); // the missing patch file is skipped
            JsonNode zone = ((JsonArray)g["zones"]!).Single()!;
            Assert.Equal("Mount", zone["Role"]!.GetValue<string>());
            Assert.Equal("Cylinder", zone["Shape"]!.GetValue<string>());
            Assert.Equal(10f, zone["RadiusMm"]!.GetValue<float>()); // scaled to mm
            Assert.Equal(6f, zone["Origin"]![2]!.GetValue<float>());
            Assert.Equal(1f, zone["Axis"]![2]!.GetValue<float>());  // directions are not scaled
        }

        [Fact]
        public void Thumbnail_Jobs_Cover_Existing_Stls_Once_And_Skip_Rendered_Ones()
        {
            string dir = Path.Combine(_root, "results", "P");
            Directory.CreateDirectory(Path.Combine(dir, InspectionCommand.ThumbnailDirectoryName));
            File.WriteAllText(Path.Combine(dir, "a.stl"), "solid\nendsolid\n");
            File.WriteAllText(Path.Combine(dir, "b.stl"), "solid\nendsolid\n");
            File.WriteAllText(Path.Combine(dir, "results.csv"),
                "Iteration;Variant;Fitness;StlPath;MeshPath;SimulationFailed;Disqualified;Feasible;FailedStage;FidelityLevel;ResultGrade\n"
                + $"1;1;1;{Path.Combine(dir, "a.stl")};;0;0;1;None;High;Exploration\n"
                + "1;2;1;b.stl;;0;0;1;None;Coarse;Exploration\n"
                + $"1;3;1;{Path.Combine(dir, "gone.stl")};;1;0;0;Mesh;High;Exploration\n");
            File.WriteAllText(Path.Combine(dir, InspectionCommand.ThumbnailDirectoryName, "Gen1_Var1.png"), "png");

            var jobs = InspectionCommand.ThumbnailJobs(dir);
            var job = Assert.Single(jobs);
            Assert.EndsWith("b.stl", job.Stl);
            Assert.EndsWith(Path.Combine(InspectionCommand.ThumbnailDirectoryName, "Gen1_Var2_Coarse.png"), job.Out);
        }

        [Fact]
        public void Renderer_Script_Is_Found_In_The_Repository()
        {
            string? script = InspectionCommand.ResolveScript();
            Assert.NotNull(script);
            Assert.EndsWith(Path.Combine("visualization", "render_inspection_sheet.py"), script);
        }
    }
}
