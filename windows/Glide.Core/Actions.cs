namespace Glide.Core;

/// Where an action points: `#12` (an element of the latest list) or `640,412` (canvas pixels).
public abstract record Target
{
    public sealed record Element(int Id) : Target;
    public sealed record Point(PointD P) : Target;

    public string ShortDescription => this switch
    {
        Element e => $"#{e.Id}",
        Point p => $"{(int)Canvas.Round(p.P.X)},{(int)Canvas.Round(p.P.Y)}",
        _ => "",
    };
    public sealed override string ToString() => ShortDescription;
}

public enum MouseButton { Left, Right, Middle }

/// `cmd`/`command` in the model's output means Control on Windows (see KeyCodes.ModifierNamed).
public enum KeyModifier { Control, Shift, Alt, Win }

/// One key press with modifiers, e.g. `ctrl+shift+t`, optionally repeated (`tab*3`). `Key` is a canonical
/// KeyCodes name ("t", "return", "left", "f5", "=").
public sealed class KeyCombo : IEquatable<KeyCombo>
{
    public IReadOnlyList<KeyModifier> Modifiers { get; }
    public string Key { get; }
    public int RepeatCount { get; }

    public KeyCombo(string key, params KeyModifier[] modifiers) : this(modifiers, key) { }
    public KeyCombo(IReadOnlyList<KeyModifier> modifiers, string key, int repeatCount = 1)
    {
        Modifiers = modifiers;
        Key = key;
        RepeatCount = Math.Max(1, repeatCount);
    }

    public bool HasExactly(params KeyModifier[] m) => Modifiers.ToHashSet().SetEquals(m);

    public string DisplayName
    {
        get
        {
            string mods = string.Concat(Modifiers.Select(m => (m == KeyModifier.Control ? "Ctrl" : m.ToString()) + "+"));
            string key = Key switch
            {
                "return" => "Enter", "keypadenter" => "Enter", "escape" => "Esc",
                _ => Key.Length > 0 ? char.ToUpperInvariant(Key[0]) + Key[1..] : "",
            };
            string b = Key.Length == 0 ? mods.TrimEnd('+') : mods + key;
            return RepeatCount > 1 ? $"{b}×{RepeatCount}" : b;
        }
    }

    public bool Equals(KeyCombo? o) => o is not null && Key == o.Key && RepeatCount == o.RepeatCount && Modifiers.SequenceEqual(o.Modifiers);
    public override bool Equals(object? o) => Equals(o as KeyCombo);
    public override int GetHashCode() => HashCode.Combine(Key, RepeatCount, Modifiers.Count);
    public override string ToString() => DisplayName;
}

public enum AnnotationKind { Circle, Arrow, Box, Highlight, Note, Path }

/// An on-screen drawing the agent uses to point things out. Rect and Points are in canvas pixels.
public sealed class Annotation : IEquatable<Annotation>
{
    public required AnnotationKind Kind { get; init; }
    public Target? Target { get; init; }
    public RectD? Rect { get; init; }
    public IReadOnlyList<PointD> Points { get; init; } = [];
    public string? Label { get; init; }
    /// Optional color name ("red") or hex ("#FF8800").
    public string? Color { get; init; }

    public bool Equals(Annotation? o) => o is not null && Kind == o.Kind && Equals(Target, o.Target) && Rect == o.Rect
        && Points.SequenceEqual(o.Points) && Label == o.Label && Color == o.Color;
    public override bool Equals(object? o) => Equals(o as Annotation);
    public override int GetHashCode() => HashCode.Combine(Kind, Target, Rect, Label, Color);
}

/// One command from the model's reply. Each line of the reply is exactly one action.
/// (Named GlideAction because System.Action is in scope everywhere.) All cases have value equality.
public abstract record GlideAction
{
    public sealed record Click(Target Target, MouseButton Button = MouseButton.Left, int Count = 1) : GlideAction
    {
        public IReadOnlyList<KeyModifier> Modifiers { get; init; } = [];
        public bool Equals(Click? o) => o is not null && Target == o.Target && Button == o.Button && Count == o.Count && Modifiers.SequenceEqual(o.Modifiers);
        public override int GetHashCode() => HashCode.Combine(Target, Button, Count);
    }
    public sealed record Move(Target Target) : GlideAction;
    /// Via: points passed on the way, for drawing and for paths that matter.
    public sealed record Drag(Target From, Target To) : GlideAction
    {
        public IReadOnlyList<Target> Via { get; init; } = [];
        public MouseButton Button { get; init; } = MouseButton.Left;
        /// For apps that missed a normal drag.
        public bool Slow { get; init; }
        public bool Equals(Drag? o) => o is not null && From == o.From && To == o.To && Button == o.Button && Slow == o.Slow && Via.SequenceEqual(o.Via);
        public override int GetHashCode() => HashCode.Combine(From, To, Via.Count, Button, Slow);
    }
    /// Scroll by lines. Dy > 0 scrolls down, Dx > 0 scrolls right. Null target = wherever the mouse is.
    public sealed record Scroll(Target? Target, int Dx, int Dy) : GlideAction;
    /// Type text into whatever has keyboard focus. `\n` presses Enter.
    public sealed record TypeText(string Text) : GlideAction;
    /// Replace the contents of a text element.
    public sealed record SetText(Target Target, string Text) : GlideAction;
    public sealed record Key(IReadOnlyList<KeyCombo> Combos) : GlideAction
    {
        public Key(params KeyCombo[] combos) : this((IReadOnlyList<KeyCombo>)combos) { }
        public bool Equals(Key? o) => o is not null && Combos.SequenceEqual(o.Combos);
        public override int GetHashCode() => Combos.Count;
    }
    /// Keeps all the keys, and a mouse button, down together, then releases them. Each combo is one key with the shared
    /// modifiers; holding only modifiers is one combo without a key.
    public sealed record Hold(IReadOnlyList<KeyCombo> Combos, int Milliseconds) : GlideAction
    {
        public const int Max = 10_000;
        public MouseButton? Button { get; init; }
        /// Where to press the button; null = where the pointer is.
        public Target? At { get; init; }
        /// Stays down over the next steps, until LetGo.
        public bool Keep { get; init; }
        public bool Equals(Hold? o) => o is not null && Milliseconds == o.Milliseconds && Button == o.Button && At == o.At && Keep == o.Keep && Combos.SequenceEqual(o.Combos);
        public override int GetHashCode() => HashCode.Combine(Combos.Count, Milliseconds, Button, Keep);
        /// What is held, by the names LetGo uses.
        public IReadOnlyList<string> Names => [.. Combos.Count == 0 ? [] : Combos[0].Modifiers.Select(NameOf), .. Combos.Select(c => c.Key).Where(k => k.Length > 0), .. Button is { } b ? [NameOf(b)] : Array.Empty<string>()];
        public static string NameOf(KeyModifier m) => m == KeyModifier.Control ? "ctrl" : m.ToString().ToLowerInvariant();
        public static string NameOf(MouseButton b) => b switch { MouseButton.Right => "rightmouse", MouseButton.Middle => "middlemouse", _ => "mouse" };
    }
    /// Releases what a Hold with Keep left down. Empty = everything.
    public sealed record LetGo(IReadOnlyList<string> Names) : GlideAction
    {
        public bool Equals(LetGo? o) => o is not null && Names.SequenceEqual(o.Names);
        public override int GetHashCode() => Names.Count;
    }
    /// Pushes the mouse by this many units without a goal on screen: turns the view in games that capture the pointer.
    public sealed record Turn(int Dx, int Dy) : GlideAction
    {
        public const int Max = 4000;
    }
    public sealed record Open(string What) : GlideAction;
    public sealed record Wait(int Milliseconds) : GlideAction;
    public sealed record Look(bool Screenshot) : GlideAction;
    public sealed record Say(string Text) : GlideAction;
    public sealed record Annotate(Annotation Annotation) : GlideAction;
    public sealed record ClearAnnotations : GlideAction;
    public sealed record Confirm(string Question) : GlideAction;
    /// Saves a note, or all open windows (then the text is a title, or empty).
    public sealed record Remember(string Text, bool Windows = false) : GlideAction;
    /// Shows the model everything in one memory, by number or by words in it. Ends the batch like `look`.
    public sealed record Recall(string What) : GlideAction;
    /// Opens the windows of a memory again.
    public sealed record Reopen(int Number) : GlideAction;
    public sealed record Forget(int Number) : GlideAction;
    public sealed record Done : GlideAction;
    /// The model's short reason for the commands that follow. Only recorded, never run.
    public sealed record Why(string Text) : GlideAction;

    /// Control actions are handled by the agent loop and never reach the executor's input layer.
    public bool IsControl => this is Look or Done or Why;
    /// True for actions that change the UI or move the pointer.
    public bool TouchesUI => this is Click or Move or Drag or Scroll or TypeText or SetText or Key or Hold or LetGo or Turn or Open or Reopen;

    public string ShortDescription
    {
        get
        {
            switch (this)
            {
                case Click c:
                    string verb = c.Button == MouseButton.Right ? "Right-click"
                        : c.Count == 2 ? "Double-click" : c.Count >= 3 ? "Triple-click" : "Click";
                    return $"{verb} {c.Target.ShortDescription}" + (c.Modifiers.Count == 0 ? "" : " with " + new KeyCombo(c.Modifiers, "").DisplayName);
                case Move m: return $"Move to {m.Target.ShortDescription}";
                case Drag d: return (d.Button == MouseButton.Left ? "Drag " : $"Drag with the {d.Button.ToString().ToLowerInvariant()} button ") + string.Join(" → ", new[] { d.From }.Concat(d.Via).Append(d.To).Select(t => t.ShortDescription)) + (d.Slow ? " slowly" : "");
                case Scroll s:
                    string dir = s.Dy > 0 ? "down" : s.Dy < 0 ? "up" : s.Dx > 0 ? "right" : "left";
                    return $"Scroll {dir} {Math.Max(Math.Abs(s.Dx), Math.Abs(s.Dy))}" + (s.Target is null ? "" : $" at {s.Target.ShortDescription}");
                case TypeText t: return $"Type “{t.Text.TruncatedForDisplay(40)}”";
                case SetText t: return $"Set {t.Target.ShortDescription} to “{t.Text.TruncatedForDisplay(32)}”";
                case Key k: return "Press " + string.Join(" ", k.Combos.Select(c => c.DisplayName));
                case Hold h:
                    var parts = h.Combos.Select((c, i) => (i == 0 ? c : new KeyCombo([], c.Key)).DisplayName).Where(n => n.Length > 0).ToList();
                    if (h.Button is { } mouse) parts.Add($"the {mouse.ToString().ToLowerInvariant()} mouse button");
                    string keys = string.Join(h.Button is null ? "+" : " and ", parts) + (h.At is null ? "" : $" on {h.At.ShortDescription}");
                    return h.Keep ? $"Keep {keys} down" : $"Hold {keys} for {(h.Milliseconds / 1000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} s";
                case LetGo l: return l.Names.Count == 0 ? "Let go of everything" : "Let go of " + string.Join(", ", l.Names.Select(n => n switch { "mouse" => "the left mouse button", "rightmouse" => "the right mouse button", "middlemouse" => "the middle mouse button", _ => new KeyCombo(n).DisplayName }));
                case Turn t: return "Turn " + string.Join(" and ", new[] { (t.Dx, "right", "left"), (t.Dy, "down", "up") }.Where(x => x.Item1 != 0).Select(x => $"{(x.Item1 > 0 ? x.Item2 : x.Item3)} {Math.Abs(x.Item1)}"));
                case Open o: return $"Open {o.What.TruncatedForDisplay(48)}";
                case Wait w: return $"Wait {w.Milliseconds} ms";
                case Look l: return l.Screenshot ? "Take a screenshot" : "Look at the screen";
                case Say s: return s.Text.TruncatedForDisplay(60);
                case Annotate a: return "Draw " + a.Annotation.Kind.ToString().ToLowerInvariant() + (a.Annotation.Label is { } l2 ? $" “{l2.TruncatedForDisplay(30)}”" : "");
                case ClearAnnotations: return "Clear drawings";
                case Confirm c: return $"Confirm: {c.Question.TruncatedForDisplay(60)}";
                case Remember r: return r.Windows ? "Remember the open windows" : $"Remember “{r.Text.TruncatedForDisplay(60)}”";
                case Recall r: return $"Look up memory {r.What.TruncatedForDisplay(40)}";
                case Reopen r: return $"Open the windows of memory {r.Number}";
                case Forget f: return $"Forget memory {f.Number}";
                case Done: return "Done";
                case Why w: return w.Text;
                default: return "";
            }
        }
    }
    public sealed override string ToString() => ShortDescription;
}

public static class StringDisplay
{
    public static string TruncatedForDisplay(this string s, int max)
    {
        string flat = s.Replace("\r\n", "\n").Replace("\n", " ⏎ ");
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }
}
