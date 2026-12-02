using McpOnce;
using ModelContextProtocol.Client;
using Npgsql;
using Testcontainers.PostgreSql;

namespace McpOnce.Harness;

public enum Tool { Transfer, ChargeCard, SendSms }

public static class ToolInfo
{
    public static string Name(this Tool t) => t switch { Tool.Transfer => "transfer", Tool.ChargeCard => "charge_card", _ => "send_sms" };

    public static Dictionary<string, object?> SampleArguments(this Tool t) => t switch
    {
        Tool.Transfer => new() { ["from"] = "ACC-1", ["to"] = "ACC-2", ["amountCents"] = 12_500 },
        Tool.ChargeCard => new() { ["card"] = "tok_visa_4242", ["amountCents"] = 4_990 },
        _ => new() { ["to"] = "+33600000000", ["text"] = "Your transfer is done." },
    };
}

/// <summary>Postgres in a container, the fake providers, and helpers to run and count.</summary>
public sealed class TestBed : IAsyncDisposable
{
    readonly PostgreSqlContainer _pg;
    readonly string _markers = Directory.CreateTempSubdirectory("mcponce-").FullName;
    public FakeProviders Providers { get; }
    public NpgsqlDataSource Db { get; }
    public string ConnectionString { get; }
    public string PostgresVersion { get; private set; } = "";

    TestBed(PostgreSqlContainer pg, FakeProviders providers)
    {
        _pg = pg;
        Providers = providers;
        ConnectionString = pg.GetConnectionString();
        Db = NpgsqlDataSource.Create(ConnectionString);
    }

    public static async Task<TestBed> StartAsync()
    {
        var pg = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await pg.StartAsync();
        var bed = new TestBed(pg, await FakeProviders.StartAsync());
        await using var cmd = bed.Db.CreateCommand("SHOW server_version");
        bed.PostgresVersion = (string)(await cmd.ExecuteScalarAsync())!;
        await new CallLedger(bed.Db).EnsureSchemaAsync();
        await using var ledger = bed.Db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS ledger_entries (
                id bigserial PRIMARY KEY, from_acct text NOT NULL, to_acct text NOT NULL,
                amount bigint NOT NULL, created_at timestamptz NOT NULL DEFAULT clock_timestamp())
            """);
        await ledger.ExecuteNonQueryAsync();
        return bed;
    }

    public async Task ResetAsync()
    {
        await using var cmd = Db.CreateCommand("TRUNCATE ledger_entries; TRUNCATE mcponce_calls;");
        await cmd.ExecuteNonQueryAsync();
        Providers.Reset();
    }

    /// <summary>How many times the effect of <paramref name="tool"/> really happened.</summary>
    public async Task<int> EffectsAsync(Tool tool)
    {
        switch (tool)
        {
            case Tool.Transfer:
                await using (var cmd = Db.CreateCommand("SELECT count(*) FROM ledger_entries"))
                    return (int)(long)(await cmd.ExecuteScalarAsync())!;
            case Tool.ChargeCard: return Providers.Charges;
            default: return Providers.SmsSent;
        }
    }

    public Dictionary<string, string> ServerEnvironment(bool mcpOnce, TimeSpan lease, string? crashAt = null, int toolDelayMs = 0, bool stalled = false) => new()
    {
        ["MCPONCE_HEARTBEAT_MS"] = stalled ? "0" : "",
        ["MCPONCE_PG"] = ConnectionString,
        ["MCPONCE_DISABLED"] = mcpOnce ? "0" : "1",
        ["MCPONCE_LEASE_MS"] = ((int)lease.TotalMilliseconds).ToString(),
        ["PAYMENTS_URL"] = Providers.Url,
        ["SMS_URL"] = Providers.Url,
        ["CRASH_AT"] = crashAt ?? "",
        ["CRASH_MARKER"] = Path.Combine(_markers, Guid.NewGuid().ToString("N")),
        ["TOOL_DELAY_MS"] = toolDelayMs.ToString(),
        ["ASPNETCORE_ENVIRONMENT"] = "Production",
    };

    /// <summary>
    /// A client that sends its first attempt to the first instance and fails over to the next one when an
    /// attempt fails, the way a load balancer stops routing to a dead pod.
    /// </summary>
    /// <param name="retryUnguarded">Retry even tools the server does not advertise as guarded: the naive client of the baseline.</param>
    public static OnceToolCaller Caller(IReadOnlyList<ServerProcess> instances, bool retryUnguarded = false)
    {
        var next = 0;
        return new OnceToolCaller(async ct =>
        {
            var alive = instances.Where(i => !i.HasExited).ToList();
            var target = alive.Count == 0 ? instances[0] : alive[next++ % alive.Count];
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = target.Endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
            });
            return await McpClient.CreateAsync(transport, cancellationToken: ct);
        }, new OnceRetryOptions { MaxAttempts = 200, InitialDelay = TimeSpan.FromMilliseconds(20), MaxDelay = TimeSpan.FromMilliseconds(200), RetryUnguardedTools = retryUnguarded });
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        await Providers.DisposeAsync();
        await _pg.DisposeAsync();
        try { Directory.Delete(_markers, recursive: true); } catch (IOException) { }
    }
}
