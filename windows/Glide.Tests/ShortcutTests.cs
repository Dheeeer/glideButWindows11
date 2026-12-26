using Glide.App.Settings;

namespace Glide.Tests;

public sealed class ShortcutTests
{
    private const uint C = Shortcut.Ctrl, A = Shortcut.Alt, S = Shortcut.Shift, W = Shortcut.Win;

    [Test] public void NamesRoundTrip()
    {
        for (uint mods = 0; mods < 16; mods++)
        for (uint vk = 1; vk < 256; vk++)
        {
            var s = new Shortcut(mods, vk);
            Check.Equal<Shortcut?>(s, Shortcut.Parse(s.DisplayName), s.DisplayName);
        }
        Check.Equal("Ctrl+Alt+G", new Shortcut(C | A, 'G').DisplayName);
        Check.Equal("F9", new Shortcut(0, 0x78).DisplayName);
        Check.Equal("Ctrl+Shift+Space", new Shortcut(C | S, 0x20).DisplayName);
    }

    [Test] public void ReadsOlderSettings()
    {
        Check.Equal<Shortcut?>(Shortcut.Default, Shortcut.Parse("CtrlAltSpace"));
        Check.Equal<Shortcut?>(new Shortcut(W | S, 0x20), Shortcut.Parse("WinShiftSpace"));
        Check.True(Shortcut.Parse("nonsense") is null);
        Check.True(Shortcut.Parse("") is null);
    }

    [Test] public void RefusesKeysOtherAppsNeed()
    {
        foreach (var bad in new Shortcut[] { new(0, 'G'), new(S, 'G'), new(0, 0x20), new(C, 'C'), new(C, 'V'), new(A, 0x73), new(A, 0x09), new(W, 'L'), new(0, 0x7B), new(C | A, 0x1B), new(C, 0x0D) })
            Check.True(bad.Problem() is not null, bad.DisplayName);
        foreach (var good in new Shortcut[] { new(C | A, 'G'), new(0, 0x78), new(C, 0x20), new(C | S, 'C'), new(A, 'G'), new(W | A, 'G'), new(S, 0x78), Shortcut.Default })
            Check.True(good.Problem() is null, $"{good.DisplayName}: {good.Problem()}");
        Check.True(Shortcut.Suggestions.Concat(Shortcut.VoiceSuggestions).All(s => s.Problem() is null));
        Check.False(Shortcut.Suggestions.Intersect(Shortcut.VoiceSuggestions).Any());
    }
}
