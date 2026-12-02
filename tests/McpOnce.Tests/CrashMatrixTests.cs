using McpOnce.Harness;

namespace McpOnce.Tests;

/// <summary>
/// The guarantee table of the README: each tool, each crash point, a real SIGKILL of the server process,
/// a client that keeps its key and fails over to a second stateless instance.
/// </summary>
[Collection("bed")]
public class CrashMatrixTests(BedFixture f)
{
    static readonly TimeSpan Lease = TimeSpan.FromSeconds(1);

    [Theory]
    // Transactional: exactly once at every point.
    [InlineData(Tool.Transfer, "none", 1, ClientOutcome.Success)]
    [InlineData(Tool.Transfer, "before-effect", 1, ClientOutcome.Success)]
    [InlineData(Tool.Transfer, "after-effect", 1, ClientOutcome.Success)]
    [InlineData(Tool.Transfer, "after-commit", 1, ClientOutcome.Replayed)]
    // Keyed external: re-sent after a crash, kept single by the provider thanks to the derived key.
    [InlineData(Tool.ChargeCard, "none", 1, ClientOutcome.Success)]
    [InlineData(Tool.ChargeCard, "before-effect", 1, ClientOutcome.Success)]
    [InlineData(Tool.ChargeCard, "after-effect", 1, ClientOutcome.Success)]
    [InlineData(Tool.ChargeCard, "after-commit", 1, ClientOutcome.Replayed)]
    // Unkeyed external: at most once; a crash mid-call is reported as unknown, never re-run.
    [InlineData(Tool.SendSms, "none", 1, ClientOutcome.Success)]
    [InlineData(Tool.SendSms, "before-effect", 0, ClientOutcome.OutcomeUnknown)]
    [InlineData(Tool.SendSms, "after-effect", 1, ClientOutcome.OutcomeUnknown)]
    [InlineData(Tool.SendSms, "after-commit", 1, ClientOutcome.Replayed)]
    public async Task With_McpOnce(Tool tool, string point, int expectedEffects, ClientOutcome expectedOutcome)
    {
        var r = await CrashScenario.RunAsync(f.Bed, tool, point, mcpOnce: true, Lease);
        Assert.True(r.Outcome == expectedOutcome, $"outcome {r.Outcome}, error: {r.Error}");
        Assert.Equal(expectedEffects, r.Effects);
    }

    /// <summary>
    /// The same scenarios without McpOnce: a retry after a crash past the effect doubles it. If this test
    /// starts failing, the SDK or the protocol has gained deduplication and this library needs a second look.
    /// </summary>
    [Theory]
    [InlineData(Tool.Transfer, "before-effect", 1)]
    [InlineData(Tool.Transfer, "after-effect", 2)]
    [InlineData(Tool.Transfer, "after-commit", 2)]
    [InlineData(Tool.ChargeCard, "after-effect", 2)]
    [InlineData(Tool.ChargeCard, "after-commit", 2)]
    [InlineData(Tool.SendSms, "after-effect", 2)]
    [InlineData(Tool.SendSms, "after-commit", 2)]
    public async Task Without_McpOnce_retries_duplicate_effects(Tool tool, string point, int expectedEffects)
    {
        var r = await CrashScenario.RunAsync(f.Bed, tool, point, mcpOnce: false, Lease);
        Assert.True(r.Outcome == ClientOutcome.Success, $"outcome {r.Outcome}, error: {r.Error}");
        Assert.Equal(expectedEffects, r.Effects);
    }
}
