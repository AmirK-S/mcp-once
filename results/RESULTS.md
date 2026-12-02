# Measured results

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
