using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace McpOnce.Harness;

/// <summary>One instance of the sample MCP server, run as a real OS process so it can be killed with SIGKILL.</summary>
public sealed class ServerProcess : IAsyncDisposable
{
    readonly Process _process;
    public Uri Endpoint { get; }
    public bool HasExited => _process.HasExited;

    /// <summary>Everything the server wrote, for diagnosing a failed test.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Output { get; private init; } = new();

    ServerProcess(Process process, Uri endpoint) { _process = process; Endpoint = endpoint; }

    public static async Task<ServerProcess> StartAsync(IReadOnlyDictionary<string, string> environment, CancellationToken ct = default)
    {
        var port = FreePort();
        var info = new ProcessStartInfo(DotnetHost(), [SampleServerDll(), "--urls", $"http://127.0.0.1:{port}"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var (k, v) in environment) info.Environment[k] = v;
        var process = Process.Start(info)!;
        var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.Enqueue(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) output.Enqueue(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var server = new ServerProcess(process, new Uri($"http://127.0.0.1:{port}/mcp")) { Output = output };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited) throw new InvalidOperationException($"Sample server exited with code {process.ExitCode} during startup.");
            try
            {
                if ((await http.GetAsync($"http://127.0.0.1:{port}/health", ct)).IsSuccessStatusCode) return server;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            await Task.Delay(50, ct);
        }
        await server.DisposeAsync();
        throw new TimeoutException("Sample server did not start.");
    }

    /// <summary>kill -9.</summary>
    public void Kill()
    {
        if (!_process.HasExited) _process.Kill();
    }

    public Task WaitForExitAsync(CancellationToken ct = default) => _process.WaitForExitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        Kill();
        await _process.WaitForExitAsync();
        _process.Dispose();
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static string DotnetHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } p ? p
        : Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "dotnet") is var d && File.Exists(d) ? d
        : "dotnet";

    static string SampleServerDll()
    {
        // Same configuration as the running test or bench assembly.
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "samples", "McpOnce.SampleServer", "bin", config, "net10.0", "McpOnce.SampleServer.dll");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("Build the solution first: McpOnce.SampleServer.dll not found.");
    }
}
