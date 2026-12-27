using System.Text.RegularExpressions;

namespace Glide.App.Voice;

/// Names of apps and other words the speech model can't know. It gets them as a hint; what it still spells wrong is
/// corrected after a word like "open", where a name is expected ("open this cord" means Discord).
public static class SpokenNames
{
    public const int Max = 50, MaxLength = 40;
    /// The speech model reads about 220 pieces of a hint; more would push out the start.
    private const int HintLength = 420;

    /// For the speech model: the user's words first, then running apps, then installed ones.
    public static string Hint(IEnumerable<string> names)
    {
        var picked = new List<string>();
        int length = 0;
        foreach (string n in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (n.Length is < 2 or > 28 || length + n.Length + 2 > HintLength) continue;
            picked.Add(n);
            length += n.Length + 2;
        }
        return string.Join(", ", picked);
    }

    /// Start menu entries that nobody asks for by name.
    public static bool IsUseful(string appName) =>
        !Regex.IsMatch(appName, @"(?i)\b(uninstall|readme|read me|help|documentation|docs|website|web site|license|release notes|manual|support|tools command prompt|on the web|sources?|\(x86\)|odbc|iscsi)\b|https?:");

    private static readonly Regex Lead = new(@"\b(?:open(?: up)?|launch|start(?: up)?|run|close|quit|exit|kill|minimi[sz]e|maximi[sz]e|restart|play|switch(?: over)? to|go to|bring up|focus(?: on)?)\s+(?:my |the )?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// The text with a misheard name after "open", "close" and the like replaced by the real one.
    public static string Fix(string text, IReadOnlyList<string> names)
    {
        if (names.Count == 0) return text;
        var known = new List<(string Name, string Sound)>();
        foreach (string n in names)
        {
            known.Add((n, SoundOf(n)));
            // "Google Chrome" is also just "Chrome".
            if (Regex.Match(n, @"^(?:Google|Microsoft|Adobe|Mozilla)\s+(\S.*)$") is { Success: true } m) known.Add((m.Groups[1].Value, SoundOf(m.Groups[1].Value)));
        }
        var from = 0;
        while (Lead.Match(text, from) is { Success: true } lead)
        {
            from = lead.Index + lead.Length;
            var words = Regex.Matches(text[from..], @"\G[\s-]*([\p{L}\p{M}\p{N}'’+#]+)").Take(4).ToList();
            if (words.Count == 0) continue;
            (int Distance, int Words, string Name)? best = null;
            for (int n = words.Count; n >= 1; n--)
            {
                string said = SoundOf(string.Concat(words.Take(n).Select(w => w.Groups[1].Value)));
                foreach (var (name, sound) in known)
                {
                    int allowed = sound.Length <= 5 ? 0 : sound.Length <= 8 ? 1 : 2;
                    if (Math.Abs(said.Length - sound.Length) > allowed) continue;
                    int d = WakePhrases.Distance(said, sound);
                    if (d <= allowed && (best is null || d < best.Value.Distance)) best = (d, n, name);
                }
            }
            if (best is not { } b) continue;
            var last = words[b.Words - 1].Groups[1];
            int start = from + words[0].Groups[1].Index, end = from + last.Index + last.Length;
            if (!text[start..end].Equals(b.Name, StringComparison.OrdinalIgnoreCase)) text = text[..start] + b.Name + text[end..];
            from = start + (text[start..].StartsWith(b.Name, StringComparison.OrdinalIgnoreCase) ? b.Name.Length : end - start);
        }
        return text;
    }

    private static string SoundOf(string name) => WakePhrases.Sound(string.Concat(Regex.Matches(name, @"[\p{L}\p{M}\p{N}]+").Select(m => m.Value))).Replace("x", "ks").Replace("kh", "k");
}
