using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPods.App.Controls;
using WinPods.App.Services;
using WinPods.Core.Diagnostics;

namespace WinPods.App.ViewModels;

/// <summary>
/// The About page's Diagnostics group: idle → collecting (time-based progress, Cancel) → saved (File Explorer opens
/// with the file selected; "Copy Path" on request), cancelled or failed. One button toggles between Export and
/// Cancel, so keyboard focus never jumps. Personal data is redacted before saving unless the user turns
/// <see cref="RedactPersonalData"/> off. The countdown lives in <see cref="StatusText"/>; the result goes to
/// <see cref="OutcomeText"/>, which changes only when an export ends, so it can be a live region without chattering.
/// UI thread only; dispose to cancel a running export.
/// </summary>
public sealed partial class DiagnosticsViewModel : ObservableObject, IDisposable
{
    // No ellipsis: no further dialog follows; the export starts right away.
    private const string ExportText = "Export Diagnostics";
    private const string NextStep = "Try again. If it keeps failing, attach the files from Log files › Open folder instead.";

    private readonly IDiagnosticsExporter _exporter;
    private readonly DispatcherTimer _progressTimer;
    private readonly Stopwatch _clock = new();
    private readonly string _idleText;
    private CancellationTokenSource? _cts;
    private string? _savedPath;
    private bool _disposed;

    [ObservableProperty]
    private bool _isExporting;

    /// <summary>0 … 1. Time-based: the report has no progress events, but its length is known (the BLE capture).</summary>
    [ObservableProperty]
    private double _progress;

    /// <summary>What the export does, or the countdown while it runs (the row's description).</summary>
    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    private string _buttonText = ExportText;

    /// <summary>Hide Bluetooth addresses and paired device names in the saved report. On by default.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisclosureText))]
    private bool _redactPersonalData = true;

    /// <summary>Result of the last export (saved / cancelled / failed); empty while none is shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutcome))]
    private string _outcomeText = string.Empty;

    [ObservableProperty]
    private StatusLevel _outcomeLevel;

    /// <summary>The last export saved a file whose path "Copy Path" can put on the clipboard.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutcomeActions))]
    private bool _canCopyPath;

    /// <summary>The technical error behind a failure, shown under "Show Details".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorDetails), nameof(HasOutcomeActions), nameof(VisibleErrorDetails))]
    private string? _errorDetails;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailsButtonText), nameof(VisibleErrorDetails))]
    private bool _isShowingDetails;

    public DiagnosticsViewModel(IDiagnosticsExporter exporter, Dispatcher dispatcher)
    {
        _exporter = exporter;
        var seconds = (int)Math.Round(exporter.ExpectedDuration.TotalSeconds);
        _idleText = $"Saves a report about Bluetooth, audio and the WinPods driver for bug reports. Takes about {seconds} seconds, then File Explorer shows the file.";
        _statusText = _idleText;
        _progressTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, OnProgressTick, dispatcher);
        _progressTimer.Stop();
    }

    public bool HasOutcome => OutcomeText.Length > 0;

    public bool HasErrorDetails => ErrorDetails is not null;

    /// <summary>"Copy Path" or "Show Details" is offered under the outcome.</summary>
    public bool HasOutcomeActions => CanCopyPath || HasErrorDetails;

    public string DetailsButtonText => IsShowingDetails ? "Hide Details" : "Show Details";

    /// <summary>The details while they are shown, else null (drives their live region: announced when opened).</summary>
    public string? VisibleErrorDetails => IsShowingDetails ? ErrorDetails : null;

    /// <summary>What the report reveals, shown before the user exports (the group's footer).</summary>
    public string DisclosureText => RedactPersonalData
        ? "The report still includes your audio devices and apps that used the microphone. Review it before sharing."
        : "The report includes Bluetooth addresses, names of paired and nearby devices, and apps that used the microphone. Review it before sharing.";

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
        ClearOutcome();
        IsExporting = true;
        ButtonText = "Cancel";
        Progress = 0;
        _clock.Restart();
        UpdateProgress();
        _progressTimer.Start();

        string? path = null;
        var redacted = false;
        var cancelled = false;
        Exception? failure = null;
        try
        {
            var report = await _exporter.CollectAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            // Read the switch now, not at the start: it stays usable while the report is collected.
            redacted = RedactPersonalData;
            if (redacted)
                report = await Task.Run(() => DiagnosticsRedactor.Redact(report), CancellationToken.None);
            cts.Token.ThrowIfCancellationRequested();

            path = await _exporter.SaveAsync(report);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Log.Info("Diagnostics export cancelled");
            cancelled = true;
        }
        catch (Exception ex)
        {
            // A failed redaction lands here too: then nothing is saved, never the unredacted text.
            Log.Error("Diagnostics export failed", ex);
            failure = ex;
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
        StatusText = _idleText;

        if (path is not null)
        {
            _savedPath = path;
            CanCopyPath = true;
            var name = Path.GetFileName(path);
            // Announce first: File Explorer takes the foreground a moment later.
            ShowOutcome(StatusLevel.Positive, redacted
                ? $"Saved {name} with addresses and device names hidden. Review it before sharing."
                : $"Saved {name}. It contains device names and Bluetooth addresses, so review it before sharing.");
            _exporter.Reveal(path);
        }
        else if (failure is not null)
        {
            ErrorDetails = $"{failure.GetType().Name}: {failure.Message}";
            ShowOutcome(StatusLevel.Warning, $"Couldn't save the report.{Reason(failure)} {NextStep}");
        }
        else if (cancelled)
        {
            ShowOutcome(StatusLevel.Neutral, "Export cancelled. Nothing was saved.");
        }
    }

    /// <summary>Puts the saved report's path on the clipboard — only when asked; the clipboard is the user's.</summary>
    [RelayCommand]
    private void CopyPath()
    {
        if (_savedPath is not { } path)
            return;

        var name = Path.GetFileName(path);
        if (DiagnosticsExporter.TryCopyToClipboard(path))
            ShowOutcome(StatusLevel.Positive, $"Copied the path of {name}. Review the report before sharing.");
        else
            ShowOutcome(StatusLevel.Warning, $"Couldn't copy the path of {name}. Another app may be using the clipboard. Try again.");
    }

    [RelayCommand]
    private void ToggleDetails() => IsShowingDetails = !IsShowingDetails;

    /// <summary>
    /// Shows a result and lets screen readers announce it. Cleared first, so the same text twice in a row (Copy Path,
    /// Copy Path) is announced again.
    /// </summary>
    private void ShowOutcome(StatusLevel level, string text)
    {
        OutcomeText = string.Empty;
        OutcomeLevel = level;
        OutcomeText = text;
    }

    private void ClearOutcome()
    {
        OutcomeText = string.Empty;
        OutcomeLevel = StatusLevel.Neutral;
        CanCopyPath = false;
        ErrorDetails = null;
        IsShowingDetails = false;
        _savedPath = null;
    }

    /// <summary>A plain-language cause for the common failures (leading space), else empty: the details hold the rest.</summary>
    private static string Reason(Exception ex) => ex switch
    {
        UnauthorizedAccessException => " Windows didn't let WinPods write to its folder.",
        IOException io when (io.HResult & 0xFFFF) is 0x70 or 0x27 => " The disk is full.",
        _ => string.Empty,
    };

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
