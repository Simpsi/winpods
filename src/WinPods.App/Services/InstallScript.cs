using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace WinPods.App.Services;

/// <summary>Exit codes of <c>install.ps1</c> (docs/DRIVER.md §5.4). The script never renumbers them.</summary>
public enum InstallExitCode
{
    Success = 0,

    /// <summary>Unexpected error. Without a log: PowerShell could not bind the parameters or the script wasn't elevated.</summary>
    Unexpected = 1,

    /// <summary>Invalid parameter combination: a bug in the caller.</summary>
    Usage = 2,

    /// <summary>32-bit PowerShell on 64-bit Windows.</summary>
    UnsupportedHost = 3,

    /// <summary>The package folder or WinPodsAap.inf / .sys / .cat is missing.</summary>
    PackageIncomplete = 10,

    /// <summary>WinPodsAap.cer is missing or unreadable, or did not sign WinPodsAap.cat.</summary>
    CertificateInvalid = 11,

    /// <summary>Install needs test mode, which is not active.</summary>
    TestModeOff = 20,

    /// <summary>Secure Boot is on, so test mode cannot be turned on.</summary>
    SecureBootOn = 21,

    BcdeditFailed = 22,

    /// <summary>BitLocker protects the Windows drive and is not suspended. Nothing was changed.</summary>
    BitLockerOn = 30,

    /// <summary>The BitLocker status could not be read. Nothing was changed.</summary>
    BitLockerUnknown = 31,

    /// <summary>Suspending BitLocker failed or is not possible. Nothing was changed.</summary>
    BitLockerSuspendFailed = 32,

    CertificateStoreFailed = 40,
    InstallFailed = 50,
    UninstallFailed = 51,
}

/// <summary>What <c>install.ps1</c> printed last: <c>WINPODS_RESULT=&lt;exit code&gt;;&lt;message&gt;</c>.</summary>
public sealed record InstallScriptResult(int ExitCode, string Message);

/// <summary>
/// The command-line interface of <c>driver/WinPodsAap/install.ps1</c> (docs/DRIVER.md §5.3–5.4): file name, parameter
/// names, which switches each <see cref="DriverAction"/> uses, and the <c>WINPODS_RESULT</c> line. The only place in
/// the app that knows them. The app starts the script through ShellExecute "runas", so it never sees stdout: it passes
/// <c>-LogPath</c> and reads the result line from that transcript afterwards.
/// </summary>
public static class InstallScript
{
    public const string FileName = "install.ps1";

    /// <summary>Folder next to WinPods.exe with the copy of install.ps1 that ships with the app (see WinPods.App.csproj).</summary>
    public const string BuiltInFolder = "Scripts";

    public const string ResultPrefix = "WINPODS_RESULT=";

    public const string PackageDir = "-PackageDir";
    public const string Uninstall = "-Uninstall";
    public const string EnableTestSigning = "-EnableTestSigning";
    public const string DisableTestSigning = "-DisableTestSigning";
    public const string SuspendBitLocker = "-SuspendBitLocker";
    public const string IUnderstandBitLockerRisk = "-IUnderstandBitLockerRisk";
    public const string PauseOnError = "-PauseOnError";
    public const string LogPath = "-LogPath";

    /// <summary>
    /// Opt-in removal of the certificates of released alpha builds. Never passed by the app (not exposed in the UI);
    /// only recognized in result messages, see <see cref="KeptLegacyCertificates"/>.
    /// </summary>
    public const string RemoveLegacyWinPodsCerts = "-RemoveLegacyWinPodsCerts";

    // Sentences in the script's messages that tell a terminal user which switch to add; the app has buttons instead.
    private static readonly Regex CommandLineHint = new(
        @"install\.ps1|(?<![\w-])-(PackageDir|Uninstall|EnableTestSigning|DisableTestSigning|SuspendBitLocker|IUnderstandBitLockerRisk|PauseOnError|LogPath|RemoveLegacyWinPodsCerts|WhatIf)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SentenceBreak = new(@"(?<=[.!?])\s+(?=[A-Z])", RegexOptions.CultureInvariant);

    /// <summary>
    /// The action switches. Both test mode actions also suspend BitLocker for the next two restarts when it protects
    /// the Windows drive (an existing suspension is renewed): a boot configuration change would otherwise make Windows
    /// ask for the recovery key. <c>-IUnderstandBitLockerRisk</c> is never passed; only a person at a terminal decides that.
    /// </summary>
    public static string Switches(DriverAction action) => action switch
    {
        DriverAction.SuspendBitLocker => SuspendBitLocker,
        DriverAction.EnableTestMode => $"{EnableTestSigning} {SuspendBitLocker}",
        DriverAction.DisableTestMode => $"{DisableTestSigning} {SuspendBitLocker}",
        DriverAction.RemoveDriver => Uninstall,
        _ => string.Empty, // install has no action switch
    };

    /// <summary>Install needs the package folder; uninstall uses it if given (to recognize that build's certificate).</summary>
    public static bool NeedsPackage(DriverAction action) => action == DriverAction.InstallDriver;

    private static bool UsesPackage(DriverAction action) =>
        action is DriverAction.InstallDriver or DriverAction.RemoveDriver;

    /// <summary>What a button runs, for its tooltip, e.g. <c>install.ps1 -EnableTestSigning -SuspendBitLocker</c>.</summary>
    public static string CommandLine(DriverAction action)
    {
        var switches = Switches(action);
        return switches.Length == 0 ? FileName : $"{FileName} {switches}";
    }

    /// <summary>The powershell.exe argument line for <paramref name="action"/>.</summary>
    public static string BuildArguments(string scriptPath, DriverAction action, string? packageFolder, string logPath)
    {
        var arguments = new StringBuilder("-NoProfile -ExecutionPolicy Bypass -File ").Append(Quote(scriptPath));
        if (packageFolder is not null && UsesPackage(action))
            arguments.Append(' ').Append(PackageDir).Append(' ').Append(Quote(packageFolder));
        var switches = Switches(action);
        if (switches.Length > 0)
            arguments.Append(' ').Append(switches);
        return arguments.Append(' ').Append(LogPath).Append(' ').Append(Quote(logPath)).ToString();
    }

    /// <summary>
    /// True when <paramref name="scriptPath"/> speaks this interface (result line, -DisableTestSigning). Older scripts
    /// would fail to bind the parameters, or worse, install the driver from -EnableTestSigning.
    /// </summary>
    public static bool IsCompatible(string scriptPath)
    {
        try
        {
            var text = File.ReadAllText(scriptPath);
            return text.Contains(ResultPrefix, StringComparison.Ordinal)
                && text.Contains(DisableTestSigning[1..], StringComparison.Ordinal)
                && text.Contains(LogPath[1..], StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The last <c>WINPODS_RESULT</c> line of a transcript, or null (no log, or the script never got that far).</summary>
    public static InstallScriptResult? ReadResult(string logPath)
    {
        string[] lines;
        try
        {
            if (!File.Exists(logPath))
                return null;
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (Exception)
        {
            return null;
        }

        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (TryParseResult(lines[i], out var result))
                return result;
        }

        return null;
    }

    /// <summary>Parses <c>WINPODS_RESULT=&lt;code&gt;;&lt;message&gt;</c>, split at the first ';'.</summary>
    public static bool TryParseResult(string line, out InstallScriptResult result)
    {
        result = new InstallScriptResult(0, string.Empty);
        var text = line.Trim();
        if (!text.StartsWith(ResultPrefix, StringComparison.Ordinal))
            return false;

        var body = text[ResultPrefix.Length..];
        var separator = body.IndexOf(';');
        var code = separator < 0 ? body : body[..separator];
        if (!int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exitCode))
            return false;

        result = new InstallScriptResult(exitCode, separator < 0 ? string.Empty : body[(separator + 1)..].Trim());
        return true;
    }

    /// <summary>
    /// The script's message without the sentences that tell a terminal user which switch to add (the sheet has a button
    /// for that). Empty when nothing is left.
    /// </summary>
    public static string ForDisplay(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return string.Empty;

        var kept = SentenceBreak.Split(message.Trim()).Where(sentence => !CommandLineHint.IsMatch(sentence));
        return string.Join(" ", kept).Trim();
    }

    /// <summary>
    /// True when install or uninstall kept test certificates of older WinPods releases (the script then suggests
    /// <see cref="RemoveLegacyWinPodsCerts"/>, which <see cref="ForDisplay"/> drops): they stay trusted roots.
    /// </summary>
    public static bool KeptLegacyCertificates(string? message) =>
        message?.Contains(RemoveLegacyWinPodsCerts, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Quotes a path for powershell.exe. No trailing backslash inside the quotes ("C:\pkg\" would escape the closing
    /// quote); a drive root keeps its separator and gets a "." instead.
    /// </summary>
    private static string Quote(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        if (Path.EndsInDirectorySeparator(trimmed))
            trimmed += ".";
        return $"\"{trimmed}\"";
    }
}
