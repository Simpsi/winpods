using Microsoft.Win32.SafeHandles;

namespace WinPods.App.Native;

/// <summary>
/// An HICON this process owns (e.g. from <c>Bitmap.GetHicon</c>), destroyed with <c>DestroyIcon</c> on
/// <see cref="IDisposable.Dispose"/> or, if a caller forgets, by the finalizer, so a re-rendered icon never leaks a
/// GDI handle. Wrap the raw handle immediately; hand it to WinForms with <c>Icon.FromHandle</c>, which only borrows it.
/// </summary>
internal sealed class SafeIconHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeIconHandle(IntPtr handle)
        : base(ownsHandle: true)
    {
        SetHandle(handle);
    }

    protected override bool ReleaseHandle() => NativeMethods.DestroyIcon(handle);
}
