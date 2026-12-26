using Glide.Core;

namespace Glide.Tests;

public sealed class KeyCodesTests
{
    private const KeyModifier Ctrl = KeyModifier.Control, Shift = KeyModifier.Shift, Alt = KeyModifier.Alt, Win = KeyModifier.Win;

    [Test] public void CanonicalKeysAndAliases()
    {
        foreach (var (raw, key) in new[] { ("enter", "return"), ("Return", "return"), ("esc", "escape"), ("backspace", "backspace"),
            ("delete", "delete"), ("del", "delete"), ("pgdn", "pagedown"), ("plus", "="), ("F12", "f12"), ("win", "win") })
            Check.Equal<string?>(key, KeyCodes.CanonicalKey(raw), raw);
        Check.Null(KeyCodes.CanonicalKey("hyper"));
    }

    [Test] public void VirtualKeyCodesAndModifiers()
    {
        foreach (var (key, code) in new[] { ("a", 0x41), ("return", 0x0D), ("tab", 0x09), ("space", 0x20), ("escape", 0x1B),
            ("left", 0x25), ("f1", 0x70), ("f20", 0x83), ("backspace", 0x08), ("delete", 0x2E) })
            Check.Equal(code, (int)KeyCodes.Codes[key], key);
        Check.False(KeyCodes.Codes.ContainsKey("nope"));
        Check.Equal<KeyModifier?>(Ctrl, KeyCodes.ModifierNamed("Cmd"));
        Check.Equal<KeyModifier?>(Ctrl, KeyCodes.ModifierNamed("⌘"));
        Check.Equal<KeyModifier?>(Alt, KeyCodes.ModifierNamed("alt"));
        Check.Equal<KeyModifier?>(Ctrl, KeyCodes.ModifierNamed("ctl"));
        Check.Equal<KeyModifier?>(Win, KeyCodes.ModifierNamed("super"));
        Check.True(KeyCodes.ModifierNamed("a") is null);
    }

    [Test] public void ParseCombo()
    {
        void Is(string token, KeyCombo expected) => Check.Equal<KeyCombo?>(expected, KeyCodes.ParseCombo(token), token);
        Is("cmd+shift+t", new("t", Ctrl, Shift));
        Is("cmd+cmd+t", new("t", Ctrl));
        Is("tab*3", new([], "tab", 3));
        Is("down*500", new([], "down", 100));
        Is("cmd++", new("=", Ctrl, Shift));
        Is("+", new("=", Shift));
        Is("cmd+?", new("/", Ctrl, Shift));
        Is("*", new("8", Shift));
        Is("ctrl+alt+delete", new("delete", Ctrl, Alt));
        Is("Z", new("z", Shift));
        Is("ctrl+C", new("c", Ctrl));
        Is("shift+A", new("a", Shift));
        Is("win", new("win"));
        foreach (var bad in new[] { "", "shift", "cmd+bogus", "tab*0", "é" }) Check.Null(KeyCodes.ParseCombo(bad));
    }

    [Test] public void DisplayName()
    {
        Check.Equal("Ctrl+Shift+T", new KeyCombo("t", Ctrl, Shift).DisplayName);
        Check.Equal("Tab×3", new KeyCombo([], "tab", 3).DisplayName);
    }
}

public sealed class CanvasTests
{
    private static void Near(double a, double b) => Check.True(Math.Abs(a - b) <= 1e-9, $"{a} vs {b}");

    [Test] public void FittingScalesDownButNeverUpscales()
    {
        var canvas = Canvas.FittingWidth(new RectD(0, 0, 1440, 900), 1280);
        Check.Equal(new SizeD(1280, 800), canvas.Size);
        Near(1280.0 / 1440.0, canvas.Scale);
        var small = Canvas.FittingWidth(new RectD(0, 0, 1024, 768), 1568);
        Check.Equal(new SizeD(1024, 768), small.Size);
        Near(1, small.Scale);
        var degenerate = Canvas.FittingWidth(default, 1280);
        Check.Equal(new SizeD(1, 1), degenerate.Size);
        Near(1, degenerate.Scale);
    }

    [Test] public void RoundTripOnSecondaryDisplay()
    {
        var canvas = Canvas.FittingWidth(new RectD(1440, -300, 2560, 1440), 1280);
        Check.Equal(new SizeD(1280, 720), canvas.Size);
        var c = canvas.ToCanvas(new PointD(2000, 100));
        Near(280, c.X); Near(200, c.Y);
        var back = canvas.ToScreen(c);
        Near(2000, back.X); Near(100, back.Y);
        var cr = canvas.ToCanvas(new RectD(1540, -200, 200, 100));
        Check.Equal(new RectD(50, 50, 100, 50), cr);
        Check.Equal(new RectD(1540, -200, 200, 100), canvas.ToScreen(cr));
    }

    [Test] public void ContainsWithTolerance()
    {
        var canvas = new Canvas(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));
        Check.True(canvas.ContainsCanvasPoint(new PointD(0, 0)));
        Check.True(canvas.ContainsCanvasPoint(new PointD(1280.5, 800.5)));
        Check.False(canvas.ContainsCanvasPoint(new PointD(-5, 10)));
        Check.False(canvas.ContainsCanvasPoint(new PointD(10, 900)));
    }
}
