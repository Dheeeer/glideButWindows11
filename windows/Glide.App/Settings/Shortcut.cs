using Glide.Core;

namespace Glide.App.Settings;

/// A system-wide keyboard shortcut. Modifiers are Win32 MOD_ flags: Alt 1, Ctrl 2, Shift 4, Win 8.
public readonly record struct Shortcut(uint Modifiers, uint Vk)
{
    public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8;
    public static readonly Shortcut Default = new(Ctrl | Alt, 0x20);

    /// Tried in this order when Glide suggests shortcuts that are free.
    public static readonly IReadOnlyList<Shortcut> Suggestions =
    [
        new(Ctrl | Alt, 'G'), new(Ctrl | Shift, 0x20), new(Ctrl | Alt, 'A'), new(Ctrl | Alt | Shift, 0x20), new(Ctrl | Alt, 'Q'), new(Ctrl | Shift, 'G'),
        new(Ctrl | Alt, 0x78), new(Ctrl | Shift, 0x78), new(Ctrl | Alt | Shift, 'G'), new(Win | Alt, 'G'), new(0, 0x78),
    ];

    /// The same for the shortcut that starts voice.
    public static readonly IReadOnlyList<Shortcut> VoiceSuggestions =
    [
        new(Ctrl | Alt, 'V'), new(Ctrl | Alt, 'M'), new(Ctrl | Alt, 'T'), new(Ctrl | Alt | Shift, 'V'), new(Ctrl | Shift, 0x79), new(Ctrl | Alt, 0x79), new(Ctrl | Alt | Shift, 'M'), new(0, 0x79),
    ];

    /// For answering a question: Y for yes, N for no.
    public static readonly IReadOnlyList<Shortcut> ApproveSuggestions = [new(Ctrl | Alt, 'Y'), new(Ctrl | Shift, 0x77), new(0, 0x77), new(Ctrl | Alt | Shift, 'Y'), new(Ctrl | Alt, 0x77)];
    public static readonly IReadOnlyList<Shortcut> DeclineSuggestions = [new(Ctrl | Alt, 'N'), new(Ctrl | Shift, 0x76), new(0, 0x76), new(Ctrl | Alt | Shift, 'N'), new(Ctrl | Alt, 0x76)];

    private static string? KeyName(uint vk)
    {
        if (vk == 0x20) return "Space";
        string? n = KeyCodes.Codes.Where(c => c.Value == vk && c.Key is not ("keypadenter" or "win")).Select(c => c.Key).FirstOrDefault();
        if (n is null) return vk is >= 0x60 and <= 0x69 ? $"Num{vk - 0x60}" : null;
        return n switch { "return" => "Enter", "pageup" => "PageUp", "pagedown" => "PageDown", _ => char.ToUpperInvariant(n[0]) + n[1..] };
    }

    public string DisplayName => ((Modifiers & Ctrl) != 0 ? "Ctrl+" : "") + ((Modifiers & Alt) != 0 ? "Alt+" : "") + ((Modifiers & Shift) != 0 ? "Shift+" : "")
        + ((Modifiers & Win) != 0 ? "Win+" : "") + (KeyName(Vk) ?? $"Key{Vk}");
    public override string ToString() => DisplayName;

    /// Reads "Ctrl+Alt+G", and the fixed choices older versions saved ("CtrlAltSpace").
    public static Shortcut? Parse(string? text)
    {
        switch (text)
        {
            case null or "": return null;
            case "CtrlAltSpace": return Default;
            case "CtrlShiftSpace": return new(Ctrl | Shift, 0x20);
            case "AltSpace": return new(Alt, 0x20);
            case "WinShiftSpace": return new(Win | Shift, 0x20);
        }
        uint mods = 0;
        string rest = text;
        foreach (var (name, flag) in new[] { ("Ctrl+", Ctrl), ("Alt+", Alt), ("Shift+", Shift), ("Win+", Win) })
            if (rest.StartsWith(name, StringComparison.OrdinalIgnoreCase)) { mods |= flag; rest = rest[name.Length..]; }
        for (uint vk = 1; vk < 256; vk++)
            if (string.Equals(KeyName(vk) ?? $"Key{vk}", rest, StringComparison.OrdinalIgnoreCase)) return new(mods, vk);
        return null;
    }

    /// Why this can't be a system-wide shortcut, or null. A shortcut takes its keys away from every other app, so
    /// ones that people type or use everywhere are refused.
    public string? Problem()
    {
        bool function = Vk is >= 0x70 and <= 0x87, character = Vk is >= '0' and <= '9' or >= 'A' and <= 'Z';
        if (Vk == 0x1B) return "Esc is already how you stop a task. Pick another key.";
        if (Modifiers is 0 or Shift && !function) return "Add Ctrl, Alt or the Windows key, or use a function key such as F9.";
        if (this == new Shortcut(0, 0x7B)) return "Windows keeps F12 for itself. Pick another key.";
        if (Modifiers == Ctrl && (character || Vk is 0x0D or 0x08 or 0x2E or 0x09 or >= 0x21 and <= 0x28)) return $"{DisplayName} would stop working in all your other apps. Add Alt or Shift to it.";
        if (Modifiers == Alt && Vk is 0x09 or 0x73 || Modifiers == Win && Vk is 'L' or 'D' or 'E' or 'V') return $"Windows needs {DisplayName}. Pick another one.";
        return null;
    }
}
