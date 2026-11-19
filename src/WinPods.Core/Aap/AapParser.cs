using System.Diagnostics.CodeAnalysis;
using System.Text;
using WinPods.Core.Models;

namespace WinPods.Core.Aap;

/// <summary>A notification received from the device over AAP.</summary>
/// <param name="Opcode">Opcode from the packet header.</param>
public abstract record AapNotification(ushort Opcode);

/// <summary>Battery component type. AirPods Max report their single battery as <see cref="Single"/> or <see cref="Right"/>, depending on firmware.</summary>
public enum AapBatteryComponentType : byte
{
    Single = 0x01,
    Right = 0x02,
    Left = 0x04,
    Case = 0x08,
}

public enum AapChargingStatus : byte
{
    Unknown = 0x00,
    Charging = 0x01,
    Discharging = 0x02,
    Disconnected = 0x04,
}

/// <param name="Percent">Battery percentage as reported (0–100 for valid components).</param>
public readonly record struct AapBatteryComponent(AapBatteryComponentType Type, int Percent, AapChargingStatus Status);

/// <summary>Opcode <c>0x0004</c>: exact battery levels.</summary>
public sealed record AapBatteryNotification(IReadOnlyList<AapBatteryComponent> Components)
    : AapNotification(AapOpcodes.Battery);

public enum AapEarState : byte
{
    InEar = 0x00,
    OutOfEar = 0x01,
    InCase = 0x02,
}

/// <summary>Opcode <c>0x0006</c>: ear detection. AirPods Max report the headset as <see cref="Primary"/>.</summary>
public sealed record AapEarDetectionNotification(AapEarState Primary, AapEarState Secondary)
    : AapNotification(AapOpcodes.EarDetection);

/// <summary>Opcode <c>0x0009</c> with id <c>0x0D</c> and a known listening mode.</summary>
public sealed record AapNoiseControlNotification(NoiseControlMode Mode)
    : AapNotification(AapOpcodes.ControlCommand);

/// <summary>Opcode <c>0x0009</c>: any other control command echo (see <see cref="AapControlCommands"/>).</summary>
public sealed record AapControlCommandNotification(byte CommandId, byte Value1, byte Value2, byte Value3, byte Value4)
    : AapNotification(AapOpcodes.ControlCommand);

/// <summary>
/// Opcode <c>0x001D</c>: device metadata as NUL-separated strings (binary fields and empty strings are skipped).
/// The documented order is name, model, firmware — verify against real captures before relying on more than the name.
/// </summary>
public sealed record AapMetadataNotification(IReadOnlyList<string> Strings)
    : AapNotification(AapOpcodes.Metadata)
{
    public string? Name => Strings.Count > 0 ? Strings[0] : null;
    public string? ModelNumber => Strings.Count > 1 ? Strings[1] : null;
    public string? Firmware => Strings.Count > 2 ? Strings[2] : null;
}

/// <summary>A well-formed packet with an opcode we do not interpret.</summary>
/// <param name="Payload">Bytes after the 6-byte header.</param>
public sealed record AapUnknownNotification(ushort Opcode, byte[] Payload) : AapNotification(Opcode);

/// <summary>Parses packets received over AAP. Never throws on malformed input.</summary>
public static class AapParser
{
    private const int HeaderLength = 6;
    private const int BatteryComponentLength = 5;

    /// <returns>
    /// True with a typed notification, or with <see cref="AapUnknownNotification"/> for unknown opcodes.
    /// False when the header is not <c>04 00 04 00</c> or a known notification is truncated.
    /// </returns>
    public static bool TryParse(ReadOnlySpan<byte> packet, [NotNullWhen(true)] out AapNotification? notification)
    {
        notification = null;
        if (packet.Length < HeaderLength || packet[0] != 0x04 || packet[1] != 0x00 || packet[2] != 0x04 || packet[3] != 0x00)
            return false;

        var opcode = (ushort)(packet[4] | (packet[5] << 8));
        var payload = packet.Slice(HeaderLength);
        notification = opcode switch
        {
            AapOpcodes.Battery => ParseBattery(payload),
            AapOpcodes.EarDetection => ParseEarDetection(payload),
            AapOpcodes.ControlCommand => ParseControlCommand(payload),
            AapOpcodes.Metadata => ParseMetadata(payload),
            _ => new AapUnknownNotification(opcode, payload.ToArray()),
        };
        return notification is not null;
    }

    // <count> then per component: <type> 01 <percent> <status> 01
    private static AapNotification? ParseBattery(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1)
            return null;

        int count = payload[0];
        if (count == 0 || payload.Length < 1 + (count * BatteryComponentLength))
            return null;

        var components = new AapBatteryComponent[count];
        for (var i = 0; i < count; i++)
        {
            var component = payload.Slice(1 + (i * BatteryComponentLength), BatteryComponentLength);
            components[i] = new AapBatteryComponent(
                (AapBatteryComponentType)component[0],
                component[2],
                (AapChargingStatus)component[3]);
        }
        return new AapBatteryNotification(components);
    }

    // <primary> <secondary>
    private static AapNotification? ParseEarDetection(ReadOnlySpan<byte> payload) =>
        payload.Length < 2 ? null : new AapEarDetectionNotification((AapEarState)payload[0], (AapEarState)payload[1]);

    // <id> <v1> <v2> <v3> <v4>; missing trailing values are treated as 0.
    private static AapNotification? ParseControlCommand(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
            return null;

        var id = payload[0];
        var value1 = payload[1];
        if (id == AapControlCommands.ListeningMode && Enum.IsDefined((NoiseControlMode)value1))
            return new AapNoiseControlNotification((NoiseControlMode)value1);

        return new AapControlCommandNotification(
            id,
            value1,
            payload.Length > 2 ? payload[2] : (byte)0,
            payload.Length > 3 ? payload[3] : (byte)0,
            payload.Length > 4 ? payload[4] : (byte)0);
    }

    private static AapNotification ParseMetadata(ReadOnlySpan<byte> payload)
    {
        var strings = new List<string>();
        while (!payload.IsEmpty)
        {
            var end = payload.IndexOf((byte)0x00);
            var segment = end < 0 ? payload : payload.Slice(0, end);
            payload = end < 0 ? ReadOnlySpan<byte>.Empty : payload.Slice(end + 1);

            if (TryDecodeText(segment, out var text))
                strings.Add(text);
        }
        return new AapMetadataNotification(strings);
    }

    private static bool TryDecodeText(ReadOnlySpan<byte> segment, [NotNullWhen(true)] out string? text)
    {
        text = null;
        var start = 0;
        var end = segment.Length;
        while (start < end && segment[start] < 0x20)
            start++;
        while (end > start && segment[end - 1] < 0x20)
            end--;
        if (start == end)
            return false;

        var decoded = Encoding.UTF8.GetString(segment.Slice(start, end - start));
        foreach (var ch in decoded)
        {
            // Replacement character = invalid UTF-8, i.e. a binary field rather than text.
            if (ch == '�' || char.IsControl(ch))
                return false;
        }
        text = decoded;
        return true;
    }
}
