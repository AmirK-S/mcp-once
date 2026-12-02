# McpOnce

**An MCP tool that moves money should move it once, even when the server dies and the client retries.**
McpOnce adds idempotent tool calls to the official [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)
(v2.4, stateless Streamable HTTP): one key per logical call, a Postgres ledger shared by every instance, and
a guarantee stated per kind of side effect instead of a blanket "exactly once".

MCP has no idempotency key today. When a `tools/call` response is lost, a retry runs the tool again; the
problem is reproduced in the spec repository
([modelcontextprotocol#3394](https://github.com/modelcontextprotocol/modelcontextprotocol/issues/3394)).
Why the protocol cannot do it alone, and every design decision: [DESIGN.md](DESIGN.md).

## Guarantees, each with a test that fails when it breaks

| | Guarantee | How | Proof |
|---|---|---|---|
| G1 | A tool whose effect is a write to the same Postgres runs **exactly once** across `kill -9` and failover | the effect and the stored result commit in one transaction; the claim is an advisory lock that dies with the connection | [CrashMatrixTests](tests/McpOnce.Tests/CrashMatrixTests.cs) `transfer` rows, [LedgerTests](tests/McpOnce.Tests/LedgerTests.cs) |
| G2 | A tool calling an API that deduplicates (payments) makes **one effect** across crashes | a key derived from (caller, key, tool) is forwarded downstream, the same on every instance and retry | `charge_card` rows |
| G3 | A tool calling an API that cannot deduplicate (SMS) runs **at most once**, and says so | claimed as `executing` before the effect; if the owner dies, retries get `-32043 outcome unknown`, never a second run | `send_sms` rows, `Unkeyed_call_whose_executor_vanished...` |
| G4 | Concurrent duplicates over several instances make one effect and one answer | non-blocking claim; duplicates get `-32041 in progress` and later the stored result | [ConcurrencyTests](tests/McpOnce.Tests/ConcurrencyTests.cs) `Sixteen_concurrent_duplicates...` |
| G5 | A slow tool is not taken over while its owner lives; a stalled owner is fenced out | lease renewed while running; takeover bumps a fencing token; results are stored only by the current fence | `Slow_call_is_not_taken_over...`, `Stalled_owner_is_taken_over_and_fenced_out...` |
| G6 | A key reused with other arguments is refused, and keys are per caller | canonical fingerprint of tool and arguments; ledger key is (principal, key) | `Key_reused...`, [FingerprintTests](tests/McpOnce.Tests/FingerprintTests.cs), [ScopeTests](tests/McpOnce.Tests/ScopeTests.cs) |
| G7 | Without McpOnce, the same scenarios **do** duplicate | the baseline is tested too, so the problem stays proven | `Without_McpOnce_retries_duplicate_effects` |

Every test runs real processes: the sample server is killed with `SIGKILL` at a chosen point or at a random
moment, a second stateless instance serves the retry, Postgres runs in a container, and fake providers in the
test process count the real effects. [tools/mutations.py](tools/mutations.py) breaks each guarantee on purpose
and checks that a test fails.

## Use it

Server (ASP.NET Core, official SDK):

```csharp
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddMcpServer()
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<BankTools>()
    .WithMcpOnce(o => o.Lease = TimeSpan.FromSeconds(30));
// once at startup: await app.Services.GetRequiredService<CallLedger>().EnsureSchemaAsync();

[McpServerToolType]
public sealed class BankTools(IdempotentCall call, IHttpClientFactory http)
{
    [McpServerTool, Idempotent(EffectClass.Transactional)]
    public async Task<string> Transfer(string from, string to, long amountCents, CancellationToken ct)
    {
        // write through call.Connection / call.Transaction: committed together with the result
    }

    [McpServerTool, Idempotent(EffectClass.KeyedExternal)]
    public async Task<string> ChargeCard(string card, long amountCents, CancellationToken ct)
    {
        // send call.DownstreamKey as the provider's Idempotency-Key
    }
}
```

Client (one key per logical call, kept through retries, reconnections and instances):

```csharp
await using var caller = new OnceToolCaller(async ct =>
    await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = serverUrl }), cancellationToken: ct));
var key = OnceToolCaller.NewKey();           // mint once, before the first send; persist it if you can crash
var result = await caller.CallAsync("transfer", args, key);

// Or for Microsoft.Extensions.AI: one key per model invocation of the tool
AIFunction tool = caller.Wrap(mcpClientTool); // hand to FunctionInvokingChatClient
```

The full sample is [samples/McpOnce.SampleServer](samples/McpOnce.SampleServer).

## Run it

Needs the .NET 10 SDK and Docker.

```bash
dotnet build
dotnet test                                                  # 52 tests, about 90 seconds
python3 tools/mutations.py                                   # each guarantee broken on purpose
dotnet run -c Release --project bench/McpOnce.Bench          # the numbers below, rewritten in place
```

## Measured

<!-- bench:start -->
<!-- bench:end -->

## Not covered, said plainly

- **The agent's own crash.** If the agent process dies and the model re-plans, the new call has a new key.
  Covering it needs the key persisted in the agent's checkpoint before the first send.
- **Unkeyed APIs** stay at most once: an "outcome unknown" needs reconciliation (`CallLedger.ResolveAsync`).
- **Postgres only.** SQL Server would need an `sp_getapplock` version of the transactional claim.
- **No retention job** for ledger rows yet.
- **Not tested end to end:** tool exceptions in the external classes (release or unknown), `RequireKey`, and
  a real authenticated principal through the HTTP pipeline (the scope function is unit-tested).
- **Not published on NuGet.** The `_meta` key is vendor-prefixed (`io.github.amirk-s.mcponce/idempotency-key`)
  until MCP standardizes one.

MIT licence.
