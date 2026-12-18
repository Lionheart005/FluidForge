using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluidForge.Core;
using FluidForge.Core.ControlRoom;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>Phase 6 (6A.1): <c>.control-room/</c> file contract, schemas and agent documentation.</summary>
    public sealed class ControlRoomContractTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_cr_contract_" + Guid.NewGuid().ToString("N"));

        public ControlRoomContractTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        private static string RepoRoot => ProjectPaths.ResolveRepositoryRoot() ?? throw new InvalidOperationException("repo root");

        [Fact]
        public void Project_Without_Control_Room_Folder_Reads_As_Absent()
        {
            Assert.Null(ControlRoomFiles.TryReadBrief(_root));
            Assert.Null(ControlRoomFiles.TryReadLock(_root));
            Assert.Empty(ControlRoomFiles.ReadApprovals(_root).Decisions);
            Assert.Null(ControlRoomFiles.TryReadLock(null));
        }

        [Fact]
        public void Brief_Lock_And_Approvals_Parse_With_Comments_And_Case_Insensitive_Keys()
        {
            string dir = ControlRoomPaths.DirectoryFor(_root);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ControlRoomPaths.BriefFileName), @"{
              // engineer's brief
              ""projectName"": ""Valve"",
              ""ProblemStatement"": ""Minimize pressure drop"",
              ""Objectives"": [ { ""Name"": ""PressureDrop"", ""Direction"": ""Minimize"", ""Weight"": 1, ""Unit"": ""Pa"" } ],
              ""Constraints"": [ { ""Name"": ""MaxVonMisesMPa"", ""Kind"": ""AtMost"", ""Limit"": ""160"" } ],
              ""Baseline"": { ""Mode"": ""Parameters"", ""Parameters"": { ""Length"": 42 } },
              ""SpecChangePolicy"": ""ApprovalRequired"",
            }");
            File.WriteAllText(Path.Combine(dir, ControlRoomPaths.LockFileName),
                @"{ ""Project"": ""Valve"", ""SpecChangePolicy"": ""ApprovalRequired"", ""Constraints"": [ { ""Name"": ""MaxVonMisesMPa"", ""Limit"": 160 } ] }");
            File.WriteAllText(Path.Combine(dir, ControlRoomPaths.ApprovalsFileName),
                @"{ ""Decisions"": [ { ""Fingerprint"": ""sha256:ab"", ""Decision"": ""Approve"", ""TimestampUtc"": ""2026-12-18T01:00:00Z"" } ] }");

            ProjectBrief brief = ControlRoomFiles.TryReadBrief(_root)!;
            Assert.Equal("Valve", brief.ProjectName);
            Assert.Equal(160f, brief.Constraints.Single().Limit);
            Assert.Equal(BaselineModes.Parameters, brief.Baseline.Mode);
            Assert.Equal(42f, brief.Baseline.Parameters["Length"]);
            Assert.True(SpecChangePolicies.IsApprovalRequired(brief.SpecChangePolicy));

            ConstraintsLock lockFile = ControlRoomFiles.TryReadLock(_root)!;
            Assert.Equal("AtMost", lockFile.Constraints.Single().Kind); // default kind
            Assert.Equal(BaselineModes.Nominal, lockFile.Baseline.Mode); // default baseline

            Assert.Equal("sha256:ab", ControlRoomFiles.ReadApprovals(_root).Decisions.Single().Fingerprint);
        }

        [Fact]
        public void Malformed_Control_Room_File_Is_A_User_Error()
        {
            string dir = ControlRoomPaths.DirectoryFor(_root);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ControlRoomPaths.LockFileName), "{ not json");
            var ex = Assert.Throws<InvalidOperationException>(() => ControlRoomFiles.TryReadLock(_root));
            Assert.StartsWith("[CONTROL-ROOM]", ex.Message);
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("Autonomous", true)]
        [InlineData("approvalrequired", true)]
        [InlineData("Manual", false)]
        public void SpecChangePolicy_Values_Are_Validated(string? policy, bool valid)
            => Assert.Equal(valid, SpecChangePolicies.IsValid(policy));

        [Theory]
        [InlineData("project-brief.schema.json", typeof(ProjectBrief))]
        [InlineData("constraints-lock.schema.json", typeof(ConstraintsLock))]
        [InlineData("approvals.schema.json", typeof(ApprovalsFile))]
        public void Committed_Control_Room_Schemas_Cover_Every_Property(string file, Type type)
        {
            string path = Path.Combine(RepoRoot, "schemas", file);
            Assert.True(File.Exists(path), $"schemas/{file} missing; run --export-schemas.");
            JsonObject properties = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!["properties"]!;
            foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
                Assert.True(properties.ContainsKey(p.Name), $"schemas/{file} lacks {p.Name}");
        }

        [Fact]
        public void Agent_Brief_Template_Placeholders_Map_To_Brief_Properties()
        {
            string template = File.ReadAllText(Path.Combine(RepoRoot, "docs", "templates", "AGENT_BRIEF.template.md"));
            var placeholders = Regex.Matches(template, @"\{\{([A-Za-z.]+)\}\}").Select(m => m.Groups[1].Value).Distinct().ToList();
            Assert.Contains("ProjectName", placeholders);
            Assert.Contains("SpecChangePolicy", placeholders);
            foreach (string placeholder in placeholders)
            {
                Type current = typeof(ProjectBrief);
                foreach (string part in placeholder.Split('.'))
                {
                    PropertyInfo? prop = current.GetProperty(part);
                    Assert.True(prop != null, $"AGENT_BRIEF placeholder {{{{{placeholder}}}}} has no ProjectBrief property");
                    current = prop!.PropertyType;
                }
            }
        }

        /// <summary>
        /// K11 (criterion 5): the playbook is the agent's only manual. Instead of checking its wording, this checks the
        /// contract a wording test cannot: every FluidForge CLI switch it tells the agent to run exists (a renamed switch
        /// turns this red), and the file names the Control Room reads are the ones it names.
        /// </summary>
        [Fact]
        public void Agent_Playbook_Only_Names_Existing_Cli_Switches_And_Control_Room_Files()
        {
            string playbook = File.ReadAllText(Path.Combine(RepoRoot, "docs", "agent-playbook.md"));

            var known = typeof(FluidForge.Cli.CliArguments)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue()!)
                .Where(v => v.StartsWith("--", StringComparison.Ordinal))
                .Concat(new[] { FluidForge.Cli.NewProjectCommand.Flag, FluidForge.Cli.NewProjectCommand.TemplateFlag, FluidForge.Cli.VerifyFemCommand.Flag })
                .ToHashSet(StringComparer.Ordinal);
            string[] dotnetOwn = { "--project", "--no-build" };
            var used = Regex.Matches(playbook, @"(?<![\w-])--[a-z][a-z-]*").Select(m => m.Value).Distinct().ToList();
            Assert.NotEmpty(used);
            foreach (string flag in used.Where(f => !dotnetOwn.Contains(f)))
                Assert.True(known.Contains(flag), $"docs/agent-playbook.md names {flag}, which the FluidForge CLI does not know.");

            foreach (string file in new[] { ControlRoomPaths.DesignSummaryFileName, "status.md", "entries.jsonl", "AGENT_BRIEF.md" })
                Assert.Contains(file, playbook);

            // The Control Room shows design_summary.md as written; its five sections are what the playbook asks for.
            string summary = File.ReadAllText(Path.Combine(RepoRoot, "docs", "templates", "design_summary.template.md"));
            foreach (string heading in new[] { "## Geometry logic", "## Parameters", "## Boundary zones", "## Modeling assumptions", "## Known limitations" })
            {
                Assert.Contains(heading, summary);
                Assert.Contains("`" + heading + "`", playbook);
            }
        }
    }
}
