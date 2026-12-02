using McpOnce;
using ModelContextProtocol.Protocol;

namespace McpOnce.Harness;

public enum ClientOutcome { Success, Replayed, OutcomeUnknown, Failed }

public sealed record ScenarioResult(Tool Tool, string CrashPoint, bool McpOnce, int Effects, ClientOutcome Outcome, int Attempts, TimeSpan Elapsed, string? Error);

/// <summary>
/// One logical call through two stateless instances. Instance A crashes at the given point (SIGKILL, once);
/// the client keeps its key and fails over to instance B. Then count real effects.
/// </summary>
public static class CrashScenario
{
    public static readonly string[] Points = ["none", "before-effect", "after-effect", "after-commit"];

    public static async Task<ScenarioResult> RunAsync(TestBed bed, Tool tool, string point, bool mcpOnce, TimeSpan lease)
    {
        await bed.ResetAsync();
        var crashAt = point == "none" ? null : $"{tool.Name()}:{point}";
        await using var a = await ServerProcess.StartAsync(bed.ServerEnvironment(mcpOnce, lease, crashAt));
        await using var b = await ServerProcess.StartAsync(bed.ServerEnvironment(mcpOnce, lease));
        await using var caller = TestBed.Caller([a, b], retryUnguarded: !mcpOnce);
        return await CallAndCountAsync(bed, caller, tool, point, mcpOnce);
    }

    public static async Task<ScenarioResult> CallAndCountAsync(TestBed bed, OnceToolCaller caller, Tool tool, string point, bool mcpOnce)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        ClientOutcome outcome;
        string? error = null;
        try
        {
            var result = await caller.CallAsync(tool.Name(), tool.SampleArguments(), OnceToolCaller.NewKey());
            outcome = result.IsError == true ? ClientOutcome.Failed
                : result.Meta?[McpOnceFilter.ReplayedMetaKey] is not null ? ClientOutcome.Replayed
                : ClientOutcome.Success;
            if (result.IsError == true) error = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        }
        catch (McpOnceException e) when (e.OutcomeUnknown)
        {
            outcome = ClientOutcome.OutcomeUnknown;
        }
        catch (Exception e)
        {
            outcome = ClientOutcome.Failed;
            error = e.GetType().Name + ": " + e.Message;
        }
        return new ScenarioResult(tool, point, mcpOnce, await bed.EffectsAsync(tool), outcome, caller.LastAttempts, started.Elapsed, error);
    }
}

/// <summary>One call, instance A killed from outside after a random delay, client fails over to B.</summary>
public static class RandomKill
{
    public const int ToolDelayMs = 60;

    public static async Task<ScenarioResult> RunOnceAsync(TestBed bed, Tool tool, Random rng, bool mcpOnce)
    {
        await bed.ResetAsync();
        var lease = TimeSpan.FromMilliseconds(500);
        await using var a = await ServerProcess.StartAsync(bed.ServerEnvironment(mcpOnce, lease, toolDelayMs: ToolDelayMs));
        await using var b = await ServerProcess.StartAsync(bed.ServerEnvironment(mcpOnce, lease, toolDelayMs: ToolDelayMs));

        // Warm both instances first (JIT, connection pools): on a cold process the first call spends longer
        // starting up than the tool takes, and the kill would almost always land before the effect.
        foreach (var instance in new[] { a, b })
        {
            await using var warm = TestBed.Caller([instance]);
            await warm.CallAsync(tool.Name(), tool.SampleArguments(), OnceToolCaller.NewKey());
        }
        await bed.ResetAsync();
        await using var caller = TestBed.Caller([a, b], retryUnguarded: !mcpOnce);
        await caller.CallAsync("no_such_tool_warmup", null, OnceToolCaller.NewKey()).ContinueWith(_ => { }); // connect and list now

        // The tool pauses ToolDelayMs before and after its effect; kill anywhere in roughly that window.
        var killAfter = TimeSpan.FromMilliseconds(rng.Next(0, 3 * ToolDelayMs));
        var call = CrashScenario.CallAndCountAsync(bed, caller, tool, $"random:{(int)killAfter.TotalMilliseconds}ms", mcpOnce);
        await Task.Delay(killAfter);
        a.Kill();
        return await call;
    }
}
