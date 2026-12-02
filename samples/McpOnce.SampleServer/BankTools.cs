using System.ComponentModel;
using System.Net.Http.Json;
using ModelContextProtocol.Server;
using Npgsql;

namespace McpOnce.SampleServer;

[McpServerToolType]
public sealed class BankTools(NpgsqlDataSource db, IHttpClientFactory http, IdempotentCall call)
{
    public static async Task EnsureSchemaAsync(NpgsqlDataSource db)
    {
        await using var cmd = db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS ledger_entries (
                id          bigserial PRIMARY KEY,
                from_acct   text   NOT NULL,
                to_acct     text   NOT NULL,
                amount      bigint NOT NULL,
                created_at  timestamptz NOT NULL DEFAULT clock_timestamp()
            )
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    [McpServerTool(Name = "transfer"), Description("Moves money between two internal accounts.")]
    [Idempotent(EffectClass.Transactional)]
    public async Task<string> Transfer(string from, string to, long amountCents, CancellationToken ct)
    {
        Faults.At("transfer", "before-effect");
        await Faults.PauseAsync(ct);

        // Guarded: write in McpOnce's transaction. Unguarded (no key, or the baseline): autocommit.
        await using var own = call.IsActive ? null : await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO ledger_entries (from_acct, to_acct, amount) VALUES ($1, $2, $3) RETURNING id",
            call.Connection ?? own, call.Transaction);
        cmd.Parameters.AddWithValue(from);
        cmd.Parameters.AddWithValue(to);
        cmd.Parameters.AddWithValue(amountCents);
        var id = (long)(await cmd.ExecuteScalarAsync(ct))!;

        await Faults.PauseAsync(ct);
        Faults.At("transfer", "after-effect");
        return $"transfer {id}: {amountCents} cents from {from} to {to}";
    }

    [McpServerTool(Name = "charge_card"), Description("Charges a card through the payment provider.")]
    [Idempotent(EffectClass.KeyedExternal)]
    public async Task<string> ChargeCard(string card, long amountCents, CancellationToken ct)
    {
        Faults.At("charge_card", "before-effect");
        await Faults.PauseAsync(ct);

        using var request = new HttpRequestMessage(HttpMethod.Post, Environment.GetEnvironmentVariable("PAYMENTS_URL") + "/charges")
        {
            Content = JsonContent.Create(new { card, amountCents }),
        };
        // A careful tool without McpOnce still sends a key, but it can only mint one per execution,
        // so a retry of the same logical call gets a new one.
        request.Headers.Add("Idempotency-Key", call.DownstreamKey ?? Guid.NewGuid().ToString());
        using var response = await http.CreateClient().SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>(ct);

        await Faults.PauseAsync(ct);
        Faults.At("charge_card", "after-effect");
        return $"charge {charge!.Id}: {amountCents} cents on {card} (provider request {charge.Request})";
    }

    [McpServerTool(Name = "send_sms"), Description("Sends a text message through a provider that cannot deduplicate.")]
    [Idempotent(EffectClass.UnkeyedExternal)]
    public async Task<string> SendSms(string to, string text, CancellationToken ct)
    {
        Faults.At("send_sms", "before-effect");
        await Faults.PauseAsync(ct);

        using var response = await http.CreateClient().PostAsJsonAsync(Environment.GetEnvironmentVariable("SMS_URL") + "/sms", new { to, text }, ct);
        // A 4xx is a refusal: nothing was sent, so McpOnce may let a retry run again.
        // A 5xx or a timeout could mean "sent, then failed": the outcome is unknown.
        if ((int)response.StatusCode is >= 400 and < 500)
            throw new EffectNotPerformedException($"SMS provider refused the message ({(int)response.StatusCode}).");
        response.EnsureSuccessStatusCode();

        await Faults.PauseAsync(ct);
        Faults.At("send_sms", "after-effect");
        return $"sms sent to {to}";
    }

    sealed record ChargeResponse(string Id, int Request);
}
