using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace McpOnce;

/// <summary>Thrown by <see cref="OnceToolCaller"/> when the server says retrying cannot help.</summary>
public sealed class McpOnceException(int code, string message, Exception inner) : Exception(message, inner)
{
    public int Code { get; } = code;
    public bool OutcomeUnknown => Code == McpOnceErrors.OutcomeUnknown;
}

public sealed class OnceRetryOptions
{
    public int MaxAttempts { get; set; } = 50;
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(2);
    public string MetaKey { get; set; } = McpOnceOptions.DefaultMetaKey;
}

/// <summary>
/// Client side: sends one logical tool call with one key, and keeps that key through every retry,
/// reconnection and server instance. The key must be minted before the first send (and persisted by the
/// caller if the caller itself can crash); a key minted per attempt protects nothing.
/// </summary>
public sealed class OnceToolCaller(Func<CancellationToken, ValueTask<McpClient>> connect, OnceRetryOptions? options = null) : IAsyncDisposable
{
    readonly OnceRetryOptions _o = options ?? new();
    McpClient? _client;

    /// <summary>A new key. Time-ordered (UUIDv7) so ledger rows cluster by creation.</summary>
    public static string NewKey() => Guid.CreateVersion7().ToString();

    /// <summary>Number of attempts made by the last call, for tests and metrics.</summary>
    public int LastAttempts { get; private set; }

    public async Task<CallToolResult> CallAsync(string tool, IReadOnlyDictionary<string, object?>? arguments, string key, CancellationToken ct = default)
    {
        var delay = _o.InitialDelay;
        for (var attempt = 1; ; attempt++)
        {
            LastAttempts = attempt;
            try
            {
                _client ??= await connect(ct);
                return await _client.CallToolAsync(tool, arguments, progress: null,
                    new RequestOptions { Meta = new JsonObject { [_o.MetaKey] = key } }, ct);
            }
            catch (McpProtocolException e) when ((int)e.ErrorCode is McpOnceErrors.KeyReused or McpOnceErrors.OutcomeUnknown)
            {
                throw new McpOnceException((int)e.ErrorCode, e.Message, e);
            }
            catch (McpProtocolException e) when ((int)e.ErrorCode != McpOnceErrors.InProgress)
            {
                throw; // a real protocol error (bad arguments, unknown tool): retrying cannot help
            }
            catch (Exception e) when (!ct.IsCancellationRequested && attempt < _o.MaxAttempts && e is not McpOnceException)
            {
                // In progress elsewhere, or the transport failed (the server died, the response was lost).
                if (e is not McpProtocolException) await ResetAsync();
            }

            await Task.Delay(delay, ct);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _o.MaxDelay.Ticks));
        }
    }

    /// <summary>
    /// Wraps an MCP tool for <c>FunctionInvokingChatClient</c>: each invocation by the model mints one key and
    /// keeps it through retries. If the agent process itself dies and the model re-plans, that is a new call
    /// with a new key; McpOnce does not cover it.
    /// </summary>
    public AIFunction Wrap(McpClientTool tool) => new OnceFunction(this, tool);

    async Task ResetAsync()
    {
        if (_client is not null)
        {
            try { await _client.DisposeAsync(); } catch { /* the transport is already broken */ }
            _client = null;
        }
    }

    public ValueTask DisposeAsync() => new(ResetAsync());

    sealed class OnceFunction(OnceToolCaller caller, McpClientTool inner) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken ct)
        {
            var result = await caller.CallAsync(Name, arguments, NewKey(), ct);
            return JsonSerializer.SerializeToElement(result, McpJsonUtilities.DefaultOptions);
        }
    }
}
