# Measured results

Measured 2026-12-02 on Apple M5, 10 cores, macOS 27.2.1; .NET 10.0.15; MCP C# SDK 2.4.0.0; Postgres 17.12 (Docker, postgres:17-alpine). Run: 12,5 min. Raw data: `results/bench-2026-12-02.json`.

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
| `transfer` | without | 22 | 18 | 0 | 0 |
| `transfer` | McpOnce | 40 | 0 | 0 | 0 |
| `charge_card` | without | 24 | 16 | 0 | 0 |
| `charge_card` | McpOnce | 40 | 0 | 0 | 0 |
| `send_sms` | without | 30 | 10 | 0 | 0 |
| `send_sms` | McpOnce | 25 | 0 | 15 | 27 |

**Cost on the happy path** (500 sequential calls per tool after 50 warm-up calls, one instance, a fresh key per call, client-side wall time in ms):

| Tool | p50 without | p50 with | p95 without | p95 with | p99 without | p99 with |
|---|---|---|---|---|---|---|
| `transfer` | 0.80 | 1.98 | 1.33 | 2.68 | 1.92 | 3.22 |
| `charge_card` | 0.60 | 2.00 | 0.75 | 3.26 | 1.02 | 3.73 |
| `send_sms` | 0.61 | 3.53 | 0.99 | 11.52 | 1.11 | 39.50 |
