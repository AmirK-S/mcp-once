using ModelContextProtocol;

namespace McpOnce;

/// <summary>
/// JSON-RPC error codes McpOnce returns, in the implementation-defined server range (-32000 to -32099).
/// </summary>
public static class McpOnceErrors
{
    /// <summary>Another execution holds this key. Retryable: retry later with the same key.</summary>
    public const int InProgress = -32041;

    /// <summary>The key was already used for a different tool or different arguments. Not retryable.</summary>
    public const int KeyReused = -32042;

    /// <summary>An unkeyed external effect may or may not have happened. Not retryable; needs a human or a reconciliation job.</summary>
    public const int OutcomeUnknown = -32043;

    internal static McpProtocolException Error(int code, string message) => new(message, (McpErrorCode)code);
}
