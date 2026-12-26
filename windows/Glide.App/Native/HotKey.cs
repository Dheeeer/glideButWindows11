using System.Windows.Interop;

namespace Glide.App.Native;

/// A system-wide keyboard shortcut. `Registered` is false when another app already uses it.
internal sealed class HotKey : IDisposable
{
    private readonly HwndSource source;
    public bool Registered { get; }

    public HotKey(uint modifiers, uint vk, Action pressed)
    {
        source = new HwndSource(new HwndSourceParameters("Glide shortcut") { ParentWindow = -3, Width = 0, Height = 0, WindowStyle = 0 }); // HWND_MESSAGE
        source.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            if (msg == 0x312) { handled = true; pressed(); }
            return 0;
        });
        Registered = Win32.RegisterHotKey(source.Handle, 1, modifiers | 0x4000, vk); // MOD_NOREPEAT
    }

    public void Dispose() { Win32.UnregisterHotKey(source.Handle, 1); source.Dispose(); }
}
