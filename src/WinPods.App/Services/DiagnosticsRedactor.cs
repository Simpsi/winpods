using System.Text;
using System.Text.RegularExpressions;

namespace WinPods.App.Services;

/// <summary>
/// Hides personal data in a diagnostics report before it is saved (About page, "Hide addresses and device names"):
/// <list type="bullet">
///   <item>Every Bluetooth address keeps only its last byte: <c>A4:83:E7:12:34:3F</c> → <c>XX:XX:XX:XX:XX:3F</c>,
///   also inside device ids and PnP instance ids (<c>&amp;0&amp;A483E712343F_C00000000</c> →
///   <c>&amp;0&amp;XXXXXXXXXX3F_C00000000</c>). The last byte still tells entries apart.</item>
///   <item>The names of paired devices, read from the "Paired Bluetooth devices" section, become <c>Device 1</c>,
///   <c>Device 2</c>, … wherever they appear (audio endpoints, PnP nodes, the monitors section).</item>
/// </list>
/// A text pass over the report layout of <c>WindowsDiagnostics</c>, so the Platform project stays untouched. Field keys
/// and section titles are left alone, and plain model names ("AirPods", "AirPods Pro 2") are kept: they say nothing
/// about the owner and are words the report itself uses ("no AirPods connected").
/// Throws only on a regex timeout; callers must then save nothing rather than the unredacted text.
/// </summary>
public static partial class DiagnosticsRedactor
{
    private const string PairedSectionTitle = "Paired Bluetooth devices";
    private const string FieldSeparator = " : ";
    private const string OriginalPrivacyNote = "nothing else is redacted";
    private const string RedactedPrivacyNote =
        "Bluetooth addresses keep only their last byte and paired device names are shown as Device 1, Device 2 and so on (redacted by WinPods)";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    public static string Redact(string report)
    {
        var lines = report.Split('\n');
        var names = FindPairedDeviceNames(lines);
        if (names.Count > 0)
            ReplaceNames(lines, names);

        var text = string.Join('\n', lines);
        text = SeparatedAddress().Replace(text, m =>
        {
            var sep = m.Groups["sep"].Value;
            return $"XX{sep}XX{sep}XX{sep}XX{sep}XX{sep}{m.Groups["last"].Value}";
        });
        text = PackedAddress().Replace(text, m => "XXXXXXXXXX" + m.Groups["last"].Value);

        return text.Contains(OriginalPrivacyNote, StringComparison.Ordinal)
            ? text.Replace(OriginalPrivacyNote, RedactedPrivacyNote, StringComparison.Ordinal)
            : "Privacy: " + RedactedPrivacyNote + Environment.NewLine + text;
    }

    /// <summary>Paired device names in report order, each mapped to its placeholder ("Device 1", …).</summary>
    private static Dictionary<string, string> FindPairedDeviceNames(string[] lines)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = Array.FindIndex(lines, line => Body(line).Trim() == PairedSectionTitle);
        if (start < 0)
            return names;

        // The section ends where the next underlined title starts.
        for (var i = start + 2; i < lines.Length && !IsSectionTitle(lines, i); i++)
        {
            var match = PairedDeviceLine().Match(Body(lines[i]));
            if (!match.Success)
                continue;
            var name = match.Groups["name"].Value.Trim();
            if (name.Length > 0 && name != "(no name)" && !ModelName().IsMatch(name) && !names.ContainsKey(name))
                names[name] = $"Device {names.Count + 1}";
        }
        return names;
    }

    private static void ReplaceNames(string[] lines, Dictionary<string, string> names)
    {
        // Longest first, so "Christian's AirPods Max" wins over a device called "Christian's AirPods".
        var alternatives = names.Keys.OrderByDescending(name => name.Length).Select(Regex.Escape);
        var pattern = new Regex(
            @"(?<![\p{L}\p{N}])(?:" + string.Join('|', alternatives) + @")(?![\p{L}\p{N}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            MatchTimeout);
        string Placeholder(Match m) => names.TryGetValue(m.Value, out var label) ? label : "Device";

        for (var i = 0; i < lines.Length; i++)
        {
            if (IsSectionTitle(lines, i) || IsUnderline(Body(lines[i])))
                continue;

            var line = lines[i];
            var body = Body(line);
            var ending = line[body.Length..];

            // "key : value": only the value can hold a name. Free text ("[1] name", "- name") is redacted whole.
            var keyEnd = PairedDeviceLine().IsMatch(body) ? -1 : body.IndexOf(FieldSeparator, StringComparison.Ordinal);
            var valueStart = keyEnd < 0 ? 0 : keyEnd + FieldSeparator.Length;
            var value = pattern.Replace(body[valueStart..], Placeholder);
            lines[i] = new StringBuilder(body.Length + 8).Append(body, 0, valueStart).Append(value).Append(ending).ToString();
        }
    }

    /// <summary>A title line: non-empty, with a line of dashes (or '=' for the report title) under it.</summary>
    private static bool IsSectionTitle(string[] lines, int index) =>
        index + 1 < lines.Length && Body(lines[index]).Trim().Length > 0 && IsUnderline(Body(lines[index + 1]));

    private static bool IsUnderline(string line) =>
        line.Length >= 3 && (line.All(c => c == '-') || line.All(c => c == '='));

    /// <summary>The line without its trailing '\r' (the report uses Windows line endings).</summary>
    private static string Body(string line) => line.EndsWith('\r') ? line[..^1] : line;

    /// <summary>A paired device's first line: "  [3] name" (classic) or "  - name" (LE), at the first indentation level.</summary>
    [GeneratedRegex(@"^ {2}(?:\[\d+\]|-) (?<name>.+)$", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PairedDeviceLine();

    /// <summary>An unrenamed AirPods name: no personal data, and a word the report uses on its own.</summary>
    [GeneratedRegex(@"^AirPods(?: (?:Pro|Max|\d+))*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ModelName();

    /// <summary>aa:bb:cc:dd:ee:ff or aa-bb-cc-dd-ee-ff (one separator throughout), e.g. in AEP ids and the capture.</summary>
    [GeneratedRegex(@"[0-9A-Fa-f]{2}(?<sep>[:-])(?:[0-9A-Fa-f]{2}\k<sep>){4}(?<last>[0-9A-Fa-f]{2})(?![0-9A-Fa-f])",
        RegexOptions.CultureInvariant, 2000)]
    private static partial Regex SeparatedAddress();

    /// <summary>12 hex digits after '&amp;' or '_' in PnP instance ids (<c>Dev_A483E712343F</c>, <c>&amp;0&amp;A483E712343F_C…</c>).</summary>
    [GeneratedRegex(@"(?<=[&_])[0-9A-Fa-f]{10}(?<last>[0-9A-Fa-f]{2})(?![0-9A-Za-z])", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex PackedAddress();
}
