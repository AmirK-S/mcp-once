using McpOnce.Harness;
using CallToolResult = ModelContextProtocol.Protocol.CallToolResult;
using TextContentBlock = ModelContextProtocol.Protocol.TextContentBlock;

namespace McpOnce.Tests;

[Collection("bed")]
public class ConcurrencyTests(BedFixture f)
{
    static string Text(CallToolResult r) => string.Join("", r.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Theory]
    [InlineData(Tool.Transfer)]
    [InlineData(Tool.ChargeCard)]
    [InlineData(Tool.SendSms)]
    public async Task Sixteen_concurrent_duplicates_over_two_instances_make_one_effect_and_one_answer(Tool tool)
    {
        await f.Bed.ResetAsync();
        await using var a = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, TimeSpan.FromSeconds(5), toolDelayMs: 100));
        await using var b = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, TimeSpan.FromSeconds(5), toolDelayMs: 100));
        var key = OnceToolCaller.NewKey();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
        {
            await using var caller = TestBed.Caller(i % 2 == 0 ? [a, b] : [b, a]);
            return await caller.CallAsync(tool.Name(), tool.SampleArguments(), key);
        }));

        Assert.Equal(1, await f.Bed.EffectsAsync(tool));
        Assert.Single(results.Select(Text).Distinct());
    }

    [Fact]
    public async Task Key_reused_with_other_arguments_is_refused_end_to_end()
    {
        await f.Bed.ResetAsync();
        await using var a = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, TimeSpan.FromSeconds(5)));
        await using var caller = TestBed.Caller([a]);
        var key = OnceToolCaller.NewKey();

        await caller.CallAsync("transfer", Tool.Transfer.SampleArguments(), key);
        var args = Tool.Transfer.SampleArguments();
        args["amountCents"] = 99_999;
        var e = await Assert.ThrowsAsync<McpOnceException>(() => caller.CallAsync("transfer", args, key));

        Assert.Equal(McpOnceErrors.KeyReused, e.Code);
        Assert.Equal(1, await f.Bed.EffectsAsync(Tool.Transfer));
    }

    [Fact]
    public async Task A_call_without_a_key_runs_unprotected_and_leaves_no_record()
    {
        await f.Bed.ResetAsync();
        await using var a = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, TimeSpan.FromSeconds(5)));
        var transport = new ModelContextProtocol.Client.HttpClientTransport(new() { Endpoint = a.Endpoint });
        await using var client = await ModelContextProtocol.Client.McpClient.CreateAsync(transport);

        await client.CallToolAsync("transfer", Tool.Transfer.SampleArguments());
        await client.CallToolAsync("transfer", Tool.Transfer.SampleArguments());

        Assert.Equal(2, await f.Bed.EffectsAsync(Tool.Transfer));
        await using var count = f.Bed.Db.CreateCommand("SELECT count(*) FROM mcponce_calls");
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Slow_call_is_not_taken_over_while_its_owner_is_alive()
    {
        await f.Bed.ResetAsync();
        var lease = TimeSpan.FromMilliseconds(300);
        f.Bed.Providers.SetChargeDelay(TimeSpan.FromSeconds(1)); // three leases long
        await using var a = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, lease));
        await using var b = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, lease));
        var key = OnceToolCaller.NewKey();

        await using var first = TestBed.Caller([a]);
        await using var second = TestBed.Caller([b]);
        var slow = first.CallAsync("charge_card", Tool.ChargeCard.SampleArguments(), key);
        await Task.Delay(lease * 2);
        var duplicate = second.CallAsync("charge_card", Tool.ChargeCard.SampleArguments(), key);
        var results = await Task.WhenAll(slow, duplicate);

        Assert.Equal(1, f.Bed.Providers.ChargeRequests);
        Assert.Equal(1, f.Bed.Providers.Charges);
        Assert.Single(results.Select(Text).Distinct());
        Assert.NotNull(results[1].Meta?[McpOnceFilter.ReplayedMetaKey]);
    }

    [Fact]
    public async Task Stalled_owner_is_taken_over_and_fenced_out_and_the_card_is_charged_once()
    {
        await f.Bed.ResetAsync();
        var lease = TimeSpan.FromMilliseconds(300);
        f.Bed.Providers.SetChargeDelay(TimeSpan.FromSeconds(1));
        // A stops renewing its lease (a GC pause, or cut off from the database) but keeps running.
        await using var a = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, lease, stalled: true));
        await using var b = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, lease));
        var key = OnceToolCaller.NewKey();

        await using var first = TestBed.Caller([a]);
        await using var second = TestBed.Caller([b]);
        var stalled = first.CallAsync("charge_card", Tool.ChargeCard.SampleArguments(), key);
        await Task.Delay(lease * 2);
        var takeover = second.CallAsync("charge_card", Tool.ChargeCard.SampleArguments(), key);
        var results = await Task.WhenAll(stalled, takeover);

        Assert.Equal(2, f.Bed.Providers.ChargeRequests); // both executions reached the provider...
        Assert.Equal(1, f.Bed.Providers.Charges);        // ...which kept one charge, thanks to the derived key
        // The stored answer is the takeover's (provider request 2), and the stalled owner's client gets it too:
        // without the fence, the stalled owner finishing first would have stored its own (request 1).
        Assert.All(results, r => Assert.Contains("(provider request 2)", Text(r)));
    }
}
