using System.Diagnostics;

namespace McpOnce.SampleServer;

/// <summary>
/// Fault injection for the tests. CRASH_AT="tool:point" kills this process with SIGKILL at that point, once:
/// the first crash writes CRASH_MARKER, so a restarted or second instance does not crash again.
/// Points: before-effect, after-effect (effect done, nothing recorded yet), after-commit (result stored, response not sent).
/// </summary>
public static class Faults
{
    static readonly string? CrashAt = Environment.GetEnvironmentVariable("CRASH_AT");
    static readonly string? Marker = Environment.GetEnvironmentVariable("CRASH_MARKER");
    static readonly int DelayMs = int.TryParse(Environment.GetEnvironmentVariable("TOOL_DELAY_MS"), out var d) ? d : 0;

    public static void At(string tool, string point)
    {
        if (CrashAt != $"{tool}:{point}" || Marker is null) return;
        try { using var _ = new FileStream(Marker, FileMode.CreateNew); }
        catch (IOException) { return; } // already crashed once
        Process.GetCurrentProcess().Kill(); // SIGKILL on Unix: no finally blocks, no flush, like kill -9
    }

    /// <summary>Optional pause around effects, so an external kill can land mid-call.</summary>
    public static Task PauseAsync(CancellationToken ct) => DelayMs > 0 ? Task.Delay(DelayMs, ct) : Task.CompletedTask;
}
