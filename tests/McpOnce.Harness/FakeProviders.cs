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
    int _chargeRequests, _sms, _failCharges, _smsStatus;
    TimeSpan _chargeDelay;

    public string Url { get; private set; } = "";
    public int Charges => _chargesByKey.Count;
    public int ChargeRequests => _chargeRequests;
    public int SmsSent => _sms;

    /// <summary>The next <paramref name="count"/> charge requests answer 500 without charging.</summary>
    public void FailNextCharges(int count) => _failCharges = count;

    /// <summary>The next SMS request answers this status without sending (400: refused; 500: the caller cannot tell).</summary>
    public void FailNextSms(int status) => _smsStatus = status;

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
            var request = Interlocked.Increment(ref providers._chargeRequests);
            if (Interlocked.Decrement(ref providers._failCharges) >= 0) return Results.StatusCode(500);
            if (providers._chargeDelay > TimeSpan.Zero) await Task.Delay(providers._chargeDelay);
            var key = req.Headers["Idempotency-Key"].ToString();
            var id = providers._chargesByKey.GetOrAdd(key, _ => "ch_" + Guid.NewGuid().ToString("N")[..12]);
            return Results.Json(new { id, request }); // request: which HTTP request produced this answer
        });
        app.MapPost("/sms", () =>
        {
            var status = Interlocked.Exchange(ref providers._smsStatus, 0);
            if (status != 0) return Results.StatusCode(status);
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
        _failCharges = 0;
        _smsStatus = 0;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
