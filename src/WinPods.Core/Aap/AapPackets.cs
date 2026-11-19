using WinPods.Core.Models;

namespace WinPods.Core.Aap;

/// <summary>AAP opcodes (bytes 4–5 of a packet, little-endian). See docs/PROTOCOL.md §2.</summary>
public static class AapOpcodes
{
    public const ushort Battery = 0x0004;
    public const ushort EarDetection = 0x0006;
    public const ushort ControlCommand = 0x0009;
    public const ushort RequestNotifications = 0x000F;
    public const ushort Metadata = 0x001D;
    public const ushort ConversationAwarenessLevel = 0x004B;
    public const ushort EnableFeatures = 0x004D;
}

/// <summary>Identifiers of AAP control commands (opcode <c>0x0009</c>).</summary>
public static class AapControlCommands
{
    /// <summary>Listening mode; value 1 is a <see cref="NoiseControlMode"/>.</summary>
    public const byte ListeningMode = 0x0D;

    /// <summary>Modes cycled by the noise-control button; value 1 is a <see cref="ListeningModes"/> mask.</summary>
    public const byte ListeningModeCycle = 0x1A;

    /// <summary>Noise cancellation with a single bud; value 1 is <c>01</c> on / <c>02</c> off.</summary>
    public const byte OneBudAnc = 0x1B;

    /// <summary>Conversation awareness; value 1 is <c>01</c> on / <c>02</c> off.</summary>
    public const byte ConversationAwareness = 0x28;
}

/// <summary>Bitmask of listening modes cycled by the noise-control button (control command <c>0x1A</c>).</summary>
[Flags]
public enum ListeningModes : byte
{
    None = 0x00,
    Off = 0x01,
    NoiseCancellation = 0x02,
    Transparency = 0x04,
    Adaptive = 0x08,
}

/// <summary>Builders for packets we send over AAP. Every call returns a new array.</summary>
public static class AapPackets
{
    private const ListeningModes AllListeningModes =
        ListeningModes.Off | ListeningModes.NoiseCancellation | ListeningModes.Transparency | ListeningModes.Adaptive;

    /// <summary>First packet after the L2CAP channel opens.</summary>
    public static byte[] Handshake() =>
        new byte[] { 0x00, 0x00, 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

    public static byte[] EnableExtendedFeatures() =>
        new byte[] { 0x04, 0x00, 0x04, 0x00, 0x4D, 0x00, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

    public static byte[] RequestNotifications() =>
        new byte[] { 0x04, 0x00, 0x04, 0x00, 0x0F, 0x00, 0xFF, 0xFF, 0xFF, 0xFF };

    /// <summary>The packets to send, in order, right after connecting.</summary>
    public static IReadOnlyList<byte[]> SetupSequence() =>
        new[] { Handshake(), EnableExtendedFeatures(), RequestNotifications() };

    /// <summary>Generic control command: <c>04 00 04 00 09 00 &lt;id&gt; &lt;v1&gt; &lt;v2&gt; &lt;v3&gt; &lt;v4&gt;</c>.</summary>
    public static byte[] ControlCommand(byte commandId, byte value1, byte value2 = 0, byte value3 = 0, byte value4 = 0) =>
        new byte[] { 0x04, 0x00, 0x04, 0x00, 0x09, 0x00, commandId, value1, value2, value3, value4 };

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined listening mode.</exception>
    public static byte[] SetNoiseControl(NoiseControlMode mode)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown listening mode.");
        return ControlCommand(AapControlCommands.ListeningMode, (byte)mode);
    }

    public static byte[] SetConversationAwareness(bool enabled) =>
        ControlCommand(AapControlCommands.ConversationAwareness, OnOff(enabled));

    public static byte[] SetOneBudAnc(bool enabled) =>
        ControlCommand(AapControlCommands.OneBudAnc, OnOff(enabled));

    /// <summary>Sets which modes the noise-control button cycles through (devices expect at least two).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="modes"/> contains undefined bits.</exception>
    public static byte[] SetListeningModeCycle(ListeningModes modes)
    {
        if ((modes & ~AllListeningModes) != 0)
            throw new ArgumentOutOfRangeException(nameof(modes), modes, "Unknown listening mode bits.");
        return ControlCommand(AapControlCommands.ListeningModeCycle, (byte)modes);
    }

    private static byte OnOff(bool enabled) => enabled ? (byte)0x01 : (byte)0x02;
}
