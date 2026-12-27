using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Glide.App.Actuation;
using Glide.App.Native;
using Glide.App.Settings;
using Glide.Core;

namespace Glide.App.UI;

/// The floating bar at the top of the screen: a small "Ask Glide" capsule at rest that grows while you type, talk, or a
/// task runs. It never takes the keyboard on its own, so an Enter meant for another app can't approve a question.
internal sealed class CommandBar : Window, IAgentUI
{
    public Action<string>? OnSubmit;
    public Action? OnStop, OnToggleVoice, OnOpenSettings, OnRetry, OnOpenThoughts;
    public Action<string>? OnPickModel;
    public Func<IReadOnlyList<ModelMenuSection>>? ModelMenu;
    public Func<string>? CurrentModel;
    /// Leaves a company out of the AI menu, or puts it back.
    public Action<string, bool>? OnHideCompany;
    public Action? OnCancelVoice, OnOpenMemory;
    /// A question appeared, or is gone.
    public Action<bool>? OnQuestion;
    /// Seconds to wait after an answer given with the mouse; 0 = don't.
    public Func<int>? AnswerCountdown;
    public Action<BarAnchor>? OnAnchorChanged;

    private const double RestWidth = 232, OpenWidth = 540, Pad = 24;
    private enum Outcome { None, Done, Stopped }

    // State
    private AgentPhase phase = AgentPhase.Idle;
    private readonly List<(bool FromUser, string Text)> messages = [];
    private string? activity, error, hint, transcript, confirmText;
    private TaskCompletionSource<bool>? confirmation;
    private long confirmShownAt, taskStartedAt, lastEscape;
    private bool listening, minimized, minimizedBeforeReturn, stopRequested, escapeArmed;
    private Outcome outcome;
    private double finishedSecondsLeft;
    private BarAnchor anchor;
    private string modelName = "";

    // Parts
    private readonly Border card;
    private readonly TextBox field;
    private readonly TextBlock placeholder, headline, elapsed, confirmLabel, errorLabel, footnote, glyph;
    private readonly System.Windows.Controls.Image picture;
    private readonly Button iconButton, mic, stop, model, thoughts, memory;
    private readonly Button yes, no;
    private readonly StackPanel answers;
    private readonly StackPanel conversation, confirmPanel, errorPanel, footer;
    private readonly ScrollViewer conversationScroll;
    private readonly StackPanel wave;
    private readonly Rectangle[] bars = new Rectangle[5];
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(200) };

    public CommandBar(BarAnchor anchor, bool hideFromCapture)
    {
        this.anchor = anchor;
        Title = Brand.Name;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = OpenWidth + Pad * 2;
        SizeToContent = SizeToContent.Height;
        FontFamily = Theme.Font;
        FontSize = 14;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        glyph = Symbol("\uE8B0", 16); // a pointer
        picture = new System.Windows.Controls.Image { Width = 20, Height = 20 };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        var face = new Grid();
        face.Children.Add(glyph);
        face.Children.Add(picture);
        iconButton = BarButton(face, "Minimize Wlide", () => { if (IsBusyOrIdleMinimizable) Minimize(); });
        field = new TextBox { BorderThickness = new(0), Background = Brushes.Transparent, Padding = new(0), VerticalContentAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxHeight = 96, AcceptsReturn = false, FocusVisualStyle = null };
        AutomationProperties.SetName(field, "Ask Wlide");
        placeholder = new TextBlock { Text = "Ask Wlide", IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        headline = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        AutomationProperties.SetLiveSetting(headline, AutomationLiveSetting.Polite);
        elapsed = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 4, 0), FontSize = 12 };
        wave = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 6, 0) };
        for (int i = 0; i < bars.Length; i++) wave.Children.Add(bars[i] = new Rectangle { Width = 3, Height = 4, RadiusX = 1.5, RadiusY = 1.5, Margin = new(1.5, 0, 1.5, 0) });
        mic = BarButton(Symbol("\uE720", 16), "Talk to Wlide (Ctrl+D)", () => OnToggleVoice?.Invoke());
        stop = BarButton(new TextBlock { Text = "Stop", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new(10, 0, 10, 0) }, "Stop the task (Esc, Esc)", RequestStop);
        stop.Width = double.NaN;
        stop.Tag = "danger";

        var input = new Grid();
        input.Children.Add(placeholder);
        input.Children.Add(field);
        input.Children.Add(headline);
        var top = new DockPanel { MinHeight = 44, Margin = new(6, 0, 6, 0), LastChildFill = true };
        Dock(top, iconButton, System.Windows.Controls.Dock.Left);
        Dock(top, stop, System.Windows.Controls.Dock.Right);
        Dock(top, mic, System.Windows.Controls.Dock.Right);
        Dock(top, elapsed, System.Windows.Controls.Dock.Right);
        Dock(top, wave, System.Windows.Controls.Dock.Right);
        top.Children.Add(input);

        conversation = new StackPanel();
        conversationScroll = new ScrollViewer { Content = conversation, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(16, 2, 10, 10), Focusable = false };

        confirmLabel = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
        confirmPanel = new StackPanel { Margin = new(16, 4, 16, 14) };
        confirmPanel.Children.Add(confirmLabel);
        confirmPanel.Children.Add(answers = Row(no = TextButton("Cancel", false, () => AnswerWithButton(false)), yes = TextButton("Continue", true, () => AnswerWithButton(true))));
        errorLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
        errorPanel = new StackPanel { Margin = new(16, 4, 16, 14) };
        errorPanel.Children.Add(errorLabel);
        errorPanel.Children.Add(Row(TextButton("Settings", false, () => OnOpenSettings?.Invoke()), TextButton("Try again", true, () => OnRetry?.Invoke())));

        footnote = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        model = BarButton(new TextBlock { FontSize = 12, Margin = new(8, 0, 8, 0) }, "Choose the AI model", ShowModelMenu);
        model.Width = double.NaN;
        model.Height = 26;
        footer = new StackPanel { Margin = new(16, 0, 10, 8) };
        var footerRow = new DockPanel();
        thoughts = BarButton(new TextBlock { Text = "Open thought process", FontSize = 12, Margin = new(8, 0, 8, 0) }, "Open thought process", () => OnOpenThoughts?.Invoke());
        thoughts.Width = double.NaN;
        thoughts.Height = 26;
        memory = BarButton(new TextBlock { Text = "Memory", FontSize = 12, Margin = new(8, 0, 8, 0) }, "Open memory", () => OnOpenMemory?.Invoke());
        memory.Width = double.NaN;
        memory.Height = 26;
        Dock(footerRow, model, System.Windows.Controls.Dock.Right);
        Dock(footerRow, thoughts, System.Windows.Controls.Dock.Right);
        Dock(footerRow, memory, System.Windows.Controls.Dock.Right);
        footerRow.Children.Add(footnote);
        footer.Children.Add(footerRow);

        var stack = new StackPanel();
        foreach (UIElement e in new UIElement[] { top, confirmPanel, errorPanel, conversationScroll, footer }) stack.Children.Add(e);
        card = new Border
        {
            Child = stack, CornerRadius = new(22), BorderThickness = new(1), Width = RestWidth, Margin = new(Pad, 10, Pad, Pad), HorizontalAlignment = HorizontalAlignment.Center,
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Opacity = 0.28, Direction = 270 },
        };
        Content = card;

        field.TextChanged += (_, _) => { if (field.Text.Length > 0) { outcome = Outcome.None; escapeArmed = false; } Refresh(); };
        field.PreviewKeyDown += FieldKey;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; OnToggleVoice?.Invoke(); } };
        card.MouseEnter += (_, _) => Refresh();
        card.MouseLeave += (_, _) => Refresh();
        card.MouseLeftButtonDown += CardPressed;
        Activated += (_, _) => Refresh();
        Deactivated += (_, _) => { escapeArmed = false; Refresh(); };
        tick.Tick += (_, _) => Tick();
        countdown.Tick += (_, _) => CountDown();
        SourceInitialized += (_, _) => Theme.MakeAuxiliary(this, false, hideFromCapture);
        SystemEventsHook();
        Brand.Changed += Rebrand;
        Closed += (_, _) => Brand.Changed -= Rebrand;
        Rebrand();
        Refresh();
    }

    private void Rebrand()
    {
        Title = Brand.Name;
        AutomationProperties.SetName(field, "Ask " + Brand.Name);
        foreach (var (b, text) in new[] { (iconButton, "Minimize " + Brand.Name), (mic, $"Talk to {Brand.Name} (Ctrl+D)") }) { b.ToolTip = text; AutomationProperties.SetName(b, text); }
        picture.Source = Brand.Image;
        Refresh();
    }

    private void SystemEventsHook()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.BeginInvoke(() => Place());
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(Refresh);
    }

    // ---- Public surface

    public bool HasPendingConfirmation => confirmation is not null;
    private bool Busy => phase.IsBusy;
    private bool IsBusyOrIdleMinimizable => !HasPendingConfirmation;

    /// Shows the bar on the display with the pointer, and puts the cursor in it.
    public void FocusInput()
    {
        minimized = minimizedBeforeReturn = false;
        ShowBar();
        InputController.Nudge();
        Activate();
        Win32.SetForegroundWindow(Theme.Handle(this));
        field.Focus();
        Keyboard.Focus(field);
        Refresh();
    }

    /// Shows the bar without giving it the keyboard.
    public void ShowForVoice()
    {
        minimized = minimizedBeforeReturn = false;
        ShowBar();
    }

    public void ShowBar()
    {
        if (!IsVisible)
        {
            Show();
            tick.Start();
        }
        Place(WindowTools.DisplayAt(WindowTools.Cursor));
        Refresh();
    }

    public void Minimize()
    {
        minimized = true;
        minimizedBeforeReturn = false;
        HideBar();
    }

    private void HideBar()
    {
        bool hadFocus = IsActive;
        Hide();
        tick.Stop();
        if (hadFocus) _ = WindowTools.HandBackFocus();
    }

    public void SetModelName(string name) { modelName = name; Refresh(); }
    public void SetHint(string? text) { hint = text; Refresh(); }
    public void SetListening(bool on) { listening = on; if (!on) transcript = null; Refresh(); }
    public void SetTranscript(string? text) { transcript = text; Refresh(); }

    public void SetLevel(double level)
    {
        if (!IsVisible) return;
        for (int i = 0; i < bars.Length; i++)
        {
            double shape = 1 - Math.Abs(i - 2) * 0.22;
            bars[i].Height = 4 + 18 * Math.Clamp(level * shape * (0.8 + Random.Shared.NextDouble() * 0.4), 0, 1);
        }
    }

    /// A short message that goes away by itself.
    public void Tell(string text)
    {
        if (Busy) return;
        if (!IsVisible) { minimized = true; ReturnFromMinimized(); }
        (notice, noticeUntil) = (Brand.T(text), Environment.TickCount64 + 7000);
        Refresh();
    }
    private string? notice;
    private long noticeUntil;

    public void NoteStopRequested() => stopRequested = true;

    // ---- IAgentUI

    public void AgentTaskStarted(string instruction)
    {
        messages.Clear();
        messages.Add((true, instruction));
        (error, activity, outcome, stopRequested, escapeArmed) = (null, null, Outcome.None, false, false);
        taskStartedAt = Environment.TickCount64;
        Refresh();
    }

    /// A new instruction while a task runs.
    public void NoteSteer(string text) { messages.Add((true, text)); Refresh(); }

    public void AgentPhaseChanged(AgentPhase p)
    {
        bool wasBusy = Busy;
        phase = p;
        if (p.Kind != AgentPhaseKind.Confirming) Answer(false);
        if (wasBusy && p.Kind == AgentPhaseKind.Idle)
        {
            outcome = stopRequested ? Outcome.Stopped : Outcome.Done;
            string last = messages.Count > 0 && !messages[^1].FromUser ? messages[^1].Text : "";
            finishedSecondsLeft = Math.Clamp(5 + last.Length * 0.06, 8, 30);
            if (minimized && last.Length > 0 && !stopRequested) ReturnFromMinimized();
        }
        Refresh();
    }

    public void AgentActivity(string? text) { activity = text; Refresh(); }

    public void AgentSaid(string text)
    {
        messages.Add((false, text));
        if (messages.Count > 30) messages.RemoveAt(0);
        Refresh();
    }

    public void AgentError(string text)
    {
        error = text;
        outcome = Outcome.None;
        if (minimized) ReturnFromMinimized();
        Refresh();
    }

    /// Takes back a message that is no longer true.
    public void ClearError(string? text = null) { if (error is not null && (text is null || error == text)) { error = null; Refresh(); } }

    public void AgentMetrics(TurnMetrics m) { }

    public Task<bool> AgentConfirm(string question)
    {
        Answer(false);
        confirmText = question;
        confirmShownAt = Environment.TickCount64;
        confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = confirmation.Task;
        OnQuestion?.Invoke(true);
        if (!IsVisible) ReturnFromMinimized();
        System.Media.SystemSounds.Asterisk.Play();
        Refresh();
        return task;
    }

    private void ReturnFromMinimized()
    {
        minimizedBeforeReturn = minimized;
        minimized = false;
        ShowBar();
    }

    private void Answer(bool approved)
    {
        var c = confirmation;
        confirmation = null;
        confirmText = null;
        chosen = null;
        countdown.Stop();
        if (c is not null) OnQuestion?.Invoke(false);
        c?.TrySetResult(approved);
        Refresh();
    }

    // An answer given with the mouse waits a moment before Wlide goes on, so your hand can leave the mouse.
    private readonly DispatcherTimer countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool? chosen;
    private int secondsLeft;

    private void AnswerWithButton(bool approved)
    {
        if (confirmation is null || chosen is not null) return;
        int seconds = InputManager.Current.MostRecentInputDevice is KeyboardDevice ? 0 : AnswerCountdown?.Invoke() ?? 0;
        if (seconds <= 0) { Answer(approved); return; }
        (chosen, secondsLeft) = (approved, seconds);
        countdown.Start();
        Refresh();
    }

    private void CountDown()
    {
        if (chosen is not { } approved || --secondsLeft > 0) { Refresh(); return; }
        Answer(approved);
    }

    /// With one of the answer keys, from any app.
    public void AnswerWithKey(bool approved)
    {
        // A key already on its way when the question appeared must not approve it.
        if (!HasPendingConfirmation || (approved && (chosen is not null || Environment.TickCount64 - confirmShownAt < 400))) return;
        Answer(approved);
    }

    public void ShowAnswerKeys(string? yesKey, string? noKey)
    {
        foreach (var (b, text, key) in new[] { (yes, "Continue", yesKey), (no, "Cancel", noKey) })
            ((TextBlock)b.Content).Text = key is null ? text : $"{text}  ({key})";
    }

    // ---- Input

    private void FieldKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)
        {
            e.Handled = true;
            string text = field.Text.Trim();
            if (HasPendingConfirmation && text.Length == 0)
            {
                // An Enter already on its way when the question appeared must not approve it.
                if (chosen is null && Environment.TickCount64 - confirmShownAt >= 400) Answer(true);
                return;
            }
            if (text.Length == 0) return;
            if (HasPendingConfirmation) Answer(false); // Typing something else declines, and the words become a new instruction.
            field.Clear();
            OnSubmit?.Invoke(text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (HasPendingConfirmation) Answer(false);
            else if (listening) OnCancelVoice?.Invoke();
            else if (Busy)
            {
                // While a task runs the app-wide double Escape stops it too; this shows the hint.
                if (escapeArmed && Environment.TickCount64 - lastEscape <= 1000) RequestStop();
                else { escapeArmed = true; lastEscape = Environment.TickCount64; Refresh(); }
            }
            else if (field.Text.Length > 0) field.Clear();
            else if (error is not null) { error = null; Refresh(); }
            else if (outcome != Outcome.None) Collapse();
            else HideBar();
        }
    }

    private void RequestStop()
    {
        stopRequested = true;
        escapeArmed = false;
        OnStop?.Invoke();
    }

    private void Collapse()
    {
        outcome = Outcome.None;
        messages.Clear();
        if (minimizedBeforeReturn) { minimizedBeforeReturn = false; Minimize(); }
        Refresh();
    }

    private void CardPressed(object sender, MouseButtonEventArgs e)
    {
        var before = (Left, Top);
        try { DragMove(); } catch (InvalidOperationException) { return; }
        if (Math.Abs(Left - before.Left) < 4 && Math.Abs(Top - before.Top) < 4) { FocusInput(); return; }
        // Snaps to the left, center or right third of the display it was dropped on.
        var f = WindowTools.Frame(Theme.Handle(this));
        var d = WindowTools.DisplayAt(f.Center);
        double third = (f.Center.X - d.Work.X) / d.Work.Width;
        anchor = third < 1 / 3.0 ? BarAnchor.Left : third > 2 / 3.0 ? BarAnchor.Right : BarAnchor.Center;
        OnAnchorChanged?.Invoke(anchor);
        Place(d);
    }

    private void Place(WindowTools.Display? on = null)
    {
        if (!IsVisible) return;
        nint h = Theme.Handle(this);
        var d = on ?? WindowTools.DisplayOf(h);
        double w = Width * d.Scale;
        double x = anchor switch { BarAnchor.Left => d.Work.X, BarAnchor.Right => d.Work.MaxX - w, _ => d.Work.X + (d.Work.Width - w) / 2 };
        Win32.SetWindowPos(h, -1, (int)x, (int)d.Work.Y, 0, 0, 0x0001 | 0x0010); // topmost, keep size, don't activate
        card.HorizontalAlignment = anchor switch { BarAnchor.Left => HorizontalAlignment.Left, BarAnchor.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Center };
    }

    private void Tick()
    {
        if (Busy) elapsed.Text = Elapsed();
        if (escapeArmed && Environment.TickCount64 - lastEscape > 1000) { escapeArmed = false; Refresh(); }
        if (notice is not null && Environment.TickCount64 > noticeUntil) { notice = null; if (outcome == Outcome.None) Collapse(); else Refresh(); }
        if (outcome != Outcome.None && !card.IsMouseOver && !IsActive && !listening)
        {
            finishedSecondsLeft -= tick.Interval.TotalSeconds;
            if (finishedSecondsLeft <= 0) Collapse();
        }
    }

    private string Elapsed()
    {
        var t = TimeSpan.FromMilliseconds(Environment.TickCount64 - taskStartedAt);
        return t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}:{t.Seconds:00}" : $"{t.Seconds}s";
    }

    private void ShowModelMenu()
    {
        var menu = new ContextMenu { PlacementTarget = model, Placement = PlacementMode.Bottom };
        bool showHidden = false, refilling = false;
        void Fill()
        {
            menu.Focusable = true;
            if (menu.IsOpen) menu.Focus(); // removing the item that has the keyboard would close the menu
            menu.Items.Clear();
            string current = CurrentModel?.Invoke() ?? "";
            var sections = ModelMenu?.Invoke() ?? [];
            foreach (var s in sections)
            {
                // The AI in use stays in the menu, whatever is hidden.
                var choices = s.Hidden ? s.Choices.Where(c => c.Id == current).ToList() : s.Choices;
                if (choices.Count == 0) continue;
                if (menu.Items.Count > 0) menu.Items.Add(new Separator());
                menu.Items.Add(Company(s));
                foreach (var c in choices)
                {
                    var item = new MenuItem { Header = c.MenuTitle.Replace("_", "__"), ToolTip = c.Detail, IsChecked = c.Id == current };
                    string id = c.Id;
                    item.Click += (_, _) => OnPickModel?.Invoke(id);
                    menu.Items.Add(item);
                }
            }
            var hidden = sections.Where(s => s.Hidden && s.Choices.All(c => c.Id != current)).ToList();
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            if (hidden.Count > 0)
            {
                var toggle = new MenuItem { Header = $"Hidden ({hidden.Count})  {(showHidden ? "▴" : "▾")}", StaysOpenOnClick = true };
                AutomationProperties.SetName(toggle, "Hidden companies");
                toggle.Click += (_, _) => { showHidden = !showHidden; Later(); };
                menu.Items.Add(toggle);
                if (showHidden) foreach (var s in hidden) menu.Items.Add(Company(s));
            }
            var more = new MenuItem { Header = "Settings…" };
            more.Click += (_, _) => OnOpenSettings?.Invoke();
            menu.Items.Add(more);
        }
        // Not while the clicked item is still handling its click. If the menu closes over it, it opens again.
        void Later()
        {
            refilling = true;
            Dispatcher.BeginInvoke(() =>
            {
                Fill();
                Dispatcher.BeginInvoke(() => { refilling = false; if (!menu.IsOpen) menu.IsOpen = true; }, DispatcherPriority.Input);
            });
        }
        menu.Closed += (_, _) => { if (refilling) Log.Info("bar", "The AI menu closed while it changed"); };

        // A company's name, with the eye on the far right that hides it or shows it again.
        MenuItem Company(ModelMenuSection s)
        {
            string what = (s.Hidden ? "Show " : "Hide ") + s.Title;
            void Toggle() { OnHideCompany?.Invoke(s.Id, !s.Hidden); Later(); }
            var eye = BarButton(Symbol(s.Hidden ? "\uE890" : "\uED1A", 14), what, Toggle);
            (eye.Width, eye.Height, eye.Focusable, eye.Margin) = (28, 26, false, new(16, 0, 0, 0));
            ((TextBlock)eye.Content).Foreground = Theme.Muted;
            var row = new DockPanel { Margin = new(12, 3, 6, 3), Background = Brushes.Transparent };
            Dock(row, eye, System.Windows.Controls.Dock.Right);
            row.Children.Add(new TextBlock { Text = s.Title, FontWeight = FontWeights.SemiBold, Foreground = Theme.Muted, VerticalAlignment = VerticalAlignment.Center });
            // The menu's own template leaves no way to reach its right edge.
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.ContentSourceProperty, "Header");
            var frame = new FrameworkElementFactory(typeof(Border));
            frame.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(MenuItem.Background)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            frame.AppendChild(content);
            var item = new MenuItem { Header = row, StaysOpenOnClick = true, Background = Brushes.Transparent, Template = new ControlTemplate(typeof(MenuItem)) { VisualTree = frame } };
            AutomationProperties.SetName(item, s.Title);
            item.GotKeyboardFocus += (_, _) => item.Background = Theme.Hover;
            item.LostKeyboardFocus += (_, _) => item.Background = Brushes.Transparent;
            // The name itself does nothing for the mouse; from the keyboard Enter is the eye.
            item.Click += (_, _) => { if (InputManager.Current.MostRecentInputDevice is KeyboardDevice) Toggle(); };
            return item;
        }
        Fill();
        menu.IsOpen = true;
    }

    // ---- Drawing the state

    private void Refresh()
    {
        if (card is null || footer is null) return;
        bool typing = field.Text.Length > 0, focused = IsActive, showsVoice = listening;
        bool open = focused || typing || Busy || showsVoice || HasPendingConfirmation || error is not null || outcome != Outcome.None || notice is not null;
        bool hover = card.IsMouseOver;

        card.Background = Theme.Surface;
        card.BorderBrush = Theme.Border;
        Foreground = field.Foreground = field.CaretBrush = headline.Foreground = Theme.Text;
        placeholder.Foreground = elapsed.Foreground = footnote.Foreground = Theme.Muted;
        foreach (var b in bars) b.Fill = Theme.Accent;
        foreach (var b in new[] { iconButton, mic, stop, model, thoughts, memory }) Paint(b);
        ((TextBlock)mic.Content).Foreground = listening ? Theme.Accent : Theme.Text;

        bool close = hover && !HasPendingConfirmation;
        picture.Visibility = Vis(Brand.HasOwnIcon && !close);
        glyph.Visibility = Vis(!Brand.HasOwnIcon || close);
        glyph.Text = close ? "\uE8BB" : "\uE8B0";
        glyph.Foreground = hover && !HasPendingConfirmation ? Theme.Muted : Theme.Accent;

        // While a task runs the headline shows the step; focusing the bar swaps it for the field, to steer.
        string? head = chosen is { } answer ? $"{(answer ? "Going on" : "Cancelled. Going on")} in {secondsLeft}…" : HasPendingConfirmation ? $"{Brand.Name} needs your OK" : showsVoice ? transcript ?? "Listening…" : Busy ? escapeArmed ? "Esc again to stop" : BusyHeadline()
            : outcome == Outcome.Done ? "Done" : outcome == Outcome.Stopped ? "Stopped" : error is not null ? "Something went wrong" : notice;
        answers.Visibility = Vis(chosen is null);
        bool showField = chosen is null && (typing || (focused && !showsVoice) || head is null);
        if (escapeArmed && !typing) showField = false;
        headline.Text = head ?? "";
        headline.FontWeight = HasPendingConfirmation || error is not null ? FontWeights.SemiBold : FontWeights.Normal;
        headline.Visibility = Vis(!showField);
        field.Opacity = showField ? 1 : 0;
        field.IsHitTestVisible = showField;
        placeholder.Text = HasPendingConfirmation ? "Enter to continue, or type something else" : Busy ? "Add to the task…" : "Ask " + Brand.Name;
        placeholder.Visibility = Vis(showField && !typing);

        elapsed.Visibility = Vis(Busy && !HasPendingConfirmation);
        if (Busy) elapsed.Text = Elapsed();
        stop.Visibility = Vis(Busy);
        wave.Visibility = Vis(showsVoice);

        confirmPanel.Visibility = Vis(HasPendingConfirmation);
        confirmLabel.Text = confirmText ?? "";
        errorPanel.Visibility = Vis(error is not null && !Busy);
        errorLabel.Text = Brand.T(error ?? "");

        conversation.Children.Clear();
        // The first message is the request itself; it stays visible so a glance tells what is going on.
        foreach (var (fromUser, text) in messages)
            conversation.Children.Add(new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 3, 0, 3), LineHeight = 20,
                Foreground = fromUser ? Theme.Muted : Theme.Text,
            });
        conversationScroll.Visibility = Vis(open && messages.Count > 0);
        conversationScroll.ScrollToEnd();

        footer.Visibility = Vis(focused || Busy || outcome != Outcome.None || (hint is not null && open));
        footnote.Text = (hint is null ? null : Brand.T(hint)) ?? (Busy ? "Esc twice stops the task" : "Enter to send, Ctrl+D to talk");
        footnote.Foreground = hint is null ? Theme.Muted : Theme.DangerText;
        ((TextBlock)model.Content).Text = modelName + "  ▾";

        double width = open ? OpenWidth : RestWidth;
        if (card.Tag is not double w || w != width)
        {
            card.Tag = width;
            if (Theme.ReduceMotion || !IsVisible) { card.BeginAnimation(WidthProperty, null); card.Width = width; }
            else card.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    private string BusyHeadline() => phase.Kind switch
    {
        AgentPhaseKind.Paused => "Paused while you use the mouse or keyboard",
        AgentPhaseKind.Starting => "Starting…",
        _ => activity ?? "Thinking…",
    };

    private static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    private static void Dock(DockPanel p, UIElement e, Dock side) { DockPanel.SetDock(e, side); p.Children.Add(e); }
    private static TextBlock Symbol(string code, double size) => new() { Text = code, FontFamily = Theme.Icons, FontSize = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    /// A flat button whose template only draws a rounded background.
    private static Button BarButton(UIElement content, string name, Action click)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(16));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var b = new Button { Content = content, Width = 32, Height = 32, Margin = new(2), Template = new ControlTemplate(typeof(Button)) { VisualTree = border }, ToolTip = name, Cursor = Cursors.Hand, BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        b.MouseEnter += (_, _) => Paint(b);
        b.MouseLeave += (_, _) => Paint(b);
        b.GotKeyboardFocus += (_, _) => Paint(b);
        b.LostKeyboardFocus += (_, _) => Paint(b);
        return b;
    }

    private static Button TextButton(string text, bool primary, Action click)
    {
        var b = BarButton(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 13, Margin = new(16, 0, 16, 0) }, text, click);
        b.Width = double.NaN;
        b.Height = 34;
        b.Margin = new(8, 0, 0, 0);
        b.Tag = primary ? "primary" : "secondary";
        b.Loaded += (_, _) => Paint(b);
        return b;
    }

    private static void Paint(Button b)
    {
        string kind = b.Tag as string ?? "";
        b.Background = kind switch { "danger" => Theme.Danger, "primary" => Theme.AccentFill, "secondary" => b.IsMouseOver ? Theme.Hover : Theme.Raised, _ => b.IsMouseOver ? Theme.Hover : Brushes.Transparent };
        b.Opacity = kind is "danger" or "primary" && b.IsMouseOver ? 0.88 : 1;
        b.BorderBrush = b.IsKeyboardFocused ? Theme.Accent : Brushes.Transparent;
        if (b.Content is TextBlock t && kind.Length > 0) t.Foreground = kind == "secondary" ? Theme.Text : Brushes.White;
        else if (b.Content is TextBlock m && b.Height == 26) m.Foreground = Theme.Muted;
    }

    /// Renders the bar in one state to a PNG (see --bar-snapshot).
    public void Snapshot(string path)
    {
        Refresh();
        UpdateLayout();
        var size = new Size(card.ActualWidth + Pad * 2, card.ActualHeight + Pad + 10);
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Theme.B(Theme.Dark ? "#FF3B4A5A" : "#FFC9D6DF"), null, new Rect(size));
            dc.DrawRectangle(new VisualBrush(card) { Stretch = Stretch.None, AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center }, null, new Rect(size));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(size.Width * 1.5), (int)(size.Height * 1.5), 144, 144, PixelFormats.Pbgra32);
        bmp.Render(v);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var f = System.IO.File.Create(path);
        enc.Save(f);
    }

    public void SetDraft(string text) => field.Text = text;
}
