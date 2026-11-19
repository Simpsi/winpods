using WinPods.Core.Aap;
using WinPods.Core.Models;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

public class AapPacketsTests
{
    [Fact]
    public void Handshake_IsByteExact() =>
        Assert.Equal(Hex.Bytes("00 00 04 00 01 00 02 00 00 00 00 00 00 00 00 00"), AapPackets.Handshake());

    [Fact]
    public void EnableExtendedFeatures_IsByteExact() =>
        Assert.Equal(Hex.Bytes("04 00 04 00 4D 00 FF 00 00 00 00 00 00 00"), AapPackets.EnableExtendedFeatures());

    [Fact]
    public void RequestNotifications_IsByteExact() =>
        Assert.Equal(Hex.Bytes("04 00 04 00 0F 00 FF FF FF FF"), AapPackets.RequestNotifications());

    [Fact]
    public void SetupSequence_IsHandshakeFeaturesNotifications()
    {
        var sequence = AapPackets.SetupSequence();

        Assert.Equal(3, sequence.Count);
        Assert.Equal(AapPackets.Handshake(), sequence[0]);
        Assert.Equal(AapPackets.EnableExtendedFeatures(), sequence[1]);
        Assert.Equal(AapPackets.RequestNotifications(), sequence[2]);
    }

    [Theory]
    [InlineData(NoiseControlMode.Off, "04 00 04 00 09 00 0D 01 00 00 00")]
    [InlineData(NoiseControlMode.NoiseCancellation, "04 00 04 00 09 00 0D 02 00 00 00")]
    [InlineData(NoiseControlMode.Transparency, "04 00 04 00 09 00 0D 03 00 00 00")]
    [InlineData(NoiseControlMode.Adaptive, "04 00 04 00 09 00 0D 04 00 00 00")]
    public void SetNoiseControl_IsByteExact(NoiseControlMode mode, string expected) =>
        Assert.Equal(Hex.Bytes(expected), AapPackets.SetNoiseControl(mode));

    [Fact]
    public void SetNoiseControl_RejectsUndefinedMode() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => AapPackets.SetNoiseControl((NoiseControlMode)0x07));

    [Theory]
    [InlineData(true, "04 00 04 00 09 00 28 01 00 00 00")]
    [InlineData(false, "04 00 04 00 09 00 28 02 00 00 00")]
    public void SetConversationAwareness_IsByteExact(bool enabled, string expected) =>
        Assert.Equal(Hex.Bytes(expected), AapPackets.SetConversationAwareness(enabled));

    [Theory]
    [InlineData(true, "04 00 04 00 09 00 1B 01 00 00 00")]
    [InlineData(false, "04 00 04 00 09 00 1B 02 00 00 00")]
    public void SetOneBudAnc_IsByteExact(bool enabled, string expected) =>
        Assert.Equal(Hex.Bytes(expected), AapPackets.SetOneBudAnc(enabled));

    [Theory]
    [InlineData(ListeningModes.NoiseCancellation | ListeningModes.Transparency, "04 00 04 00 09 00 1A 06 00 00 00")]
    [InlineData(ListeningModes.Off | ListeningModes.NoiseCancellation | ListeningModes.Transparency, "04 00 04 00 09 00 1A 07 00 00 00")]
    [InlineData(ListeningModes.Off | ListeningModes.NoiseCancellation | ListeningModes.Transparency | ListeningModes.Adaptive, "04 00 04 00 09 00 1A 0F 00 00 00")]
    public void SetListeningModeCycle_IsByteExact(ListeningModes modes, string expected) =>
        Assert.Equal(Hex.Bytes(expected), AapPackets.SetListeningModeCycle(modes));

    [Fact]
    public void SetListeningModeCycle_RejectsUndefinedBits() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => AapPackets.SetListeningModeCycle((ListeningModes)0x12));

    [Fact]
    public void ControlCommand_WritesAllValues() =>
        Assert.Equal(Hex.Bytes("04 00 04 00 09 00 33 01 02 03 04"), AapPackets.ControlCommand(0x33, 0x01, 0x02, 0x03, 0x04));

    [Fact]
    public void Builders_ReturnFreshArrays()
    {
        var first = AapPackets.Handshake();
        first[0] = 0xFF;

        Assert.Equal((byte)0x00, AapPackets.Handshake()[0]);
    }
}

public class AapParserTests
{
    [Theory]
    // AirPods Max, firmware reporting the single battery as type 0x02: 85 %, discharging
    [InlineData("04 00 04 00 04 00 01 02 01 55 02 01", AapBatteryComponentType.Right, 85, AapChargingStatus.Discharging)]
    // AirPods Max, firmware reporting the single battery as type 0x01: 100 %, charging
    [InlineData("04 00 04 00 04 00 01 01 01 64 01 01", AapBatteryComponentType.Single, 100, AapChargingStatus.Charging)]
    public void Battery_SingleComponent(string hex, AapBatteryComponentType type, int percent, AapChargingStatus status)
    {
        Assert.True(AapParser.TryParse(Hex.Bytes(hex), out var notification));

        var battery = Assert.IsType<AapBatteryNotification>(notification);
        Assert.Equal(AapOpcodes.Battery, battery.Opcode);
        var component = Assert.Single(battery.Components);
        Assert.Equal(new AapBatteryComponent(type, percent, status), component);
    }

    [Fact]
    public void Battery_ThreeComponents()
    {
        var packet = Hex.Bytes("04 00 04 00 04 00 03 02 01 64 02 01 04 01 63 01 01 08 01 11 02 01");

        Assert.True(AapParser.TryParse(packet, out var notification));

        var battery = Assert.IsType<AapBatteryNotification>(notification);
        Assert.Equal(
            new[]
            {
                new AapBatteryComponent(AapBatteryComponentType.Right, 100, AapChargingStatus.Discharging),
                new AapBatteryComponent(AapBatteryComponentType.Left, 99, AapChargingStatus.Charging),
                new AapBatteryComponent(AapBatteryComponentType.Case, 17, AapChargingStatus.Discharging),
            },
            battery.Components);
    }

    [Theory]
    [InlineData("04 00 04 00 04 00")]                                // no count
    [InlineData("04 00 04 00 04 00 00")]                             // zero components
    [InlineData("04 00 04 00 04 00 01 02 01 55")]                    // component cut off
    [InlineData("04 00 04 00 04 00 03 02 01 64 02 01")]              // count says 3, one present
    public void Battery_Truncated_ReturnsFalse(string hex)
    {
        Assert.False(AapParser.TryParse(Hex.Bytes(hex), out var notification));
        Assert.Null(notification);
    }

    [Theory]
    [InlineData("04 00 04 00 06 00 00 00", AapEarState.InEar, AapEarState.InEar)]
    [InlineData("04 00 04 00 06 00 01 01", AapEarState.OutOfEar, AapEarState.OutOfEar)]
    [InlineData("04 00 04 00 06 00 00 02", AapEarState.InEar, AapEarState.InCase)]
    public void EarDetection(string hex, AapEarState primary, AapEarState secondary)
    {
        Assert.True(AapParser.TryParse(Hex.Bytes(hex), out var notification));

        var ear = Assert.IsType<AapEarDetectionNotification>(notification);
        Assert.Equal(primary, ear.Primary);
        Assert.Equal(secondary, ear.Secondary);
    }

    [Fact]
    public void EarDetection_Truncated_ReturnsFalse() =>
        Assert.False(AapParser.TryParse(Hex.Bytes("04 00 04 00 06 00 00"), out _));

    [Theory]
    [InlineData("04 00 04 00 09 00 0D 01 00 00 00", NoiseControlMode.Off)]
    [InlineData("04 00 04 00 09 00 0D 02 00 00 00", NoiseControlMode.NoiseCancellation)]
    [InlineData("04 00 04 00 09 00 0D 03 00 00 00", NoiseControlMode.Transparency)]
    [InlineData("04 00 04 00 09 00 0D 04 00 00 00", NoiseControlMode.Adaptive)]
    [InlineData("04 00 04 00 09 00 0D 02", NoiseControlMode.NoiseCancellation)] // without padding
    public void ListeningMode_IsNoiseControlNotification(string hex, NoiseControlMode mode)
    {
        Assert.True(AapParser.TryParse(Hex.Bytes(hex), out var notification));

        var noise = Assert.IsType<AapNoiseControlNotification>(notification);
        Assert.Equal(mode, noise.Mode);
        Assert.Equal(AapOpcodes.ControlCommand, noise.Opcode);
    }

    [Theory]
    [InlineData("04 00 04 00 09 00 28 01 00 00 00", 0x28, 0x01, 0x00)] // conversation awareness on
    [InlineData("04 00 04 00 09 00 1A 06 00 00 00", 0x1A, 0x06, 0x00)] // button cycles ANC + transparency
    [InlineData("04 00 04 00 09 00 0D 07 00 00 00", 0x0D, 0x07, 0x00)] // undefined listening mode
    [InlineData("04 00 04 00 09 00 2C 01 02", 0x2C, 0x01, 0x02)]       // short form
    public void OtherControlCommands_AreGeneric(string hex, int id, int value1, int value2)
    {
        Assert.True(AapParser.TryParse(Hex.Bytes(hex), out var notification));

        var command = Assert.IsType<AapControlCommandNotification>(notification);
        Assert.Equal((byte)id, command.CommandId);
        Assert.Equal((byte)value1, command.Value1);
        Assert.Equal((byte)value2, command.Value2);
        Assert.Equal((byte)0, command.Value3);
        Assert.Equal((byte)0, command.Value4);
    }

    [Fact]
    public void ControlCommand_WithoutValue_ReturnsFalse() =>
        Assert.False(AapParser.TryParse(Hex.Bytes("04 00 04 00 09 00 0D"), out _));

    [Fact]
    public void Metadata_SplitsNulSeparatedStrings()
    {
        var packet = Hex.WithStrings("04 00 04 00 1D 00", "AirPods Max", "A2096", "7E108");

        Assert.True(AapParser.TryParse(packet, out var notification));

        var metadata = Assert.IsType<AapMetadataNotification>(notification);
        Assert.Equal(new[] { "AirPods Max", "A2096", "7E108" }, metadata.Strings);
        Assert.Equal("AirPods Max", metadata.Name);
        Assert.Equal("A2096", metadata.ModelNumber);
        Assert.Equal("7E108", metadata.Firmware);
    }

    [Fact]
    public void Metadata_SkipsBinaryFieldsAndEmptyStrings()
    {
        var packet = Hex.WithStrings("04 00 04 00 1D 00 01 C8 00 00 00", "Simon’s AirPods Max", "", "A2096");

        Assert.True(AapParser.TryParse(packet, out var notification));

        var metadata = Assert.IsType<AapMetadataNotification>(notification);
        Assert.Equal(new[] { "Simon’s AirPods Max", "A2096" }, metadata.Strings);
    }

    [Fact]
    public void UnknownOpcode_ReturnsUnknownNotificationWithPayload()
    {
        Assert.True(AapParser.TryParse(Hex.Bytes("04 00 04 00 4B 00 02 00 01 05"), out var notification));

        var unknown = Assert.IsType<AapUnknownNotification>(notification);
        Assert.Equal(AapOpcodes.ConversationAwarenessLevel, unknown.Opcode);
        Assert.Equal(Hex.Bytes("02 00 01 05"), unknown.Payload);
    }

    [Theory]
    [InlineData("")]
    [InlineData("04 00 04")]
    [InlineData("04 00 04 00 04")]
    [InlineData("00 00 04 00 01 00 02 00 00 00 00 00 00 00 00 00")] // handshake-style header
    [InlineData("05 00 04 00 04 00 01 02 01 55 02 01")]
    [InlineData("04 00 05 00 04 00 01 02 01 55 02 01")]
    public void InvalidHeader_ReturnsFalse(string hex)
    {
        Assert.False(AapParser.TryParse(Hex.Bytes(hex), out var notification));
        Assert.Null(notification);
    }

    [Fact]
    public void RandomInput_NeverThrows()
    {
        var random = new Random(4242);
        ushort[] opcodes = { AapOpcodes.Battery, AapOpcodes.EarDetection, AapOpcodes.ControlCommand, AapOpcodes.Metadata, 0x4B };
        for (var i = 0; i < 20_000; i++)
        {
            var buffer = new byte[random.Next(0, 48)];
            random.NextBytes(buffer);
            if (buffer.Length >= 6 && random.Next(4) != 0)
            {
                buffer[0] = 0x04;
                buffer[1] = 0x00;
                buffer[2] = 0x04;
                buffer[3] = 0x00;
                var opcode = opcodes[random.Next(opcodes.Length)];
                buffer[4] = (byte)opcode;
                buffer[5] = (byte)(opcode >> 8);
            }

            if (AapParser.TryParse(buffer, out var notification))
                Assert.NotNull(notification);
        }
    }
}
