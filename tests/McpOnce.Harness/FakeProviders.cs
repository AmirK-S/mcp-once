using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace McpOnce.Harness;

/// <summary>
/// The outside world, kept in the test process so it survives every kill of the MCP server.
/// The payment provider deduplicates on Idempotency-Key, as Stripe does; the SMS provider cannot.
/// Counters here are the ground truth of how many effects happened.
/// </summary>
public sealed class FakeProviders : IAsyncDisposable
{
    readonly WebApplication _app;
    readonly ConcurrentDictionary<string, string> _chargesByKey = new();
    int _chargeRequests, _sms;
    TimeSpan _chargeDelay;

    public string Url { get; private set; } = "";
    public int Charges => _chargesByKey.Count;
    public int ChargeRequests => _chargeRequests;
    public int SmsSent => _sms;

    /// <summary>Makes every charge request wait, so a test can push a call past its lease.</summary>
    public void SetChargeDelay(TimeSpan delay) => _chargeDelay = delay;

    FakeProviders(WebApplication app) => _app = app;

    public static async Task<FakeProviders> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var providers = new FakeProviders(app);

        app.MapPost("/charges", async (HttpRequest req) =>
        {
            Interlocked.Increment(ref providers._chargeRequests);
            if (providers._chargeDelay > TimeSpan.Zero) await Task.Delay(providers._chargeDelay);
            var key = req.Headers["Idempotency-Key"].ToString();
            var id = providers._chargesByKey.GetOrAdd(key, _ => "ch_" + Guid.NewGuid().ToString("N")[..12]);
            return Results.Json(new { id });
        });
        app.MapPost("/sms", () =>
        {
            Interlocked.Increment(ref providers._sms);
            return Results.Ok();
        });

        await app.StartAsync();
        providers.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return providers;
    }

    public void Reset()
    {
        _chargesByKey.Clear();
        _chargeRequests = 0;
        _sms = 0;
        _chargeDelay = TimeSpan.Zero;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
