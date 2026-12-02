using McpOnce.Harness;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace McpOnce.Tests;

/// <summary>The Microsoft.Extensions.AI side: what FunctionInvokingChatClient would call.</summary>
[Collection("bed")]
public class AgentToolTests(BedFixture f)
{
    [Fact]
    public async Task Wrapped_MCP_tool_keeps_one_key_through_a_crash_and_failover()
    {
        await f.Bed.ResetAsync();
        await using var a = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, TimeSpan.FromSeconds(1), crashAt: "transfer:after-effect"));
        await using var b = await ServerProcess.StartAsync(f.Bed.ServerEnvironment(true, TimeSpan.FromSeconds(1)));

        await using var listing = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = b.Endpoint }));
        var tool = (await listing.ListToolsAsync()).Single(t => t.Name == "transfer");
        await using var caller = TestBed.Caller([a, b]);
        AIFunction function = caller.Wrap(tool);

        Assert.Equal(tool.JsonSchema.ToString(), function.JsonSchema.ToString());
        await function.InvokeAsync(new AIFunctionArguments(Tool.Transfer.SampleArguments()));

        Assert.True(a.HasExited, "instance A should have been killed mid-call");
        Assert.True(caller.LastAttempts >= 2);
        Assert.Equal(1, await f.Bed.EffectsAsync(Tool.Transfer));
    }
}
