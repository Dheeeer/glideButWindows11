using Glide.Core;

namespace Glide.Tests;

public sealed class ActionParserTests
{
    private static string Show(ParseResult? r) => r switch
    {
        ParseResult.ActionResult a => a.Action.ToString(),
        _ => r?.ToString() ?? "null",
    };
    private static void Is(string line, GlideAction expected)
    {
        var r = ActionParser.Parse(line);
        Check.True(r is ParseResult.ActionResult a && a.Action.Equals(expected), $"{line} -> {Show(r)}");
    }
    private static void Invalid(string line, string fragment)
    {
        var r = ActionParser.Parse(line);
        Check.True(r is ParseResult.Invalid i && i.Reason.Contains(fragment), $"{line} -> {Show(r)}");
    }
    private static void Prose(string line) => Check.Equal<ParseResult?>(new ParseResult.Prose(line), ActionParser.Parse(line));

    private static Target El(int id) => new Target.Element(id);
    private static Target Pt(double x, double y) => new Target.Point(new PointD(x, y));
    private static GlideAction Click(Target t, MouseButton b = MouseButton.Left, int count = 1, params KeyModifier[] mods) =>
        new GlideAction.Click(t, b, count) { Modifiers = mods };
    private static GlideAction Scroll(Target? t, int dx, int dy) => new GlideAction.Scroll(t, dx, dy);
    private static GlideAction Type(string s) => new GlideAction.TypeText(s);
    private static GlideAction Keys(params KeyCombo[] c) => new GlideAction.Key(c);
    private static KeyCombo K(string key, params KeyModifier[] m) => new(key, m);
    private static GlideAction Ann(AnnotationKind kind, Target? target = null, string? label = null, string? color = null,
        RectD? rect = null, PointD[]? points = null) =>
        new GlideAction.Annotate(new Annotation { Kind = kind, Target = target, Label = label, Color = color, Rect = rect, Points = points ?? [] });
    private const KeyModifier Ctrl = KeyModifier.Control, Shift = KeyModifier.Shift, Alt = KeyModifier.Alt, Win = KeyModifier.Win;

    [Test] public void ClickSynonymsTargetsAndModifiers()
    {
        foreach (var line in new[] { "click #3", "tap #3", "leftclick #3", "left-click #3", "left_click #3", "CLICK #3", "Click: #3", "click #3.", "click #3 \"Send\"" })
            Is(line, Click(El(3)));
        foreach (var line in new[] { "click 640,400", "click @640,400", "click (640, 400)", "click 640, 400" })
            Is(line, Click(Pt(640, 400)));
        Is("click [12]", Click(El(12)));
        foreach (var line in new[] { "double-click #3", "doubleclick #3", "dblclick #3", "click #3 double", "click #3 twice" })
            Is(line, Click(El(3), count: 2));
        Is("triple-click #3", Click(El(3), count: 3));
        Is("click #3 triple", Click(El(3), count: 3));
        foreach (var line in new[] { "right-click #3", "rightclick #3", "click #3 right" }) Is(line, Click(El(3), MouseButton.Right));
        Is("middleclick #3", Click(El(3), MouseButton.Middle));
        Is("click #3 cmd", Click(El(3), mods: Ctrl));
        Is("click #3 with shift", Click(El(3), mods: Shift));
        Is("click #3 cmd+shift", Click(El(3), mods: [Ctrl, Shift]));
        Is("click #3 double opt", Click(El(3), count: 2, mods: Alt));
        Is("click #3 win", Click(El(3), mods: Win));
        Invalid("click", "target");
        Invalid("click nowhere", "target");
        Invalid("click #-1", "target");
    }

    [Test] public void MouseHoldsDragsTurnsAndKeptKeys()
    {
        GlideAction Mouse(int ms, MouseButton b = MouseButton.Left, Target? at = null, params KeyCombo[] c) => new GlideAction.Hold(c, ms) { Button = b, At = at };
        Is("hold mouse 2000", Mouse(2000));
        Is("hold left mouse 2000", Mouse(2000));
        Is("hold left 2000", new GlideAction.Hold([K("left")], 2000));
        Is("hold rightmouse 800", Mouse(800, MouseButton.Right));
        Is("hold right mouse button for 2 seconds", Mouse(2000, MouseButton.Right));
        Is("hold mouse #4 1000", Mouse(1000, at: El(4)));
        Is("hold mouse at 640,400 1000", Mouse(1000, at: Pt(640, 400)));
        Is("hold w+mouse 1500", Mouse(1500, c: K("w")));
        Is("hold shift+w mouse 1500", Mouse(1500, c: K("w", Shift)));
        Is("hold mouse", Mouse(1000));
        Is("down shift", new GlideAction.Hold([K("", Shift)], 0) { Keep = true });
        Is("keep shift down", new GlideAction.Hold([K("", Shift)], 0) { Keep = true });
        Is("down shift+w", new GlideAction.Hold([K("w", Shift)], 0) { Keep = true });
        Is("down mouse", new GlideAction.Hold([], 0) { Button = MouseButton.Left, Keep = true });
        Is("mousedown", new GlideAction.Hold([], 0) { Button = MouseButton.Left, Keep = true });
        Is("mousedown right", new GlideAction.Hold([], 0) { Button = MouseButton.Right, Keep = true });
        Is("up shift", new GlideAction.LetGo(["shift"]));
        Is("up shift+w mouse", new GlideAction.LetGo(["shift", "w", "mouse"]));
        Is("up right mouse", new GlideAction.LetGo(["rightmouse"]));
        Is("mouseup", new GlideAction.LetGo(["mouse"]));
        Is("up all", new GlideAction.LetGo([]));
        Is("up", new GlideAction.LetGo([]));
        Is("turn right 300", new GlideAction.Turn(300, 0));
        Is("turn left 200 up 50", new GlideAction.Turn(-200, -50));
        Is("turn -200 50", new GlideAction.Turn(-200, 50));
        Is("turn right 99999", new GlideAction.Turn(4000, 0));
        Is("drag #1 #2 slow", new GlideAction.Drag(El(1), El(2)) { Slow = true });
        Is("drag 10,10 20,20 30,10 right", new GlideAction.Drag(Pt(10, 10), Pt(30, 10)) { Via = [Pt(20, 20)], Button = MouseButton.Right });
        Prose("Keep going until the page loads.");
        Prose("Turn on dark mode in Settings.");
        Prose("Up next is the second file.");
        Invalid("down win", "Windows key");
        Check.Equal("Keep Shift down", new GlideAction.Hold([K("", Shift)], 0) { Keep = true }.ShortDescription);
        Check.Equal("Hold W and the left mouse button for 1.5 s", Mouse(1500, c: K("w")).ShortDescription);
        Check.Equal("Let go of Shift, the left mouse button", new GlideAction.LetGo(["shift", "mouse"]).ShortDescription);
        Check.Equal("Turn left 200 and up 50", new GlideAction.Turn(-200, -50).ShortDescription);
        Check.Equal("Drag #1 → 5,5 → #2 slowly", new GlideAction.Drag(El(1), El(2)) { Via = [Pt(5, 5)], Slow = true }.ShortDescription);
    }

    [Test] public void HoldTakesKeysAndATime()
    {
        GlideAction Hold(int ms, params KeyCombo[] c) => new GlideAction.Hold(c, ms);
        foreach (var line in new[] { "hold w 2000", "hold W 2s", "hold w for 2 seconds", "hold key w 2000ms" }) Is(line, Hold(2000, K("w")));
        Is("hold ctrl+w+space 1500", Hold(1500, K("w", Ctrl), K("space", Ctrl)));
        Is("hold w a 700", Hold(700, K("w"), K("a")));
        Is("hold shift 500", Hold(500, K("", Shift)));
        Is("hold down 500", Hold(500, K("down")));
        Is("hold 1 500", Hold(500, K("1")));
        Is("hold w", Hold(1000, K("w")));
        Is("hold w 99999", Hold(10_000, K("w")));
        Invalid("hold", "needs a key");
        Invalid("hold foo 500", "use keys or mouse");
        Invalid("hold win+l 500", "Windows key");
        Prose("Hold on, I will check.");
        Check.Equal("Hold Ctrl+W+Space for 1.5 s", Hold(1500, K("w", Ctrl), K("space", Ctrl)).ShortDescription);
        Check.Equal("Hold Shift for 0.5 s", Hold(500, K("", Shift)).ShortDescription);
    }

    [Test] public void MoveDragAndScroll()
    {
        Is("move #4", new GlideAction.Move(El(4)));
        Is("hover 10,20", new GlideAction.Move(Pt(10, 20)));
        Is("drag #3 #9", new GlideAction.Drag(El(3), El(9)));
        Is("drag #3 to #9", new GlideAction.Drag(El(3), El(9)));
        Is("drag 10,10 -> 20,20", new GlideAction.Drag(Pt(10, 10), Pt(20, 20)));
        Invalid("move", "target");
        Invalid("drag #3", "two targets");
        Is("scroll down", Scroll(null, 0, 5));
        Is("scroll down 10", Scroll(null, 0, 10));
        Is("scroll up 3", Scroll(null, 0, -3));
        Is("scroll left 2", Scroll(null, -2, 0));
        Is("scroll right", Scroll(null, 5, 0));
        Is("scroll #5 up 3", Scroll(El(5), 0, -3));
        Is("scroll 640,400 down 2", Scroll(Pt(640, 400), 0, 2));
        Is("scroll down by 4 lines", Scroll(null, 0, 4));
        Is("scroll down 3 at #5", Scroll(El(5), 0, 3));
        Is("scroll 7", Scroll(null, 0, 7));
        Is("scroll -4", Scroll(null, 0, -4));
        Is("scroll 2 -6", Scroll(null, 2, -6));
        Is("scroll up 500", Scroll(null, 0, -100));
        Is("swipe down 1", Scroll(null, 0, 1));
    }

    [Test] public void TypeAndSet()
    {
        Is("type \"hello\"", Type("hello"));
        Is("type \"apple.com\\n\"", Type("apple.com\n"));
        Is("type \"a\\tb\"", Type("a\tb"));
        Is("type \"He said \\\"hi\\\"\"", Type("He said \"hi\""));
        Is("type \"back\\\\slash\"", Type("back\\slash"));
        Is("type “curly quotes”", Type("curly quotes"));
        Is("type „low quotes“", Type("low quotes"));
        Is("write \"x\"", Type("x"));
        Is("input \"don't stop\"", Type("don't stop"));
        Is("type hello world", Type("hello world"));
        Is("type   spaced   out  ", Type("spaced   out"));
        Is("type apple.com\\n", Type("apple.com\n"));
        Is("type 'single quoted'", Type("single quoted"));
        Is("type `npm test`", Type("npm test"));
        Is("type it's fine", Type("it's fine"));
        Is("type C:\\path", Type("C:\\path"));
        Invalid("type", "needs text");
        Is("set #7 \"hello\"", new GlideAction.SetText(El(7), "hello"));
        Is("set #7 to \"hello\"", new GlideAction.SetText(El(7), "hello"));
        Is("set #7 = hello world", new GlideAction.SetText(El(7), "hello world"));
        Is("fill #2 \"a\"", new GlideAction.SetText(El(2), "a"));
        Is("set #7", new GlideAction.SetText(El(7), ""));
        Invalid("set \"hello\"", "target");
    }

    [Test] public void UnterminatedQuoteTypesNothing()
    {
        // A half-written message must not be typed (a later `key enter` would send it).
        Invalid("type \"unterminated rest", "unterminated quote: nothing was typed");
        Invalid("type \"Hi Sam,", "use \\n for line breaks");
        Invalid("set #7 \"abc", "unterminated quote");
        Is("type \"Hi\"\n", Type("Hi"));
        Is("say \"hello", new GlideAction.Say("hello"));
        Is("confirm \"Send it?", new GlideAction.Confirm("Send it?"));
        Is("open \"Safari", new GlideAction.Open("Safari"));
        Is("type “Hi”", Type("Hi"));
    }

    [Test] public void CapitalizedSentencesAreProse()
    {
        Prose("Type the query into search");
        Prose("Write a haiku.");
        Prose("Open the settings app");
        Prose("Go to the Downloads folder.");
        Is("Type \"hello\"", Type("hello"));
        Is("Type hello", Type("hello"));
        Is("Open System Settings", new GlideAction.Open("System Settings"));
        Is("Open Safari", new GlideAction.Open("Safari"));
        Is("open the settings", new GlideAction.Open("the settings"));
    }

    [Test] public void KeyCombos()
    {
        Is("key cmd+shift+t", Keys(K("t", Ctrl, Shift)));
        Is("key Cmd+Shift+T", Keys(K("t", Ctrl, Shift)));
        Is("key tab*3", Keys(new KeyCombo([], "tab", 3)));
        Is("key cmd++", Keys(K("=", Ctrl, Shift)));
        Is("key cmd+?", Keys(K("/", Ctrl, Shift)));
        Is("key cmd+,", Keys(K(",", Ctrl)));
        Is("key A", Keys(K("a", Shift)));
        Is("key cmd+A", Keys(K("a", Ctrl)));
        Is("key enter", Keys(K("return")));
        Is("press esc", Keys(K("escape")));
        Is("key win", Keys(K("win")));
        Is("key win+r", Keys(K("r", Win)));
        Is("key cmd+l, enter", Keys(K("l", Ctrl), K("return")));
        Is("key tab then tab and enter", Keys(K("tab"), K("tab"), K("return")));
        Is("key \"cmd+s\"", Keys(K("s", Ctrl)));
        Is("hotkey ctrl+alt+f5", Keys(K("f5", Ctrl, Alt)));
        Is("key down*10", Keys(new KeyCombo([], "down", 10)));
        Invalid("key blah", "unknown key");
        Invalid("key cmd+shift", "use names like ctrl+shift+t");
        Invalid("key hyper+t", "unknown key");
        Invalid("key", "at least one key");
    }

    [Test] public void OpenWaitLookSayConfirmDone()
    {
        Is("open \"Safari\"", new GlideAction.Open("Safari"));
        Is("open https://apple.com/mac", new GlideAction.Open("https://apple.com/mac"));
        Is("launch app Notes", new GlideAction.Open("Notes"));
        Is("go to apple.com", new GlideAction.Open("apple.com"));
        Invalid("open", "app name");
        foreach (var (line, ms) in new[] { ("wait 500", 500), ("wait 300ms", 300), ("wait 2s", 2000), ("wait 1.5 s", 1500), ("wait", 500), ("sleep 60s", 15_000) })
            Is(line, new GlideAction.Wait(ms));
        Is("look", new GlideAction.Look(false));
        Is("look screenshot", new GlideAction.Look(true));
        Is("screenshot", new GlideAction.Look(true));
        Is("say \"Hi there\"", new GlideAction.Say("Hi there"));
        Is("say hello there", new GlideAction.Say("hello there"));
        Check.Null(ActionParser.Parse("say"));
        Is("confirm \"Send the email?\"", new GlideAction.Confirm("Send the email?"));
        Is("confirm", new GlideAction.Confirm("Continue?"));
        foreach (var line in new[] { "done", "Done.", "DONE!", "finish", "completed" }) Is(line, new GlideAction.Done());
        Is("clear", new GlideAction.ClearAnnotations());
    }

    [Test] public void Annotations()
    {
        Is("circle #4 \"here\" red", Ann(AnnotationKind.Circle, El(4), "here", "red"));
        Is("arrow #4 \"Click\"", Ann(AnnotationKind.Arrow, El(4), "Click"));
        Is("point-to 100,200", Ann(AnnotationKind.Arrow, Pt(100, 200)));
        Is("highlight #3 #FF8800", Ann(AnnotationKind.Highlight, El(3), color: "#ff8800"));
        Is("circle #2 in blue labeled Save", Ann(AnnotationKind.Circle, El(2), "Save", "blue"));
        Invalid("circle", "target");
        var rect = new RectD(10, 20, 300, 200);
        Is("box 10,20,300,200", Ann(AnnotationKind.Box, rect: rect));
        Is("box 10, 20, 300, 200 \"Area\"", Ann(AnnotationKind.Box, rect: rect, label: "Area"));
        Is("box (10,20,300,200) green", Ann(AnnotationKind.Box, rect: rect, color: "green"));
        Is("highlight 10,20,300,200", Ann(AnnotationKind.Highlight, rect: rect));
        Is("box #3", Ann(AnnotationKind.Box, El(3)));
        Is("circle 100,100", Ann(AnnotationKind.Circle, Pt(100, 100))); // two numbers are a point
        Is("note \"Click here\" #12", Ann(AnnotationKind.Note, El(12), "Click here"));
        Is("note #12 \"Click here\"", Ann(AnnotationKind.Note, El(12), "Click here"));
        Is("note 640,400 \"Text\" blue", Ann(AnnotationKind.Note, Pt(640, 400), "Text", "blue"));
        Is("note \"Free floating\"", Ann(AnnotationKind.Note, label: "Free floating"));
        Is("note #3 loose words here", Ann(AnnotationKind.Note, El(3), "loose words here"));
        Invalid("note", "needs text");
        PointD[] pts = [new(100, 100), new(200, 150), new(300, 100)];
        Is("draw 100,100 200,150 300,100", Ann(AnnotationKind.Path, points: pts));
        Is("draw 100,100 -> 200,150 -> 300,100 red", Ann(AnnotationKind.Path, points: pts, color: "red"));
        Invalid("draw 100,100", "two points");
    }

    [Test] public void Leniency()
    {
        foreach (var line in new[] { "- click #3", "* click #3", "• click #3", "1. click #3", "12) click #3", "`click #3`", "  - `click #3`" })
            Is(line, Click(El(3)));
        foreach (var line in new[] { "```", "```text", "", "   ", "// comment", "#", "# Heading" })
            Check.Null(ActionParser.Parse(line));
        Prose("Sure! Opening Safari now.");
        Prose("Okay.");
        Invalid("frobnicate", "unknown command");
        Invalid("#12", "unknown command");
        Invalid("42", "unknown command");
        Is("<｜DSML｜ invoke name=\"click #15</｜DSML｜ parameter>", Click(El(15)));
        Check.Null(ActionParser.Parse("<｜DSML｜ calls>"));
    }

    private static ParseResult A(GlideAction a) => new ParseResult.ActionResult(a);

    [Test] public void StreamingCharacterByCharacter()
    {
        var parser = new StreamingActionParser();
        var results = new List<ParseResult>();
        foreach (var ch in "click #3\ntype \"hi\\n\"\nkey cmd+s\nlook\ndone") results.AddRange(parser.Feed(ch.ToString()));
        Check.Equal(4, results.Count);
        Check.Equal("done", parser.Pending);
        results.AddRange(parser.Finish());
        Check.Seq([A(Click(El(3))), A(Type("hi\n")), A(Keys(K("s", Ctrl))), A(new GlideAction.Look(false)), A(new GlideAction.Done())], results);
        Check.Equal("", parser.Pending);
        Check.Equal(0, parser.Finish().Count);
    }

    [Test] public void StreamingChunksCrlfAndReset()
    {
        const string reply = "- click #1\n```\nscroll down 3\r\nsay \"Done with that\"\n\ndone\n";
        ParseResult[] expected = [A(Click(El(1))), A(Scroll(null, 0, 3)), A(new GlideAction.Say("Done with that")), A(new GlideAction.Done())];
        foreach (int size in new[] { 1, 2, 3, 5, 7, 11, 64 })
        {
            var p = new StreamingActionParser();
            var results = new List<ParseResult>();
            for (int i = 0; i < reply.Length; i += size) results.AddRange(p.Feed(reply.Substring(i, Math.Min(size, reply.Length - i))));
            results.AddRange(p.Finish());
            Check.Seq(expected, results);
        }
        var parser = new StreamingActionParser();
        Check.Seq([A(Click(El(1)))], parser.Feed("click #1\r"));
        Check.Seq([A(Click(El(2)))], parser.Feed("\nclick #2\r\n"));
        Check.Equal(0, parser.Finish().Count);
        Check.Equal(0, parser.Feed("click #").Count);
        parser.Reset();
        Check.Seq([A(new GlideAction.Done())], parser.Feed("done\n"));
    }
}
