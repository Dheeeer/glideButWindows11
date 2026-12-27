using System.Windows.Automation;
using Glide.App.Native;
using Glide.App.Perception;
using Glide.Core;

namespace Glide.App.Actuation;

/// What the executor draws with (see UI/Overlay).
internal interface IOverlay
{
    void MoveAgentCursor(PointD to, double seconds);
    void ClickRipple(PointD at);
    /// Rect and points in screen pixels; color is #RRGGBB or null.
    void Show(AnnotationKind kind, RectD? rect, IReadOnlyList<PointD> points, string? label, string? color);
    void ClearAnnotations();
}

/// Runs actions strictly in order on the UI thread, checking each target again right before acting on it.
internal sealed class ActionExecutor(PerceptionEngine perception, IOverlay overlay, Func<double> glideSeconds) : IActionExecuting
{
    public IActionExecutorDelegate? Delegate { get; set; }
    public int? OpenedAppPid { get; private set; }
    /// Lets clicks through Glide's own bar while the action at these points runs.
    public Func<IReadOnlyList<PointD>, IDisposable?> PassThrough { get; set; } = _ => null;
    public AppLauncher Launcher { get; } = new();
    public MemoryKeeper? Memory { get; set; }

    private readonly InputController input = new();
    private readonly Queue<GlideAction> queue = new();
    private readonly List<string> feedback = [];
    private readonly BatchDrop drop = new();
    private CancellationTokenSource cancel = new();
    private int generation;
    private bool running, paused;
    private TaskCompletionSource? drained, resumed;

    // Approvals. A `confirm` covers the next action of its own batch only.
    private string? approvedConfirm, precedingConfirm;
    private long approvedConfirmAt;
    private readonly List<(int[] Id, long At)> approvedPasswordFields = [];
    private (string Question, long At)? lastExactApproval;
    private KeyboardTarget.Hold? hold;
    private const int ApprovalWindowMs = 15_000, FocusTimeoutMs = 350, MaxFeedback = 20;

    private sealed class Failed(string message) : Exception(message);
    private sealed class Declined(string message) : Exception(message);
    private readonly record struct Resolved(PointD Point, ResolvedElement? Element);

    // ---- IActionExecuting

    public bool IsPaused
    {
        get => paused;
        set
        {
            paused = value;
            if (!value) { resumed?.TrySetResult(); resumed = null; }
        }
    }

    public void Enqueue(GlideAction action)
    {
        if (action.IsControl) return;
        if (drop.IsDropping) { drop.Drop(action); Delegate?.ExecutorDidSkip(action); return; }
        queue.Enqueue(action);
        if (!running) RunQueue(generation, cancel.Token);
    }

    public Task Drain() => running || queue.Count > 0 ? (drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task : Task.CompletedTask;

    public void CancelAll()
    {
        generation++;
        queue.Clear();
        cancel.Cancel();
        LetGoBecause(paused ? "the user took over" : "the task was interrupted");
        cancel = new();
        running = false;
        drop.TakeNote();
        EndBatch();
        approvedPasswordFields.Clear();
        lastExactApproval = null;
        resumed?.TrySetResult();
        resumed = null;
        Finish();
    }

    public IReadOnlyList<string> TakeFeedback()
    {
        List<string> items = [.. feedback];
        if (drop.TakeNote() is { } note) items.Add(note);
        if (InputController.Kept is { Count: > 0 } down) items.Add($"still kept down: {string.Join(", ", down)} (`up {down[0]}` or `up all` lets go)");
        feedback.Clear();
        EndBatch();
        return items;
    }

    public void ReleaseKept() { InputController.LetGo([]); keptWatch.Stop(); }

    // ---- Kept keys. They never stay down unattended: not in another window, not while the user is asked or has taken
    // over, and not when no step has come for a while.

    private const int KeptMaxIdleMs = 60_000;
    private readonly System.Windows.Threading.DispatcherTimer keptWatch = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private nint keptWindow;
    private long lastStep;

    private void LetGoBecause(string reason)
    {
        if (InputController.Kept is not { Count: > 0 } down) return;
        ReleaseKept();
        AddFeedback($"let go of {string.Join(", ", down)} because {reason}; press again with `down` if still needed");
    }

    private void WatchKept(object? sender, EventArgs e)
    {
        if (InputController.Kept.Count == 0) { keptWatch.Stop(); return; }
        if (Win32.GetForegroundWindow() is var now && now != 0 && now != keptWindow) LetGoBecause("another window came to the front");
        else if (Environment.TickCount64 - lastStep > KeptMaxIdleMs) LetGoBecause("no step came for a minute");
    }

    private void EndBatch()
    {
        hold = null;
        OpenedAppPid = null;
        approvedConfirm = precedingConfirm = null;
    }

    private void Finish() { var d = drained; drained = null; d?.TrySetResult(); }

    private void AddFeedback(string text)
    {
        feedback.Add(text);
        if (feedback.Count > MaxFeedback) feedback.RemoveAt(0);
    }

    private async void RunQueue(int gen, CancellationToken ct)
    {
        running = true;
        // Never inside Enqueue: a question the user declines must stop the commands enqueued right after it.
        await Task.Yield();
        while (gen == generation && queue.Count > 0)
        {
            if (paused)
            {
                await (resumed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                continue;
            }
            await Perform(queue.Dequeue(), gen, ct);
        }
        if (gen != generation) return; // CancelAll already reset the state for the new generation
        running = false;
        Finish();
    }

    private async Task Perform(GlideAction action, int gen, CancellationToken ct)
    {
        if (action.TouchesUI)
        {
            precedingConfirm = approvedConfirm is not null && Environment.TickCount64 - approvedConfirmAt < ApprovalWindowMs ? approvedConfirm : null;
            approvedConfirm = null;
        }
        lastStep = Environment.TickCount64;
        try
        {
            // Kept modifiers would turn text into shortcuts.
            if (action is GlideAction.TypeText or GlideAction.SetText or GlideAction.Open) LetGoBecause("text was typed or an app opened");
            await Execute(action, ct);
            if (gen == generation) Delegate?.ExecutorDidFinish(action);
        }
        catch (OperationCanceledException) { }
        catch (Declined e)
        {
            if (gen != generation) return;
            AddFeedback("User declined: " + e.Message);
            foreach (var a in queue) Delegate?.ExecutorDidSkip(a);
            drop.Start(null, queue);
            queue.Clear();
        }
        catch (Exception e)
        {
            if (gen != generation) return;
            if (e is not (Failed or AppLauncher.OpenException)) Log.Info("executor", $"{action.GetType().Name}: {e}");
            AddFeedback(e.Message);
            List<GlideAction> skipped = BatchDrop.FailureDropsRest(action) ? [.. queue] : [];
            if (BatchDrop.FailureDropsRest(action))
            {
                drop.Start(action.ShortDescription, queue);
                queue.Clear();
            }
            Delegate?.ExecutorDidFail(action, e.Message);
            foreach (var a in skipped) Delegate?.ExecutorDidSkip(a);
        }
    }

    private async Task Execute(GlideAction action, CancellationToken ct)
    {
        switch (action)
        {
            case GlideAction.Click c:
                Announce(action, $"{Verb(c)} {Phrase(c.Target)}" + (c.Modifiers.Count == 0 ? "" : " with " + new KeyCombo(c.Modifiers, "").DisplayName));
                RefuseElevated();
                await Click(await ResolveEnabled(c.Target, ct), c.Button, c.Count, c.Modifiers, ct);
                break;

            case GlideAction.Move m:
            {
                Announce(action, $"Move to {Phrase(m.Target)}");
                var at = (await Resolve(m.Target, false)).Point;
                using (PassThrough([at])) await GlideTo(at, ct);
                break;
            }

            case GlideAction.Drag d:
            {
                Announce(action, $"Drag {Phrase(d.From)} to {Phrase(d.To)}" + (d.Slow ? " slowly" : ""));
                RefuseElevated();
                await Drag(d, ct);
                break;
            }

            case GlideAction.Scroll s:
            {
                Announce(action, action.ShortDescription.Split(" at ")[0] + (s.Target is null ? "" : " in " + Phrase(s.Target)));
                PointD? at = s.Target is null ? null : (await Resolve(s.Target, false)).Point;
                if (at is null && !WindowTools.Frame(WindowTools.Target()).Contains(WindowTools.Cursor)) // The pointer is over something else (Glide's bar, say).
                    at = WindowTools.Frame(WindowTools.Target()).Center;
                using (PassThrough([at ?? WindowTools.Cursor]))
                {
                    if (at is { } p) await GlideTo(p, ct);
                    await input.Scroll(s.Dx, s.Dy, ct);
                }
                break;
            }

            case GlideAction.TypeText t:
            {
                await PrepareKeyboard(ct);
                var field = await LiveReader.FocusedField();
                ct.ThrowIfCancellationRequested();
                Announce(action, TypeDescription(FocusParts(t.Text).FirstOrDefault() ?? "", field));
                await CheckPasswordField(field, ct);
                await TypeGuarded(t.Text, field, action, ct);
                break;
            }

            case GlideAction.SetText t: await Set(t, ct); break;

            case GlideAction.Key k:
                Announce(action, action.ShortDescription);
                foreach (var c in k.Combos)
                    if (GuardedActions.KeyQuestion(c, FrontName()) is { } q) await RequireExactApproval(q, ct);
                await PrepareKeyboard(ct);
                await PressChecked(k.Combos, ct);
                break;

            case GlideAction.Hold h: await HoldDown(h, ct); break;

            case GlideAction.LetGo l:
                Announce(action, action.ShortDescription);
                if (InputController.Kept.Contains("mouse") && (l.Names.Count == 0 || l.Names.Contains("mouse"))
                    && await LiveReader.At(WindowTools.Cursor) is { } under && RiskGate.IsTrash(under.Label))
                {
                    await input.Press([new KeyCombo("escape")], ct); // takes the drag back
                    InputController.LetGo([]);
                    throw new Failed($"not dropped on “{under.Label.TruncatedForDisplay(40)}”, which deletes things; use `drag T T` for that, so the user is asked");
                }
                InputController.LetGo(l.Names);
                await Task.Delay(35, ct);
                break;

            case GlideAction.Turn t:
                Announce(action, action.ShortDescription);
                await PrepareKeyboard(ct); // the game has to be in front to read the mouse
                await input.Turn(t.Dx, t.Dy, ct);
                await Task.Delay(35, ct);
                break;

            case GlideAction.Open o: await Open(o, ct); break;

            case GlideAction.Remember or GlideAction.Recall or GlideAction.Reopen or GlideAction.Forget: await UseMemory(action, ct); break;

            case GlideAction.Wait w:
                Announce(action, action.ShortDescription);
                await Task.Delay(Math.Clamp(w.Milliseconds, 0, 15_000), ct);
                break;

            case GlideAction.Say s:
                Announce(action, s.Text.TruncatedForDisplay(60));
                Delegate?.ExecutorDidSay(s.Text);
                break;

            case GlideAction.Annotate a: await Draw(action, a.Annotation); break;

            case GlideAction.ClearAnnotations:
                Announce(action, action.ShortDescription);
                overlay.ClearAnnotations();
                break;

            case GlideAction.Confirm c:
                Announce(action, action.ShortDescription);
                await Ask(c.Question, ct);
                approvedConfirm = c.Question;
                approvedConfirmAt = Environment.TickCount64;
                lastExactApproval = null;
                break;
        }
    }

    private void Announce(GlideAction a, string description) => Delegate?.ExecutorWillPerform(a, description);

    // ---- Memory

    private async Task UseMemory(GlideAction action, CancellationToken ct)
    {
        Announce(action, action.ShortDescription);
        if (Memory is not { } memory) throw new Failed("memory isn't available here");
        MemoryEntry Find(int n) => memory.Store.Get(n) ?? throw new Failed($"there is no memory [{n}]; use a number from <memories>");
        void Tell(string text) { Delegate?.ExecutorDidSay(text); AddFeedback($"{text} (the user has been told)"); }
        try
        {
            switch (action)
            {
                case GlideAction.Remember { Windows: true } r: Tell(await memory.RememberWindows(r.Text)); break;
                case GlideAction.Remember r:
                    memory.Store.Add(r.Text);
                    Tell($"Remembered: {r.Text.TruncatedForDisplay(120)}");
                    break;
                case GlideAction.Recall r:
                    IReadOnlyList<MemoryEntry> found = int.TryParse(r.What, out int n) && memory.Store.Get(n) is { } one ? [one] : memory.Store.Find(r.What);
                    if (found.Count == 0) AddFeedback($"no memory matches “{r.What.TruncatedForDisplay(40)}”");
                    foreach (var m in found.Take(4)) AddFeedback(MemoryStore.Details(m));
                    if (found.Count > 4) AddFeedback($"{found.Count - 4} more match; use another word");
                    break;
                case GlideAction.Reopen r:
                    var saved = Find(r.Number);
                    if (saved.Windows.Count == 0) throw new Failed($"memory [{r.Number}] is a note, not windows");
                    Tell(await memory.Reopen(saved, ct));
                    break;
                case GlideAction.Forget f:
                    var old = Find(f.Number);
                    await RequireExactApproval($"Delete the memory “{old.Title.TruncatedForDisplay(60)}”?", ct);
                    memory.Store.Delete([old]);
                    Tell("Deleted that memory.");
                    break;
            }
        }
        catch (System.IO.IOException e) { throw new Failed("couldn't do that: " + e.Message); }
    }

    // ---- Mouse

    private async Task GlideTo(PointD to, CancellationToken ct)
    {
        double seconds = glideSeconds(), distance = Math.Sqrt(Math.Pow(to.X - WindowTools.Cursor.X, 2) + Math.Pow(to.Y - WindowTools.Cursor.Y, 2));
        seconds = distance < 1 ? 0 : seconds * Math.Clamp(distance / 600, 0.4, 1);
        overlay.MoveAgentCursor(to, seconds);
        await input.Glide(to, seconds, ct);
    }

    private async Task Click(Resolved target, MouseButton button, int count, IReadOnlyList<KeyModifier> modifiers, CancellationToken ct)
    {
        using (PassThrough([target.Point]))
        {
            await GlideTo(target.Point, ct);
            await input.Click(target.Point, button, count, modifiers, ct);
            overlay.ClickRipple(target.Point);
            await Task.Delay(35, ct);
        }
    }

    private async Task Drag(GlideAction.Drag d, CancellationToken ct)
    {
        var path = new List<PointD>();
        var stops = new[] { d.From }.Concat(d.Via).Append(d.To).ToList();
        ResolvedElement? source = null;
        foreach (var t in stops)
        {
            var r = await Resolve(t, false);
            if (path.Count == 0) source = r.Element;
            path.Add(r.Point);
        }
        double length = 0;
        for (int i = 1; i < path.Count; i++) length += Math.Sqrt(Math.Pow(path[i].X - path[i - 1].X, 2) + Math.Pow(path[i].Y - path[i - 1].Y, 2));
        double seconds = Math.Clamp(length / 1100, 0.35, d.Via.Count > 0 ? 8 : 1.4) * (d.Slow ? 2.2 : 1);
        using (PassThrough(path))
        {
            await GlideTo(path[0], ct);
            var before = source is null ? null : (await LiveReader.Refresh(source.Live))?.Frame;
            var (start, end) = (Probe(path[0]), Probe(path[^1]));
            overlay.MoveAgentCursor(path[^1], seconds + 0.3);
            await input.Drag(path, d.Button, seconds, d.Slow, ct);
            await Task.Delay(250, ct);
            if (d.Button != MouseButton.Left) return;
            // Say what it looks like; whether that is a failure is for the model to judge (a copied file stays where it was).
            var after = source is null ? null : (await LiveReader.Refresh(source.Live))?.Frame;
            bool stayed = before is { } b && after is { } a && b == a, same = Same(start, Probe(path[0])) && Same(end, Probe(path[^1]));
            string retry = d.Slow ? "check with a screenshot and find another way if it didn't work" : "check, and if it didn't work drag again with `slow`";
            if (same) AddFeedback($"nothing changed where the drag started or ended; {retry}");
            else if (stayed) AddFeedback($"{d.From.ShortDescription} is still where it was after the drag; {retry}");
        }
    }

    /// The pixels around a point.
    private static int[]? Probe(PointD at)
    {
        try
        {
            const int size = 40;
            using var bmp = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen((int)at.X - size / 2, (int)at.Y - size / 2, 0, 0, bmp.Size);
            var data = bmp.LockBits(new(0, 0, size, size), System.Drawing.Imaging.ImageLockMode.ReadOnly, bmp.PixelFormat);
            var pixels = new int[size * size];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            bmp.UnlockBits(data);
            return pixels;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ArgumentException or System.Runtime.InteropServices.ExternalException) { return null; }
    }

    private static bool Same(int[]? a, int[]? b) => a is not null && b is not null && a.Zip(b).Count(p => p.First != p.Second) < 12;

    // ---- set

    private async Task Set(GlideAction.SetText action, CancellationToken ct)
    {
        var el = action.Target as Target.Element;
        var info = el is null ? null : perception.Resolve(el.Id)?.Info;
        if (el is not null && SetFocusCheck.Preflight(info?.Role, el.Id) is { } refusal) throw new Failed(refusal);
        bool secure = info?.IsSecure ?? false;
        Announce(action, secure ? $"Fill password field {Phrase(action.Target)}"
            : $"Set {Phrase(action.Target)} to “{(FocusParts(action.Text).FirstOrDefault() ?? "").TruncatedForDisplay(32)}”");
        RefuseElevated();
        var target = await ResolveEnabled(action.Target, ct);
        if (secure) await CheckPasswordField(new(target.Element?.Live, null, LiveReader.Security.Secure), ct);

        // Focusing the field through UI Automation saves the glide and click, when it works.
        var field = secure || target.Element is null || WindowTools.OwnWindowInFront ? null : await FocusWithoutClicking(target.Element);
        if (field is null)
        {
            await Click(target, MouseButton.Left, 1, [], ct);
            field = await FocusAfterClick(target, action.Target, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (!secure) await CheckPasswordField(field, ct);
        await PrepareKeyboard(ct);
        await input.Press([new KeyCombo("a", KeyModifier.Control)], ct);
        await Task.Delay(15, ct);
        if (action.Text.Length == 0) await input.Press([new KeyCombo("backspace")], ct);
        else await TypeGuarded(action.Text, field, action, ct);
    }

    private static async Task<LiveReader.Field?> FocusWithoutClicking(ResolvedElement e)
    {
        if (!await LiveReader.SetFocus(e.Live)) return null;
        await Task.Delay(20);
        var field = await LiveReader.FocusedField();
        return SetFocusCheck.FocusLanded(field.Role, await LiveReader.Relation(field.Element, e.Live)) ? field : null;
    }

    private static async Task<LiveReader.Field> FocusAfterClick(Resolved target, Target t, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + FocusTimeoutMs;
        while (true)
        {
            bool late = Environment.TickCount64 >= deadline;
            var field = await LiveReader.FocusedField();
            ct.ThrowIfCancellationRequested();
            var relation = target.Element is null ? SetFocusCheck.Relation.Unknown : await LiveReader.Relation(field.Element, target.Element.Live);
            var d = SetFocusCheck.Decide(target.Element is not null, field.Role, relation, late, t.ShortDescription);
            if (d.Proceed) return field;
            if (d.Refusal is { } refusal) throw new Failed(refusal);
            await Task.Delay(25, ct);
        }
    }

    // ---- Keyboard

    /// Hands the keyboard back if Glide's bar has it, and makes sure keys reach the app they were planned for.
    private async Task PrepareKeyboard(CancellationToken ct)
    {
        if (WindowTools.OwnWindowInFront)
        {
            if (!await WindowTools.HandBackFocus()) throw new Failed("no app window is in front to type into; open or click one first");
            await Task.Delay(40, ct);
        }
        await InputController.WaitForModifiersUp(ct);
        var front = WindowTools.Describe(Win32.GetForegroundWindow());
        if (KeyboardTarget.IsUnseenSystemPrompt(front?.AppId, perception.Last?.AppId)) throw new Failed(KeyboardTarget.SystemPromptMessage(front?.Name));
        if (ActiveHold() is not { } h) { RefuseElevated(); return; }
        long deadline = Environment.TickCount64 + (h.Refused ? 0 : 800);
        while (true)
        {
            front = WindowTools.Describe(Win32.GetForegroundWindow());
            switch (KeyboardTarget.Decide(h.Pid, front?.Pid, WindowTools.OwnPid, Environment.TickCount64 >= deadline))
            {
                case KeyboardTarget.Verdict.Proceed: hold = null; RefuseElevated(); return;
                case KeyboardTarget.Verdict.Refuse:
                    hold = h with { Refused = true };
                    throw new Failed(KeyboardTarget.RefusalMessage(front?.Name, h.Name));
            }
            await Task.Delay(25, ct);
        }
    }

    private KeyboardTarget.Hold? ActiveHold()
        => hold is not null && hold.IsStale(perception.Last?.Timestamp, generation, Environment.TickCount64) ? hold = null : hold;

    /// Windows silently drops input sent to an administrator's window, so say it instead.
    private static void RefuseElevated()
    {
        if (WindowTools.Describe(WindowTools.Target()) is { Elevated: true } a)
            throw new Failed($"{a.Name} runs as administrator, and Windows blocks Wlide's input to it; the user has to do this step, or start Wlide as administrator");
    }

    private static string FrontName() => WindowTools.Describe(WindowTools.Target())?.Name ?? "the app";

    /// Types in parts, so that each part after a Tab or Enter checks the field it lands in, and each Enter checks what it presses.
    private async Task TypeGuarded(string text, LiveReader.Field first, GlideAction action, CancellationToken ct)
    {
        var parts = FocusParts(text.Replace("\r\n", "\n").Replace('\r', '\n'));
        var field = first;
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                field = await FieldAfter(parts[i - 1], field, ct);
                Announce(action, TypeDescription(parts[i], field));
                await CheckPasswordField(field, ct);
            }
            await PrepareKeyboard(ct);
            int newline = parts[i].IndexOf('\n');
            if (newline < 0) { await input.Type(parts[i], ct); continue; }
            if (newline > 0)
            {
                await input.Type(parts[i][..newline], ct);
                await Task.Delay(20, ct);
            }
            await CheckLiveKey("return", ct);
            await input.Type(parts[i][newline..], ct);
        }
        await Task.Delay(10, ct);
    }

    private static List<string> FocusParts(string text)
    {
        var parts = new List<string>();
        int start = 0;
        for (int i = 1; i < text.Length; i++)
            if (text[i - 1] is '\t' or '\n' && text[i] is not ('\t' or '\n')) { parts.Add(text[start..i]); start = i; }
        if (start < text.Length) parts.Add(text[start..]);
        return parts;
    }

    /// The focus after a part that ended in Tab or Enter: give it a moment to move.
    private static async Task<LiveReader.Field> FieldAfter(string part, LiveReader.Field previous, CancellationToken ct)
    {
        if (previous.Role == "AXTextArea" || !(part.Contains('\t') || previous.Role is "AXTextField" or "AXComboBox")) return await LiveReader.FocusedField();
        long deadline = Environment.TickCount64 + 250;
        while (true)
        {
            await Task.Delay(15, ct);
            var f = await LiveReader.FocusedField();
            if (!f.IsSame(previous) || Environment.TickCount64 >= deadline) return f;
        }
    }

    private async Task PressChecked(IReadOnlyList<KeyCombo> combos, CancellationToken ct)
    {
        var pending = new List<KeyCombo>();
        foreach (var c in combos)
        {
            if (LiveKeyCheck.IsGuarded(c))
            {
                if (pending.Count > 0)
                {
                    await input.Press(pending, ct);
                    pending.Clear();
                    await Task.Delay(20, ct); // let the focus follow the keys before reading it
                }
                await CheckLiveKey(c.Key, ct);
            }
            pending.Add(c);
        }
        await input.Press(pending, ct);
        await Task.Delay(15, ct);
    }

    /// Holds keys and mouse buttons for a time, or keeps them down. Lets go at once when the task stops, the user takes
    /// over, or another window comes to the front.
    private async Task HoldDown(GlideAction.Hold action, CancellationToken ct)
    {
        Announce(action, action.At is null ? action.ShortDescription : action.ShortDescription.Replace(" on " + action.At.ShortDescription, " on " + Phrase(action.At)));
        foreach (var c in action.Combos)
            if (GuardedActions.KeyQuestion(c, FrontName()) is { } q) await RequireExactApproval(q, ct);
        if (action.At is null || action.Combos.Count > 0) await PrepareKeyboard(ct); else RefuseElevated();
        foreach (var c in action.Combos.Where(LiveKeyCheck.IsGuarded)) await CheckLiveKey(c.Key, ct);
        using (action.At is { } at ? await PressPlace(at, ct) : null)
        {
            // Without a target the model may not know what is under the pointer.
            if (action is { Button: MouseButton.Left, At: null } && await LiveReader.At(WindowTools.Cursor) is { } under && RiskGate.RiskyLabel(under) is { } label)
                await RequireExactApproval($"Click “{label}” in {FrontName()}?", ct);
            ct.ThrowIfCancellationRequested();
            if (action.Keep)
            {
                InputController.Keep(action);
                await Task.Delay(35, ct); // a press on a background window brings it to the front
                keptWindow = Win32.GetForegroundWindow();
                keptWatch.Tick -= WatchKept;
                keptWatch.Tick += WatchKept;
                keptWatch.Start();
                return;
            }
            nint window = Win32.GetForegroundWindow();
            long began = Environment.TickCount64;
            string? stopped = await input.Hold(action, () =>
            {
                if (paused) return "the user took over";
                nint now = Win32.GetForegroundWindow();
                if (now == 0 || now == window) return null;
                if (action.Button is not null && Environment.TickCount64 - began < 300) { window = now; return null; } // the press itself brought it forward
                return "another window came to the front";
            }, ct);
            if (stopped is not null) throw new Failed($"let go early because {stopped}; look again");
            await Task.Delay(35, ct);
        }
    }

    private async Task<IDisposable?> PressPlace(Target at, CancellationToken ct)
    {
        var r = await ResolveEnabled(at, ct);
        var pass = PassThrough([r.Point]);
        await GlideTo(r.Point, ct);
        return pass;
    }

    private async Task CheckLiveKey(string key, CancellationToken ct)
    {
        nint window = Win32.GetForegroundWindow();
        var target = await LiveReader.KeyTarget(key, window);
        ct.ThrowIfCancellationRequested();
        if (target is null || LiveKeyCheck.Question(key, target, FrontName()) is not { } q) return;
        if (precedingConfirm is not null && q.IsCovered(precedingConfirm)) return;
        if (lastExactApproval is { } last && Environment.TickCount64 - last.At < ApprovalWindowMs && q.IsCovered(last.Question)) { lastExactApproval = null; return; }
        await Ask(q.Text, ct);
        lastExactApproval = null;
        await PrepareKeyboard(ct);
    }

    private static string TypeDescription(string text, LiveReader.Field f) => f.Security switch
    {
        LiveReader.Security.Secure => "Type into a password field",
        LiveReader.Security.Unknown => "Type into the focused field",
        _ => $"Type “{text.TruncatedForDisplay(40)}”",
    };

    // ---- open

    private async Task Open(GlideAction.Open action, CancellationToken ct)
    {
        Announce(action, $"Open {action.What.TruncatedForDisplay(48)}");
        string? note = null;
        // In the current tab, like typing in the address bar. While keys are held for another app, no keys.
        if (AppLauncher.WebUrl(action.What) is { } url && ActiveHold() is null && AppLauncher.FrontBrowser() is { } browser)
        {
            if (await OpenInCurrentTab(url, browser, ct))
            {
                AddFeedback($"opened {url.AbsoluteUri.TruncatedForDisplay(80)} in the current {browser.Name} tab");
                return;
            }
            note = " (the address bar didn't take focus, so it opened in a new tab)";
        }
        var r = await Launcher.Open(action.What, q => RequireExactApproval(q, ct), ct);
        ct.ThrowIfCancellationRequested();
        OpenedAppPid = r.Pid;
        hold = r.NotInFront && r.Pid is { } pid ? new(pid, r.Name, perception.Last?.Timestamp, generation, Environment.TickCount64) : null;
        AddFeedback(r.Message + note + (hold is null ? "" : "; keys wait for it and are refused if another app stays in front"));
    }

    private async Task<bool> OpenInCurrentTab(Uri url, WindowApp browser, CancellationToken ct)
    {
        await PrepareKeyboard(ct);
        await input.Press([new KeyCombo("l", KeyModifier.Control)], ct);
        long deadline = Environment.TickCount64 + 500;
        while (true)
        {
            await Task.Delay(25, ct);
            var f = await LiveReader.FocusedField();
            if (f.Element is not null)
            {
                bool samePid = Uia.Get(f.Element, AutomationElement.ProcessIdProperty, 0) == browser.Pid;
                if (AddressBarCheck.Accepts(f.Role, f.Role is "AXTextField" or "AXComboBox" ? await LiveReader.IsInsideWebArea(f.Element) : null, samePid)) break;
            }
            if (Environment.TickCount64 >= deadline) return false;
        }
        await input.Type(url.AbsoluteUri, ct);
        await input.Press([new KeyCombo("return")], ct);
        return true;
    }

    // ---- Targets

    private async Task<Resolved> ResolveEnabled(Target target, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + (long)ElementCheck.EnabledWait.TotalMilliseconds;
        while (true)
        {
            try { return await Resolve(target, true); }
            catch (DisabledTarget e) { if (Environment.TickCount64 >= deadline) throw new Failed(e.Message); }
            await Task.Delay(ElementCheck.EnabledPoll, ct);
        }
    }

    private sealed class DisabledTarget(string message) : Exception(message);

    /// The live position of a target, after checking that it is still what the model saw.
    private async Task<Resolved> Resolve(Target target, bool requireEnabled)
    {
        if (target is Target.Point p)
        {
            var at = perception.Canvas.ToScreen(p.P);
            return WindowTools.OnAnyDisplay(at) ? new(at, null) : throw new Failed($"{p.ShortDescription} is outside the screen");
        }
        int id = ((Target.Element)target).Id;
        var e = perception.Resolve(id) ?? throw new Failed($"#{id} is no longer on screen; look again");
        var live = await LiveReader.Refresh(e.Live) ?? throw new Failed($"#{id} is no longer on screen; look again");
        if (live.Frame.IsEmpty) throw new Failed($"#{id} is no longer on screen; look again");
        if (requireEnabled && ElementCheck.DisabledRefusal(live.Role, live.Enabled, id, live.Label) is { } disabled) throw new DisabledTarget(disabled);
        string shownRole = e.Info.IsMenuBarItem ? "AXMenuItem" : e.Info.Role;
        if (live.Role != shownRole && !(RiskGate.CommittingRoles.Contains(live.Role) == RiskGate.CommittingRoles.Contains(shownRole) && live.IsTextInput == e.Info.IsTextInput))
            throw new Failed($"#{id} changed since you looked (it is now a different kind of element); look again");
        if (ElementCheck.LabelChangeMatters(e.Info.Role, e.Info.Label, live.Label))
            throw new Failed($"#{id} changed from “{e.Info.Label.TruncatedForDisplay(30)}” to “{live.Label.TruncatedForDisplay(30)}”; look again");
        // The visible part inside its window: a long list row's center may be scrolled out of view.
        var frame = live.Frame.Intersection(WindowTools.Frame(e.Window));
        if (frame.IsEmpty) frame = live.Frame;
        if (!WindowTools.OnAnyDisplay(frame.Center)) throw new Failed($"#{id} is off screen; scroll it into view or look again");
        CheckCovered(id, frame.Center, e.Window);
        return new(frame.Center, e);
    }

    /// Another window may have come up over the target since the model looked.
    private static void CheckCovered(int id, PointD at, nint window)
    {
        nint top = Win32.GetAncestor(Win32.WindowFromPoint(new() { X = (int)at.X, Y = (int)at.Y }), Win32.GA_ROOT);
        if (top == 0 || top == window || WindowTools.IsOwn(top)) return; // clicks pass through Glide's own windows
        if (Win32.GetAncestor(top, Win32.GA_ROOTOWNER) == window && Win32.IsWindowEnabled(window)) return; // a tool window or popup of the same window
        if (!Win32.IsWindowEnabled(window)) throw new Failed($"#{id} is behind an open dialog; use the dialog's buttons or close it, then look again");
        if (WindowTools.IsAppWindow(top) || TreeReader.IsDialog(top))
            throw new Failed($"#{id} is covered by {(WindowTools.Title(top) is { Length: > 0 } t ? $"the window “{t.TruncatedForDisplay(30)}”" : "another window")}; look again");
    }

    private string Phrase(Target target)
    {
        if (target is not Target.Element e) return target.ShortDescription;
        if (perception.Resolve(e.Id)?.Info is not { } info) return $"#{e.Id}";
        string label = info.Label.Trim();
        return label.Length > 0 ? $"“{label.TruncatedForDisplay(32)}”" : $"{ObservationFormatter.RoleName(info.Role, info.Subrole)} #{e.Id}";
    }

    private static string Verb(GlideAction.Click c) => (c.Button, c.Count) switch
    {
        (MouseButton.Right, _) => "Right-click", (MouseButton.Middle, _) => "Middle-click", (_, 2) => "Double-click", (_, >= 3) => "Triple-click", _ => "Click",
    };

    // ---- Drawings

    private async Task Draw(GlideAction action, Annotation a)
    {
        Announce(action, action.ShortDescription);
        var canvas = perception.Canvas;
        RectD? rect = null;
        if (a.Rect is { } r) rect = canvas.ToScreen(r);
        else if (a.Target is Target.Element e)
        {
            var el = perception.Resolve(e.Id) ?? throw new Failed($"#{e.Id} is no longer on screen; look again");
            rect = (await LiveReader.Refresh(el.Live))?.Frame ?? el.Info.Frame;
        }
        else if (a.Target is Target.Point p) rect = new RectD(canvas.ToScreen(p.P).X, canvas.ToScreen(p.P).Y, 0, 0).Inflate(24);
        overlay.Show(a.Kind, rect, [.. a.Points.Select(canvas.ToScreen)], a.Label, Color(a.Color));
    }

    private static string? Color(string? raw)
    {
        string name = raw?.Trim().ToLowerInvariant() ?? "";
        if (name.StartsWith('#') && name.Length is 4 or 7 && name[1..].All(Uri.IsHexDigit)) return name.Length == 7 ? name : $"#{name[1]}{name[1]}{name[2]}{name[2]}{name[3]}{name[3]}";
        return name switch
        {
            "red" => "#E5484D", "orange" => "#F76B15", "yellow" => "#FFC53D", "green" => "#30A46C", "blue" => "#0090FF", "purple" => "#8E4EC6", "pink" => "#E93D82",
            "white" => "#FFFFFF", "black" => "#111111", "gray" or "grey" => "#8B8D98", "cyan" => "#00A2C7", "teal" => "#12A594", "indigo" => "#3E63DD", "brown" => "#AD7F58", "mint" => "#86EAD4",
            _ => null,
        };
    }

    // ---- Approvals

    private async Task CheckPasswordField(LiveReader.Field f, CancellationToken ct)
    {
        if (f.Security == LiveReader.Security.NotSecure) return;
        if (precedingConfirm is not null && PasswordCheck.ConfirmCovers(precedingConfirm)) return;
        long now = Environment.TickCount64;
        approvedPasswordFields.RemoveAll(a => now - a.At >= ApprovalWindowMs);
        if (f.Id.Length > 0 && approvedPasswordFields.Any(a => a.Id.AsSpan().SequenceEqual(f.Id))) return;
        await Ask(f.Security == LiveReader.Security.Secure ? "Type into a password field?" : "Type into a field that may be a password field?", ct);
        lastExactApproval = null;
        if (f.Id.Length > 0) approvedPasswordFields.Add((f.Id, Environment.TickCount64));
    }

    /// Approval with Glide's own question: a model-written `confirm` doesn't stand in for it, unless it is the same text.
    private async Task RequireExactApproval(string question, CancellationToken ct)
    {
        if (lastExactApproval is { } last && last.Question == question && Environment.TickCount64 - last.At < ApprovalWindowMs) return;
        await Ask(question, ct);
        lastExactApproval = (question, Environment.TickCount64);
    }

    private async Task Ask(string question, CancellationToken ct)
    {
        // Nobody can answer well with Shift down, and a pressed button would let go wherever the pointer went.
        LetGoBecause("the user was asked something");
        bool approved = Delegate is not null && await Delegate.ExecutorNeedsConfirmation(question);
        ct.ThrowIfCancellationRequested();
        if (!approved) throw new Declined(question);
    }
}
