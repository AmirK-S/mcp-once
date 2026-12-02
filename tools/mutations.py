"""Break each guarantee on purpose and check that a test fails. Run from the repo root: python3 tools/mutations.py
Each mutation edits one library file, builds, runs the tests that guard it, then restores the file with git."""
import subprocess, sys

MUTATIONS = [
    ("downstream key changes on every execution",
     "src/McpOnce/Fingerprint.cs",
     'return "mcponce-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();',
     'return "mcponce-" + Guid.NewGuid().ToString("N");',
     "FullyQualifiedName~CrashMatrixTests.With_McpOnce"),
    ("unkeyed call re-run after its owner vanished",
     "src/McpOnce/CallLedger.cs",
     'if (row.State == "executing")',
     'if (false && row.State == "executing")',
     "FullyQualifiedName~CrashMatrixTests.With_McpOnce|FullyQualifiedName~LedgerTests"),
    ("completion without fence check",
     "src/McpOnce/CallLedger.cs",
     "WHERE scope = $1 AND key = $2 AND fence = $3 AND state IN ('claimed', 'executing', 'unknown')",
     "WHERE scope = $1 AND key = $2 AND $3 = $3 AND state IN ('claimed', 'executing', 'unknown')",
     "FullyQualifiedName~LedgerTests|FullyQualifiedName~ConcurrencyTests.Stalled_owner"),
    ("release deletes the row, so the fence restarts at 1",
     "src/McpOnce/CallLedger.cs",
     "UPDATE {_t} SET state = 'released', lease_until = NULL\n",
     "DELETE FROM {_t}\n",
     "FullyQualifiedName~ToolFailureTests"),
    ("client retries tools the server does not guard",
     "src/McpOnce/OnceToolCaller.cs",
     "(guarded || !sent || _o.RetryUnguardedTools)",
     "(true)",
     "FullyQualifiedName~ToolFailureTests.Client_does_not_retry"),
    ("fingerprint ignores arguments",
     "src/McpOnce/Fingerprint.cs",
     "foreach (var (name, value) in (arguments ?? new Dictionary<string, JsonElement>())",
     "foreach (var (name, value) in (new Dictionary<string, JsonElement>())",
     "FullyQualifiedName~ConcurrencyTests.Key_reused|FullyQualifiedName~FingerprintTests"),
    ("completed call executed again instead of replayed",
     "src/McpOnce/McpOnceFilter.cs",
     "ClaimKind.Completed => Replay(claim.ResultJson!),",
     "ClaimKind.Completed => throw McpOnceErrors.Error(McpOnceErrors.InProgress, \"mutant\"),",
     "FullyQualifiedName~CrashMatrixTests.With_McpOnce"),
    ("transactional claim committed apart from the effect",
     "src/McpOnce/McpOnceFilter.cs",
     "call.Bind(key, downstream, claim.Connection, claim.Transaction);",
     "await ledger.CompleteTransactionalAsync(claim, id, \"{}\", ct); call.Bind(key, downstream, null, null);",
     "FullyQualifiedName~CrashMatrixTests.With_McpOnce"),
    ("no lease renewal while a slow tool runs",
     "src/McpOnce/McpOnceOptions.cs",
     "internal TimeSpan HeartbeatInterval => Heartbeat ?? Lease / 3;",
     "internal TimeSpan HeartbeatInterval => TimeSpan.Zero;",
     "FullyQualifiedName~ConcurrencyTests.Slow_call"),
    ("callers share one key space",
     "src/McpOnce/McpOnceFilter.cs",
     'user?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user?.FindFirst("sub")?.Value ?? "anonymous";',
     '"anonymous";',
     "FullyQualifiedName~ScopeTests"),
]

def run(cmd):
    return subprocess.run(cmd, shell=True, capture_output=True, text=True)

results = []
for name, path, old, new, filt in MUTATIONS:
    src = open(path).read()
    if old not in src:
        results.append((name, "MUTATION NOT APPLIED (text not found)")); continue
    open(path, "w").write(src.replace(old, new, 1))
    try:
        b = run("dotnet build -v q 2>&1")
        if b.returncode != 0:
            results.append((name, "build failed")); continue
        t = run(f'dotnet test --no-build --filter "{filt}" 2>&1')
        caught = t.returncode != 0
        failed = [l.strip() for l in t.stdout.splitlines() if l.strip().startswith(("Échoué ", "Failed "))]
        results.append((name, ("caught: " + "; ".join(failed[:3])) if caught else "NOT CAUGHT"))
    finally:
        run(f"git checkout -- {path}")
    print(results[-1], flush=True)

run("dotnet build -v q")
print("\n| Mutation | Result |\n|---|---|")
for n, r in results: print(f"| {n} | {r} |")
sys.exit(0 if all(r.startswith("caught") for _, r in results) else 1)
