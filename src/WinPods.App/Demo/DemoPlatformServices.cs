using WinPods.Core.Abstractions;

namespace WinPods.App.Demo;

/// <summary>In-memory autostart switch for <c>--demo</c>, so the settings window never touches the Run key.</summary>
public sealed class DemoAutostartService : IAutostartService
{
    public bool IsEnabled { get; private set; } = true;

    public void SetEnabled(bool enabled) => IsEnabled = enabled;
}

/// <summary>
/// Fixed audio endpoints for <c>--demo</c>: the AirPods Max (stereo + hands-free), built-in speakers and a few
/// microphones, including a disabled one, so the settings window's microphone picker and its filtering can be seen
/// without touching Core Audio. Switching and enabling succeed without doing anything.
/// </summary>
public sealed class DemoAudioEndpointService : IAudioEndpointService
{
    private const string AirPodsContainer = "{00000000-0000-0000-0000-00000000A1B2}";

    private static readonly AudioEndpoint[] Endpoints =
    {
        new("demo-render-airpods", "Headphones (AirPods Max)", AudioFlow.Render,
            IsBluetooth: true, IsHandsFree: false, IsEnabled: true, ContainerId: AirPodsContainer),
        new("demo-render-airpods-hf", "Headset (AirPods Max Hands-Free)", AudioFlow.Render,
            IsBluetooth: true, IsHandsFree: true, IsEnabled: true, ContainerId: AirPodsContainer),
        new("demo-render-speakers", "Speakers (Realtek(R) Audio)", AudioFlow.Render,
            IsBluetooth: false, IsHandsFree: false, IsEnabled: true),
        new("demo-capture-airpods-hf", "Headset (AirPods Max Hands-Free)", AudioFlow.Capture,
            IsBluetooth: true, IsHandsFree: true, IsEnabled: true, ContainerId: AirPodsContainer),
        new("demo-capture-array", "Microphone Array (Realtek(R) Audio)", AudioFlow.Capture,
            IsBluetooth: false, IsHandsFree: false, IsEnabled: true),
        new("demo-capture-usb", "Headset Microphone (USB Audio Device)", AudioFlow.Capture,
            IsBluetooth: false, IsHandsFree: false, IsEnabled: true),
        new("demo-capture-line", "Line In (Realtek(R) Audio)", AudioFlow.Capture,
            IsBluetooth: false, IsHandsFree: false, IsEnabled: false),
    };

    // The demo endpoints never change.
    public event EventHandler? EndpointsChanged
    {
        add { }
        remove { }
    }

    public IReadOnlyList<AudioEndpoint> GetEndpoints(AudioFlow flow) =>
        Endpoints.Where(e => e.Flow == flow && (flow == AudioFlow.Capture || e.IsEnabled)).ToArray();

    public AudioEndpoint? GetDefault(AudioFlow flow, AudioRole role) =>
        Endpoints.FirstOrDefault(e => e.Flow == flow && e.IsEnabled && !e.IsHandsFree);

    public bool TrySetDefault(string endpointId, AudioRole role) => true;

    public bool TrySetEnabled(string endpointId, bool enabled) => true;

    public void Dispose()
    {
    }
}
