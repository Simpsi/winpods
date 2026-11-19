namespace WinPods.Platform.Windows;

/// <summary>
/// PnP container ids in the format used by the contract (<see cref="WinPods.Core.Abstractions.ConnectedDevice.ContainerId"/>,
/// <see cref="WinPods.Core.Abstractions.AudioEndpoint.ContainerId"/>): lowercase GUID without braces, e.g.
/// <c>3f2504e0-4f89-11d3-9a0c-0305e82c3301</c>. Both sides normalize the same way, so consumers compare ordinally.
/// </summary>
internal static class ContainerIds
{
    /// <summary>Null for <see cref="Guid.Empty"/> (no container).</summary>
    public static string? FromGuid(Guid id) => id == Guid.Empty ? null : id.ToString("D");

    /// <summary>Accepts a boxed <see cref="Guid"/> or a GUID string in any standard format (with or without braces).</summary>
    public static string? FromValue(object? value) => value switch
    {
        Guid guid => FromGuid(guid),
        string text when Guid.TryParse(text.Trim(), out var parsed) => FromGuid(parsed),
        _ => null,
    };
}
