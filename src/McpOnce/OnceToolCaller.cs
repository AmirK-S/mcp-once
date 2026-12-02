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

    /// <summary>
    /// Retry tools the server does not advertise as guarded. Off by default: retrying an unguarded tool after a
    /// lost response can repeat its effect. The test suite turns it on only to reproduce that.
    /// </summary>
    public bool RetryUnguardedTools { get; set; }
}

/// <summary>
/// Client side: sends one logical tool call with one key, and keeps that key through every retry,
/// reconnection and server instance. The key must be minted before the first send (and persisted by the
/// caller if the caller itself can crash); a key minted per attempt protects nothing.
/// Retries happen only for tools the server lists as guarded (<see cref="McpOnceFilter.EffectMetaKey"/>), and
/// only on transport failures and "in progress". Safe for concurrent calls.
/// </summary>
public sealed class OnceToolCaller(Func<CancellationToken, ValueTask<McpClient>> connect, OnceRetryOptions? options = null) : IAsyncDisposable
{
    readonly OnceRetryOptions _o = options ?? new();
    readonly SemaphoreSlim _gate = new(1, 1);
    McpClient? _client;
    HashSet<string> _guarded = [];

    /// <summary>A new key. Time-ordered (UUIDv7) so ledger rows cluster by creation.</summary>
    public static string NewKey() => Guid.CreateVersion7().ToString();

    /// <summary>Number of attempts made by the most recent call to finish, for tests and metrics.</summary>
    public int LastAttempts { get; private set; }

    public async Task<CallToolResult> CallAsync(string tool, IReadOnlyDictionary<string, object?>? arguments, string key, CancellationToken ct = default)
    {
        var delay = _o.InitialDelay;
        for (var attempt = 1; ; attempt++)
        {
            McpClient? client = null;
            var guarded = false;
            var sent = false; // until the call is sent, a retry cannot repeat anything
            try
            {
                (client, guarded) = await GetClientAsync(tool, ct);
                sent = true;
                var result = await client.CallToolAsync(tool, arguments, progress: null,
                    new RequestOptions { Meta = new JsonObject { [_o.MetaKey] = key } }, ct);
                LastAttempts = attempt;
                return result;
            }
            catch (McpProtocolException e) when ((int)e.ErrorCode is McpOnceErrors.KeyReused or McpOnceErrors.OutcomeUnknown)
            {
                LastAttempts = attempt;
                throw new McpOnceException((int)e.ErrorCode, e.Message, e);
            }
            catch (Exception e) when (Retryable(e, ct) && (guarded || !sent || _o.RetryUnguardedTools) && attempt < _o.MaxAttempts)
            {
                if (e is not McpProtocolException && client is not null) await ResetAsync(client);
            }
            catch
            {
                LastAttempts = attempt;
                throw;
            }

            await Task.Delay(delay, ct);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _o.MaxDelay.Ticks));
        }
    }

    /// <summary>In progress elsewhere, or the transport failed: the server died or the response was lost.</summary>
    static bool Retryable(Exception e, CancellationToken ct) => e switch
    {
        McpProtocolException p => (int)p.ErrorCode == McpOnceErrors.InProgress,
        OperationCanceledException => !ct.IsCancellationRequested, // a transport timeout, not the caller
        HttpRequestException or IOException or TimeoutException => true,
        McpException => true, // the SDK's own transport and session failures
        _ => false,
    };

    /// <summary>
    /// Wraps an MCP tool for <c>FunctionInvokingChatClient</c>: each invocation by the model mints one key and
    /// keeps it through retries. If the agent process itself dies and the model re-plans, that is a new call
    /// with a new key; McpOnce does not cover it.
    /// </summary>
    public AIFunction Wrap(McpClientTool tool) => new OnceFunction(this, tool);

    async Task<(McpClient Client, bool Guarded)> GetClientAsync(string tool, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is null)
            {
                var client = await connect(ct);
                try
                {
                    _guarded = (await client.ListToolsAsync(cancellationToken: ct))
                        .Where(t => t.ProtocolTool.Meta?[McpOnceFilter.EffectMetaKey] is not null)
                        .Select(t => t.Name).ToHashSet();
                }
                catch
                {
                    await client.DisposeAsync();
                    throw;
                }
                _client = client;
            }
            return (_client, _guarded.Contains(tool));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Drops the client that failed, unless another call already replaced it.</summary>
    async Task ResetAsync(McpClient failed)
    {
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_client, failed)) return;
            _client = null;
        }
        finally { _gate.Release(); }
        try { await failed.DisposeAsync(); } catch { /* the transport is already broken */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is { } c) await ResetAsync(c);
    }

    sealed class OnceFunction(OnceToolCaller caller, McpClientTool inner) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken ct)
        {
            var result = await caller.CallAsync(Name, arguments, NewKey(), ct);
            return JsonSerializer.SerializeToElement(result, McpJsonUtilities.DefaultOptions);
        }
    }
}
