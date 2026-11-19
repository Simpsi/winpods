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

    public async Task<string> ExportAsync(CancellationToken ct)
    {
        await Task.Delay(ExpectedDuration + TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        var folder = Path.Combine(Path.GetTempPath(), "WinPods");
        return await DiagnosticsExporter.SaveAsync(folder, "diagnostics-demo",
            "WinPods diagnostics report (demo mode: no hardware was queried)" + Environment.NewLine).ConfigureAwait(false);
    }

    public void Reveal(string path) => Log.Info($"Demo mode: would show {path} in File Explorer");
}
