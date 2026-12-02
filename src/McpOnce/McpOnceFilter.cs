using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpOnce;

/// <summary>The call-tool filter. Tools without <see cref="IdempotentAttribute"/> pass through untouched.</summary>
public sealed class McpOnceFilter(CallLedger ledger, McpOnceOptions options)
{
    /// <summary>Set to true in <c>_meta</c> of a result that was replayed from the ledger instead of executed.</summary>
    public const string ReplayedMetaKey = "io.github.amirk-s.mcponce/replayed";

    /// <summary>
    /// Set in <c>_meta</c> of each guarded tool in <c>tools/list</c> (value: its effect class), so a client knows
    /// which tools are safe to retry with the same key.
    /// </summary>
    public const string EffectMetaKey = "io.github.amirk-s.mcponce/effect";

    /// <summary>Marks guarded tools in the <c>tools/list</c> result.</summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> AdvertiseGuardedTools(McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, ct) =>
        {
            var result = await next(context, ct);
            var collection = context.Server.ServerOptions.ToolCollection;
            foreach (var tool in result.Tools)
            {
                McpServerTool? server = null;
                if (collection?.TryGetPrimitive(tool.Name, out server) != true) continue;
                if (server!.Metadata.OfType<IdempotentAttribute>().FirstOrDefault() is not { } attr) continue;
                tool.Meta ??= new JsonObject();
                tool.Meta[EffectMetaKey] = attr.Effect.ToString();
            }
            return result;
        };

    public McpRequestHandler<CallToolRequestParams, CallToolResult> Wrap(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, ct) =>
        {
            var effect = FindEffect(context);
            if (effect is null) return await next(context, ct);

            var key = ReadKey(context.Params?.Meta);
            if (key is null)
            {
                if (options.RequireKey)
                    throw new McpProtocolException($"Tool '{context.Params!.Name}' requires an idempotency key in _meta['{options.MetaKey}'].", McpErrorCode.InvalidParams);
                return await next(context, ct);
            }

            var tool = context.Params!.Name;
            var id = new CallId(ScopeOf(context.User), key);
            var fingerprint = Fingerprint.Of(tool, context.Params.Arguments);
            var call = context.Services!.GetRequiredService<IdempotentCall>();
            var downstream = Fingerprint.Downstream(id.Scope, key, tool);

            if (effect == EffectClass.Transactional)
            {
                await using var claim = await ledger.BeginTransactionalAsync(id, fingerprint, ct);
                if (claim.Kind != ClaimKind.Acquired) return Refuse(claim, key);

                call.Bind(key, downstream, claim.Connection, claim.Transaction);
                var result = await next(context, ct); // an exception disposes the claim: effect and claim roll back together
                await ledger.CompleteTransactionalAsync(claim, id, Serialize(result), ct);
                return result;
            }

            var external = await ledger.ClaimAsync(id, fingerprint, effect.Value, options.Lease, ct);
            if (external.Kind != ClaimKind.Acquired) return Refuse(external, key);

            call.Bind(key, downstream, null, null);
            using var stopRenewing = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var renewal = RenewWhileRunningAsync(id, external.Fence, stopRenewing.Token);
            CallToolResult executed;
            try
            {
                executed = await next(context, ct);
            }
            catch (EffectNotPerformedException)
            {
                await ledger.ReleaseAsync(id, external.Fence, CancellationToken.None);
                throw;
            }
            catch when (effect == EffectClass.KeyedExternal)
            {
                // Safe to run again: the downstream key keeps the effect single.
                await ledger.ReleaseAsync(id, external.Fence, CancellationToken.None);
                throw;
            }
            catch
            {
                await ledger.MarkUnknownAsync(id, external.Fence, CancellationToken.None);
                throw;
            }
            finally
            {
                stopRenewing.Cancel();
                await renewal;
            }

            if (!await ledger.CompleteAsync(id, external.Fence, Serialize(executed), CancellationToken.None))
                throw McpOnceErrors.Error(McpOnceErrors.InProgress,
                    $"Call '{key}' was taken over by another execution after its lease expired; retry with the same key to read its result.");
            return executed;
        };

    async Task RenewWhileRunningAsync(CallId id, long fence, CancellationToken ct)
    {
        if (options.HeartbeatInterval <= TimeSpan.Zero) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.HeartbeatInterval, ct);
                if (!await ledger.RenewAsync(id, fence, options.Lease, ct)) return; // fenced out: stop
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { /* a transient database error: try again next beat; if it lasts, the lease lapses and fencing takes over */ }
        }
    }

    static CallToolResult Refuse(CallClaim claim, string key) => claim.Kind switch
    {
        ClaimKind.Completed => Replay(claim.ResultJson!),
        ClaimKind.InProgress => throw McpOnceErrors.Error(McpOnceErrors.InProgress, $"Call '{key}' is in progress elsewhere; retry with the same key."),
        ClaimKind.KeyReused => throw McpOnceErrors.Error(McpOnceErrors.KeyReused, $"Key '{key}' was already used for another tool or other arguments."),
        ClaimKind.Unknown => throw McpOnceErrors.Error(McpOnceErrors.OutcomeUnknown, $"Call '{key}' started an effect that cannot be deduplicated and its executor stopped; the outcome is unknown and it will not be run again."),
        _ => throw new InvalidOperationException(claim.Kind.ToString()),
    };

    static CallToolResult Replay(string json)
    {
        var result = JsonSerializer.Deserialize<CallToolResult>(json, McpJsonUtilities.DefaultOptions)!;
        result.Meta ??= new JsonObject();
        result.Meta[ReplayedMetaKey] = true;
        return result;
    }

    static string Serialize(CallToolResult result) => JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions);

    string? ReadKey(JsonObject? meta)
    {
        if (meta is null || !meta.TryGetPropertyValue(options.MetaKey, out var node) || node is null) return null;
        if (node.GetValueKind() != JsonValueKind.String)
            throw new McpProtocolException($"_meta['{options.MetaKey}'] must be a string.", McpErrorCode.InvalidParams);
        var key = node.GetValue<string>();
        if (key.Length == 0 || key.Length > options.MaxKeyLength)
            throw new McpProtocolException($"_meta['{options.MetaKey}'] must be 1 to {options.MaxKeyLength} characters.", McpErrorCode.InvalidParams);
        return key;
    }

    static EffectClass? FindEffect(RequestContext<CallToolRequestParams> context)
    {
        var tool = context.MatchedPrimitive as McpServerTool;
        if (tool is null && context.Params?.Name is { } name)
            context.Server.ServerOptions.ToolCollection?.TryGetPrimitive(name, out tool);
        return tool?.Metadata.OfType<IdempotentAttribute>().FirstOrDefault()?.Effect;
    }

    /// <summary>Keys are per caller: one tenant cannot read another's stored result by guessing a key.</summary>
    internal static string ScopeOf(ClaimsPrincipal? user) =>
        user?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user?.FindFirst("sub")?.Value ?? "anonymous";
}
