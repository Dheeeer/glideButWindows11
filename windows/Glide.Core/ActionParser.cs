using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Glide.Core;

/// Result of parsing one line of the model's reply.
public abstract record ParseResult
{
    public sealed record ActionResult(GlideAction Action) : ParseResult;
    /// Not a command: natural language the model wrote anyway. Shown to the user as text.
    public sealed record Prose(string Text) : ParseResult;
    /// Looked like a command but could not be parsed. Reported back to the model.
    public sealed record Invalid(string Line, string Reason) : ParseResult;
}

/// Parses the Glide action language, one command per line. Deliberately lenient: models sometimes add list
/// markers, backticks, curly quotes or unquoted strings, and those still parse.
public static class ActionParser
{
    /// Why a `type` or `set` line whose quote never closes is not run. Typing the part before the line
    /// break and pressing a later `key enter` would send a half-written message.
    public const string UnterminatedQuoteReason = "unterminated quote: nothing was typed; close the quote and use \\n for line breaks";

    /// Words that start a sentence rather than an app name after a capitalized "Open".
    private static readonly HashSet<string> SentenceStarters = ["the", "a", "an", "it", "this", "that", "your", "my", "up", "into"];

    /// DeepSeek models sometimes wrap commands in their own tool-call markup ("DSML"). For such a line this
    /// returns the command inside `invoke name="…"`, or "" for the markup around it, which is skipped.
    /// Null for any other line. Recovered commands are parsed and risk-checked like any other line.
    private static string? ToolCallMarkup(string line)
    {
        if (!line.Contains("DSML", StringComparison.Ordinal) || !line.Contains('<')) return null;
        const string marker = "invoke name=\"";
        int start = line.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return "";
        string payload = line[(start + marker.Length)..];
        int close = payload.IndexOf("</", StringComparison.Ordinal);
        if (close >= 0) payload = payload[..close];
        payload = payload.Trim().TrimEnd('>', '/');
        // The attribute's own closing quote: drop it when it leaves the quotes unbalanced.
        if (payload.EndsWith('"') && payload.Count(c => c == '"') % 2 == 1) payload = payload[..^1];
        payload = payload.Trim();
        // Never recurse into more markup.
        return payload.Contains("DSML", StringComparison.Ordinal) ? "" : payload;
    }

    /// Parses one line. Returns null for blank lines, comments and code fences.
    public static ParseResult? Parse(string raw)
    {
        string line = raw.Trim();
        if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("//", StringComparison.Ordinal)
            || line == "#" || line.StartsWith("# ", StringComparison.Ordinal))
            return null;
        // "- click #3", "* click #3", "1. click #3", "2) click #3"
        line = Regex.Replace(line, @"^(?:[-*•]\s+|[0-9]{1,2}[.)]\s+)", "");
        // `click #3`
        if (line.Length >= 2 && line[0] == '`' && line[^1] == '`') line = line[1..^1].Trim();
        if (line.Length == 0) return null;
        if (ToolCallMarkup(line) is { } markup) return markup.Length == 0 ? null : Parse(markup);

        var tokens = Tokenize(line);
        if (tokens.Count == 0) return null;
        var first = tokens[0];
        string command = first.Text.ToLowerInvariant();
        // "click:", "done." and "Done!" are still commands.
        while (command.Length > 1 && ":.!".Contains(command[^1])) command = command[..^1];
        var c = new ArgCursor(line, tokens, 1);

        switch (command)
        {
            case "click" or "tap" or "leftclick" or "left-click" or "left_click":
                return ParseClick(c, line, 1, MouseButton.Left);
            case "doubleclick" or "double-click" or "double_click" or "dblclick":
                return ParseClick(c, line, 2, MouseButton.Left);
            case "tripleclick" or "triple-click" or "triple_click":
                return ParseClick(c, line, 3, MouseButton.Left);
            case "rightclick" or "right-click" or "right_click" or "contextclick":
                return ParseClick(c, line, 1, MouseButton.Right);
            case "middleclick" or "middle-click":
                return ParseClick(c, line, 1, MouseButton.Middle);

            case "move" or "hover" or "mouse" or "moveto" or "mouseto":
                return c.Target() is { } m ? Act(new GlideAction.Move(m)) : Bad(line, "move needs a target like #12 or 640,400");

            case "drag" or "dragto":
                const string twoTargets = "drag needs two targets: drag #3 #9";
                var stops = new List<Target>();
                MouseButton dragButton = MouseButton.Left;
                bool slow = false;
                while (!c.IsAtEnd)
                {
                    if (c.Target() is { } stop) { stops.Add(stop); continue; }
                    switch (CommandWord(c.Next()!))
                    {
                        case "slow" or "slowly" or "slower": slow = true; break;
                        case "right" or "rightmouse": dragButton = MouseButton.Right; break;
                        case "middle" or "middlemouse": dragButton = MouseButton.Middle; break;
                    }
                }
                return stops.Count < 2 ? Bad(line, twoTargets)
                    : Act(new GlideAction.Drag(stops[0], stops[^1]) { Via = stops.Count > 2 ? stops[1..^1] : [], Button = dragButton, Slow = slow });

            case "scroll" or "swipe":
                return ParseScroll(c);

            case "type" or "write" or "input" or "enter_text" or "typetext":
            {
                if (LooksLikeSentence(first, c, line)) return new ParseResult.Prose(line);
                var (text, unterminated) = c.RestAsStringChecked();
                if (string.IsNullOrEmpty(text)) return Bad(line, "type needs text: type \"hello\"");
                return unterminated ? Bad(line, UnterminatedQuoteReason) : Act(new GlideAction.TypeText(text));
            }

            case "set" or "fill" or "replace" or "settext":
            {
                if (c.Target() is not { } target) return Bad(line, "set needs a target and text: set #7 \"hello\"");
                c.Skip("to", "=");
                var (text, unterminated) = c.RestAsStringChecked();
                return unterminated ? Bad(line, UnterminatedQuoteReason) : Act(new GlideAction.SetText(target, text ?? ""));
            }

            case "key" or "keys" or "press" or "hotkey" or "shortcut" or "keypress" or "keystroke":
                return ParseKeys(c, line);
            case "hold" or "holdkey" or "hold_key":
                return ParseHold(c, line, char.IsUpper(first.Text[0]), false);
            case "down" or "keydown" or "key_down" or "mousedown" or "mouse_down" or "keep":
                if (command.StartsWith("mouse", StringComparison.Ordinal)) c = MouseFirst(c, line, tokens);
                return ParseHold(c, line, char.IsUpper(first.Text[0]) || command == "keep", true);
            case "up" or "keyup" or "key_up" or "mouseup" or "mouse_up" or "release" or "letgo":
                return ParseLetGo(command.StartsWith("mouse", StringComparison.Ordinal) ? MouseFirst(c, line, tokens) : c, line, char.IsUpper(first.Text[0]) || command == "release");
            case "turn" or "aim" or "lookaround":
                return ParseTurn(c, line, c.Peek()?.Text is not { Length: > 0 } way || !(way.ToLowerInvariant() is "left" or "right" or "up" or "down" || way[0] == '-' || char.IsDigit(way[0])));

            case "open" or "launch" or "goto" or "go" or "navigate" or "visit" or "activate":
            {
                c.Skip("to", "app");
                if (char.IsUpper(first.Text[0]) && c.Peek() is { Quoted: false } next
                    && SentenceStarters.Contains(next.Text.ToLowerInvariant()))
                    return new ParseResult.Prose(line); // "Open the settings app to change it."
                return c.RestAsString() is { Length: > 0 } what
                    ? Act(new GlideAction.Open(what)) : Bad(line, "open needs an app name or URL: open \"Notepad\"");
            }

            case "wait" or "sleep" or "pause" or "delay":
                return Act(new GlideAction.Wait(Math.Clamp(c.Duration() ?? 500, 0, 15_000)));

            case "look" or "observe" or "refresh" or "inspect":
            {
                string rest = (c.RestAsString() ?? "").ToLowerInvariant();
                return Act(new GlideAction.Look(rest.Contains("shot") || rest.Contains("image") || rest.Contains("screen")));
            }

            case "screenshot" or "snap" or "capture":
                return Act(new GlideAction.Look(true));

            // Only with quotes: an answer may start with the word "Why".
            case "why" when line.Contains('"') || line.Contains('“'):
                return c.RestAsString() is { Length: > 0 } reason ? Act(new GlideAction.Why(reason)) : null;

            case "say" or "tell" or "reply" or "answer" or "respond" or "speak":
                return c.RestAsString() is { Length: > 0 } said ? Act(new GlideAction.Say(said)) : null;

            case "circle" or "ring" or "mark":
                return ParseAnnotation(AnnotationKind.Circle, c, line);
            case "arrow" or "point" or "pointer" or "pointto" or "point-to" or "point_to" or "indicate":
                return ParseAnnotation(AnnotationKind.Arrow, c, line);
            case "box" or "rect" or "rectangle" or "outline" or "frame":
                return ParseAnnotation(AnnotationKind.Box, c, line);
            case "highlight" or "hl" or "emphasize":
                return ParseAnnotation(AnnotationKind.Highlight, c, line);
            case "note" or "label" or "caption" or "bubble" or "annotate" or "text":
                return ParseNote(c, line);
            case "draw" or "path" or "line" or "scribble" or "sketch" or "polyline":
                return ParseDraw(c, line);
            case "clear" or "erase" or "cleanup" or "clearall" or "clear-annotations" or "clear_annotations":
                return Act(new GlideAction.ClearAnnotations());

            case "confirm" or "ask" or "approve" or "askuser" or "ask_user":
                return Act(new GlideAction.Confirm(c.RestAsString() is { Length: > 0 } q ? q : "Continue?"));

            case "remember" or "memorize":
            {
                if (c.Peek() is { Quoted: false } w && w.Text.ToLowerInvariant().Trim('.', ',') is "windows" or "window")
                {
                    c.Next();
                    return Act(new GlideAction.Remember(c.RestAsString() ?? "", true));
                }
                if (c.Peek() is not { Quoted: true }) return char.IsUpper(first.Text[0]) ? new ParseResult.Prose(line) : Bad(line, "remember needs a note in quotes, or windows: remember \"Sam likes tea\", remember windows");
                var (text, unterminated) = c.RestAsStringChecked();
                return unterminated ? Bad(line, "unterminated quote: nothing was remembered; close the quote and use \\n for line breaks") : string.IsNullOrWhiteSpace(text) ? Bad(line, "remember needs a note in quotes") : Act(new GlideAction.Remember(text));
            }
            case "recall":
                return c.RestAsString() is { Length: > 0 } sought ? Act(new GlideAction.Recall(sought.Trim('[', ']', '#', ' '))) : Bad(line, "recall needs a number or a word: recall 3, recall \"jobs\"");
            case "reopen" or "forget":
            {
                string? rest = c.Peek()?.Text.Trim('[', ']', '#', '.', ',');
                if (rest?.ToLowerInvariant() is "memory" or "windows") { c.Next(); rest = c.Peek()?.Text.Trim('[', ']', '#', '.', ','); }
                if (int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return Act(command == "forget" ? new GlideAction.Forget(number) : new GlideAction.Reopen(number));
                return char.IsUpper(first.Text[0]) ? new ParseResult.Prose(line) : Bad(line, $"{command} needs the number of a memory: {command} 3");
            }

            case "done" or "finish" or "finished" or "complete" or "completed" or "end" or "stop" or "exit":
                return Act(new GlideAction.Done());

            default:
                // Natural language slipped in ("Sure! Opening Edge."). Show it rather than fail.
                if (first.Text.Length > 0 && char.IsLetter(first.Text[0]) && (line.Contains(' ') || ".!?".Contains(line[^1])))
                    return new ParseResult.Prose(line);
                return Bad(line, $"unknown command \"{first.Text}\"");
        }
    }

    private static ParseResult Act(GlideAction a) => new ParseResult.ActionResult(a);
    private static ParseResult Bad(string line, string reason) => new ParseResult.Invalid(line, reason);

    /// A capitalized `Type` followed by unquoted words is a sentence the model wrote ("Type the name of the
    /// file"), not a command: two or more words, or a line ending like a sentence.
    private static bool LooksLikeSentence(Token verb, ArgCursor rest, string line)
    {
        if (verb.Text.Length == 0 || !char.IsUpper(verb.Text[0]) || rest.Peek() is not { Quoted: false }) return false;
        return rest.Remaining >= 2 || ".!?:".Contains(line[^1]);
    }

    private static string CommandWord(Token t) => t.Text.ToLowerInvariant().Trim(',', ';');

    private static ParseResult ParseClick(ArgCursor c, string line, int count, MouseButton button)
    {
        if (c.Target() is not { } t) return Bad(line, "click needs a target like #12 or 640,400");
        var mods = new List<KeyModifier>();
        while (c.Next() is { } tok)
        {
            string w = CommandWord(tok);
            switch (w)
            {
                case "double" or "twice" or "x2" or "2x" or "dbl": count = 2; break;
                case "triple" or "thrice" or "x3" or "3x": count = 3; break;
                case "right" or "secondary" or "context": button = MouseButton.Right; break;
                case "middle": button = MouseButton.Middle; break;
                case "left" or "primary" or "once" or "with" or "holding" or "and": break;
                default:
                    var parts = w.Split('+', StringSplitOptions.RemoveEmptyEntries);
                    var parsed = parts.Select(KeyCodes.ModifierNamed).OfType<KeyModifier>().ToList();
                    if (parsed.Count > 0 && parsed.Count == parts.Length)
                        foreach (var m in parsed)
                            if (!mods.Contains(m)) mods.Add(m);
                    break;
            }
        }
        return Act(new GlideAction.Click(t, button, count) { Modifiers = mods });
    }

    private static ParseResult ParseScroll(ArgCursor c)
    {
        var target = c.Target();
        string? direction = null;
        var numbers = new List<long>();
        while (!c.IsAtEnd)
        {
            // The target may also come last: "scroll down 3 at #5".
            if (target is null && c.Target() is { } t) { target = t; continue; }
            if (c.Next() is not { } tok) break;
            string w = CommandWord(tok);
            if (w is "up" or "down" or "left" or "right") direction = w;
            else if (long.TryParse(w, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n)) numbers.Add(n);
        }
        static int Limit(long v) => (int)Math.Clamp(v, -100, 100);
        int dx = 0, dy = 0;
        if (direction is not null)
        {
            int a = numbers.Count > 0 ? Math.Abs(Limit(numbers[0])) : 5;
            switch (direction)
            {
                case "up": dy = -a; break;
                case "down": dy = a; break;
                case "left": dx = -a; break;
                default: dx = a; break;
            }
        }
        else if (numbers.Count >= 2) (dx, dy) = (Limit(numbers[0]), Limit(numbers[1]));
        else dy = numbers.Count == 1 ? Limit(numbers[0]) : 5;
        return Act(new GlideAction.Scroll(target, dx, dy));
    }

    /// `mousedown right` is `down rightmouse`.
    private static ArgCursor MouseFirst(ArgCursor c, string line, List<Token> tokens)
    {
        string? which = c.Peek()?.Text.ToLowerInvariant();
        bool named = which is "left" or "right" or "middle";
        return new ArgCursor(line, [.. Tokenize(which is "right" or "middle" ? which + "mouse" : "mouse"), .. tokens.Skip(named ? 2 : 1)], 0);
    }

    /// "mouse", "rightmouse", "left mouse button". Alone, "left" and "right" are the arrow keys.
    private static MouseButton? MouseButtonNamed(ArgCursor c)
    {
        string? word = c.Peek()?.Text.ToLowerInvariant().Trim(',');
        MouseButton? b = word switch
        {
            "mouse" or "leftmouse" or "left-mouse" or "left_mouse" or "lmb" or "mouse1" or "leftclick" or "left-click" or "click" => MouseButton.Left,
            "rightmouse" or "right-mouse" or "right_mouse" or "rmb" or "mouse2" or "rightclick" or "right-click" => MouseButton.Right,
            "middlemouse" or "middle-mouse" or "middle_mouse" or "mmb" or "mouse3" => MouseButton.Middle,
            _ => null,
        };
        if (b is null && word is "left" or "right" or "middle" && c.Peek(1)?.Text.ToLowerInvariant().Trim(',') is "mouse" or "button" or "click" or "mousebutton")
        {
            c.Next();
            b = word switch { "right" => MouseButton.Right, "middle" => MouseButton.Middle, _ => MouseButton.Left };
        }
        if (b is null) return null;
        c.Next();
        c.Skip("mouse", "button", "at", "on");
        return b;
    }

    /// `up shift`, `up w mouse`, `up all`, `release everything`
    private static ParseResult ParseLetGo(ArgCursor c, string line, bool sentence)
    {
        var names = new List<string>();
        void Add(string n) { if (!names.Contains(n)) names.Add(n); }
        while (c.Peek() is { } tok)
        {
            if (MouseButtonNamed(c) is { } b) { Add(GlideAction.Hold.NameOf(b)); continue; }
            c.Next();
            string t = tok.Text.TrimEnd(',', '.').ToLowerInvariant();
            if (t is "all" or "everything" or "keys") return Act(new GlideAction.LetGo([]));
            if (t is "" or "and" or "the" or "key" or "of") continue;
            foreach (string part in t.Split('+', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == "mouse") Add("mouse");
                else if (part is "rightmouse" or "middlemouse") Add(part);
                else if (KeyCodes.ModifierNamed(part) is { } m) Add(GlideAction.Hold.NameOf(m));
                else if (KeyCodes.CanonicalKey(part) is { } key) Add(key);
                else return sentence ? new ParseResult.Prose(line) : Bad(line, $"up can't release \"{part}\"; use up shift, up w, up mouse or up all");
            }
        }
        return Act(new GlideAction.LetGo(names));
    }

    /// `turn right 300`, `turn left 200 up 50`, `turn -200 50`
    private static ParseResult ParseTurn(ArgCursor c, string line, bool sentence)
    {
        int dx = 0, dy = 0;
        string? direction = null;
        var plain = new List<int>();
        while (c.Next() is { } tok)
        {
            foreach (string w in tok.Text.ToLowerInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (w is "left" or "right" or "up" or "down") { if (direction is not null) Go(direction, 200); direction = w; }
                else if (double.TryParse(w, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double n) && Math.Abs(n) < 1e6)
                {
                    if (direction is null) plain.Add((int)n);
                    else { Go(direction, Math.Abs((int)n)); direction = null; }
                }
                else if (w is not ("and" or "by" or "the" or "view" or "camera" or "a" or "bit"))
                    return sentence ? new ParseResult.Prose(line) : Bad(line, "turn needs a direction and a distance: turn right 300, or turn left 200 up 50");
            }
        }
        if (direction is not null) Go(direction, 200);
        if (dx == 0 && dy == 0 && plain.Count > 0) (dx, dy) = (plain[0], plain.Count > 1 ? plain[1] : 0);
        if (dx == 0 && dy == 0) return Bad(line, "turn needs a direction and a distance: turn right 300, or turn left 200 up 50");
        return Act(new GlideAction.Turn(Math.Clamp(dx, -GlideAction.Turn.Max, GlideAction.Turn.Max), Math.Clamp(dy, -GlideAction.Turn.Max, GlideAction.Turn.Max)));

        void Go(string d, int by)
        {
            switch (d) { case "left": dx -= by; break; case "right": dx += by; break; case "up": dy -= by; break; default: dy += by; break; }
        }
    }

    /// `hold w 2000`, `hold shift+w+space 1.5s`, `hold w for 2 seconds`, `hold mouse #4 1000`, `hold w+mouse 2000`.
    /// With keep: `down shift`, `down mouse`.
    private static ParseResult ParseHold(ArgCursor c, string line, bool sentence, bool keep)
    {
        MouseButton? button = null;
        Target? at = null;
        var mods = new List<KeyModifier>();
        var keys = new List<string>();
        int? ms = null;
        while (c.Peek() is { } tok)
        {
            if (button is not null && at is null && c.Target() is { } target) { at = target; continue; }
            // The first token is always a key, so `hold 1 500` holds the 1 key.
            if (keys.Count + mods.Count > 0 || button is not null)
                if (c.Duration() is { } d) { ms ??= d; continue; }
            if (MouseButtonNamed(c) is { } b) { button = b; continue; }
            c.Next();
            string t = tok.Text.TrimEnd(',');
            // `keep shift down`
            if (keep && keys.Count + mods.Count > 0 && t.Equals("down", StringComparison.OrdinalIgnoreCase)) continue;
            if (t.Length == 0 || (t.ToLowerInvariant() is "for" or "and" or "key" or "keys" or "the" or "at" or "on")) continue;
            foreach (string part in t.Split('+', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.ToLowerInvariant() is "mouse" or "leftmouse" or "lmb") button = MouseButton.Left;
                else if (part.ToLowerInvariant() is "rightmouse" or "rmb") button = MouseButton.Right;
                else if (KeyCodes.ModifierNamed(part) is { } m)
                {
                    if (m == KeyModifier.Win) return Bad(line, "the Windows key can't be held; use key win+…");
                    if (!mods.Contains(m)) mods.Add(m);
                }
                else if (KeyCodes.CanonicalKey(part) is { } key) { if (!keys.Contains(key)) keys.Add(key); }
                else return sentence ? new ParseResult.Prose(line) // "Hold on, I'll check."
                    : Bad(line, $"can't hold \"{part}\"; use keys or mouse: hold w 2000, hold ctrl+w+space 1500, hold mouse #4 1000, down shift");
            }
        }
        if (keys.Count + mods.Count == 0 && button is null) return Bad(line, keep ? "down needs a key or mouse: down shift" : "hold needs a key and a time in milliseconds: hold w 2000");
        List<KeyCombo> combos = keys.Count == 0 ? mods.Count == 0 ? [] : [new KeyCombo(mods, "")] : [.. keys.Select(k => new KeyCombo(mods, k))];
        return Act(new GlideAction.Hold(combos, keep ? 0 : Math.Clamp(ms ?? 1000, 50, GlideAction.Hold.Max)) { Button = button, At = at, Keep = keep });
    }

    private static ParseResult ParseKeys(ArgCursor c, string line)
    {
        var combos = new List<KeyCombo>();
        while (c.Next() is { } tok)
        {
            string t = tok.Text;
            if (!tok.Quoted)
            {
                // Separators ("ctrl+s, enter") are dropped, but a comma that is the key itself ("ctrl+,") is kept.
                t = t.TrimStart(',');
                while (t.EndsWith(',') && !t.EndsWith("+,", StringComparison.Ordinal)) t = t[..^1];
                if (t.Length == 0 || t.ToLowerInvariant() is "then" or "and") continue;
            }
            if (KeyCodes.ParseCombo(t) is not { } combo)
                return Bad(line, $"unknown key \"{tok.Text}\" (use names like ctrl+shift+t, enter, tab, esc, up, f5)");
            combos.Add(combo);
        }
        return combos.Count == 0 ? Bad(line, "key needs at least one key, e.g. key ctrl+s") : Act(new GlideAction.Key(combos));
    }

    private static ParseResult ParseAnnotation(AnnotationKind kind, ArgCursor c, string line)
    {
        RectD? rect = null;
        Target? target = null;
        if (kind is AnnotationKind.Box or AnnotationKind.Highlight or AnnotationKind.Circle && c.RectLiteral() is { } r) rect = r;
        else target = c.Target();
        if (target is null && rect is null)
            return Bad(line, $"{kind.ToString().ToLowerInvariant()} needs a target like #12, 640,400 or x,y,w,h");
        var (label, color) = c.LabelAndColor();
        return Act(new GlideAction.Annotate(new Annotation { Kind = kind, Target = target, Rect = rect, Label = label, Color = color }));
    }

    private static ParseResult ParseNote(ArgCursor c, string line)
    {
        // note "text" | note #12 "text" | note "text" #12 | note 640,400 "text"
        var target = c.Target();
        string? label, color;
        if (target is null && c.Peek() is { Quoted: true } tok)
        {
            label = tok.Text;
            c.Next();
            target = c.Target();
            color = c.LabelAndColor().Color;
        }
        else (label, color) = c.LabelAndColor();
        if (string.IsNullOrEmpty(label)) return Bad(line, "note needs text: note \"Click here\" #12");
        return Act(new GlideAction.Annotate(new Annotation { Kind = AnnotationKind.Note, Target = target, Label = label, Color = color }));
    }

    private static ParseResult ParseDraw(ArgCursor c, string line)
    {
        var points = new List<PointD>();
        while (c.PointLiteral() is { } p)
        {
            points.Add(p);
            c.Skip("->", "→", "to", "-");
        }
        if (points.Count < 2) return Bad(line, "draw needs at least two points: draw 100,100 200,150 300,100");
        var (label, color) = c.LabelAndColor();
        return Act(new GlideAction.Annotate(new Annotation { Kind = AnnotationKind.Path, Points = points, Label = label, Color = color }));
    }

    // Tokenizer

    /// `Offset` is where the token starts in the line. `Unterminated`: a quoted token whose closing quote never came.
    private sealed record Token(string Text, bool Quoted, int Offset, bool Unterminated = false);

    private static List<Token> Tokenize(string line)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < line.Length)
        {
            char ch = line[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            int start = i;
            char? close = ch switch { '"' => '"', '“' => '”', '„' => '“', '«' => '»', _ => null };
            if (close is null)
            {
                while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
                tokens.Add(new Token(line[start..i], false, start));
                continue;
            }
            i++;
            var s = new StringBuilder();
            bool closed = false;
            while (i < line.Length)
            {
                char c = line[i];
                if (c == '\\' && i + 1 < line.Length)
                {
                    char n = line[i + 1];
                    switch (n)
                    {
                        case 'n': s.Append('\n'); break;
                        case 't': s.Append('\t'); break;
                        case 'r': s.Append('\r'); break;
                        case '\\' or '"' or '”' or '“': s.Append(n); break;
                        default: s.Append('\\').Append(n); break;
                    }
                    i += 2;
                    continue;
                }
                if (c == close || c == '"') { closed = true; i++; break; }
                s.Append(c);
                i++;
            }
            // An unterminated quote takes the rest of the line; text commands refuse it.
            tokens.Add(new Token(s.ToString(), true, start, !closed));
        }
        return tokens;
    }

    // Argument cursor

    private sealed class ArgCursor(string line, List<Token> tokens, int index)
    {
        private int index = index;

        public bool IsAtEnd => index >= tokens.Count;
        public int Remaining => tokens.Count - index;
        public Token? Peek(int offset = 0) => index + offset < tokens.Count ? tokens[index + offset] : null;
        public Token? Next() => index < tokens.Count ? tokens[index++] : null;

        public void Skip(params string[] words)
        {
            while (Peek() is { Quoted: false } t && words.Contains(t.Text.ToLowerInvariant())) index++;
        }

        private static bool TryId(string s, out int id) =>
            int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out id);

        /// `#12` or a point literal.
        public Target? Target()
        {
            if (Peek() is not { Quoted: false } t) return null;
            string text = t.Text;
            if (text.StartsWith('#'))
            {
                text = text[1..].Trim(',', ';', ':', '.', ')', ']');
                if (!TryId(text, out int n) || n < 0 || text.Length > 5) return null;
                index++;
                return new Core.Target.Element(n);
            }
            if (text.Length >= 2 && text[0] == '[' && text[^1] == ']' && TryId(text[1..^1], out int id))
            {
                index++;
                return new Core.Target.Element(id);
            }
            return PointLiteral() is { } p ? new Core.Target.Point(p) : null;
        }

        /// `640,412` / `@640,412` / `(640,412)` / `640, 412`.
        public PointD? PointLiteral()
        {
            if (Peek() is not { Quoted: false } t) return null;
            var nums = Numbers(t.Text);
            if (nums.Count == 2 && t.Text.Contains(','))
            {
                index++;
                return new PointD(nums[0], nums[1]);
            }
            // "640," "412"
            if (nums.Count == 1 && t.Text.EndsWith(',') && Peek(1) is { Quoted: false } n && Numbers(n.Text) is [var y])
            {
                index += 2;
                return new PointD(nums[0], y);
            }
            return null;
        }

        /// `x,y,w,h` in one token (or split by spaces after commas).
        public RectD? RectLiteral()
        {
            if (Peek() is not { Quoted: false } t) return null;
            var nums = Numbers(t.Text);
            int consumed = 1;
            while (nums.Count < 4 && Peek(consumed) is { Quoted: false } n && Peek(consumed - 1)!.Text.EndsWith(','))
            {
                var more = Numbers(n.Text);
                if (more.Count == 0) break;
                nums.AddRange(more);
                consumed++;
            }
            if (nums.Count != 4 || !t.Text.Contains(',')) return null;
            index += consumed;
            return new RectD(nums[0], nums[1], nums[2], nums[3]);
        }

        private static double? Number(string s) =>
            double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

        /// Milliseconds from `500`, `500ms`, `0.5s`, `2s`, `1.5 s`.
        public int? Duration()
        {
            if (Peek() is not { Quoted: false } t) return null;
            string w = t.Text.ToLowerInvariant();
            double? value;
            bool seconds = false;
            if (w.EndsWith("ms", StringComparison.Ordinal)) value = Number(w[..^2]);
            else if (w.EndsWith('s') && Number(w[..^1]) is { } s) (value, seconds) = (s, true);
            else if ((value = Number(w)) is not null)
            {
                string? unit = Peek(1)?.Text.ToLowerInvariant();
                if (unit is "s" or "sec" or "secs" or "second" or "seconds") { seconds = true; index++; }
                else if (unit == "ms") index++;
            }
            if (value is not { } v) return null;
            index++;
            return (int)Math.Clamp(Canvas.Round(seconds ? v * 1000 : v), int.MinValue, int.MaxValue);
        }

        /// The remaining text: the first quoted token if it comes next, otherwise the raw rest of the line
        /// (with single quotes or backticks around it removed and the same escapes as quoted strings).
        public string? RestAsString()
        {
            if (Peek() is not { } t) return null;
            if (t.Quoted)
            {
                index++;
                return t.Text;
            }
            index = tokens.Count;
            string rest = line[t.Offset..].Trim();
            return rest.Length == 0 ? null : Unescape(StripEnclosingQuotes(rest));
        }

        /// `RestAsString()`, and whether its text came from a quote that was never closed.
        public (string? Text, bool Unterminated) RestAsStringChecked()
        {
            bool unterminated = Peek() is { Quoted: true, Unterminated: true };
            return (RestAsString(), unterminated);
        }

        private static string StripEnclosingQuotes(string s) =>
            s.Length >= 2 && (s[0], s[^1]) is ('\'', '\'') or ('‘', '’') or ('`', '`') ? s[1..^1] : s;

        /// `\n`, `\t`, `\r`, `\\` and `\"` as in quoted strings; other backslashes are kept.
        private static string Unescape(string s)
        {
            if (!s.Contains('\\')) return s;
            var o = new StringBuilder();
            bool pending = false;
            foreach (char ch in s)
            {
                if (pending)
                {
                    pending = false;
                    switch (ch)
                    {
                        case 'n': o.Append('\n'); break;
                        case 't': o.Append('\t'); break;
                        case 'r': o.Append('\r'); break;
                        case '\\' or '"': o.Append(ch); break;
                        default: o.Append('\\').Append(ch); break;
                    }
                }
                else if (ch == '\\') pending = true;
                else o.Append(ch);
            }
            if (pending) o.Append('\\');
            return o.ToString();
        }

        /// Remaining tokens split into a label (quoted or loose words) and an optional color.
        public (string? Label, string? Color) LabelAndColor()
        {
            string? label = null, color = null;
            var words = new List<string>();
            while (Next() is { } t)
            {
                if (t.Quoted)
                {
                    if (label is null) label = t.Text;
                    else words.Add(t.Text);
                }
                else if (color is null && IsColor(t.Text)) color = t.Text.ToLowerInvariant();
                else if (t.Text.ToLowerInvariant() is not ("in" or "with" or "color" or "colour" or "labeled" or "labelled" or "saying"))
                    words.Add(t.Text);
            }
            if (label is null && words.Count > 0) label = string.Join(" ", words);
            return (label, color);
        }

        private static bool IsColor(string s)
        {
            string w = s.ToLowerInvariant();
            if (w is "red" or "orange" or "yellow" or "green" or "blue" or "purple" or "pink" or "white" or "black"
                or "gray" or "grey" or "cyan" or "teal" or "indigo" or "brown" or "mint") return true;
            // Needs a letter, so an element id like #100000 is not taken for a color.
            return w.Length == 7 && w[0] == '#' && w.Skip(1).All(char.IsAsciiHexDigit) && w.Skip(1).Any(char.IsLetter);
        }

        private static List<double> Numbers(string s) =>
            s.Trim('@', '(', ')', '[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => Number(p.Trim(' ', ';', ')', '('))).OfType<double>().ToList();
    }
}

/// Splits a streaming reply into lines and parses each complete line as soon as it arrives,
/// so actions can run while the model is still writing.
public sealed class StreamingActionParser
{
    private static readonly char[] Newlines = ['\n', '\r', '\v', '\f', '\u0085', '\u2028', '\u2029'];
    private string buffer = "";

    /// Feed a text delta; returns results for every line completed by it.
    public IReadOnlyList<ParseResult> Feed(string chunk)
    {
        buffer += chunk;
        var results = new List<ParseResult>();
        int start = 0, nl;
        while ((nl = buffer.IndexOfAny(Newlines, start)) >= 0)
        {
            if (ActionParser.Parse(buffer[start..nl]) is { } r) results.Add(r);
            start = nl + 1;
        }
        buffer = buffer[start..];
        return results;
    }

    /// Parse whatever is left (the last line usually has no trailing newline).
    public IReadOnlyList<ParseResult> Finish()
    {
        var r = ActionParser.Parse(buffer);
        buffer = "";
        return r is null ? [] : [r];
    }

    public void Reset() => buffer = "";

    /// Text received but not yet terminated by a newline.
    public string Pending => buffer;
}
