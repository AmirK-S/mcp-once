using McpOnce;
using McpOnce.SampleServer;
using ModelContextProtocol.Server;
using Npgsql;

// A small "bank" MCP server with one tool per effect class. Stateless HTTP (the SDK default since v2),
// so any instance can serve any retry. Environment:
//   MCPONCE_PG          Postgres connection string (ledger and bank tables)
//   MCPONCE_DISABLED=1  run the same tools without McpOnce (the baseline)
//   MCPONCE_LEASE_MS    lease for external-effect calls; MCPONCE_HEARTBEAT_MS=0 simulates a stalled owner
//   PAYMENTS_URL, SMS_URL  the external providers
//   CRASH_AT, CRASH_MARKER, TOOL_DELAY_MS  fault injection, see Faults.cs
var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var dataSource = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("MCPONCE_PG")
    ?? throw new InvalidOperationException("MCPONCE_PG is not set"));
builder.Services.AddSingleton(dataSource);
builder.Services.AddHttpClient();

var mcp = builder.Services.AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<BankTools>();

// Outermost filter: "after-commit" fires once McpOnce has stored the result, before the response leaves.
mcp.WithRequestFilters(f => f.AddCallToolFilter(next => async (context, ct) =>
{
    var result = await next(context, ct);
    Faults.At(context.Params!.Name, "after-commit");
    return result;
}));

var enabled = Environment.GetEnvironmentVariable("MCPONCE_DISABLED") != "1";
if (enabled)
{
    mcp.WithMcpOnce(o =>
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("MCPONCE_LEASE_MS"), out var ms)) o.Lease = TimeSpan.FromMilliseconds(ms);
        if (int.TryParse(Environment.GetEnvironmentVariable("MCPONCE_HEARTBEAT_MS"), out var hb)) o.Heartbeat = TimeSpan.FromMilliseconds(hb);
    });
}
else
{
    builder.Services.AddScoped<IdempotentCall>();
}

var app = builder.Build();
await BankTools.EnsureSchemaAsync(dataSource);
if (enabled) await app.Services.GetRequiredService<CallLedger>().EnsureSchemaAsync();

app.MapMcp("/mcp");
app.MapGet("/health", () => "ok");
app.Run();
