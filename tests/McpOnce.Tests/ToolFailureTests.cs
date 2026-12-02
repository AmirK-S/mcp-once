using McpOnce.Harness;
using ModelContextProtocol.Client;
using CallToolResult = ModelContextProtocol.Protocol.CallToolResult;
using Tool = McpOnce.Harness.Tool;

namespace McpOnce.Tests;

/// <summary>
/// A tool that throws (not a crash). The SDK turns the exception into an error result for the client; the ledger
/// must still follow the effect class: keyed and refused calls may run again, an unkeyed 5xx is unknown.
/// </summary>
[Collection("bed")]
public class ToolFailureTests(BedFixture f)
{
    async Task<(ServerProcess Server, McpClient Client)> StartAsync()
    {
        await f.Bed.ResetAsync();
        var server = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, TimeSpan.FromSeconds(30)));
        var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = server.Endpoint }));
        return (server, client);
    }

    static async Task<CallToolResult> Call(McpClient client, Tool tool, string key) => await
        client.CallToolAsync(tool.Name(), tool.SampleArguments(), progress: null,
            new ModelContextProtocol.RequestOptions { Meta = new() { [McpOnceOptions.DefaultMetaKey] = key } });

    [Fact]
    public async Task Keyed_tool_that_failed_runs_again_with_a_higher_fence_and_charges_once()
    {
        var (server, client) = await StartAsync();
        await using var _ = server; await using var __ = client;
        f.Bed.Providers.FailNextCharges(1);
        var key = OnceToolCaller.NewKey();

        Assert.True((await Call(client, Tool.ChargeCard, key)).IsError);
        Assert.Equal("released", await new CallLedger(f.Bed.Db).GetStateAsync(new("anonymous", key)));

        var second = await Call(client, Tool.ChargeCard, key);
        Assert.NotEqual(true, second.IsError);
        Assert.Equal(1, f.Bed.Providers.Charges);
        await using var fence = f.Bed.Db.CreateCommand($"SELECT fence FROM mcponce_calls WHERE key = '{key}'");
        Assert.Equal(2L, await fence.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Unkeyed_tool_refused_by_its_provider_may_run_again()
    {
        var (server, client) = await StartAsync();
        await using var _ = server; await using var __ = client;
        f.Bed.Providers.FailNextSms(400);
        var key = OnceToolCaller.NewKey();

        Assert.True((await Call(client, Tool.SendSms, key)).IsError);
        Assert.NotEqual(true, (await Call(client, Tool.SendSms, key)).IsError);
        Assert.Equal(1, f.Bed.Providers.SmsSent);
    }

    [Fact]
    public async Task Unkeyed_tool_failing_ambiguously_becomes_unknown_and_is_not_run_again()
    {
        var (server, client) = await StartAsync();
        await using var _ = server; await using var __ = client;
        f.Bed.Providers.FailNextSms(500);
        var key = OnceToolCaller.NewKey();

        Assert.True((await Call(client, Tool.SendSms, key)).IsError);
        Assert.Equal("unknown", await new CallLedger(f.Bed.Db).GetStateAsync(new("anonymous", key)));
        var e = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(() => Call(client, Tool.SendSms, key));
        Assert.Equal(McpOnceErrors.OutcomeUnknown, (int)e.ErrorCode);
        Assert.Equal(0, f.Bed.Providers.SmsSent);
    }

    [Fact]
    public async Task Guarded_tools_are_advertised_in_tools_list()
    {
        var (server, client) = await StartAsync();
        await using var _ = server; await using var __ = client;
        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool.Meta?[McpOnceFilter.EffectMetaKey]?.ToString());
        Assert.Equal("Transactional", tools["transfer"]);
        Assert.Equal("KeyedExternal", tools["charge_card"]);
        Assert.Equal("UnkeyedExternal", tools["send_sms"]);
    }

    [Fact]
    public async Task Client_does_not_retry_a_tool_the_server_does_not_guard()
    {
        await f.Bed.ResetAsync();
        // Baseline server: same tools, no McpOnce, so nothing is advertised as guarded.
        await using var a = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(false, TimeSpan.FromSeconds(1), crashAt: "transfer:after-effect"));
        await using var b = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(false, TimeSpan.FromSeconds(1)));
        await using var caller = TestBed.Caller([a, b]);

        await Assert.ThrowsAnyAsync<Exception>(() => caller.CallAsync("transfer", Tool.Transfer.SampleArguments(), OnceToolCaller.NewKey()));
        Assert.Equal(1, caller.LastAttempts);
        Assert.Equal(1, await f.Bed.EffectsAsync(Tool.Transfer));
    }
}
