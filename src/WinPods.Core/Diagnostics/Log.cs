using System.Diagnostics;

namespace WinPods.Core.Diagnostics;

/// <summary>Minimal logger: Trace output plus an optional rolling file (set <see cref="FilePath"/> at startup).</summary>
public static class Log
{
    private static readonly object Gate = new();

    public static string? FilePath { get; set; }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);
    public static void Error(string message, Exception ex) => Write("ERROR", $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        Trace.WriteLine(line);
        var path = FilePath;
        if (path is null) return;
        try
        {
            lock (Gate)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 1_000_000)
                    File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never crash the app.
        }
    }
}
