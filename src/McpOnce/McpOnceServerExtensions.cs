using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace McpOnce;

public static class McpOnceServerExtensions
{
    /// <summary>
    /// Guards every tool marked <see cref="IdempotentAttribute"/>. Needs an <see cref="NpgsqlDataSource"/> in DI
    /// (the ledger lives there, and transactional tools write their effect there). Call
    /// <see cref="CallLedger.EnsureSchemaAsync"/> once at startup.
    /// </summary>
    public static IMcpServerBuilder WithMcpOnce(this IMcpServerBuilder builder, Action<McpOnceOptions>? configure = null)
    {
        var options = new McpOnceOptions();
        configure?.Invoke(options);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new CallLedger(sp.GetRequiredService<NpgsqlDataSource>(), options.Table));
        builder.Services.AddSingleton<McpOnceFilter>();
        builder.Services.AddScoped<IdempotentCall>();
        builder.Services.Configure<ModelContextProtocol.Server.McpServerOptions>(o => o.ScopeRequests = true);
        builder.Services.PostConfigure<ModelContextProtocol.Server.McpServerOptions>(McpOnceFilter.AdvertiseGuardedTools);
        return builder.WithRequestFilters(f => f.AddCallToolFilter(next =>
        {
            McpOnceFilter? filter = null;
            var wrapped = (ModelContextProtocol.Server.McpRequestHandler<ModelContextProtocol.Protocol.CallToolRequestParams, ModelContextProtocol.Protocol.CallToolResult>?)null;
            return async (context, ct) =>
            {
                filter ??= context.Services!.GetRequiredService<McpOnceFilter>();
                wrapped ??= filter.Wrap(next);
                return await wrapped(context, ct);
            };
        }));
    }
}
