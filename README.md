# McpOnce

**An MCP tool that moves money should move it once, even when the server dies and the client retries.**
McpOnce adds idempotent tool calls to the official [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)
(v2.4, stateless Streamable HTTP): one key per logical call, a Postgres ledger shared by every instance, and
a guarantee stated per kind of side effect instead of a blanket "exactly once".

MCP has no idempotency key today. When a `tools/call` response is lost, a retry runs the tool again; the
problem is reproduced in the spec repository
([modelcontextprotocol#3394](https://github.com/modelcontextprotocol/modelcontextprotocol/issues/3394)).
Why the protocol cannot do it alone, and every design decision: [DESIGN.md](https://github.com/AmirK-S/mcp-once/blob/main/DESIGN.md).

## Guarantees, each with a test that fails when it breaks

| | Guarantee | How | Proof |
|---|---|---|---|
| G1 | A tool whose effect is a write to the same Postgres runs **exactly once** across `kill -9` and failover | the effect and the stored result commit in one transaction; the claim is an advisory lock that dies with the connection | [CrashMatrixTests](https://github.com/AmirK-S/mcp-once/blob/main/tests/McpOnce.Tests/CrashMatrixTests.cs) `transfer` rows, [LedgerTests](https://github.com/AmirK-S/mcp-once/blob/main/tests/McpOnce.Tests/LedgerTests.cs) |
| G2 | A tool calling an API that deduplicates (payments) makes **one effect** across crashes | a key derived from (caller, key, tool) is forwarded downstream, the same on every instance and retry | `charge_card` rows |
| G3 | A tool calling an API that cannot deduplicate (SMS) runs **at most once**, and says so | claimed as `executing` before the effect; if the owner dies, retries get `-32043 outcome unknown`, never a second run | `send_sms` rows, `Unkeyed_call_whose_executor_vanished...` |
| G4 | Concurrent duplicates over several instances make one effect and one answer | non-blocking claim; duplicates get `-32041 in progress` and later the stored result | [ConcurrencyTests](https://github.com/AmirK-S/mcp-once/blob/main/tests/McpOnce.Tests/ConcurrencyTests.cs) `Sixteen_concurrent_duplicates...` |
| G5 | A slow tool is not taken over while its owner lives; a stalled owner is fenced out | lease renewed while running; takeover bumps a fencing token; results are stored only by the current fence | `Slow_call_is_not_taken_over...`, `Stalled_owner_is_taken_over_and_fenced_out...` |
| G6 | A key reused with other arguments is refused, and keys are per authenticated caller | canonical fingerprint of tool and arguments; ledger key is (principal, key); unauthenticated callers share one scope | `Key_reused...`, [FingerprintTests](https://github.com/AmirK-S/mcp-once/blob/main/tests/McpOnce.Tests/FingerprintTests.cs), [ScopeTests](https://github.com/AmirK-S/mcp-once/blob/main/tests/McpOnce.Tests/ScopeTests.cs) |
| G7 | A tool that throws is handled by class: re-run if safe, "outcome unknown" if not | released (fence kept) or marked unknown; `EffectNotPerformedException` for known refusals | [ToolFailureTests](https://github.com/AmirK-S/mcp-once/blob/main/tests/McpOnce.Tests/ToolFailureTests.cs) |
| G8 | The client retries only what the server guards | guarded tools carry `_meta[".../effect"]` in `tools/list`; other tools are never re-sent once sent | `Client_does_not_retry_a_tool_the_server_does_not_guard` |
| G9 | Without McpOnce, the same scenarios **do** duplicate | the baseline is tested too, so the problem stays proven | `Without_McpOnce_retries_duplicate_effects` |

Every test runs real processes: the sample server is killed with `SIGKILL` at a chosen point or at a random
moment, a second stateless instance serves the retry, Postgres runs in a container, and fake providers in the
test process count the real effects. [tools/mutations.py](https://github.com/AmirK-S/mcp-once/blob/main/tools/mutations.py) breaks each guarantee on purpose
and checks that a test fails.

## Use it

```bash
dotnet add package McpOnce
```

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

The full sample is [samples/McpOnce.SampleServer](https://github.com/AmirK-S/mcp-once/blob/main/samples/McpOnce.SampleServer).

## Run it

Needs the .NET 10 SDK and Docker.

```bash
dotnet build
dotnet test                                                  # 63 tests, about 2 minutes
python3 tools/mutations.py                                   # each guarantee broken on purpose
dotnet run -c Release --project bench/McpOnce.Bench          # the numbers below, rewritten in place
```

## Measured

<!-- bench:start -->
Measured 2026-12-02 on Apple M5, 10 cores, macOS 27.2.1; .NET 10.0.15; MCP C# SDK 2.4.0.0; Postgres 17.12 (Docker, postgres:17-alpine). Run: 11,8 min. Raw data: `results/bench-2026-12-02.json`.

**Crash at a chosen point** (SIGKILL of instance A, client keeps its key and fails over to instance B; 5 runs per cell; cell = real effects per logical call, then what the client got):

| Tool (effect class) | Crash point | Without McpOnce | With McpOnce |
|---|---|---|---|
| `transfer` (transactional) | none | 1 effect, success | 1 effect, success |
| `transfer` (transactional) | before-effect | 1 effect, success | 1 effect, success |
| `transfer` (transactional) | after-effect | 2 effects, success | 1 effect, success |
| `transfer` (transactional) | after-commit | 2 effects, success | 1 effect, stored result replayed |
| `charge_card` (keyed external) | none | 1 effect, success | 1 effect, success |
| `charge_card` (keyed external) | before-effect | 1 effect, success | 1 effect, success |
| `charge_card` (keyed external) | after-effect | 2 effects, success | 1 effect, success |
| `charge_card` (keyed external) | after-commit | 2 effects, success | 1 effect, stored result replayed |
| `send_sms` (unkeyed external) | none | 1 effect, success | 1 effect, success |
| `send_sms` (unkeyed external) | before-effect | 1 effect, success | 0 effects, "outcome unknown" |
| `send_sms` (unkeyed external) | after-effect | 2 effects, success | 1 effect, "outcome unknown" |
| `send_sms` (unkeyed external) | after-commit | 2 effects, success | 1 effect, stored result replayed |

**kill -9 at a random moment** (40 calls per tool and mode, kill delay uniform in 0 to 180 ms, tool pauses 60 ms before and after its effect):

| Tool | Mode | Exactly one effect | Duplicated (2+) | No effect | Client told "outcome unknown" |
|---|---|---|---|---|---|
| `transfer` | without | 21 | 19 | 0 | 0 |
| `transfer` | McpOnce | 40 | 0 | 0 | 0 |
| `charge_card` | without | 22 | 18 | 0 | 0 |
| `charge_card` | McpOnce | 40 | 0 | 0 | 0 |
| `send_sms` | without | 29 | 11 | 0 | 0 |
| `send_sms` | McpOnce | 23 | 0 | 17 | 30 |

**Cost on the happy path** (500 calls per tool and mode after 50 warm-up rounds; one instance per mode, calls alternating between them; a fresh key per call; client-side wall time in ms; machine load average 7.32 7.39 8.67 at the end, the machine was not idle):

| Tool | p50 without | p50 with | p95 without | p95 with | p99 without | p99 with |
|---|---|---|---|---|---|---|
| `transfer` | 1.40 | 3.22 | 2.47 | 5.29 | 2.80 | 6.13 |
| `charge_card` | 1.17 | 3.25 | 2.34 | 5.96 | 2.96 | 7.09 |
| `send_sms` | 1.00 | 2.82 | 1.72 | 4.81 | 2.48 | 7.27 |
<!-- bench:end -->

How to read it: the crash table is deterministic, one row per guarantee. The random-kill table is the same
failure without choosing the moment; the baseline's duplicates are the calls killed between the effect and the
response. For `send_sms`, "outcome unknown" covers both kills before and after the effect: that is the price of
an API that cannot deduplicate, and the client is told rather than guessing. The happy-path cost is the ledger's
Postgres round trips (Postgres runs in Docker on the same machine). Calls alternate between the two modes
because the machine was busy with other work during the run and absolute times moved between runs; the
difference between the columns is the figure to read, not the absolute values.

## Not covered, said plainly

- **The agent's own crash.** If the agent process dies and the model re-plans, the new call has a new key.
  Covering it needs the key persisted in the agent's checkpoint before the first send.
- **Unkeyed APIs** stay at most once: an "outcome unknown" needs reconciliation (`CallLedger.ResolveAsync`).
- **Postgres only.** SQL Server would need an `sp_getapplock` version of the transactional claim.
- **No retention job** for ledger rows yet.
- **Not tested end to end:** `RequireKey`, a real authenticated principal through the HTTP pipeline (the scope
  function is unit-tested), and lease renewal through a transient database outage.
- **Version 0.1.0, a first release.** The `_meta` key is vendor-prefixed
  (`io.github.amirk-s.mcponce/idempotency-key`) until MCP standardizes one.

MIT licence.
