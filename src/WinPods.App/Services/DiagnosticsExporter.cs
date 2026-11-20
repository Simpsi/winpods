using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using WinPods.Core.Diagnostics;
using WinPods.Platform.Windows;

namespace WinPods.App.Services;

/// <summary>
/// Collects the diagnostics report and saves it as a text file (About page and <c>--diagnose</c>). Two steps, so the
/// caller can redact the text in between (<see cref="DiagnosticsRedactor"/>).
/// </summary>
public interface IDiagnosticsExporter
{
    /// <summary>How long one export takes, roughly (the BLE capture). Drives the progress bar.</summary>
    TimeSpan ExpectedDuration { get; }

    /// <summary>
    /// Collects the report text. When <paramref name="ct"/> is cancelled <see cref="OperationCanceledException"/> is
    /// thrown (a partial report is never returned). Safe to call from the UI thread.
    /// </summary>
    Task<string> CollectAsync(CancellationToken ct);

    /// <summary>Saves <paramref name="report"/> as a new file and returns its path. Safe to call from the UI thread.</summary>
    Task<string> SaveAsync(string report);

    /// <summary>Opens File Explorer with the file selected. Never throws.</summary>
    void Reveal(string path);
}

/// <summary>
/// Runs <see cref="WindowsDiagnostics"/> with a 15 s BLE capture and writes the report to
/// <c>%LOCALAPPDATA%\WinPods\diagnostics-&lt;yyyyMMdd-HHmmss&gt;.txt</c>. The diagnostics use their own Platform
/// instances, so this works while another WinPods instance is running.
/// </summary>
public sealed class DiagnosticsExporter : IDiagnosticsExporter
{
    public static readonly TimeSpan CaptureDuration = TimeSpan.FromSeconds(15);

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPods");

    public TimeSpan ExpectedDuration => CaptureDuration;

    public async Task<string> CollectAsync(CancellationToken ct)
    {
        var report = await new WindowsDiagnostics().CollectAsync(CaptureDuration, ct).ConfigureAwait(false);

        // A cancelled run returns a partial report; the user asked for nothing, so nothing is saved.
        ct.ThrowIfCancellationRequested();
        return report;
    }

    public Task<string> SaveAsync(string report) => WriteReportAsync(Folder, "diagnostics", report);

    public void Reveal(string path) => RevealInExplorer(path);

    /// <summary>Writes <paramref name="text"/> to <c>&lt;folder&gt;\&lt;prefix&gt;-&lt;timestamp&gt;.txt</c> without overwriting anything.</summary>
    internal static async Task<string> WriteReportAsync(string folder, string prefix, string text)
    {
        Directory.CreateDirectory(folder);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var path = Path.Combine(folder, $"{prefix}-{stamp}.txt");
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(folder, $"{prefix}-{stamp}-{n}.txt");

        await File.WriteAllTextAsync(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);
        Log.Info($"Diagnostics saved to {path}");
        return path;
    }

    internal static void RevealInExplorer(string path)
    {
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"Could not show {path} in File Explorer", ex);
        }
    }

    /// <summary>
    /// Puts <paramref name="text"/> on the clipboard (kept after WinPods exits). Only on request ("Copy Path"): the
    /// clipboard is the user's. Another app can hold the clipboard
    /// open for a moment, so it retries briefly. UI thread only. Returns false when it gave up.
    /// </summary>
    public static bool TryCopyToClipboard(string text)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                return true;
            }
            catch (ExternalException) when (attempt < 5)
            {
                Thread.Sleep(40);
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not copy to the clipboard: {ex.Message}");
                return false;
            }
        }
    }
}
