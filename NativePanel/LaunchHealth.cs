using System;
using System.IO;
using System.Threading.Tasks;

internal static class LaunchHealth
{
    private static readonly LaunchStatusWriter? Writer = CreateWriter();
    private static string? hostVersion;

    internal static string? HostVersion => hostVersion;
    internal static void SetHostVersion(string? version) => hostVersion = version;

    internal static void Report(LaunchPhase phase, ExportBridgeState export = ExportBridgeState.Checking,
        ViewerHealth viewer = ViewerHealth.Unchecked) => Writer?.Report(new(phase, export.ToString(), viewer, hostVersion));

    internal static Task Complete() => Writer?.Complete() ?? Task.CompletedTask;

    private static LaunchStatusWriter? CreateWriter()
    {
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable("SPEKTRAFILM_LAUNCH_ID"), "N", out var id)
            || Environment.GetEnvironmentVariable("SPEKTRAFILM_PANEL_LOG") is not { } log || !Path.IsPathFullyQualified(log))
            return null;
        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(log)) is not { } folder)
                return null;
            var directory = Path.Combine(folder, "Launch status");
            var session = id.ToString("N");
            var path = Path.Combine(directory, session + ".json");
            return new LaunchStatusWriter((current, validateCurrent) =>
            {
                Directory.CreateDirectory(directory);
                var data = PanelFiles.EncodeCompactPreset(new ReportFile(1, session, Environment.ProcessId, DateTime.UtcNow,
                    current.Phase.ToString(), current.HostVersion, current.Export, current.Viewer.ToString()));
                // This receipt is diagnostic. Durable edits use their own flush policy.
                PanelFiles.WriteAtomically(path, stream => stream.Write(data), beforeCommit: validateCurrent,
                    discardOnProcessExit: true, flushToDisk: false);
            }, error => StartupHook.Log("Could not record Spektrafilm launch status: " + error.GetBaseException().Message));
        }
        catch (ArgumentException) { return null; }
    }

    private sealed record ReportFile(int SchemaVersion, string SessionId, int ProcessId, DateTime UpdatedUtc,
        string Phase, string? HostVersion, string Export, string Viewer);
}
