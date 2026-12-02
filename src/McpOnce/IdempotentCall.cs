using Npgsql;

namespace McpOnce;

/// <summary>
/// Per-request view of the guarded call, injected into tool methods. Inactive when the tool is called
/// without a key (or McpOnce is not installed); the tool must then run its effect on its own.
/// </summary>
public sealed class IdempotentCall
{
    public bool IsActive { get; private set; }

    /// <summary>The client's key, as sent.</summary>
    public string? Key { get; private set; }

    /// <summary>
    /// A key derived from (caller, key, tool), the same on every instance and every retry.
    /// Forward it to downstream APIs as their own idempotency key.
    /// </summary>
    public string? DownstreamKey { get; private set; }

    /// <summary>Transactional calls only: the connection holding the claim.</summary>
    public NpgsqlConnection? Connection { get; private set; }

    /// <summary>Transactional calls only: write your effect in this transaction; McpOnce commits it with the result.</summary>
    public NpgsqlTransaction? Transaction { get; private set; }

    internal void Bind(string key, string downstreamKey, NpgsqlConnection? connection, NpgsqlTransaction? transaction)
    {
        IsActive = true;
        Key = key;
        DownstreamKey = downstreamKey;
        Connection = connection;
        Transaction = transaction;
    }
}
