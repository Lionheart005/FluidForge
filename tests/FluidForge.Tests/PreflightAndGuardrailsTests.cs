using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluidForge.Cli;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>WP 7.5.2: DesignFreedom, design-space variation metrics, <c>--preflight</c> and agent entry files.</summary>
    public sealed class PreflightAndGuardrailsTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_preflight_" + Guid.NewGuid().ToString("N"));

        public PreflightAndGuardrailsTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private static string RepoRoot => ProjectPaths.ResolveRepositoryRoot() ?? throw new InvalidOperationException("repo root");

        // ---- DesignFreedom ------------------------------------------------------------------------------------------

        [Fact]
        public void DesignFreedom_Roundtrips_And_Is_Omitted_When_Null()
        {
            var brief = new ProjectBrief { ProjectName = "P", DesignFreedom = 3 };
            string json = JsonSerializer.Serialize(brief, ControlRoomFiles.WriteOptions);
            Assert.Contains("\"DesignFreedom\": 3", json);
            Assert.Equal(3, JsonSerializer.Deserialize<ProjectBrief>(json, ControlRoomFiles.ReadOptions)!.DesignFreedom);

            string without = JsonSerializer.Serialize(new ProjectBrief { ProjectName = "P" }, ControlRoomFiles.WriteOptions);
            Assert.DoesNotContain("DesignFreedom", without);
        }

        [Fact]
        public void Old_Brief_Without_DesignFreedom_Reads_As_Null()
        {
            string dir = ControlRoomPaths.DirectoryFor(_root);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ControlRoomPaths.BriefFileName),
                "{ \"SchemaVersion\": 1, \"ProjectName\": \"Old\", \"ProblemStatement\": \"x\", \"PhysicsIntent\": \"InternalCfd\" }");
            ProjectBrief? brief = ControlRoomFiles.TryReadBrief(_root);
            Assert.NotNull(brief);
            Assert.Null(brief!.DesignFreedom);
        }

        [Fact]
        public void DesignFreedom_Is_Not_Part_Of_The_Lock_And_Schema_Accepts_It()
        {
            Assert.Null(typeof(ConstraintsLock).GetProperty("DesignFreedom"));
            JsonObject schema = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot, "schemas", "project-brief.schema.json")))!.AsObject();
            Assert.Equal("integer", schema["properties"]!["DesignFreedom"]!["type"]!.GetValue<string>());
            Assert.DoesNotContain("DesignFreedom", schema["required"]?.ToJsonString() ?? "");
            Assert.DoesNotContain("DesignFreedom", File.ReadAllText(Path.Combine(RepoRoot, "schemas", "constraints-lock.schema.json")));
        }

        // ---- Printer (WP 7.5.4) -------------------------------------------------------------------------------------

        [Fact]
        public void Printer_Roundtrips_Is_Omitted_When_Null_And_Is_Not_Part_Of_The_Lock()
        {
            var brief = new ProjectBrief
            {
                ProjectName = "P",
                Printer = new BriefPrinter { PresetName = "X1", Process = "FDM", NozzleDiameterMm = 0.4f, LineWidthMm = 0.45f, BuildDirection = "+Z" }
            };
            string json = JsonSerializer.Serialize(brief, ControlRoomFiles.WriteOptions);
            Assert.Contains("\"Printer\"", json);
            Assert.DoesNotContain("MinThicknessMm", json);
            BriefPrinter back = JsonSerializer.Deserialize<ProjectBrief>(json, ControlRoomFiles.ReadOptions)!.Printer!;
            Assert.Equal("X1", back.PresetName);
            Assert.Equal("FDM", back.Process);
            Assert.Equal(0.4f, back.NozzleDiameterMm);
            Assert.Equal(0.45f, back.LineWidthMm);
            Assert.Equal("+Z", back.BuildDirection);
            Assert.Null(back.MinThicknessMm);
            Assert.Null(back.BuildVolumeMm);

            Assert.DoesNotContain("Printer", JsonSerializer.Serialize(new ProjectBrief { ProjectName = "P" }, ControlRoomFiles.WriteOptions));

            string dir = ControlRoomPaths.DirectoryFor(_root);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ControlRoomPaths.BriefFileName),
                "{ \"SchemaVersion\": 1, \"ProjectName\": \"Old\", \"ProblemStatement\": \"x\", \"PhysicsIntent\": \"InternalCfd\" }");
            Assert.Null(ControlRoomFiles.TryReadBrief(_root)!.Printer);

            Assert.Null(typeof(ConstraintsLock).GetProperty("Printer"));
            Assert.DoesNotContain("Printer", File.ReadAllText(Path.Combine(RepoRoot, "schemas", "constraints-lock.schema.json")));
        }

        // ---- DesignVariationAnalyzer --------------------------------------------------------------------------------

        private static IEnumerable<StlTriangle> Box(Vector3 min, Vector3 max, bool inward = false)
        {
            Vector3 P(int i) => new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
            int[][] faces =
            {
                new[] { 0, 2, 3, 1 }, new[] { 4, 5, 7, 6 }, new[] { 0, 1, 5, 4 },
                new[] { 2, 6, 7, 3 }, new[] { 0, 4, 6, 2 }, new[] { 1, 3, 7, 5 }
            };
            foreach (int[] f in faces)
            {
                var a = new StlTriangle(P(f[0]), P(f[1]), P(f[2]));
                var b = new StlTriangle(P(f[0]), P(f[2]), P(f[3]));
                yield return inward ? new StlTriangle(a.A, a.C, a.B) : a;
                yield return inward ? new StlTriangle(b.A, b.C, b.B) : b;
            }
        }

        private static StlVariationMeasurement Cube(float size) => DesignVariationAnalyzer.Measure(Box(Vector3.Zero, new Vector3(size)).ToList());

        private static StlVariationMeasurement Hollow(float cavity)
            => DesignVariationAnalyzer.Measure(Box(Vector3.Zero, new Vector3(10)).Concat(Box(new Vector3(5 - cavity / 2), new Vector3(5 + cavity / 2), inward: true)).ToList());

        [Fact]
        public void Measure_Computes_Volume_Area_And_Watertightness()
        {
            StlVariationMeasurement m = Cube(10);
            Assert.True(m.Watertight);
            Assert.Equal(0, m.OpenEdges);
            Assert.Equal(1000, m.VolumeMm3, 3);
            Assert.Equal(600, m.SurfaceAreaMm2, 3);
            Assert.Equal(1000, m.BBoxVolumeMm3, 3);
        }

        [Fact]
        public void High_Variation_Is_Reported_Per_Parameter_And_Overall()
        {
            DesignVariation v = DesignVariationAnalyzer.Analyze(Cube(10), new[] { new VariationRow("SizeMm", Cube(5), Cube(20)) });
            Assert.Equal(3, v.SampleCount);
            Assert.Equal((8000 - 125) / 1000.0 * 100, v.VolumeSpreadPct, 2);
            Assert.Equal((2400 - 150) / 600.0 * 100, v.SurfaceAreaSpreadPct, 2);
            Assert.True(v.ShapeDeviationPct > 10);
            Assert.Equal(new[] { v.VolumeSpreadPct, v.SurfaceAreaSpreadPct, v.BBoxVolumeSpreadPct, v.ShapeDeviationPct }.Max(), v.EffectiveSpreadPct);
            Assert.Equal(2, v.ExtremeWatertightCount);
            Assert.Equal(2, v.ExtremeTotalCount);
            Assert.Equal("SizeMm", Assert.Single(v.PerParameter).Parameter);
        }

        [Fact]
        public void Constant_BBox_With_Changing_Interior_Is_Still_Detected()
        {
            DesignVariation v = DesignVariationAnalyzer.Analyze(Hollow(4), new[] { new VariationRow("CavityMm", Hollow(2), Hollow(6)) });
            Assert.Equal(0, v.BBoxVolumeSpreadPct, 6);
            Assert.True(v.VolumeSpreadPct > 0);
            Assert.True(v.SurfaceAreaSpreadPct > 0);
            Assert.True(v.PerParameter[0].ShapeDeviationPct > 0);
            Assert.Equal(2, v.ExtremeWatertightCount);
        }

        [Fact]
        public void Identical_Extremes_Give_Zero_Spread()
        {
            DesignVariation v = DesignVariationAnalyzer.Analyze(Cube(10), new[] { new VariationRow("DeadParam", Cube(10), Cube(10)) });
            Assert.Equal(0, v.EffectiveSpreadPct, 6);
        }

        [Fact]
        public void Non_Watertight_Extreme_Is_Counted()
        {
            StlVariationMeasurement open = DesignVariationAnalyzer.Measure(Box(Vector3.Zero, new Vector3(12)).Skip(1).ToList());
            Assert.False(open.Watertight);
            Assert.True(open.OpenEdges > 0);
            DesignVariation v = DesignVariationAnalyzer.Analyze(Cube(10), new[] { new VariationRow("WallMm", Cube(8), open) });
            Assert.Equal(1, v.ExtremeWatertightCount);
            Assert.Equal(2, v.ExtremeTotalCount);
            Assert.False(v.PerParameter[0].MaxWatertight);
            Assert.Equal(PreflightCommand.Outcome.Warn, PreflightCommand.VariationItem(v).Outcome);
            Assert.Equal(PreflightCommand.Outcome.Warn, PreflightCommand.VariationItem(v, designFreedom: 4).Outcome);
            PreflightCommand.Item wildPartial = PreflightCommand.VariationItem(v, designFreedom: 5);
            Assert.Equal(PreflightCommand.Outcome.Pass, wildPartial.Outcome);
            Assert.Contains("acceptable at freedom level 5", wildPartial.Detail);

            DesignVariation allOpen = DesignVariationAnalyzer.Analyze(Cube(10), new[] { new VariationRow("WallMm", open, open) });
            Assert.Equal(PreflightCommand.Outcome.Warn, PreflightCommand.VariationItem(allOpen, designFreedom: 5).Outcome);
        }

        [Fact]
        public void Fallback_Summary_Is_Written_From_Request_Stls_Without_Pyvista()
        {
            string Write(string name, float size)
            {
                string path = Path.Combine(_root, name + ".stl");
                StlWriter.WriteBinary(path, Box(Vector3.Zero, new Vector3(size)).ToList());
                return path;
            }
            JsonObject G(string stl) => new() { ["label"] = Path.GetFileNameWithoutExtension(stl), ["stl"] = stl, ["scale"] = 1.0f };
            var request = new JsonObject
            {
                ["project"] = "Demo",
                ["main"] = G(Write("nominal", 10)),
                ["strip"] = new JsonArray(new JsonObject { ["parameter"] = "SizeMm", ["min"] = G(Write("min", 8)), ["max"] = G(Write("max", 12)) })
            };
            string summaryPath = Path.Combine(_root, "inspection", InspectionCommand.SummaryFileName);
            DesignVariation? v = InspectionCommand.WriteFallbackSummary(request, summaryPath);

            Assert.NotNull(v);
            JsonObject summary = JsonNode.Parse(File.ReadAllText(summaryPath))!.AsObject();
            Assert.Equal(10, summary["BoundingBoxMm"]!["X"]!.GetValue<double>(), 3);
            Assert.True(summary["Watertight"]!.GetValue<bool>());
            Assert.Equal("SizeMm", summary["StripParameters"]![0]!.GetValue<string>());
            JsonObject variation = summary["Variation"]!.AsObject();
            foreach (string key in new[] { "SampleCount", "VolumeSpreadPct", "SurfaceAreaSpreadPct", "BBoxVolumeSpreadPct", "ShapeDeviationPct",
                                           "EffectiveSpreadPct", "ExtremeWatertightCount", "ExtremeTotalCount", "PerParameter" })
                Assert.True(variation.ContainsKey(key), key);
            Assert.Equal(3, variation["SampleCount"]!.GetValue<int>());
            JsonObject row = variation["PerParameter"]![0]!.AsObject();
            foreach (string key in new[] { "Parameter", "VolumeSpreadPct", "SurfaceAreaSpreadPct", "BBoxVolumeSpreadPct", "ShapeDeviationPct", "MinWatertight", "MaxWatertight" })
                Assert.True(row.ContainsKey(key), key);
        }

        [Fact]
        public void Fallback_Summary_Contains_Parameters_And_Boundary_Zones()
        {
            string stl = Path.Combine(_root, "nominal.stl");
            StlWriter.WriteBinary(stl, Box(Vector3.Zero, new Vector3(10)).ToList());
            string inlet = Path.Combine(_root, "inlet.stl");
            StlWriter.WriteBinary(inlet, Box(Vector3.Zero, new Vector3(1)).ToList());
            var request = new JsonObject
            {
                ["project"] = "Demo",
                ["main"] = new JsonObject
                {
                    ["label"] = "Base", ["stl"] = stl, ["scale"] = 1.0f,
                    ["patches"] = new JsonObject { ["inlet"] = inlet, ["wall"] = stl, ["outlet_missing"] = Path.Combine(_root, "nope.stl") },
                    ["zones"] = new JsonArray(
                        new JsonObject { ["Name"] = "clamp_b", ["Role"] = "Mount", ["Shape"] = "Box" },
                        new JsonObject { ["Name"] = "clamp_a", ["Role"] = "Mount", ["Shape"] = "Box" },
                        new JsonObject { ["Name"] = "tip", ["Role"] = "Load", ["Shape"] = "Box" }),
                    ["parameters"] = new JsonObject { ["WallMm"] = 2.0f, ["LengthMm"] = 60.0f }
                },
                ["strip"] = new JsonArray()
            };
            string summaryPath = Path.Combine(_root, "inspection", InspectionCommand.SummaryFileName);
            InspectionCommand.WriteFallbackSummary(request, summaryPath);
            JsonObject summary = JsonNode.Parse(File.ReadAllText(summaryPath))!.AsObject();

            JsonObject parameters = summary["Parameters"]!.AsObject();
            Assert.Equal(new[] { "LengthMm", "WallMm" }, parameters.Select(kv => kv.Key).ToArray());
            Assert.Equal(60.0, parameters["LengthMm"]!.GetValue<double>(), 3);

            JsonArray zones = summary["BoundaryZones"]!.AsArray();
            Assert.Equal(new[] { "Inlet", "Load", "Mount" }, zones.Select(z => z!["Role"]!.GetValue<string>()).ToArray());
            JsonObject mount = zones[2]!.AsObject();
            Assert.Equal("Fixed support", mount["Label"]!.GetValue<string>());
            Assert.Equal("#D55E00", mount["Color"]!.GetValue<string>());
            Assert.Equal(new[] { "clamp_a", "clamp_b" }, mount["Names"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
            Assert.Equal("#0072B2", zones[0]!["Color"]!.GetValue<string>());
        }

        // ---- PreflightCommand -----------------------------------------------------------------------------------------

        [Fact]
        public void Preflight_Flag_Is_Parsed()
        {
            Assert.True(CliArguments.Parse(new[] { "Demo", "--preflight" }).Preflight);
            Assert.False(CliArguments.Parse(new[] { "Demo", "--check" }).Preflight);
        }

        [Fact]
        public void Document_Check_Warns_For_Missing_Empty_And_Template_Files()
        {
            Assert.Equal(PreflightCommand.Outcome.Warn, PreflightCommand.CheckDocument("d", Path.Combine(_root, "missing.md")).Outcome);

            string empty = Path.Combine(_root, "empty.md");
            File.WriteAllText(empty, "  \n");
            Assert.Equal(PreflightCommand.Outcome.Warn, PreflightCommand.CheckDocument("d", empty).Outcome);

            foreach (string template in new[] { "design_summary.template.md", "logbook-status.template.md" })
            {
                string copy = Path.Combine(_root, template);
                File.Copy(Path.Combine(RepoRoot, "docs", "templates", template), copy);
                PreflightCommand.Item item = PreflightCommand.CheckDocument(template, copy);
                Assert.Equal(PreflightCommand.Outcome.Warn, item.Outcome);
                Assert.Contains("placeholder", item.Detail);
            }
        }

        [Fact]
        public void Document_Check_Passes_For_Filled_In_Files()
        {
            string status = Path.Combine(_root, "status.md");
            File.WriteAllText(status, "## Current goal\n\nLower the pressure drop by 10 %.\n\n## Next step\n\nRun --preflight.\n");
            Assert.Equal(PreflightCommand.Outcome.Pass, PreflightCommand.CheckDocument("status", status).Outcome);
        }

        [Fact]
        public void Checklist_Exits_1_Only_On_Failure()
        {
            var output = new StringWriter();
            int warnOnly = PreflightCommand.Finish(new[]
            {
                new PreflightCommand.Item(PreflightCommand.Outcome.Pass, "check", "ok"),
                new PreflightCommand.Item(PreflightCommand.Outcome.Warn, "design_summary.md", "missing")
            }, output);
            Assert.Equal(0, warnOnly);
            Assert.Contains("[PASS] check", output.ToString());
            Assert.Contains("[WARN] design_summary.md", output.ToString());

            int failed = PreflightCommand.Finish(new[] { new PreflightCommand.Item(PreflightCommand.Outcome.Fail, "check", "--check failed") }, new StringWriter());
            Assert.Equal(1, failed);
        }

        // ---- Agent entry files ----------------------------------------------------------------------------------------

        [Fact]
        public void Agents_And_Claude_Md_Exist_And_Point_To_The_Workflow()
        {
            string agents = File.ReadAllText(Path.Combine(RepoRoot, "AGENTS.md"));
            string claude = File.ReadAllText(Path.Combine(RepoRoot, "CLAUDE.md"));
            foreach (string needle in new[] { "docs/agent-playbook.md", "AGENT_BRIEF.md", "attachments/", "logbook/status.md", "logbook/entries.jsonl", "design_summary.md", "--preflight" })
                Assert.Contains(needle, agents);
            Assert.Contains("AGENTS.md", claude);
            Assert.True(claude.Split('\n').Length <= 10);
        }
    }
}
