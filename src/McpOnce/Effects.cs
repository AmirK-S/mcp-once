namespace McpOnce;

/// <summary>
/// What a tool's side effect is made of. The class decides what "once" can honestly mean.
/// </summary>
public enum EffectClass
{
    /// <summary>
    /// The effect is a write to the same Postgres database as the call ledger, made through
    /// <see cref="IdempotentCall.Connection"/> and <see cref="IdempotentCall.Transaction"/>.
    /// The effect and the recorded result commit together: exactly once.
    /// </summary>
    Transactional = 1,

    /// <summary>
    /// The effect is a call to an external API that deduplicates on a key (payments, most
    /// ticketing APIs). The tool forwards <see cref="IdempotentCall.DownstreamKey"/>; the call may
    /// be re-sent after a crash, and the provider keeps it to one effect.
    /// </summary>
    KeyedExternal = 2,

    /// <summary>
    /// The effect is a call to an external API that cannot deduplicate (SMS, legacy SOAP).
    /// At most once: after a crash mid-call the outcome is unknown, and a retry gets
    /// an "outcome unknown" error instead of a second effect.
    /// </summary>
    UnkeyedExternal = 3,
}

/// <summary>Marks an MCP server tool as guarded by McpOnce, with the class of its side effect.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IdempotentAttribute(EffectClass effect) : Attribute
{
    public EffectClass Effect { get; } = effect;
}

/// <summary>
/// Thrown by an <see cref="EffectClass.UnkeyedExternal"/> tool when it knows for certain that the
/// effect did not happen (for example the provider refused the request). The claim is released and
/// a retry may execute again. Any other exception leaves the outcome unknown.
/// </summary>
public sealed class EffectNotPerformedException(string message, Exception? inner = null) : Exception(message, inner);
