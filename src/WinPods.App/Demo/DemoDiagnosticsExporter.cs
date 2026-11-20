using System.IO;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.Demo;

/// <summary>
/// <c>--demo</c> stand-in for the diagnostics export: waits a few seconds so the progress state can be seen, writes a
/// placeholder report (with a paired device and addresses, so redaction shows) to the temp folder (never the real
/// WinPods folder) and never opens File Explorer. Every second export fails on purpose, so the failure outcome
/// ("Couldn't save the report…", Show Details) can be checked too, e.g. with Narrator.
/// </summary>
public sealed class DemoDiagnosticsExporter : IDiagnosticsExporter
{
    private int _saves;

    public TimeSpan ExpectedDuration { get; } = TimeSpan.FromSeconds(6);

    public async Task<string> CollectAsync(CancellationToken ct)
    {
        await Task.Delay(ExpectedDuration + TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        var nl = Environment.NewLine;
        return "WinPods diagnostics report (demo mode: no hardware was queried)" + nl
            + "==============================================================" + nl
            + "Privacy                : the user profile folder is shown as ~; nothing else is redacted" + nl
            + nl
            + "Paired Bluetooth devices" + nl
            + "------------------------" + nl
            + "Classic devices        : 1" + nl
            + nl
            + "  [1] Alex's AirPods Max" + nl
            + "    Address                : A4:83:E7:12:34:3F" + nl
            + "    AirPods candidate      : yes (WinPods tracks this device)" + nl
            + nl
            + "Audio endpoints" + nl
            + "---------------" + nl
            + "  [1] Headphones (Alex's AirPods Max)" + nl;
    }

    public Task<string> SaveAsync(string report)
    {
        if (++_saves % 2 == 0)
            throw new IOException("Demo mode: every second export fails on purpose, so this message can be checked.");
        return DiagnosticsExporter.WriteReportAsync(Path.Combine(Path.GetTempPath(), "WinPods"), "diagnostics-demo", report);
    }

    public void Reveal(string path) => Log.Info($"Demo mode: would show {path} in File Explorer");
}
