using System.Diagnostics;
using McpOnce.Harness;
using Npgsql;

namespace McpOnce.Tests;

/// <summary>The ledger's state machine, against a real Postgres, without MCP in the way.</summary>
[Collection("bed")]
public class LedgerTests(BedFixture f)
{
    readonly CallLedger _ledger = new(f.Bed.Db);
    static CallId Id() => new("tenant-a", OnceToolCaller.NewKey());

    [Fact]
    public async Task Transactional_duplicate_is_refused_at_once_while_the_first_holds_the_claim()
    {
        await f.Bed.ResetAsync();
        var id = Id();
        await using var first = await _ledger.BeginTransactionalAsync(id, "fp");
        Assert.Equal(ClaimKind.Acquired, first.Kind);

        var sw = Stopwatch.StartNew();
        await using var second = await _ledger.BeginTransactionalAsync(id, "fp");
        Assert.Equal(ClaimKind.InProgress, second.Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"duplicate waited {sw.Elapsed} instead of failing fast");
    }

    [Fact]
    public async Task Transactional_effect_and_claim_vanish_together_when_the_connection_dies()
    {
        await f.Bed.ResetAsync();
        var id = Id();
        var first = await _ledger.BeginTransactionalAsync(id, "fp");
        await using (var effect = new NpgsqlCommand("INSERT INTO ledger_entries (from_acct, to_acct, amount) VALUES ('a','b',1)", first.Connection, first.Transaction))
            await effect.ExecuteNonQueryAsync();

        // What kill -9 does to the server: its database session ends without a commit.
        await using (var kill = f.Bed.Db.CreateCommand("SELECT pg_terminate_backend($1)"))
        {
            kill.Parameters.AddWithValue(first.Connection!.ProcessID);
            await kill.ExecuteNonQueryAsync();
        }
        try { await first.DisposeAsync(); } catch (Exception) { /* the session is already gone */ }

        Assert.Equal(0, await f.Bed.EffectsAsync(Tool.Transfer));
        await using var retry = await _ledger.BeginTransactionalAsync(id, "fp");
        Assert.Equal(ClaimKind.Acquired, retry.Kind);
    }

    [Fact]
    public async Task Transactional_completed_call_replays_its_result()
    {
        await f.Bed.ResetAsync();
        var id = Id();
        await using (var first = await _ledger.BeginTransactionalAsync(id, "fp"))
            await _ledger.CompleteTransactionalAsync(first, id, """{"content":[]}""");

        await using var again = await _ledger.BeginTransactionalAsync(id, "fp");
        Assert.Equal(ClaimKind.Completed, again.Kind);
        Assert.Contains("content", again.ResultJson);
    }

    [Fact]
    public async Task Keyed_claim_is_taken_over_after_its_lease_and_the_late_owner_is_fenced_out()
    {
        await f.Bed.ResetAsync();
        var id = Id();
        var lease = TimeSpan.FromMilliseconds(200);
        var slow = await _ledger.ClaimAsync(id, "fp", EffectClass.KeyedExternal, lease);
        Assert.Equal((ClaimKind.Acquired, 1L), (slow.Kind, slow.Fence));

        Assert.Equal(ClaimKind.InProgress, (await _ledger.ClaimAsync(id, "fp", EffectClass.KeyedExternal, lease)).Kind);
        await Task.Delay(lease * 2);

        var takeover = await _ledger.ClaimAsync(id, "fp", EffectClass.KeyedExternal, lease);
        Assert.Equal((ClaimKind.Acquired, 2L), (takeover.Kind, takeover.Fence));

        Assert.False(await _ledger.CompleteAsync(id, slow.Fence, """{"by":"slow"}"""));
        Assert.True(await _ledger.CompleteAsync(id, takeover.Fence, """{"by":"takeover"}"""));
        var replay = await _ledger.ClaimAsync(id, "fp", EffectClass.KeyedExternal, lease);
        Assert.Equal(ClaimKind.Completed, replay.Kind);
        Assert.Contains("takeover", replay.ResultJson);
    }

    [Fact]
    public async Task Unkeyed_call_whose_executor_vanished_becomes_unknown_and_is_never_rerun()
    {
        await f.Bed.ResetAsync();
        var id = Id();
        var lease = TimeSpan.FromMilliseconds(200);
        var first = await _ledger.ClaimAsync(id, "fp", EffectClass.UnkeyedExternal, lease);
        Assert.Equal(ClaimKind.Acquired, first.Kind);
        Assert.Equal("executing", await _ledger.GetStateAsync(id));

        await Task.Delay(lease * 2);
        Assert.Equal(ClaimKind.Unknown, (await _ledger.ClaimAsync(id, "fp", EffectClass.UnkeyedExternal, lease)).Kind);
        Assert.Equal(ClaimKind.Unknown, (await _ledger.ClaimAsync(id, "fp", EffectClass.UnkeyedExternal, lease)).Kind);
        Assert.Equal("unknown", await _ledger.GetStateAsync(id));

        // The original executor was only slow: its late completion resolves the unknown.
        Assert.True(await _ledger.CompleteAsync(id, first.Fence, """{"late":true}"""));
        Assert.Equal(ClaimKind.Completed, (await _ledger.ClaimAsync(id, "fp", EffectClass.UnkeyedExternal, lease)).Kind);
    }

    [Fact]
    public async Task Unknown_call_can_be_resolved_by_reconciliation()
    {
        await f.Bed.ResetAsync();
        var id = Id();
        var first = await _ledger.ClaimAsync(id, "fp", EffectClass.UnkeyedExternal, TimeSpan.FromSeconds(30));
        await _ledger.MarkUnknownAsync(id, first.Fence);
        Assert.True(await _ledger.ResolveAsync(id, """{"reconciled":true}"""));
        Assert.Equal(ClaimKind.Completed, (await _ledger.ClaimAsync(id, "fp", EffectClass.UnkeyedExternal, TimeSpan.FromSeconds(30))).Kind);
    }

    [Theory]
    [InlineData(EffectClass.Transactional)]
    [InlineData(EffectClass.KeyedExternal)]
    [InlineData(EffectClass.UnkeyedExternal)]
    public async Task Key_reused_with_other_arguments_is_refused(EffectClass effect)
    {
        await f.Bed.ResetAsync();
        var id = Id();
        if (effect == EffectClass.Transactional)
        {
            await using (var c = await _ledger.BeginTransactionalAsync(id, "fp-1")) await _ledger.CompleteTransactionalAsync(c, id, "{}");
            await using var reused = await _ledger.BeginTransactionalAsync(id, "fp-2");
            Assert.Equal(ClaimKind.KeyReused, reused.Kind);
        }
        else
        {
            await _ledger.ClaimAsync(id, "fp-1", effect, TimeSpan.FromSeconds(30));
            Assert.Equal(ClaimKind.KeyReused, (await _ledger.ClaimAsync(id, "fp-2", effect, TimeSpan.FromSeconds(30))).Kind);
        }
    }

    [Fact]
    public async Task Keys_are_scoped_per_caller()
    {
        await f.Bed.ResetAsync();
        var key = OnceToolCaller.NewKey();
        await using (var a = await _ledger.BeginTransactionalAsync(new("tenant-a", key), "fp"))
            await _ledger.CompleteTransactionalAsync(a, new("tenant-a", key), """{"secret":"a"}""");

        await using var b = await _ledger.BeginTransactionalAsync(new("tenant-b", key), "fp");
        Assert.Equal(ClaimKind.Acquired, b.Kind);
    }
}
