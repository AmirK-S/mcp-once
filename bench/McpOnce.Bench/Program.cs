using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using McpOnce;
using McpOnce.Harness;

// The numbers in the README. Everything is measured here and written to results/; nothing is typed by hand.
//   dotnet run -c Release --project bench/McpOnce.Bench -- [matrixReps] [randomKillsPerTool] [latencyCalls]
var matrixReps = args.Length > 0 ? int.Parse(args[0]) : 5;
var randomKills = args.Length > 1 ? int.Parse(args[1]) : 40;
var latencyCalls = args.Length > 2 ? int.Parse(args[2]) : 500;
var root = FindRoot();
var started = DateTime.UtcNow;
Console.WriteLine($"matrix x{matrixReps}, random kills x{randomKills} per tool and mode, latency x{latencyCalls} per tool and mode");

await using var bed = await TestBed.StartAsync();
var tools = new[] { Tool.Transfer, Tool.ChargeCard, Tool.SendSms };

// 1. Crash matrix: chosen crash points, SIGKILL, failover to a second instance.
var matrix = new List<ScenarioResult>();
foreach (var mode in new[] { false, true })
foreach (var tool in tools)
foreach (var point in CrashScenario.Points)
for (var i = 0; i < matrixReps; i++)
{
    var r = await CrashScenario.RunAsync(bed, tool, point, mode, TimeSpan.FromSeconds(1));
    matrix.Add(r);
    Console.WriteLine($"matrix {(mode ? "mcponce " : "baseline")} {tool.Name(),-12} {point,-14} effects={r.Effects} {r.Outcome}");
}

// 2. Random kills from outside, at a random moment of the call.
var kills = new List<ScenarioResult>();
var rng = new Random(20261202);
foreach (var mode in new[] { false, true })
foreach (var tool in tools)
for (var i = 0; i < randomKills; i++)
{
    var r = await RandomKill.RunOnceAsync(bed, tool, rng, mode);
    kills.Add(r);
    Console.WriteLine($"kill   {(mode ? "mcponce " : "baseline")} {tool.Name(),-12} {r.CrashPoint,-14} effects={r.Effects} {r.Outcome}");
}

// 3. Latency overhead on the happy path: one instance, sequential calls, a fresh key per call.
var latency = new List<Latency>();
foreach (var mode in new[] { false, true })
{
    await bed.ResetAsync();
    await using var server = await ServerProcess.StartAsync(bed.ServerEnvironment(mode, TimeSpan.FromSeconds(30)));
    await using var caller = TestBed.Caller([server]);
    foreach (var tool in tools)
    {
        for (var i = 0; i < 50; i++) await caller.CallAsync(tool.Name(), tool.SampleArguments(), OnceToolCaller.NewKey()); // warm-up
        var ms = new double[latencyCalls];
        for (var i = 0; i < latencyCalls; i++)
        {
            var sw = Stopwatch.StartNew();
            await caller.CallAsync(tool.Name(), tool.SampleArguments(), OnceToolCaller.NewKey());
            ms[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(ms);
        latency.Add(new Latency(mode, tool.Name(), latencyCalls, Pct(ms, 50), Pct(ms, 95), Pct(ms, 99), ms.Average()));
        Console.WriteLine($"latency {(mode ? "mcponce " : "baseline")} {tool.Name(),-12} p50={Pct(ms, 50):F2} p95={Pct(ms, 95):F2} p99={Pct(ms, 99):F2} ms");
    }
}

// ---------------------------------------------------------------- write results
var env = new
{
    date = started.ToString("yyyy-MM-dd"),
    os = RuntimeInformation.OSDescription,
    arch = RuntimeInformation.OSArchitecture.ToString(),
    cpu = Cpu(),
    cores = Environment.ProcessorCount,
    dotnet = RuntimeInformation.FrameworkDescription,
    postgres = bed.PostgresVersion + " (Docker, postgres:17-alpine)",
    mcpSdk = typeof(ModelContextProtocol.Client.McpClient).Assembly.GetName().Version!.ToString(),
    durationMinutes = Math.Round((DateTime.UtcNow - started).TotalMinutes, 1),
};
Directory.CreateDirectory(Path.Combine(root, "results"));
var json = JsonSerializer.Serialize(new { env, matrixReps, randomKills, matrix, kills, latency }, new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
await File.WriteAllTextAsync(Path.Combine(root, "results", $"bench-{env.date}.json"), json);

var md = new StringBuilder();
md.AppendLine($"Measured {env.date} on {env.cpu}, {env.cores} cores, {env.os}; {env.dotnet}; MCP C# SDK {env.mcpSdk}; Postgres {env.postgres}. Run: {env.durationMinutes} min. Raw data: `results/bench-{env.date}.json`.");
md.AppendLine();
md.AppendLine($"**Crash at a chosen point** (SIGKILL of instance A, client keeps its key and fails over to instance B; {matrixReps} runs per cell; cell = real effects per logical call, then what the client got):");
md.AppendLine();
md.AppendLine("| Tool (effect class) | Crash point | Without McpOnce | With McpOnce |");
md.AppendLine("|---|---|---|---|");
foreach (var tool in tools)
foreach (var point in CrashScenario.Points)
{
    string Cell(bool mode)
    {
        var runs = matrix.Where(r => r.Tool == tool && r.CrashPoint == point && r.McpOnce == mode).ToList();
        var effects = string.Join("/", runs.Select(r => r.Effects).Distinct().Order());
        var outcomes = string.Join(", ", runs.GroupBy(r => r.Outcome).Select(g => runs.Count == g.Count() ? Label(g.Key) : $"{Label(g.Key)} x{g.Count()}"));
        return $"{effects} effect{(effects == "1" ? "" : "s")}, {outcomes}";
    }
    md.AppendLine($"| `{tool.Name()}` ({Class(tool)}) | {point} | {Cell(false)} | {Cell(true)} |");
}
md.AppendLine();
md.AppendLine($"**kill -9 at a random moment** ({randomKills} calls per tool and mode, kill delay uniform in 0 to {3 * RandomKill.ToolDelayMs} ms, tool pauses {RandomKill.ToolDelayMs} ms before and after its effect):");
md.AppendLine();
md.AppendLine("| Tool | Mode | Exactly one effect | Duplicated (2+) | No effect | Client told \"outcome unknown\" |");
md.AppendLine("|---|---|---|---|---|---|");
foreach (var tool in tools)
foreach (var mode in new[] { false, true })
{
    var runs = kills.Where(r => r.Tool == tool && r.McpOnce == mode).ToList();
    md.AppendLine($"| `{tool.Name()}` | {(mode ? "McpOnce" : "without")} | {runs.Count(r => r.Effects == 1)} | {runs.Count(r => r.Effects >= 2)} | {runs.Count(r => r.Effects == 0)} | {runs.Count(r => r.Outcome == ClientOutcome.OutcomeUnknown)} |");
}
md.AppendLine();
md.AppendLine($"**Cost on the happy path** ({latencyCalls} sequential calls per tool after 50 warm-up calls, one instance, a fresh key per call, client-side wall time in ms):");
md.AppendLine();
md.AppendLine("| Tool | p50 without | p50 with | p95 without | p95 with | p99 without | p99 with |");
md.AppendLine("|---|---|---|---|---|---|---|");
foreach (var tool in tools)
{
    var off = latency.Single(l => l.Tool == tool.Name() && !l.McpOnce);
    var on = latency.Single(l => l.Tool == tool.Name() && l.McpOnce);
    md.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| `{tool.Name()}` | {off.P50:F2} | {on.P50:F2} | {off.P95:F2} | {on.P95:F2} | {off.P99:F2} | {on.P99:F2} |"));
}
var section = md.ToString();
await File.WriteAllTextAsync(Path.Combine(root, "results", "RESULTS.md"), "# Measured results\n\n" + section);

var readmePath = Path.Combine(root, "README.md");
if (File.Exists(readmePath))
{
    var readme = await File.ReadAllTextAsync(readmePath);
    const string start = "<!-- bench:start -->", end = "<!-- bench:end -->";
    var a = readme.IndexOf(start, StringComparison.Ordinal);
    var b = readme.IndexOf(end, StringComparison.Ordinal);
    if (a >= 0 && b > a)
        await File.WriteAllTextAsync(readmePath, readme[..(a + start.Length)] + "\n" + section + readme[b..]);
}
Console.WriteLine(section);
return;

static double Pct(double[] sorted, int p) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p / 100.0 * sorted.Length) - 1)];

static string Label(ClientOutcome o) => o switch
{
    ClientOutcome.Success => "success",
    ClientOutcome.Replayed => "stored result replayed",
    ClientOutcome.OutcomeUnknown => "\"outcome unknown\"",
    _ => "error",
};

static string Class(Tool t) => t switch { Tool.Transfer => "transactional", Tool.ChargeCard => "keyed external", _ => "unkeyed external" };

static string Cpu()
{
    try
    {
        var p = Process.Start(new ProcessStartInfo("sysctl", "-n machdep.cpu.brand_string") { RedirectStandardOutput = true })!;
        var s = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return s.Length > 0 ? s : RuntimeInformation.ProcessArchitecture.ToString();
    }
    catch { return RuntimeInformation.ProcessArchitecture.ToString(); }
}

static string FindRoot()
{
    for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "McpOnce.slnx"))) return d.FullName;
    throw new DirectoryNotFoundException("McpOnce.slnx not found");
}

record Latency(bool McpOnce, string Tool, int Calls, double P50, double P95, double P99, double Mean);
