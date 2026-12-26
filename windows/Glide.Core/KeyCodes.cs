namespace Glide.Core;

/// Key names → Windows virtual-key codes, and parsing of combos like `ctrl+shift+t`. Characters are translated
/// through the active keyboard layout by the actuation layer; the codes here are the US-layout fallback.
public static class KeyCodes
{
    public static readonly IReadOnlyDictionary<string, ushort> Codes = Build();

    private static Dictionary<string, ushort> Build()
    {
        var m = new Dictionary<string, ushort>
        {
            ["="] = 0xBB, ["-"] = 0xBD, ["["] = 0xDB, ["]"] = 0xDD, ["'"] = 0xDE, [";"] = 0xBA, ["\\"] = 0xDC,
            [","] = 0xBC, ["."] = 0xBE, ["/"] = 0xBF, ["`"] = 0xC0,
            ["return"] = 0x0D, ["keypadenter"] = 0x0D, ["tab"] = 0x09, ["space"] = 0x20, ["backspace"] = 0x08,
            ["delete"] = 0x2E, ["escape"] = 0x1B, ["capslock"] = 0x14, ["insert"] = 0x2D,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
            ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["mute"] = 0xAD, ["playpause"] = 0xB3,
            ["nexttrack"] = 0xB0, ["prevtrack"] = 0xB1, ["printscreen"] = 0x2C, ["menu"] = 0x5D, ["win"] = 0x5B,
        };
        for (char c = 'a'; c <= 'z'; c++) m[c.ToString()] = (ushort)(c - 'a' + 'A');
        for (char c = '0'; c <= '9'; c++) m[c.ToString()] = c;
        for (int i = 1; i <= 24; i++) m[$"f{i}"] = (ushort)(0x70 + i - 1);
        return m;
    }

    public static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>
    {
        ["enter"] = "return", ["ret"] = "return", ["newline"] = "return", ["⏎"] = "return", ["↩"] = "return",
        ["esc"] = "escape", ["⎋"] = "escape", ["bksp"] = "backspace", ["⌫"] = "backspace",
        ["del"] = "delete", ["forwarddelete"] = "delete", ["fwddelete"] = "delete", ["forward_delete"] = "delete", ["⌦"] = "delete",
        ["spacebar"] = "space", ["␣"] = "space", ["ins"] = "insert",
        ["arrowup"] = "up", ["uparrow"] = "up", ["↑"] = "up", ["arrowdown"] = "down", ["downarrow"] = "down", ["↓"] = "down",
        ["arrowleft"] = "left", ["leftarrow"] = "left", ["←"] = "left", ["arrowright"] = "right", ["rightarrow"] = "right", ["→"] = "right",
        ["pgup"] = "pageup", ["page_up"] = "pageup", ["pgdn"] = "pagedown", ["pgdown"] = "pagedown", ["page_down"] = "pagedown",
        ["equal"] = "=", ["equals"] = "=", ["plus"] = "=", ["minus"] = "-", ["dash"] = "-", ["hyphen"] = "-",
        ["comma"] = ",", ["period"] = ".", ["dot"] = ".", ["slash"] = "/", ["backslash"] = "\\",
        ["semicolon"] = ";", ["quote"] = "'", ["apostrophe"] = "'", ["grave"] = "`", ["backtick"] = "`",
        ["leftbracket"] = "[", ["rightbracket"] = "]", ["bracketleft"] = "[", ["bracketright"] = "]",
        ["caps"] = "capslock", ["prtsc"] = "printscreen", ["prtscn"] = "printscreen", ["apps"] = "menu", ["contextmenu"] = "menu",
        ["windows"] = "win", ["super"] = "win", ["start"] = "win",
    };

    /// Shifted characters → base key. Lets the model write `key ctrl+?`.
    public static readonly IReadOnlyDictionary<string, string> Shifted = new Dictionary<string, string>
    {
        ["!"] = "1", ["@"] = "2", ["#"] = "3", ["$"] = "4", ["%"] = "5", ["^"] = "6", ["&"] = "7", ["("] = "9", [")"] = "0",
        ["_"] = "-", ["+"] = "=", ["{"] = "[", ["}"] = "]", ["|"] = "\\", [":"] = ";", ["\""] = "'", ["<"] = ",", [">"] = ".",
        ["?"] = "/", ["~"] = "`", ["*"] = "8",
    };

    /// Models slip into Mac habits, so `cmd` means Ctrl here and `option` means Alt. `win`/`super`/`meta` is the Windows key.
    public static KeyModifier? ModifierNamed(string raw) => raw.ToLowerInvariant() switch
    {
        "ctrl" or "control" or "ctl" or "⌃" or "cmd" or "command" or "⌘" => KeyModifier.Control,
        "shift" or "⇧" => KeyModifier.Shift,
        "alt" or "opt" or "option" or "⌥" => KeyModifier.Alt,
        "win" or "windows" or "super" or "meta" => KeyModifier.Win,
        _ => null,
    };

    public static string? CanonicalKey(string raw)
    {
        string lower = raw.ToLowerInvariant();
        if (Codes.ContainsKey(lower)) return lower;
        return Aliases.TryGetValue(lower, out var a) && Codes.ContainsKey(a) ? a : null;
    }

    /// Parses one combo token like `ctrl+shift+t`, `tab*3`, `ctrl++`, `win`. Null if it isn't one.
    public static KeyCombo? ParseCombo(string token)
    {
        string text = token.Trim();
        if (text.Length == 0) return null;
        int repeat = 1;
        int star = text.LastIndexOf('*');
        if (star > 0 && int.TryParse(text[(star + 1)..], System.Globalization.NumberStyles.None, null, out int n) && n > 0)
        {
            repeat = Math.Min(n, 100);
            text = text[..star];
        }
        List<string> parts;
        if (text == "+") parts = ["+"];
        else if (text.EndsWith("++")) parts = [.. text[..^2].Split('+', StringSplitOptions.RemoveEmptyEntries), "+"];
        else parts = [.. text.Split('+', StringSplitOptions.RemoveEmptyEntries)];
        if (parts.Count == 0) return null;
        string keyRaw = parts[^1];
        parts.RemoveAt(parts.Count - 1);
        var mods = new List<KeyModifier>();
        foreach (var p in parts)
        {
            if (ModifierNamed(p) is not { } m) return null;
            if (!mods.Contains(m)) mods.Add(m);
        }
        // A lone uppercase letter means shift + letter; with other modifiers the case is ignored.
        if (mods.Count == 0 && keyRaw.Length == 1 && char.IsUpper(keyRaw[0]) && CanonicalKey(keyRaw) is { } letter)
            return new KeyCombo([KeyModifier.Shift], letter, repeat);
        if (CanonicalKey(keyRaw) is { } key) return new KeyCombo(mods, key, repeat);
        if (Shifted.TryGetValue(keyRaw, out var b))
        {
            if (!mods.Contains(KeyModifier.Shift)) mods.Add(KeyModifier.Shift);
            return new KeyCombo(mods, b, repeat);
        }
        return null;
    }
}
