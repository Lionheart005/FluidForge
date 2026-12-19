using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace FluidForge.Tests
{
    /// <summary>
    /// Phase 6 (6C.2): the MCP facade (tools/FluidForge.Mcp) speaks MCP over stdio and only wraps the FluidForge CLI.
    /// The CLI is replaced by a fake executable, so the test needs no solver, no PicoGK and no network.
    /// </summary>
    public sealed class McpFacadeTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ff_mcp_" + Guid.NewGuid().ToString("N"));

        public McpFacadeTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }

        /// <summary>tools/FluidForge.Mcp/bin/&lt;Configuration&gt;/net9.0/FluidForge.Mcp.dll of the same build.</summary>
        private static string McpDll()
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string configuration = Path.GetFileName(Path.GetDirectoryName(baseDir)!);
            string repo = FluidForge.Core.ProjectPaths.ResolveRepositoryRoot()!;
            return Path.Combine(repo, "tools", "FluidForge.Mcp", "bin", configuration, "net9.0", "FluidForge.Mcp.dll");
        }

        private sealed class Session : IDisposable
        {
            private readonly Process _p;
            private int _id;
            public Session(string repo, string fakeDotnet)
            {
                var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add(McpDll());
                psi.Environment["FLUIDFORGE_REPO"] = repo;
                psi.Environment["FLUIDFORGE_DOTNET"] = fakeDotnet;
                _p = Process.Start(psi)!;
                Request("initialize", new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "0" }
                });
                Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
            }

            private void Send(JsonObject msg)
            {
                _p.StandardInput.WriteLine(msg.ToJsonString());
                _p.StandardInput.Flush();
            }

            public JsonNode Request(string method, JsonObject parameters)
            {
                int id = ++_id;
                Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
                while (true)
                {
                    var read = _p.StandardOutput.ReadLineAsync();
                    if (!read.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException($"no MCP response to {method}");
                    string? line = read.Result;
                    if (line == null) throw new InvalidOperationException("MCP server exited: " + _p.StandardError.ReadToEnd());
                    JsonNode? msg = JsonNode.Parse(line);
                    if (msg?["id"]?.GetValue<int>() == id) return msg!;
                }
            }

            public (bool IsError, string Text) Call(string tool, string project)
            {
                JsonNode r = Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject { ["project"] = project } });
                if (r["error"] != null) return (true, r["error"]!.ToJsonString());
                JsonNode result = r["result"]!;
                return (result["isError"]?.GetValue<bool>() ?? false, result["content"]![0]!["text"]!.GetValue<string>());
            }

            public void Dispose()
            {
                try { _p.StandardInput.Close(); if (!_p.WaitForExit(5000)) _p.Kill(entireProcessTree: true); } catch { /* best effort */ }
                _p.Dispose();
            }
        }

        private (string Repo, string FakeDotnet) Setup()
        {
            string repo = Path.Combine(_root, "repo");
            Directory.CreateDirectory(repo);
            File.WriteAllText(Path.Combine(repo, "FluidForge.sln"), "");
            string step = Path.Combine(repo, "results", "Demo", "workflow", "opt");
            Directory.CreateDirectory(step);
            File.WriteAllText(Path.Combine(step, "preset-diff.json"), "{\"Summary\":{\"Overridden\":1}}");
            string fake = FakeExecutable.CreateExiting(Path.Combine(_root, "bin"), "fake-dotnet", 0, "fake FluidForge CLI ran");
            return (repo, fake);
        }

        [Fact]
        public void Lists_The_Five_Deterministic_Tools_And_Wraps_The_Cli()
        {
            Assert.True(File.Exists(McpDll()), $"MCP facade not built: {McpDll()}");
            var (repo, fake) = Setup();
            using var s = new Session(repo, fake);

            JsonArray tools = (JsonArray)s.Request("tools/list", new JsonObject())["result"]!["tools"]!;
            Assert.Equal(
                new[] { "check_project", "explain_workflow", "get_diagnose_json", "get_preset_diff", "smoke_test_and_render" },
                tools.Select(t => t!["name"]!.GetValue<string>()).OrderBy(n => n, StringComparer.Ordinal).ToArray());

            var check = s.Call("check_project", "Demo");
            Assert.False(check.IsError);
            Assert.Contains("exit code 0 (passed)", check.Text);
            Assert.Contains("fake FluidForge CLI ran", check.Text);
            Assert.Contains("Demo --check", check.Text);

            var diff = s.Call("get_preset_diff", "Demo");
            Assert.Contains("workflow/opt", diff.Text);
            Assert.Contains("\"Overridden\": 1", diff.Text);

            var bad = s.Call("check_project", "../../etc");
            Assert.True(bad.IsError);
            Assert.Contains("Invalid project name", bad.Text);
        }

        [Fact]
        public void Facade_Has_No_Llm_Sdk_And_No_Core_Reference()
        {
            string repo = FluidForge.Core.ProjectPaths.ResolveRepositoryRoot()!;
            string csproj = File.ReadAllText(Path.Combine(repo, "tools", "FluidForge.Mcp", "FluidForge.Mcp.csproj"));
            Assert.DoesNotContain("ProjectReference", csproj);
            foreach (string banned in new[] { "Anthropic", "OpenAI", "SemanticKernel", "Microsoft.Extensions.AI", "Azure.AI" })
                Assert.DoesNotContain(banned, csproj, StringComparison.OrdinalIgnoreCase);
        }
    }
}
