namespace WinPods.Core.Models;

public static class AirPodsModelInfo
{
    public static ModelCapabilities GetCapabilities(AirPodsModel model) => model switch
    {
        AirPodsModel.AirPodsMax or AirPodsModel.AirPodsMaxUsbC =>
            new("AirPods Max", HasSingleBattery: true, SupportsNoiseCancellation: true, SupportsTransparency: true,
                SupportsAdaptive: false, SupportsConversationAwareness: false, SupportsWearDetection: true),
        AirPodsModel.AirPodsPro2 or AirPodsModel.AirPodsPro2UsbC or AirPodsModel.AirPodsPro3 =>
            new(model == AirPodsModel.AirPodsPro3 ? "AirPods Pro 3" : "AirPods Pro 2", false, true, true, true, true, true),
        AirPodsModel.AirPodsPro =>
            new("AirPods Pro", false, true, true, false, false, true),
        AirPodsModel.AirPods4Anc =>
            new("AirPods 4 (ANC)", false, true, true, true, true, true),
        AirPodsModel.AirPods4 => new("AirPods 4", false, false, false, false, false, true),
        AirPodsModel.AirPods3 => new("AirPods 3", false, false, false, false, false, true),
        AirPodsModel.AirPods2 => new("AirPods 2", false, false, false, false, false, true),
        AirPodsModel.AirPods1 => new("AirPods", false, false, false, false, false, true),
        _ => new("AirPods", false, false, false, false, false, false),
    };
}
