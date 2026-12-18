using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>Phase 6 (6A.6): agent logbook contract (schema, status.md headings, entries.jsonl rules).</summary>
    public sealed class LogbookContractTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_logbook_" + Guid.NewGuid().ToString("N"));

        public LogbookContractTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private static string RepoRoot => ProjectPaths.ResolveRepositoryRoot()!;

        [Fact]
        public void Valid_Entry_Passes_And_Every_Rule_Is_Enforced()
        {
            Assert.Empty(LogbookContract.ValidateEntry(
                "{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"SpecChange\",\"title\":\"Relaxed stress limit\",\"text\":\"Material is LPBF AlSi10Mg.\",\"specVersion\":\"v2\",\"variantIds\":[\"Gen3_Var2\"],\"attachments\":[\"stress.png\"]}"));

            Assert.Contains(LogbookContract.ValidateEntry("{not json"), p => p.StartsWith("not valid JSON"));
            Assert.Contains(LogbookContract.ValidateEntry("{\"timestamp\":\"yesterday\",\"type\":\"Idea\",\"title\":\"a\",\"text\":\"b\"}"), p => p.StartsWith("timestamp"));
            Assert.Contains(LogbookContract.ValidateEntry("{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"Chat\",\"title\":\"a\",\"text\":\"b\"}"), p => p.StartsWith("type"));
            Assert.Contains(LogbookContract.ValidateEntry($"{{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"Idea\",\"title\":\"{new string('x', 81)}\",\"text\":\"b\"}}"), p => p.Contains("max 80"));
            Assert.Contains(LogbookContract.ValidateEntry($"{{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"Idea\",\"title\":\"a\",\"text\":\"{new string('x', 601)}\"}}"), p => p.Contains("max 600"));
            Assert.Contains(LogbookContract.ValidateEntry("{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"SpecChange\",\"title\":\"a\",\"text\":\"b\"}"), p => p.Contains("need specVersion"));
            Assert.Contains(LogbookContract.ValidateEntry("{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"Idea\",\"title\":\"a\",\"text\":\"b\",\"attachments\":[\"../../etc/passwd.png\"]}"), p => p.StartsWith("attachments"));
            Assert.Contains(LogbookContract.ValidateEntry("{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"Idea\",\"title\":\"a\",\"text\":\"b\",\"mood\":\"great\"}"), p => p.Contains("unknown field"));
        }

        [Fact]
        public void Status_Template_Is_Valid_And_Missing_Headings_Or_Long_Text_Are_Reported()
        {
            string template = File.ReadAllText(Path.Combine(RepoRoot, "docs", "templates", "logbook-status.template.md"));
            Assert.Empty(LogbookContract.ValidateStatus(template));

            Assert.Contains(LogbookContract.ValidateStatus("## Current goal\nx\n## Next step\ny"), p => p.Contains("Last result"));
            string longText = "## Current goal\n" + string.Join(" ", Enumerable.Repeat("word", 200))
                              + "\n## What is being tested and why\n## Last result\n## Next step\n## Questions for you\nNone";
            Assert.Contains(LogbookContract.ValidateStatus(longText), p => p.Contains("max 150"));
        }

        [Fact]
        public void Schema_File_Encodes_The_Same_Limits_As_The_Validator()
        {
            JsonObject schema = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot, "schemas", "logbook.schema.json")))!;
            JsonNode props = schema["properties"]!;
            Assert.Equal(LogbookContract.MaxTitleLength, props["title"]!["maxLength"]!.GetValue<int>());
            Assert.Equal(LogbookContract.MaxTextLength, props["text"]!["maxLength"]!.GetValue<int>());
            Assert.Equal(LogbookContract.EntryTypes, ((JsonArray)props["type"]!["enum"]!).Select(n => n!.GetValue<string>()));
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        }

        [Fact]
        public void Project_Check_Reports_Invalid_Lines_And_Missing_Media()
        {
            string dir = ControlRoomPaths.LogbookDirectory(_root);
            Directory.CreateDirectory(Path.Combine(dir, ControlRoomPaths.LogbookMediaDirectoryName));
            File.WriteAllText(Path.Combine(dir, ControlRoomPaths.LogbookMediaDirectoryName, "ok.png"), "x");
            File.WriteAllLines(Path.Combine(dir, ControlRoomPaths.LogbookEntriesFileName), new[]
            {
                "{\"timestamp\":\"2026-12-18T03:12:00Z\",\"type\":\"Result\",\"title\":\"a\",\"text\":\"b\",\"attachments\":[\"ok.png\"]}",
                "",
                "{\"timestamp\":\"2026-12-18T03:13:00Z\",\"type\":\"Result\",\"title\":\"a\",\"text\":\"b\",\"attachments\":[\"missing.svg\"]}",
                "{\"type\":\"Idea\"}"
            });
            var warnings = LogbookContract.CheckProject(_root);
            Assert.Contains(warnings, w => w.Contains("line 3") && w.Contains("missing.svg"));
            Assert.Contains(warnings, w => w.Contains("line 4") && w.Contains("title is required"));
            Assert.DoesNotContain(warnings, w => w.Contains("line 1"));
            Assert.Empty(LogbookContract.CheckProject(Path.Combine(_root, "none")));
        }
    }
}
