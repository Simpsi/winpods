using WinPods.Core.Ble;
using WinPods.Core.Models;
using WinPods.Core.Tests.Fakes;

namespace WinPods.Core.Tests;

public class ProximityPairingParserTests
{
    // Offsets 11–26 are encrypted; their content does not matter to the parser.
    internal const string EncryptedPayload = " 3A 91 C4 07 5E 22 B8 F0 19 6D 84 AE 2C 53 E7 0B";

    /// <summary>Builds a full 27-byte message from its unencrypted 11-byte header (offsets 0–10).</summary>
    internal static byte[] Message(string header) => Hex.Bytes(header + EncryptedPayload);

    [Theory]
    // status 0x22: left broadcasting + worn; battery low nibble 8 → 80 %
    [InlineData("07 19 01 0A 20 22 F8 0F 05 02 00", AirPodsModel.AirPodsMax, 80, false, WearState.Worn)]
    // not worn, 60 %
    [InlineData("07 19 01 0A 20 20 F6 0F 05 02 00", AirPodsModel.AirPodsMax, 60, false, WearState.NotWorn)]
    // charging flag bit0 (this side), 50 %
    [InlineData("07 19 01 0A 20 20 F5 1F 06 02 00", AirPodsModel.AirPodsMax, 50, true, WearState.NotWorn)]
    // flip bit clear: battery in the high nibble (70 %), charging flag bit1
    [InlineData("07 19 01 0A 20 02 7F 2F 01 01 00", AirPodsModel.AirPodsMax, 70, true, WearState.Worn)]
    // AirPods Max USB-C, 100 % (nibble 0xA)
    [InlineData("07 19 01 1F 20 22 FA 0F 00 03 00", AirPodsModel.AirPodsMaxUsbC, 100, false, WearState.Worn)]
    // battery not available
    [InlineData("07 19 01 0A 20 20 FF 0F 00 00 00", AirPodsModel.AirPodsMax, null, false, WearState.NotWorn)]
    public void AirPodsMax_MapsSingleBatteryToHeadset(string header, AirPodsModel model, int? percent, bool charging, WearState wear)
    {
        Assert.True(ProximityPairingParser.TryParse(Message(header), out var message));

        Assert.Equal(model, message!.Model);
        Assert.Equal(new BatteryLevel(percent, charging), message.Battery.Headset);
        Assert.Equal(BatteryLevel.Unknown, message.Battery.Left);
        Assert.Equal(BatteryLevel.Unknown, message.Battery.Right);
        Assert.Equal(BatteryLevel.Unknown, message.Battery.Case);
        Assert.Equal(wear, message.Wear);
    }

    [Theory]
    // AirPods Pro 2, left broadcasting (0x20), both in case (0x04); 0x98 → left 80 / right 90; 0x75 → all charging, case 50
    [InlineData("07 19 01 14 20 25 98 75 0C 00 00", AirPodsModel.AirPodsPro2,
        80, true, 90, true, 50, true, WearState.InCase, false, false)]
    // AirPods Pro 2, right broadcasting (flip bit clear), both in ear; 0x98 → right 80 / left 90; case 60
    [InlineData("07 19 01 14 20 0B 98 06 0C 00 00", AirPodsModel.AirPodsPro2,
        90, false, 80, false, 60, false, WearState.Worn, true, true)]
    // AirPods Pro 2 USB-C, right broadcasting, only the right bud in an ear; left (other side, bit1) charging
    [InlineData("07 19 01 24 20 12 96 24 0C 00 00", AirPodsModel.AirPodsPro2UsbC,
        90, true, 60, false, 40, false, WearState.Worn, false, true)]
    // AirPods Pro, left broadcasting, out of the ears, case battery unknown
    [InlineData("07 19 01 0E 20 21 55 0F 03 00 00", AirPodsModel.AirPodsPro,
        50, false, 50, false, null, false, WearState.NotWorn, false, false)]
    // AirPods 2, left broadcasting, left bud in ear, right bud unknown
    [InlineData("07 19 01 0F 20 22 F7 0F 01 00 00", AirPodsModel.AirPods2,
        70, false, null, false, null, false, WearState.Worn, true, false)]
    public void Earbuds_MapBatteryChargingAndWear(
        string header,
        AirPodsModel model,
        int? left, bool leftCharging,
        int? right, bool rightCharging,
        int? casePercent, bool caseCharging,
        WearState wear,
        bool leftInEar,
        bool rightInEar)
    {
        Assert.True(ProximityPairingParser.TryParse(Message(header), out var message));

        Assert.Equal(model, message!.Model);
        Assert.Equal(new BatteryLevel(left, leftCharging), message.Battery.Left);
        Assert.Equal(new BatteryLevel(right, rightCharging), message.Battery.Right);
        Assert.Equal(new BatteryLevel(casePercent, caseCharging), message.Battery.Case);
        Assert.Equal(BatteryLevel.Unknown, message.Battery.Headset);
        Assert.Equal(wear, message.Wear);
        Assert.Equal(leftInEar, message.IsLeftInEar);
        Assert.Equal(rightInEar, message.IsRightInEar);
    }

    [Theory]
    [InlineData(0x2002, AirPodsModel.AirPods1)]
    [InlineData(0x200F, AirPodsModel.AirPods2)]
    [InlineData(0x2013, AirPodsModel.AirPods3)]
    [InlineData(0x2019, AirPodsModel.AirPods4)]
    [InlineData(0x201B, AirPodsModel.AirPods4Anc)]
    [InlineData(0x200E, AirPodsModel.AirPodsPro)]
    [InlineData(0x2014, AirPodsModel.AirPodsPro2)]
    [InlineData(0x2024, AirPodsModel.AirPodsPro2UsbC)]
    [InlineData(0x2027, AirPodsModel.AirPodsPro3)]
    [InlineData(0x200A, AirPodsModel.AirPodsMax)]
    [InlineData(0x201F, AirPodsModel.AirPodsMaxUsbC)]
    [InlineData(0x2055, AirPodsModel.Unknown)]
    [InlineData(0x0000, AirPodsModel.Unknown)]
    public void ModelId_MapsToModel(int modelId, AirPodsModel expected)
    {
        var low = (modelId & 0xFF).ToString("X2");
        var high = (modelId >> 8).ToString("X2");

        Assert.True(ProximityPairingParser.TryParse(Message($"07 19 01 {low} {high} 21 55 05 00 00 00"), out var message));

        Assert.Equal(expected, message!.Model);
        Assert.Equal((ushort)modelId, message.ModelId);
        Assert.Equal(expected, ProximityPairingParser.GetModel((ushort)modelId));
    }

    [Fact]
    public void ParsesRawFields()
    {
        Assert.True(ProximityPairingParser.TryParse(Message("07 19 01 14 20 25 98 75 0C 05 00"), out var message));

        Assert.Equal((ushort)0x2014, message!.ModelId);
        Assert.Equal((byte)0x25, message.StatusFlags);
        Assert.Equal((byte)0x0C, message.LidOpenCounter);
        Assert.Equal((byte)0x05, message.Color);
        Assert.True(message.IsLeftBroadcasting);
        Assert.True(message.IsBothInCase);
        Assert.False(message.IsBroadcasterInEar);
        Assert.False(message.IsOtherInEar);
    }

    [Fact]
    public void AcceptsTrailingBytesAfterTheMessage()
    {
        var data = Message("07 19 01 0A 20 22 F8 0F 05 02 00").Concat(new byte[] { 0x10, 0x02, 0x0B, 0x1C }).ToArray();

        Assert.True(ProximityPairingParser.TryParse(data, out var message));
        Assert.Equal(80, message!.Battery.Headset.Percent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("07")]
    [InlineData("07 19")]
    // Nearby-info message (type 0x10) from an iPhone
    [InlineData("10 05 01 18 1A 2B 3C")]
    // Declares 25 bytes but is truncated after the unencrypted header
    [InlineData("07 19 01 0A 20 22 F8 0F 05 02 00")]
    // Declared length too short to contain the header
    [InlineData("07 05 01 0A 20 22 F8")]
    [InlineData("07 08 01 0A 20 22 F8 0F 05 02")]
    // Wrong type with an otherwise complete message
    [InlineData("12 19 01 0A 20 22 F8 0F 05 02 00 3A 91 C4 07 5E 22 B8 F0 19 6D 84 AE 2C 53 E7 0B")]
    public void RejectsInvalidInput(string hex)
    {
        Assert.False(ProximityPairingParser.TryParse(Hex.Bytes(hex), out var message));
        Assert.Null(message);
    }

    [Fact]
    public void RandomInput_NeverThrows()
    {
        var random = new Random(20261119);
        for (var i = 0; i < 20_000; i++)
        {
            var buffer = new byte[random.Next(0, 40)];
            random.NextBytes(buffer);
            if (buffer.Length > 0 && random.Next(2) == 0)
                buffer[0] = ProximityPairingParser.MessageType;
            if (buffer.Length > 1 && random.Next(2) == 0)
                buffer[1] = (byte)(buffer.Length - 2);

            if (ProximityPairingParser.TryParse(buffer, out var message))
                Assert.NotNull(message);
        }
    }
}
