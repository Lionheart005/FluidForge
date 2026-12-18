# FluidForge MCP facade (optional, Phase 6 — 6C.2)

A local [Model Context Protocol](https://modelcontextprotocol.io) server over stdio that exposes FluidForge's deterministic CLI gates as structured tools for MCP-capable workspace agents (Claude Code, Cursor, Antigravity, …). **No LLM inside**: every tool starts the FluidForge CLI as a subprocess (or reads a file the CLI wrote) and returns its output. It does not reference the core; the trust boundary stays the CLI and the Control Room.

| Tool | Equivalent |
| :--- | :--- |
| `check_project` | `FluidForge <project> --check` |
| `smoke_test_and_render` | `FluidForge <project> --smoke-test --render` |
| `explain_workflow` | `FluidForge <project> --explain-workflow --format json` |
| `get_diagnose_json` | `FluidForge <project> --diagnose`, then every `diagnose.json` |
| `get_preset_diff` | every `results/<project>/…/preset-diff.json` (read-only) |

## Build and register

```bash
dotnet build FluidForge.sln            # also builds tools/FluidForge.Mcp
```

Register it with your agent as a stdio server, for example (Claude Code):

```bash
claude mcp add fluidforge -- dotnet tools/FluidForge.Mcp/bin/Debug/net9.0/FluidForge.Mcp.dll
```

- The repository is found from the working directory (or set `FLUIDFORGE_REPO`). The built `src/FluidForge/bin/Debug/net9.0/FluidForge.dll` is used when present, otherwise `dotnet run --project src/FluidForge`; rebuild FluidForge after core updates.
- `FLUIDFORGE_DOTNET` overrides the `dotnet` executable (used by the tests). Each call times out after 30 min; output is capped at 60 000 characters (the tail is kept).
- Project names are validated (folder names only); invalid input is reported to the agent with its reason.
