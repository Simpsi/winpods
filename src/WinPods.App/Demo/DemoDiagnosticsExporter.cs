using System.IO;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Demo;

/// <summary>
/// <c>--demo</c> stand-in for the diagnostics export: waits a few seconds so the progress state can be seen, writes a
/// placeholder report to the temp folder (never the real WinPods folder) and never opens File Explorer.
/// </summary>
public sealed class DemoDiagnosticsExporter : IDiagnosticsExporter
{
    public TimeSpan ExpectedDuration { get; } = TimeSpan.FromSeconds(6);

    public async Task<string> CollectAsync(CancellationToken ct)
    {
        await Task.Delay(ExpectedDuration + TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        return "WinPods diagnostics report (demo mode: no hardware was queried)" + Environment.NewLine
            + "Privacy : the user profile folder is shown as ~; nothing else is redacted" + Environment.NewLine
            + "Demo address : 00:11:22:33:44:55" + Environment.NewLine;
    }

    public Task<string> SaveAsync(string report) =>
        DiagnosticsExporter.WriteReportAsync(Path.Combine(Path.GetTempPath(), "WinPods"), "diagnostics-demo", report);

    public void Reveal(string path) => Log.Info($"Demo mode: would show {path} in File Explorer");
}
