namespace WinPods.Platform.Windows;

/// <summary>
/// Keeps Core Audio COM objects in the multithreaded apartment. Work requested from an STA thread (the WPF UI thread)
/// runs on the thread pool instead, so no object is ever bound to the UI apartment: <c>IPolicyConfig</c> has no
/// registered proxy/stub, so a cross-apartment call would fail, and a busy UI thread could stall COM calls made
/// from background threads. Only the caller blocks; the pooled thread never needs the UI thread.
/// </summary>
internal static class ComApartment
{
    public static T Run<T>(Func<T> func)
    {
        if (!IsSta) return func();
        return Task.Run(func).GetAwaiter().GetResult();
    }

    public static void Run(Action action)
    {
        if (!IsSta)
        {
            action();
            return;
        }
        Task.Run(action).GetAwaiter().GetResult();
    }

    private static bool IsSta => Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
}
