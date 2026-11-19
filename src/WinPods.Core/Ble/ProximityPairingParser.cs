using System.Diagnostics.CodeAnalysis;
using WinPods.Core.Models;

namespace WinPods.Core.Ble;

/// <summary>
/// Decoded Apple proximity pairing message (BLE manufacturer data type <c>0x07</c>). See docs/PROTOCOL.md §1.
/// </summary>
/// <param name="ModelId">Raw little-endian model id (offsets 3–4), e.g. <c>0x200A</c> for AirPods Max.</param>
/// <param name="Model">Model mapped from <paramref name="ModelId"/>; <see cref="AirPodsModel.Unknown"/> for unknown ids.</param>
/// <param name="StatusFlags">Raw status byte (offset 5).</param>
/// <param name="Battery">
/// Battery levels mapped to left/right/case, or to <see cref="BatteryStatus.Headset"/> for single-battery models
/// (AirPods Max). Nibble values above 10 (<c>0xF</c> = not available) are reported as unknown.
/// </param>
/// <param name="Wear">
/// Single-battery models: <see cref="WearState.Worn"/> when the headset is on the head, else <see cref="WearState.NotWorn"/>.
/// Earbuds: <see cref="WearState.InCase"/> when both buds are in the case, <see cref="WearState.Worn"/> when at least one
/// bud is in an ear, else <see cref="WearState.NotWorn"/>.
/// </param>
/// <param name="LidOpenCounter">Lid open counter (offset 8).</param>
/// <param name="Color">Device color code (offset 9).</param>
public sealed record ProximityPairingMessage(
    ushort ModelId,
    AirPodsModel Model,
    byte StatusFlags,
    BatteryStatus Battery,
    WearState Wear,
    byte LidOpenCounter,
    byte Color)
{
    /// <summary>True when the broadcasting bud is the left one (status bit <c>0x20</c>); when false the nibbles are flipped.</summary>
    public bool IsLeftBroadcasting => (StatusFlags & ProximityPairingParser.LeftBroadcastingFlag) != 0;

    /// <summary>Broadcasting bud in ear, or (single-battery models) headset worn. Status bit <c>0x02</c>.</summary>
    public bool IsBroadcasterInEar => (StatusFlags & ProximityPairingParser.BroadcasterInEarFlag) != 0;

    /// <summary>The other bud is in an ear. Status bit <c>0x08</c>.</summary>
    public bool IsOtherInEar => (StatusFlags & ProximityPairingParser.OtherInEarFlag) != 0;

    /// <summary>Both buds are in the case. Status bit <c>0x04</c>.</summary>
    public bool IsBothInCase => (StatusFlags & ProximityPairingParser.BothInCaseFlag) != 0;

    public bool IsLeftInEar => IsLeftBroadcasting ? IsBroadcasterInEar : IsOtherInEar;

    public bool IsRightInEar => IsLeftBroadcasting ? IsOtherInEar : IsBroadcasterInEar;
}

/// <summary>Parses Apple proximity pairing BLE messages. Never throws on malformed input.</summary>
public static class ProximityPairingParser
{
    /// <summary>Message type of a proximity pairing message (offset 0).</summary>
    public const byte MessageType = 0x07;

    /// <summary>Remaining length (offset 1) of the messages AirPods send today.</summary>
    public const byte StandardLength = 0x19;

    /// <summary>Smallest accepted remaining length: covers the unencrypted part up to offset 10.</summary>
    public const byte MinimumLength = 9;

    internal const byte BroadcasterInEarFlag = 0x02;
    internal const byte BothInCaseFlag = 0x04;
    internal const byte OtherInEarFlag = 0x08;
    internal const byte LeftBroadcastingFlag = 0x20;

    private const int UnknownNibbleThreshold = 10;

    /// <summary>
    /// Parses Apple manufacturer data (the bytes after the 2-byte company id <c>0x004C</c>).
    /// </summary>
    /// <returns>False when the data is not a proximity pairing message or is truncated.</returns>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out ProximityPairingMessage? message)
    {
        message = null;
        if (data.Length < 2 || data[0] != MessageType)
            return false;

        int declaredLength = data[1];
        if (declaredLength < MinimumLength || data.Length < 2 + declaredLength)
            return false;

        var modelId = (ushort)(data[3] | (data[4] << 8));
        var model = GetModel(modelId);
        var status = data[5];
        var singleBattery = AirPodsModelInfo.GetCapabilities(model).HasSingleBattery;

        message = new ProximityPairingMessage(
            modelId,
            model,
            status,
            ParseBattery(status, data[6], data[7], singleBattery),
            ParseWear(status, singleBattery),
            LidOpenCounter: data[8],
            Color: data[9]);
        return true;
    }

    /// <summary>Maps a proximity pairing model id to <see cref="AirPodsModel"/>.</summary>
    public static AirPodsModel GetModel(ushort modelId) => modelId switch
    {
        0x2002 => AirPodsModel.AirPods1,
        0x200F => AirPodsModel.AirPods2,
        0x2013 => AirPodsModel.AirPods3,
        0x2019 => AirPodsModel.AirPods4,
        0x201B => AirPodsModel.AirPods4Anc,
        0x200E => AirPodsModel.AirPodsPro,
        0x2014 => AirPodsModel.AirPodsPro2,
        0x2024 => AirPodsModel.AirPodsPro2UsbC,
        0x2027 => AirPodsModel.AirPodsPro3,
        0x200A => AirPodsModel.AirPodsMax,
        0x201F => AirPodsModel.AirPodsMaxUsbC,
        _ => AirPodsModel.Unknown,
    };

    private static BatteryStatus ParseBattery(byte status, byte podBattery, byte chargingAndCase, bool singleBattery)
    {
        var broadcasterNibble = podBattery & 0x0F;
        var otherNibble = podBattery >> 4;
        var chargingFlags = chargingAndCase >> 4;
        var caseNibble = chargingAndCase & 0x0F;

        if (singleBattery)
        {
            // One battery: whichever nibble is valid holds it; the case nibble is 0xF.
            var nibble = broadcasterNibble <= UnknownNibbleThreshold ? broadcasterNibble : otherNibble;
            return new BatteryStatus { Headset = Level(nibble, (chargingFlags & 0x03) != 0) };
        }

        var broadcaster = Level(broadcasterNibble, (chargingFlags & 0x01) != 0);
        var other = Level(otherNibble, (chargingFlags & 0x02) != 0);
        var leftBroadcasting = (status & LeftBroadcastingFlag) != 0;
        return new BatteryStatus
        {
            Left = leftBroadcasting ? broadcaster : other,
            Right = leftBroadcasting ? other : broadcaster,
            Case = Level(caseNibble, (chargingFlags & 0x04) != 0),
        };
    }

    private static WearState ParseWear(byte status, bool singleBattery)
    {
        var broadcasterInEar = (status & BroadcasterInEarFlag) != 0;
        if (singleBattery)
            return broadcasterInEar ? WearState.Worn : WearState.NotWorn;

        if ((status & BothInCaseFlag) != 0)
            return WearState.InCase;
        if (broadcasterInEar || (status & OtherInEarFlag) != 0)
            return WearState.Worn;
        return WearState.NotWorn;
    }

    private static BatteryLevel Level(int nibble, bool charging) =>
        nibble <= UnknownNibbleThreshold ? new BatteryLevel(nibble * 10, charging) : BatteryLevel.Unknown;
}
