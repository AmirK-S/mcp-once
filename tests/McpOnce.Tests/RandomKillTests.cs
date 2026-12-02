using McpOnce.Harness;

namespace McpOnce.Tests;

/// <summary>
/// kill -9 from outside at a random moment of a call, not at a chosen point. Seeded, so a failure replays.
/// The bench runs the same loop many more times.
/// </summary>
[Collection("bed")]
public class RandomKillTests(BedFixture f)
{
    [Theory]
    [InlineData(Tool.Transfer, 11)]
    [InlineData(Tool.ChargeCard, 12)]
    [InlineData(Tool.SendSms, 13)]
    public async Task Random_kills_never_duplicate(Tool tool, int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < 8; i++)
        {
            var r = await RandomKill.RunOnceAsync(f.Bed, tool, rng, mcpOnce: true);
            if (tool == Tool.SendSms)
            {
                Assert.InRange(r.Effects, 0, 1);
                Assert.True(r.Outcome != ClientOutcome.Failed, $"run {i}: {r.Error}");
                if (r.Outcome is ClientOutcome.Success or ClientOutcome.Replayed) Assert.Equal(1, r.Effects);
            }
            else
            {
                Assert.True(r.Outcome is ClientOutcome.Success or ClientOutcome.Replayed, $"run {i}: {r.Outcome} {r.Error}");
                Assert.Equal(1, r.Effects);
            }
        }
    }
}
