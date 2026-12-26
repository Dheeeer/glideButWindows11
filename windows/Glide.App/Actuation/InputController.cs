using System.Runtime.InteropServices;
using Glide.App.Native;
using Glide.Core;
using static Glide.App.Native.Win32;

namespace Glide.App.Actuation;

/// Mouse and keyboard events through SendInput. Every event carries Tag, so Glide's own hooks can tell its input from yours.
internal sealed class InputController
{
    public const uint Tag = 0x474C4944; // "GLID"
    private const uint MOVE = 1, ABSOLUTE = 0x8000, VIRTUALDESK = 0x4000, WHEEL = 0x800, HWHEEL = 0x1000;
    private const uint EXTENDED = 1, KEYUP = 2, UNICODE = 4;

    private static void Send(params INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != inputs.Length)
            Log.Info("input", $"SendInput was blocked (error {Marshal.GetLastWin32Error()})");
    }

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0, int data = 0)
        => new() { Type = 0, U = new() { Mouse = new() { Dx = dx, Dy = dy, MouseData = unchecked((uint)data), Flags = flags, ExtraInfo = Tag } } };
    private static INPUT Key(ushort vk, ushort scan, uint flags)
        => new() { Type = 1, U = new() { Key = new() { Vk = vk, Scan = scan, Flags = flags, ExtraInfo = Tag } } };

    /// A harmless event that makes Glide the process with the latest input (see WindowTools.Activate).
    public static void Nudge() => Send(Mouse(MOVE));

    private static INPUT MoveTo(PointD p)
    {
        // Normalized to 0…65535 over the virtual desktop; the half pixel lands in the middle of the target pixel.
        double x = GetSystemMetrics(76), y = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);
        return Mouse(MOVE | ABSOLUTE | VIRTUALDESK, (int)((Math.Floor(p.X) - x + 0.5) * 65536 / w), (int)((Math.Floor(p.Y) - y + 0.5) * 65536 / h));
    }

    public async Task Glide(PointD to, double seconds, CancellationToken ct)
    {
        var from = WindowTools.Cursor;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (seconds > 0)
        {
            ct.ThrowIfCancellationRequested();
            double t = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds / seconds;
            if (t >= 1) break;
            double e = 1 - Math.Pow(1 - t, 3);
            Send(MoveTo(new(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e)));
            await Task.Delay(7, ct);
        }
        ct.ThrowIfCancellationRequested();
        Send(MoveTo(to));
    }

    private static (uint Down, uint Up) Flags(MouseButton b) => b switch { MouseButton.Right => (8, 0x10), MouseButton.Middle => (0x20, 0x40), _ => (2u, 4u) };

    public async Task Click(PointD at, MouseButton button, int count, IReadOnlyList<KeyModifier> modifiers, CancellationToken ct)
    {
        // With swapped mouse buttons Windows swaps injected ones too.
        if (GetSystemMetrics(23) != 0) button = button switch { MouseButton.Left => MouseButton.Right, MouseButton.Right => MouseButton.Left, _ => button };
        var (down, up) = Flags(button);
        ct.ThrowIfCancellationRequested();
        Send([MoveTo(at), .. modifiers.Select(m => Modifier(m, true))]);
        try
        {
            for (int i = 0; i < Math.Clamp(count, 1, 3); i++)
            {
                if (i > 0) await Task.Delay(30, CancellationToken.None);
                Send(Mouse(down));
                await Task.Delay(12, CancellationToken.None); // Some apps miss a press and release in the same instant.
                Send(Mouse(up));
            }
        }
        finally { Send([.. modifiers.Reverse().Select(m => Modifier(m, false))]); }
    }

    public async Task Drag(PointD to, double seconds, CancellationToken ct)
    {
        Send(Mouse(2));
        try
        {
            await Task.Delay(60, ct); // Drags start only after the press has registered.
            await Glide(to, seconds, ct);
            await Task.Delay(80, ct); // Drop targets highlight a moment after the pointer arrives.
        }
        finally { Send(Mouse(4)); }
    }

    public async Task Scroll(int dx, int dy, CancellationToken ct)
    {
        // One wheel notch scrolls about three lines.
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) / 3.0));
        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (dy != 0) Send(Mouse(WHEEL, data: -120 * Math.Sign(dy)));
            if (dx != 0) Send(Mouse(HWHEEL, data: 120 * Math.Sign(dx)));
            await Task.Delay(8, ct);
        }
    }

    // ---- Keyboard

    private static nint Layout => GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), out _));
    private static readonly HashSet<ushort> ExtendedKeys = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2C, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB3];

    private static INPUT Vk(ushort vk, bool down, bool extended = false)
        => Key(vk, (ushort)MapVirtualKeyExW(vk, 0, Layout), (down ? 0 : KEYUP) | (extended || ExtendedKeys.Contains(vk) ? EXTENDED : 0));

    private static INPUT Modifier(KeyModifier m, bool down) => Vk(m switch { KeyModifier.Control => 0x11, KeyModifier.Shift => 0x10, KeyModifier.Alt => 0x12, _ => 0x5B }, down);

    /// Releases of the keys that are down now.
    private static readonly List<INPUT> held = [];

    /// Lets go of every key `Hold` has down. Also called when the app closes: a key left down would stay down in Windows.
    public static void ReleaseHeld()
    {
        if (held.Count == 0) return;
        Send([.. Enumerable.Reverse(held)]);
        held.Clear();
    }

    /// Holds all keys at once. `stop` is asked all the time; its reason ends the hold early and is returned.
    public async Task<string?> Hold(IReadOnlyList<KeyCombo> combos, int milliseconds, Func<string?> stop, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var mods = combos[0].Modifiers;
        var keys = combos.Where(c => c.Key.Length > 0).Select(c => (Vk: c.Key.Length == 1 && VkKeyScanExW(c.Key[0], Layout) is var s and not -1 ? (ushort)(s & 0xFF) : KeyCodes.Codes[c.Key], Pad: c.Key == "keypadenter")).ToList();
        // A held key repeats, as on a real keyboard, but never one that could press a button or run a shortcut again and again.
        bool repeats = keys.Count > 0 && !LiveKeyCheck.IsGuarded(combos[^1]) && mods.All(m => m == KeyModifier.Shift) && combos[^1].Key != "delete";
        try
        {
            foreach (var m in mods) { held.Add(Modifier(m, false)); Send(Modifier(m, true)); }
            foreach (var k in keys) { held.Add(Vk(k.Vk, false, k.Pad)); Send(Vk(k.Vk, true, k.Pad)); }
            long start = Environment.TickCount64;
            while (Environment.TickCount64 - start is var elapsed && elapsed < milliseconds)
            {
                if (stop() is { } reason) return reason;
                if (repeats && elapsed > 500) Send(Vk(keys[^1].Vk, true, keys[^1].Pad));
                await Task.Delay((int)Math.Clamp(milliseconds - elapsed, 1, 30), ct);
            }
            return null;
        }
        finally { ReleaseHeld(); }
    }

    public async Task Press(IReadOnlyList<KeyCombo> combos, CancellationToken ct)
    {
        foreach (var c in combos)
        for (int i = 0; i < c.RepeatCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            ushort vk = KeyCodes.Codes[c.Key];
            var mods = c.Modifiers.ToList();
            // Letters and punctuation sit elsewhere on other keyboard layouts.
            if (c.Key.Length == 1 && VkKeyScanExW(c.Key[0], Layout) is var s and not -1)
            {
                vk = (ushort)(s & 0xFF);
                if ((s >> 8 & 1) != 0 && !mods.Contains(KeyModifier.Shift)) mods.Add(KeyModifier.Shift);
            }
            bool keypad = c.Key == "keypadenter";
            Send([.. mods.Select(m => Modifier(m, true)), Vk(vk, true, keypad)]);
            await Task.Delay(8, CancellationToken.None);
            Send([Vk(vk, false, keypad), .. Enumerable.Reverse(mods).Select(m => Modifier(m, false))]);
            await Task.Delay(8, CancellationToken.None);
        }
    }

    /// Types text as Unicode characters, so it works on every keyboard layout. `\n` presses Enter and `\t` presses Tab.
    public async Task Type(string text, CancellationToken ct)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var batch = new List<INPUT>();
        int chars = 0;
        foreach (char c in text)
        {
            if (c is '\n' or '\t')
            {
                await Flush();
                await Press([new KeyCombo(c == '\n' ? "return" : "tab")], ct);
                continue;
            }
            batch.Add(Key(0, c, UNICODE));
            batch.Add(Key(0, c, UNICODE | KEYUP));
            if (++chars >= 24 && !char.IsHighSurrogate(c)) await Flush();
        }
        await Flush();

        async Task Flush()
        {
            if (batch.Count == 0) return;
            ct.ThrowIfCancellationRequested();
            Send([.. batch]);
            batch.Clear();
            chars = 0;
            await Task.Delay(6, CancellationToken.None);
        }
    }

    /// Keys a person may still be holding (from the shortcut that opened Glide) would change what ours mean.
    public static async Task WaitForModifiersUp(CancellationToken ct)
    {
        for (int i = 0; i < 50 && new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(k => (GetAsyncKeyState(k) & 0x8000) != 0); i++) await Task.Delay(20, ct);
    }
}
