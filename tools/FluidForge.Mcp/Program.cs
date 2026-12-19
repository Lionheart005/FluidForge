using FluidForge.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// FluidForge MCP facade (Phase 6, 6C.2): stdio MCP server exposing FluidForge's deterministic CLI gates as tools.
// stdout carries the MCP protocol, so all logging goes to stderr.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton(_ => new FluidForgeCli());
builder.Services
    .AddMcpServer(options => options.ServerInfo = new() { Name = "fluidforge", Version = "1.0.0" })
    .WithStdioServerTransport()
    .WithTools<FluidForgeTools>();

await builder.Build().RunAsync();
