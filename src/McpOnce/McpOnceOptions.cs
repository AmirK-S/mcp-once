namespace McpOnce;

public sealed class McpOnceOptions
{
    /// <summary>
    /// The <c>_meta</c> key that carries the idempotency key on <c>tools/call</c>. MCP has no standard key yet
    /// (see modelcontextprotocol/modelcontextprotocol#3394), so the default is vendor-prefixed, as the spec asks.
    /// </summary>
    public string MetaKey { get; set; } = DefaultMetaKey;

    public const string DefaultMetaKey = "io.github.amirk-s.mcponce/idempotency-key";

    /// <summary>
    /// How long a claim on an external-effect call lives without completing before another instance may
    /// take over (keyed) or declare the outcome unknown (unkeyed). Set it above your slowest tool.
    /// Transactional calls do not use it: their claim is a Postgres lock that dies with the connection.
    /// </summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often a running external-effect call renews its lease. Null means a third of <see cref="Lease"/>.
    /// <see cref="TimeSpan.Zero"/> turns renewal off (only to simulate a stalled owner in tests).
    /// With renewal, a slow tool is never taken over while its process is alive; a takeover means the owner
    /// died or lost the database, and fencing keeps its late result out.
    /// </summary>
    public TimeSpan? Heartbeat { get; set; }

    internal TimeSpan HeartbeatInterval => Heartbeat ?? Lease / 3;

    /// <summary>When true, a guarded tool called without a key is rejected instead of running unprotected.</summary>
    public bool RequireKey { get; set; }

    /// <summary>Longest key accepted.</summary>
    public int MaxKeyLength { get; set; } = 255;

    /// <summary>Name of the ledger table.</summary>
    public string Table { get; set; } = "mcponce_calls";
}
