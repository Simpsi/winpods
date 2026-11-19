namespace WinPods.Core.Services;

/// <summary>Normalizes PnP container ids (DEVPKEY_Device_ContainerId) so they can be compared ordinally.</summary>
internal static class ContainerIds
{
    /// <summary>Container of the PC itself, shared by all built-in devices; it never identifies a Bluetooth device.</summary>
    private static readonly Guid RootContainer = new("00000000-0000-0000-ffff-ffffffffffff");

    /// <summary>
    /// A GUID becomes lowercase without braces (<c>3f2504e0-4f89-11d3-9a0c-0305e82c3301</c>); other text is trimmed,
    /// stripped of braces and lowercased. Null for missing values, <see cref="Guid.Empty"/> and the PC's root container.
    /// </summary>
    public static string? Normalize(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var text = id.Trim();
        if (Guid.TryParse(text, out var guid))
            return guid == Guid.Empty || guid == RootContainer ? null : guid.ToString("D");

        text = text.Trim('{', '}').Trim();
        return text.Length == 0 ? null : text.ToLowerInvariant();
    }
}
