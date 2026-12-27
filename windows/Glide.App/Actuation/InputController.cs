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

    private static (uint Down, uint Up) Flags(MouseButton b)
    {
        // With swapped mouse buttons Windows swaps injected ones too.
        if (GetSystemMetrics(23) != 0) b = b switch { MouseButton.Left => MouseButton.Right, MouseButton.Right => MouseButton.Left, _ => b };
        return b switch { MouseButton.Right => (8, 0x10), MouseButton.Middle => (0x20, 0x40), _ => (2u, 4u) };
    }

    public async Task Click(PointD at, MouseButton button, int count, IReadOnlyList<KeyModifier> modifiers, CancellationToken ct)
    {
        LetGo([GlideAction.Hold.NameOf(button)]);
        var (down, up) = Flags(button);
        modifiers = [.. modifiers.Where(m => !IsKept(m))];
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

    /// Presses at the first point, moves through the others and lets go at the last. Apps start a drag only after a
    /// small, visible movement, and accept a drop only after the pointer has rested on the target.
    public async Task Drag(IReadOnlyList<PointD> path, MouseButton button, double seconds, bool slow, CancellationToken ct)
    {
        LetGo([GlideAction.Hold.NameOf(button)]);
        var (down, up) = Flags(button);
        ct.ThrowIfCancellationRequested();
        Send(MoveTo(path[0]));
        Send(Mouse(down));
        bool done = false;
        try
        {
            await Task.Delay(slow ? 400 : 120, ct);
            double total = 0;
            for (int i = 1; i < path.Count; i++) total += Distance(path[i - 1], path[i]);
            if (path.Count == 2 && total > 24)
                for (int i = 1; i <= 4; i++)
                {
                    Send(MoveTo(Along(path[0], path[1], i * 3 / total)));
                    await Task.Delay(slow ? 40 : 15, ct);
                }
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            double from = path.Count == 2 && total > 24 ? 12 : 0;
            while (total > 0)
            {
                double t = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds / seconds;
                if (t >= 1) break;
                // Gently off and gently in; along a drawn path at an even speed, so its corners stay sharp.
                double e = path.Count == 2 ? t * t * (3 - 2 * t) : t;
                double way = from + (total - from) * e;
                int leg = 1;
                while (leg < path.Count - 1 && way > Distance(path[leg - 1], path[leg])) way -= Distance(path[leg - 1], path[leg++]);
                double length = Distance(path[leg - 1], path[leg]);
                Send(MoveTo(length <= 0 ? path[leg] : Along(path[leg - 1], path[leg], Math.Min(1, way / length))));
                await Task.Delay(8, ct);
            }
            var end = path[^1];
            Send(MoveTo(end));
            await Task.Delay(slow ? 350 : 90, ct);
            if (path.Count == 2)
            {
                // Some drop targets only wake up when the pointer moves over them.
                Send(MoveTo(new(end.X + 2, end.Y)));
                await Task.Delay(30, ct);
                Send(MoveTo(end));
            }
            await Task.Delay(slow ? 350 : 90, ct);
            done = true;
        }
        finally
        {
            // Stopped halfway: Esc takes the drag back, so nothing is dropped where it happens to be.
            if (!done) Send(Vk(0x1B, true), Vk(0x1B, false));
            Send(Mouse(up));
        }
    }

    private static double Distance(PointD a, PointD b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static PointD Along(PointD a, PointD b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    /// Relative movement in many small pushes, which is what games that capture the pointer read.
    public async Task Turn(int dx, int dy, CancellationToken ct)
    {
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) / 15.0)), x = 0, y = 0;
        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            int nx = (int)((long)dx * i / steps), ny = (int)((long)dy * i / steps);
            Send(Mouse(MOVE, nx - x, ny - y));
            (x, y) = (nx, ny);
            await Task.Delay(8, ct);
        }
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

    private sealed record Down(string Name, INPUT Up);
    /// Down for one timed hold, and kept down over several steps.
    private static readonly List<Down> held = [], kept = [];

    /// What is kept down, by name ("shift", "w", "mouse").
    public static IReadOnlyList<string> Kept => [.. kept.Select(d => d.Name)];
    private static bool IsKept(KeyModifier m) => kept.Any(d => d.Name == GlideAction.Hold.NameOf(m));

    private static void Release(List<Down> from, Func<Down, bool> which)
    {
        var up = from.Where(which).Reverse().ToList();
        if (up.Count == 0) return;
        Send([.. up.Select(d => d.Up)]);
        from.RemoveAll(d => up.Contains(d));
    }

    /// Lets go of everything that is down. Also called when the app closes: a key left down would stay down in Windows.
    public static void ReleaseHeld() { Release(held, _ => true); LetGo([]); }

    /// Lets go of what is kept down under these names; none = everything.
    public static void LetGo(IReadOnlyList<string> names) => Release(kept, d => names.Count == 0 || names.Contains(d.Name));

    private static ushort Code(string key) => key.Length == 1 && VkKeyScanExW(key[0], Layout) is var s and not -1 ? (ushort)(s & 0xFF) : KeyCodes.Codes[key];

    /// Presses what the action holds, except what is kept down already.
    private static void PressAll(GlideAction.Hold action, List<Down> into)
    {
        void One(string name, INPUT down, INPUT up)
        {
            if (kept.Any(d => d.Name == name) || into.Any(d => d.Name == name)) return;
            into.Add(new(name, up));
            Send(down);
        }
        if (action.Combos.Count > 0) foreach (var m in action.Combos[0].Modifiers) One(GlideAction.Hold.NameOf(m), Modifier(m, true), Modifier(m, false));
        foreach (string k in action.Combos.Select(c => c.Key).Where(k => k.Length > 0)) One(k, Vk(Code(k), true, k == "keypadenter"), Vk(Code(k), false, k == "keypadenter"));
        if (action.Button is { } b) One(GlideAction.Hold.NameOf(b), Mouse(Flags(b).Down), Mouse(Flags(b).Up));
    }

    /// Presses and leaves down, until LetGo.
    public static void Keep(GlideAction.Hold action) => PressAll(action, kept);

    /// Holds everything at once. `stop` is asked all the time; its reason ends the hold early and is returned.
    public async Task<string?> Hold(GlideAction.Hold action, Func<string?> stop, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var last = action.Combos.LastOrDefault(c => c.Key.Length > 0);
        // A held key repeats, as on a real keyboard, but never one that could press a button or run a shortcut again and again.
        bool repeats = last is not null && !LiveKeyCheck.IsGuarded(last) && last.Modifiers.All(m => m == KeyModifier.Shift) && last.Key != "delete" && !Kept.Any(k => k is "ctrl" or "alt");
        try
        {
            PressAll(action, held);
            long start = Environment.TickCount64;
            while (Environment.TickCount64 - start is var elapsed && elapsed < action.Milliseconds)
            {
                if (stop() is { } reason) return reason;
                if (repeats && elapsed > 500) Send(Vk(Code(last!.Key), true, last.Key == "keypadenter"));
                await Task.Delay((int)Math.Clamp(action.Milliseconds - elapsed, 1, 30), ct);
            }
            return null;
        }
        finally { Release(held, _ => true); }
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
            mods.RemoveAll(IsKept);
            LetGo([c.Key]);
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
        var keys = new List<int> { 0x5B, 0x5C };
        foreach (var (m, vk) in new[] { (KeyModifier.Shift, 0x10), (KeyModifier.Control, 0x11), (KeyModifier.Alt, 0x12) }) if (!IsKept(m)) keys.Add(vk);
        for (int i = 0; i < 50 && keys.Any(k => (GetAsyncKeyState(k) & 0x8000) != 0); i++) await Task.Delay(20, ct);
    }
}
