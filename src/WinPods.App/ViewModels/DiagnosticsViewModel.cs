using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.ViewModels;

/// <summary>
/// The About page's "Export Diagnostics…" row: idle → collecting (time-based progress, Cancel) → saved (File Explorer
/// opens with the file selected, the path goes to the clipboard) or failed. One button toggles between Export and
/// Cancel, so keyboard focus never jumps. UI thread only; dispose to cancel a running export.
/// </summary>
public sealed partial class DiagnosticsViewModel : ObservableObject, IDisposable
{
    private const string ExportText = "Export Diagnostics…";

    private readonly IDiagnosticsExporter _exporter;
    private readonly DispatcherTimer _progressTimer;
    private readonly Stopwatch _clock = new();
    private readonly string _idleText;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    [ObservableProperty]
    private bool _isExporting;

    /// <summary>0 … 1. Time-based: the report has no progress events, but its length is known (the BLE capture).</summary>
    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    private string _buttonText = ExportText;

    public DiagnosticsViewModel(IDiagnosticsExporter exporter, Dispatcher dispatcher)
    {
        _exporter = exporter;
        var seconds = (int)Math.Round(exporter.ExpectedDuration.TotalSeconds);
        _idleText = $"Saves a report about Bluetooth, audio and the WinPods driver for bug reports. Takes about {seconds} seconds.";
        _statusText = _idleText;
        _progressTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, OnProgressTick, dispatcher);
        _progressTimer.Stop();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _progressTimer.Stop();
        _cts?.Cancel();
    }

    /// <summary>Starts an export, or cancels the running one (so the command must stay enabled while it runs).</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ExportOrCancelAsync()
    {
        if (_cts is { } running)
        {
            running.Cancel();
            return;
        }

        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsExporting = true;
        ButtonText = "Cancel";
        Progress = 0;
        _clock.Restart();
        UpdateProgress();
        _progressTimer.Start();

        string? path = null;
        string? error = null;
        try
        {
            path = await _exporter.ExportAsync(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Log.Info("Diagnostics export cancelled");
        }
        catch (Exception ex)
        {
            Log.Error("Diagnostics export failed", ex);
            error = ex.Message;
        }
        finally
        {
            _cts = null;
            _progressTimer.Stop();
            _clock.Stop();
        }

        if (_disposed)
            return;

        IsExporting = false;
        ButtonText = ExportText;
        Progress = 0;

        if (path is not null)
        {
            var copied = DiagnosticsExporter.TryCopyToClipboard(path);
            _exporter.Reveal(path);
            var name = Path.GetFileName(path);
            StatusText = copied
                ? $"Saved {name}. The path is copied to the clipboard."
                : $"Saved {name} in the WinPods folder.";
        }
        else
        {
            StatusText = error is null
                ? _idleText
                : $"Couldn't save the report: {error}";
        }
    }

    private void OnProgressTick(object? sender, EventArgs e) => UpdateProgress();

    private void UpdateProgress()
    {
        var expected = _exporter.ExpectedDuration.TotalSeconds;
        var elapsed = _clock.Elapsed.TotalSeconds;
        // Stop short of full until the report is really done; the last sections run after the capture.
        Progress = expected <= 0 ? 0.9 : Math.Min(elapsed / expected, 1) * 0.9;

        var left = (int)Math.Ceiling(expected - elapsed);
        StatusText = left > 0
            ? $"Collecting diagnostics… about {left} {(left == 1 ? "second" : "seconds")} left."
            : "Finishing up…";
    }
}
