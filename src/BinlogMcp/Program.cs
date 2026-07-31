using BinlogMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Diagnostic commands bypass the MCP host entirely so they can write freely to stdout.
if (IndexCommand.TryRun(args) is { } exitCode)
    return exitCode;

var builder = Host.CreateApplicationBuilder(args);

// Disable console logging - MCP uses stdout for JSON-RPC, logging would corrupt it
builder.Logging.ClearProviders();

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

var app = builder.Build();

await app.RunAsync();
return 0;
