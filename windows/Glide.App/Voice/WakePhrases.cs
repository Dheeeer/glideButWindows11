using System.Text;
using System.Text.RegularExpressions;

namespace Glide.App.Voice;

/// Finds a wake phrase in what the speech model wrote down. Made-up names come out spelled in many ways ("Hey, Wilde",
/// "Hey Glide"), so words are compared by how they sound and may differ a little.
public static class WakePhrases
{
    public static readonly IReadOnlyList<string> Defaults = ["Hey Wlide", "Okay Wlide"];
    public const int Max = 10, MaxLength = 40;

    /// What to tell the speech model to expect: only the unusual words. Given whole phrases it starts to hear them in
    /// "Hey wait", or leaves them out as already said.
    public static string Hint(IEnumerable<string> phrases)
        => string.Join(", ", phrases.SelectMany(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(w => w.Trim(',', '.', '!', '?'))
            .Where(w => w.Length > 0 && w.ToLowerInvariant() is not ("hey" or "hi" or "hello" or "ok" or "okay" or "yo")).Distinct(StringComparer.OrdinalIgnoreCase));

    /// What was said after the phrase ("" when nothing was), or null when no phrase was said. Words before it are dropped.
    public static string? CommandAfter(string text, IEnumerable<string> phrases)
    {
        var words = Regex.Matches(text, @"[\p{L}\p{M}\p{N}]+(?:['’][\p{L}]+)*").ToList();
        // "Okay, well I'd say" isn't a name heard as two words, so short forms never join (a space can't match).
        var sounds = words.Select(w => (w.Value.Contains('\'') || w.Value.Contains('’') ? " " : "") + Sound(w.Value)).ToList();
        int? end = null;
        foreach (string phrase in phrases)
        {
            var wanted = Regex.Matches(phrase, @"[\p{L}\p{M}\p{N}]+(?:['’][\p{L}]+)*").Select(w => Sound(w.Value)).ToList();
            if (wanted.Count == 0) continue;
            for (int start = 0; start < words.Count; start++)
                if (Match(sounds, start, wanted, 0) is { } after && (end is null || after < end)) { end = after; break; }
        }
        if (end is not { } e) return null;
        return e >= words.Count ? "" : text[words[e].Index..].Trim();
    }

    /// The word after the phrase when it is spoken from `at` on. One word of the phrase may have been heard as two.
    private static int? Match(List<string> said, int at, List<string> wanted, int next)
    {
        if (next == wanted.Count) return at;
        if (at < said.Count && Alike(said[at].TrimStart(), wanted[next]) && Match(said, at + 1, wanted, next + 1) is { } one) return one;
        return at + 1 < said.Count && wanted[next].Length > 3 && !(said[at] + said[at + 1]).Contains(' ') && Alike(said[at] + said[at + 1], wanted[next]) ? Match(said, at + 2, wanted, next + 1) : null;
    }

    private static bool Alike(string said, string wanted)
        => said == wanted || Distance(said, wanted) <= (wanted.Length <= 3 ? 0 : wanted.Length <= 7 ? 1 : 2);

    /// Roughly how a word sounds: "Wlide", "wlyde" and "wlied" all become "wlit".
    internal static string Sound(string word)
    {
        string w = word.ToLowerInvariant().Replace("'", "").Replace("’", "");
        // Everyday words the speech model gets right: they only match themselves.
        if (w is "white" or "wild" or "light" or "while" or "with" or "wait" or "what" or "well" or "will") return "=" + w + "=";
        w = w switch { "hay" or "heya" or "hei" or "hej" => "hey", "ok" or "okey" or "okej" => "okay", _ => w };
        w = Regex.Replace(w, "ied$", "ide");
        w = w.Replace("igh", "i").Replace("wh", "w").Replace("ph", "f").Replace("ck", "k").Replace('y', 'i').Replace('c', 'k').Replace('d', 't').Replace('z', 's');
        var s = new StringBuilder();
        foreach (char c in w) if (s.Length == 0 || s[^1] != c) s.Append(c);
        if (s.Length > 3 && s[^1] == 'e') s.Length--;
        return s.ToString();
    }

    private static bool Vowel(char c) => "aeiou".Contains(c);

    /// Edits between two words. Neighbours swapping places count once; a vowel for a consonant counts twice.
    internal static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
            {
                int change = a[i - 1] == b[j - 1] ? 0 : Vowel(a[i - 1]) == Vowel(b[j - 1]) ? 1 : 2;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j], d[i, j - 1]) + 1, d[i - 1, j - 1] + change);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }
}
