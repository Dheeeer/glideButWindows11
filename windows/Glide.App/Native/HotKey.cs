using System.Runtime.InteropServices;
using System.Windows.Interop;
using Glide.App.Settings;

namespace Glide.App.Native;

/// A system-wide keyboard shortcut. `Registered` is false when another app already uses it.
internal sealed class HotKey : IDisposable
{
    private readonly HwndSource source;
    public bool Registered { get; }
    private readonly Shortcut shortcut;
    /// The shortcuts Glide holds right now.
    private static readonly HashSet<Shortcut> Held = [];

    public HotKey(Shortcut shortcut, Action pressed)
    {
        this.shortcut = shortcut;
        source = new HwndSource(new HwndSourceParameters("Glide shortcut") { ParentWindow = -3, Width = 0, Height = 0, WindowStyle = 0 }); // HWND_MESSAGE
        source.AddHook((nint h, int msg, nint w, nint l, ref bool handled) =>
        {
            if (msg == 0x312) { handled = true; pressed(); }
            return 0;
        });
        Registered = Win32.RegisterHotKey(source.Handle, 1, shortcut.Modifiers | 0x4000, shortcut.Vk); // MOD_NOREPEAT
        if (Registered) Held.Add(shortcut);
    }

    /// Whether Windows would give Glide this shortcut now: it tries, and lets go again. Apps that watch the keyboard
    /// themselves instead of registering with Windows (AutoHotkey scripts, some game overlays) can't be detected.
    public static bool IsFree(Shortcut s)
    {
        if (Held.Contains(s)) return true;
        if (!Win32.RegisterHotKey(0, 0x4711, s.Modifiers | 0x4000, s.Vk)) return false;
        Win32.UnregisterHotKey(0, 0x4711);
        return true;
    }

    public void Dispose()
    {
        Win32.UnregisterHotKey(source.Handle, 1);
        if (Registered) Held.Remove(shortcut);
        source.Dispose();
    }
}

/// Listens for the next key combination. It sees keys before other apps' shortcuts do and keeps them from firing, so
/// pressing a taken shortcut tells you so instead of opening the other app. Esc cancels.
internal sealed class ShortcutRecorder : IDisposable
{
    private readonly nint hook;
    private readonly Win32.HookProc proc; // keeps the delegate alive
    private readonly HashSet<uint> down = [];
    private uint modifiers;
    private bool done;

    /// changed: the modifiers held so far. finished: the combination, or null when cancelled.
    public ShortcutRecorder(Action<uint> changed, Action<Shortcut?> finished)
    {
        var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        proc = (code, w, l) =>
        {
            if (code < 0 || done) return Win32.CallNextHookEx(0, code, w, l);
            uint vk = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(l).Vk;
            uint flag = vk switch { 0x11 or 0xA2 or 0xA3 => Shortcut.Ctrl, 0x12 or 0xA4 or 0xA5 => Shortcut.Alt, 0x10 or 0xA0 or 0xA1 => Shortcut.Shift, 0x5B or 0x5C => Shortcut.Win, _ => 0 };
            if (w is 0x100 or 0x104)
            {
                down.Add(vk);
                if (flag != 0) { modifiers |= flag; uint now = modifiers; ui.BeginInvoke(() => changed(now)); return 1; }
                done = true;
                var s = new Shortcut(modifiers, vk);
                ui.BeginInvoke(() => finished(vk == 0x1B && s.Modifiers == 0 ? null : s));
                return 1;
            }
            if (!down.Remove(vk)) return Win32.CallNextHookEx(0, code, w, l); // pressed before recording started
            if (flag != 0) { modifiers &= ~flag; uint now = modifiers; ui.BeginInvoke(() => changed(now)); }
            return 1;
        };
        hook = Win32.SetWindowsHookExW(13, proc, Win32.GetModuleHandleW(null), 0);
    }

    public void Dispose() { done = true; Win32.UnhookWindowsHookEx(hook); GC.KeepAlive(proc); }
}
