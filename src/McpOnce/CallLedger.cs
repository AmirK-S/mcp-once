using Npgsql;
using NpgsqlTypes;

namespace McpOnce;

/// <summary>Who called (the authenticated principal, or "anonymous") and the key they sent.</summary>
public readonly record struct CallId(string Scope, string Key);

public enum ClaimKind
{
    /// <summary>This execution owns the call and must run the tool.</summary>
    Acquired,
    /// <summary>Another execution owns the call and is still within its lease.</summary>
    InProgress,
    /// <summary>The call already completed; replay the stored result.</summary>
    Completed,
    /// <summary>The key was used with another tool or other arguments.</summary>
    KeyReused,
    /// <summary>An unkeyed external effect was started and its executor is gone.</summary>
    Unknown,
}

/// <summary>Outcome of a claim. For transactional calls it owns the open connection and transaction.</summary>
public sealed class CallClaim : IAsyncDisposable
{
    public ClaimKind Kind { get; }
    public long Fence { get; }
    public string? ResultJson { get; }
    public NpgsqlConnection? Connection { get; }
    public NpgsqlTransaction? Transaction { get; }

    internal CallClaim(ClaimKind kind, long fence = 0, string? resultJson = null, NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null)
    {
        Kind = kind;
        Fence = fence;
        ResultJson = resultJson;
        Connection = connection;
        Transaction = transaction;
    }

    /// <summary>Rolls back anything not committed and returns the connection to the pool.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Transaction is not null) await Transaction.DisposeAsync();
        if (Connection is not null) await Connection.DisposeAsync();
    }
}

/// <summary>
/// The durable record of guarded calls, in Postgres, shared by every server instance.
/// States: claimed (external call owned, effect not started or keyed), executing (unkeyed effect started),
/// released (failed, safe to run again), completed (result stored), unknown (unkeyed executor died mid-effect).
/// </summary>
public sealed class CallLedger(NpgsqlDataSource dataSource, string table = "mcponce_calls")
{
    readonly string _t = Quote(table);

    public NpgsqlDataSource DataSource => dataSource;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS {_t} (
                scope        text        NOT NULL,
                key          text        NOT NULL,
                fingerprint  text        NOT NULL,
                effect_class smallint    NOT NULL,
                state        text        NOT NULL,
                fence        bigint      NOT NULL,
                lease_until  timestamptz,
                result       jsonb,
                created_at   timestamptz NOT NULL DEFAULT clock_timestamp(),
                completed_at timestamptz,
                PRIMARY KEY (scope, key)
            )
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------- transactional

    /// <summary>
    /// Opens a transaction and claims the call inside it. The claim is a transaction-scoped advisory lock
    /// taken without waiting: a concurrent duplicate gets <see cref="ClaimKind.InProgress"/> at once, and if this
    /// process dies the connection drops, Postgres rolls back the effect and the claim together, and the lock
    /// is free for the retry. No lease, no fence: the database session is the lease.
    /// </summary>
    public async Task<CallClaim> BeginTransactionalAsync(CallId id, string fingerprint, CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        NpgsqlTransaction? tx = null;
        try
        {
            tx = await conn.BeginTransactionAsync(ct);

            await using (var lockCmd = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtextextended($1, 0))", conn, tx))
            {
                lockCmd.Parameters.AddWithValue(id.Scope + "\n" + id.Key);
                if (!(bool)(await lockCmd.ExecuteScalarAsync(ct))!)
                {
                    await DisposeAsync(conn, tx);
                    return new CallClaim(ClaimKind.InProgress);
                }
            }

            await using (var insert = new NpgsqlCommand($"""
                INSERT INTO {_t} (scope, key, fingerprint, effect_class, state, fence)
                VALUES ($1, $2, $3, $4, 'claimed', 1)
                ON CONFLICT (scope, key) DO NOTHING
                RETURNING fence
                """, conn, tx))
            {
                insert.Parameters.AddWithValue(id.Scope);
                insert.Parameters.AddWithValue(id.Key);
                insert.Parameters.AddWithValue(fingerprint);
                insert.Parameters.AddWithValue((short)EffectClass.Transactional);
                if (await insert.ExecuteScalarAsync(ct) is long)
                    return new CallClaim(ClaimKind.Acquired, 1, connection: conn, transaction: tx);
            }

            var existing = await ReadAsync(conn, tx, id, forUpdate: false, ct);
            await DisposeAsync(conn, tx);
            return Classify(existing!, fingerprint);
        }
        catch
        {
            await DisposeAsync(conn, tx);
            throw;
        }
    }

    /// <summary>Stores the result in the claim's transaction and commits the effect and the result together.</summary>
    public async Task CompleteTransactionalAsync(CallClaim claim, CallId id, string resultJson, CancellationToken ct = default)
    {
        await using (var cmd = new NpgsqlCommand($"""
            UPDATE {_t} SET state = 'completed', result = $3, completed_at = clock_timestamp()
            WHERE scope = $1 AND key = $2
            """, claim.Connection, claim.Transaction))
        {
            cmd.Parameters.AddWithValue(id.Scope);
            cmd.Parameters.AddWithValue(id.Key);
            cmd.Parameters.Add(new NpgsqlParameter { Value = resultJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await claim.Transaction!.CommitAsync(ct);
    }

    // ---------------------------------------------------------------- external effects

    /// <summary>
    /// Claims an external-effect call in its own short transaction. A first claim gets fence 1. A keyed claim
    /// whose lease expired is taken over with fence + 1, so the slow owner can no longer complete. An unkeyed
    /// claim is recorded as already executing: if its lease expires, the outcome is unknown, never re-run.
    /// </summary>
    public async Task<CallClaim> ClaimAsync(CallId id, string fingerprint, EffectClass effect, TimeSpan lease, CancellationToken ct = default)
    {
        if (effect == EffectClass.Transactional)
            throw new ArgumentException("Transactional calls use BeginTransactionalAsync.", nameof(effect));

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO {_t} (scope, key, fingerprint, effect_class, state, fence, lease_until)
            VALUES ($1, $2, $3, $4, $5, 1, clock_timestamp() + $6)
            ON CONFLICT (scope, key) DO NOTHING
            RETURNING fence
            """, conn, tx))
        {
            insert.Parameters.AddWithValue(id.Scope);
            insert.Parameters.AddWithValue(id.Key);
            insert.Parameters.AddWithValue(fingerprint);
            insert.Parameters.AddWithValue((short)effect);
            insert.Parameters.AddWithValue(effect == EffectClass.UnkeyedExternal ? "executing" : "claimed");
            insert.Parameters.AddWithValue(lease);
            if (await insert.ExecuteScalarAsync(ct) is long)
            {
                await tx.CommitAsync(ct);
                return new CallClaim(ClaimKind.Acquired, 1);
            }
        }

        // Rows are never deleted while a call is open, so the row the INSERT collided with is still there.
        var row = (await ReadAsync(conn, tx, id, forUpdate: true, ct))!;
        if (row.Fingerprint != fingerprint || row.State is "completed" or "unknown" || (row.LeaseAlive && row.State != "released"))
        {
            await tx.CommitAsync(ct);
            return Classify(row, fingerprint);
        }

        if (row.State == "executing")
        {
            // The unkeyed executor is gone and we cannot tell whether the effect happened.
            await SetStateAsync(conn, tx, id, "unknown", ct);
            await tx.CommitAsync(ct);
            return new CallClaim(ClaimKind.Unknown, row.Fence);
        }

        await using (var takeover = new NpgsqlCommand($"""
            UPDATE {_t} SET fence = fence + 1, lease_until = clock_timestamp() + $3, state = $4
            WHERE scope = $1 AND key = $2
            RETURNING fence
            """, conn, tx))
        {
            takeover.Parameters.AddWithValue(id.Scope);
            takeover.Parameters.AddWithValue(id.Key);
            takeover.Parameters.AddWithValue(lease);
            takeover.Parameters.AddWithValue(effect == EffectClass.UnkeyedExternal ? "executing" : "claimed");
            var fence = (long)(await takeover.ExecuteScalarAsync(ct))!;
            await tx.CommitAsync(ct);
            return new CallClaim(ClaimKind.Acquired, fence);
        }
    }

    /// <summary>
    /// Stores the result if <paramref name="fence"/> still owns the call. Returns false when another execution
    /// took over (the caller's result is then discarded). An unkeyed call marked unknown is resolved by its own
    /// executor finishing late.
    /// </summary>
    public async Task<bool> CompleteAsync(CallId id, long fence, string resultJson, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"""
            UPDATE {_t} SET state = 'completed', result = $4, completed_at = clock_timestamp(), lease_until = NULL
            WHERE scope = $1 AND key = $2 AND fence = $3 AND state IN ('claimed', 'executing', 'unknown')
            """);
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        cmd.Parameters.AddWithValue(fence);
        cmd.Parameters.Add(new NpgsqlParameter { Value = resultJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Extends the lease of a call this execution still owns. Returns false once another execution has taken
    /// it over (or it completed): the caller has been fenced out and should stop renewing.
    /// </summary>
    public async Task<bool> RenewAsync(CallId id, long fence, TimeSpan lease, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"""
            UPDATE {_t} SET lease_until = clock_timestamp() + $4
            WHERE scope = $1 AND key = $2 AND fence = $3 AND state IN ('claimed', 'executing')
            """);
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        cmd.Parameters.AddWithValue(fence);
        cmd.Parameters.AddWithValue(lease);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// The tool failed and running it again is safe: the next claim takes the call over at once, with fence + 1.
    /// The row is kept (not deleted) so the fence keeps growing and an old owner can never match it again.
    /// </summary>
    public async Task ReleaseAsync(CallId id, long fence, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"""
            UPDATE {_t} SET state = 'released', lease_until = NULL
            WHERE scope = $1 AND key = $2 AND fence = $3 AND state IN ('claimed', 'executing')
            """);
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        cmd.Parameters.AddWithValue(fence);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The unkeyed tool failed in a way that may have left an effect.</summary>
    public async Task MarkUnknownAsync(CallId id, long fence, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"""
            UPDATE {_t} SET state = 'unknown' WHERE scope = $1 AND key = $2 AND fence = $3 AND state = 'executing'
            """);
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        cmd.Parameters.AddWithValue(fence);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>For a reconciliation job or an operator: record the true outcome of an unknown call.</summary>
    public async Task<bool> ResolveAsync(CallId id, string resultJson, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"""
            UPDATE {_t} SET state = 'completed', result = $3, completed_at = clock_timestamp(), lease_until = NULL
            WHERE scope = $1 AND key = $2 AND state IN ('unknown', 'executing')
            """);
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        cmd.Parameters.Add(new NpgsqlParameter { Value = resultJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>Current state of a call, or null. For tests and reconciliation.</summary>
    public async Task<string?> GetStateAsync(CallId id, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand($"SELECT state FROM {_t} WHERE scope = $1 AND key = $2");
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        return (string?)await cmd.ExecuteScalarAsync(ct);
    }

    // ---------------------------------------------------------------- internals

    sealed record Row(string Fingerprint, string State, long Fence, bool LeaseAlive, string? Result);

    static CallClaim Classify(Row row, string fingerprint) =>
        row.Fingerprint != fingerprint ? new CallClaim(ClaimKind.KeyReused)
        : row.State == "completed" ? new CallClaim(ClaimKind.Completed, row.Fence, row.Result)
        : row.State == "unknown" ? new CallClaim(ClaimKind.Unknown, row.Fence)
        : new CallClaim(ClaimKind.InProgress, row.Fence);

    async Task<Row?> ReadAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CallId id, bool forUpdate, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand($"""
            SELECT fingerprint, state, fence, coalesce(lease_until > clock_timestamp(), false), result::text
            FROM {_t} WHERE scope = $1 AND key = $2 {(forUpdate ? "FOR UPDATE" : "")}
            """, conn, tx);
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new Row(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetBoolean(3), r.IsDBNull(4) ? null : r.GetString(4));
    }

    async Task SetStateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CallId id, string state, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand($"UPDATE {_t} SET state = $3 WHERE scope = $1 AND key = $2", conn, tx);
        cmd.Parameters.AddWithValue(id.Scope);
        cmd.Parameters.AddWithValue(id.Key);
        cmd.Parameters.AddWithValue(state);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    static async Task DisposeAsync(NpgsqlConnection conn, NpgsqlTransaction? tx)
    {
        if (tx is not null) await tx.DisposeAsync();
        await conn.DisposeAsync();
    }

    static string Quote(string identifier) =>
        identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? "\"" + identifier + "\""
            : throw new ArgumentException("Table name must be letters, digits and underscores.", nameof(identifier));
}
