using System.Globalization;
using System.Text;

namespace WinPods.Platform.Windows;

/// <summary>
/// Plain-text layout used by <see cref="WindowsDiagnostics"/>: underlined section headers, indented blocks and
/// <c>key : value</c> lines whose values start in one column (multi-line values continue in that column).
/// <para>
/// Thread-safe. After <see cref="Seal"/> every further write is ignored, so a section that timed out can keep running
/// in the background without changing the report that was already returned.
/// </para>
/// </summary>
internal sealed class DiagnosticsReportWriter
{
    /// <summary>Width of the key column after the indentation; longer keys push their value to the right.</summary>
    public const int KeyWidth = 22;

    private const int IndentSize = 2;

    private readonly object _gate = new();
    private readonly StringBuilder _text = new();
    private int _indent;
    private bool _sealed;

    /// <summary>Section title underlined with dashes.</summary>
    public void Section(string title)
    {
        lock (_gate)
        {
            if (_sealed) return;
            _text.AppendLine(title);
            _text.AppendLine(new string('-', Math.Max(title.Length, 3)));
        }
    }

    /// <summary>One indented line of free text (or several, when <paramref name="text"/> contains line breaks).</summary>
    public void Line(string text)
    {
        lock (_gate)
        {
            if (_sealed) return;
            var pad = new string(' ', _indent * IndentSize);
            foreach (var line in SplitLines(text))
                _text.Append(pad).AppendLine(line);
        }
    }

    public void Blank()
    {
        lock (_gate)
        {
            if (_sealed) return;
            _text.AppendLine();
        }
    }

    /// <summary><c>[error] message</c> at the current indentation.</summary>
    public void Error(string message) => Line("[error] " + message);

    /// <summary>
    /// <c>key : value</c>. Null becomes <c>(none)</c>, booleans <c>yes</c>/<c>no</c>, numbers are formatted with the
    /// invariant culture; values containing line breaks continue under the value column.
    /// </summary>
    public void Field(string key, object? value) => WriteField(key, FormatValue(value));

    /// <summary>Like <see cref="Field(string, object?)"/>, but evaluates the value here and prints <c>[error] …</c> when it throws.</summary>
    public void SafeField(string key, Func<object?> getValue)
    {
        string text;
        try
        {
            text = FormatValue(getValue());
        }
        catch (Exception ex)
        {
            text = "[error] " + ex.Describe();
        }
        WriteField(key, text);
    }

    /// <summary>Indents everything written until the returned scope is disposed.</summary>
    public IDisposable Indent()
    {
        lock (_gate) _indent++;
        return new IndentScope(this);
    }

    /// <summary>Returns the text and ignores all later writes.</summary>
    public string Seal()
    {
        lock (_gate)
        {
            _sealed = true;
            return _text.ToString();
        }
    }

    public override string ToString()
    {
        lock (_gate) return _text.ToString();
    }

    public static string FormatValue(object? value) => value switch
    {
        null => "(none)",
        string { Length: 0 } => "(empty)",
        string text => text,
        bool flag => flag ? "yes" : "no",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private void WriteField(string key, string value)
    {
        lock (_gate)
        {
            if (_sealed) return;
            var pad = new string(' ', _indent * IndentSize);
            var lines = SplitLines(value);
            _text.Append(pad).Append(key.PadRight(KeyWidth)).Append(" : ").AppendLine(lines[0]);

            if (lines.Length == 1) return;
            var continuation = new string(' ', pad.Length + Math.Max(KeyWidth, key.Length) + 3);
            for (var i = 1; i < lines.Length; i++)
                _text.Append(continuation).AppendLine(lines[i]);
        }
    }

    private void Unindent()
    {
        lock (_gate)
        {
            if (_indent > 0) _indent--;
        }
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');

    private sealed class IndentScope : IDisposable
    {
        private DiagnosticsReportWriter? _owner;

        public IndentScope(DiagnosticsReportWriter owner) => _owner = owner;

        public void Dispose()
        {
            _owner?.Unindent();
            _owner = null;
        }
    }
}
