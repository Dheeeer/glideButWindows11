using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Glide.Core;

namespace Glide.App.UI;

/// The thought process: the tasks on the left, and what the chosen one looked at, decided and did on the right. The
/// running task fills in live.
internal sealed class ThoughtsWindow : Window
{
    private readonly TaskRecorder recorder;
    private readonly ListBox list = new() { BorderThickness = new(0), Background = Brushes.Transparent };
    private readonly StackPanel steps = new() { Margin = new(24, 0, 24, 24) };
    private readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock title = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }, about = new() { Opacity = 0.7, Margin = new(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock counter = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, Opacity = 0.8 };
    private readonly Button deleteAll;
    private readonly DispatcherTimer later = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly Dictionary<TraceEntry, FrameworkElement> rows = [];
    private TaskTrace? shown;
    private bool listChanged, contentChanged, filling;

    public ThoughtsWindow(TaskRecorder recorder)
    {
        this.recorder = recorder;
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        FontFamily = Theme.Font;
        FontSize = 14;
        (Width, Height, MinWidth, MinHeight) = (860, Math.Min(640, SystemParameters.WorkArea.Height), 560, 360);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        AutomationProperties.SetName(list, "Tasks");
        AutomationProperties.SetName(counter, "Space used");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.SelectionChanged += (_, _) => { if (!filling && (list.SelectedItem as ListBoxItem)?.Tag is TaskTrace t) Open(t); };
        deleteAll = new Button { Content = "Delete all" };
        AutomationProperties.SetName(deleteAll, "Delete all thought processes");
        deleteAll.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Delete all saved thought processes? This can't be undone.", Title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK) recorder.DeleteAll();
        };

        var bottom = new DockPanel { Margin = new(14, 10, 12, 12) };
        DockPanel.SetDock(deleteAll, Dock.Right);
        bottom.Children.Add(deleteAll);
        bottom.Children.Add(counter);
        var left = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        left.Children.Add(bottom);
        left.Children.Add(list);
        var side = new Border { Child = left, BorderThickness = new(0, 0, 1, 0) };
        side.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");

        var head = new StackPanel { Margin = new(24, 16, 24, 8) };
        head.Children.Add(title);
        head.Children.Add(about);
        var right = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        right.Children.Add(head);
        scroll.Content = steps;
        right.Children.Add(scroll);

        var root = new Grid();
        root.ColumnDefinitions.Add(new() { Width = new(270) });
        root.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(right, 1);
        root.Children.Add(side);
        root.Children.Add(right);
        Content = root;

        // Steps can come many times a second: draw them in small batches.
        later.Tick += (_, _) =>
        {
            later.Stop();
            if (listChanged) FillList();
            if (contentChanged && shown is not null) FillSteps();
            UpdateCounter();
            listChanged = contentChanged = false;
        };
        void Heard(TaskTrace? t)
        {
            if (t is null || t.Ended is not null) listChanged = true;
            if (t is not null && t == shown) contentChanged = true;
            if (!later.IsEnabled) later.Start();
        }
        void Rebrand() { Title = $"{Brand.Name} thought process"; Brand.Apply(this); }
        Rebrand();
        recorder.Changed += Heard;
        Brand.Changed += Rebrand;
        Closed += (_, _) => { recorder.Changed -= Heard; Brand.Changed -= Rebrand; later.Stop(); };
        FillList();
        UpdateCounter();
    }

    private void UpdateCounter()
    {
        int n = recorder.Tasks.Count;
        counter.Text = $"{n} {(n == 1 ? "task" : "tasks")}, {TaskRecorder.SizeText(recorder.Bytes)}";
        deleteAll.IsEnabled = recorder.Tasks.Any(t => t != recorder.Current);
    }

    private void FillList()
    {
        // Somebody reading the newest task follows along to the next one; an older task stays open.
        bool follow = shown is null || !recorder.Tasks.Contains(shown) || (list.Items.Count > 0 && (list.Items[0] as ListBoxItem)?.Tag == shown);
        filling = true;
        list.Items.Clear();
        foreach (var t in recorder.Tasks)
        {
            var name = new TextBlock { Text = t.Title, TextTrimming = TextTrimming.CharacterEllipsis };
            var when = new TextBlock { Text = $"{When(t.Started)}, {(t == recorder.Current ? "running" : (t.Outcome ?? "").ToLowerInvariant())}", FontSize = 12, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
            var item = new ListBoxItem { Tag = t, ToolTip = t.Title, Padding = new(12, 7, 8, 8), Content = Column(name, when) };
            AutomationProperties.SetName(item, t.Title);
            list.Items.Add(item);
        }
        filling = false;
        var target = follow ? recorder.Tasks.FirstOrDefault() : shown;
        if (target is null) { Open(null); return; }
        list.SelectedItem = list.Items.Cast<ListBoxItem>().First(i => i.Tag == target);
        if (shown != target) Open(target); else FillSteps();
    }

    private static string When(DateTime t) => t.Date == DateTime.Today ? t.ToString("t") : t.Date == DateTime.Today.AddDays(-1) ? "Yesterday " + t.ToString("t") : t.ToString("d");

    private void Open(TaskTrace? t)
    {
        if (t is not null && t == shown) return;
        shown = t;
        rows.Clear();
        steps.Children.Clear();
        if (t is null)
        {
            title.Text = "No tasks yet";
            about.Text = "Give a task, and every step of it appears here.";
            return;
        }
        FillSteps();
        scroll.ScrollToTop();
    }

    private void FillSteps()
    {
        var t = shown!;
        title.Text = t.Title;
        about.Text = $"{t.Started:f}" + (t.Model.Length > 0 ? $", {Settings.ModelChoice.Named(t.Model).Name}" : "") + (t.Outcome is null ? ", running" : "");
        bool atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 24;
        for (int i = 0; i < t.Entries.Count; i++)
        {
            var e = t.Entries[i];
            if (rows.TryGetValue(e, out var old))
            {
                if (i < t.Entries.Count - 40 || (string?)old.Tag == State(e)) continue; // Only the latest steps still change.
                var fresh = Row(e);
                steps.Children[steps.Children.IndexOf(old)] = fresh;
                rows[e] = fresh;
            }
            else steps.Children.Add(rows[e] = Row(e));
        }
        if (atEnd && t == recorder.Current) scroll.ScrollToEnd();
    }

    private static string State(TraceEntry e) => $"{e.Status} {e.Ms} {e.Detail} {e.Text}";

    private static FrameworkElement Row(TraceEntry e)
    {
        var (icon, color, bold) = e.Kind switch
        {
            TraceKind.Instruction => ("\uE77B", null, true),
            TraceKind.Look => ("\uE7B3", null, false),
            TraceKind.Thought => ("\uE916", null, false),
            TraceKind.Why => ("\uEA80", "SystemFillColorAttentionBrush", false),
            TraceKind.Say => ("\uE8BD", null, false),
            TraceKind.Question => ("\uE897", "SystemFillColorCautionBrush", false),
            TraceKind.Error => ("\uE783", "SystemFillColorCriticalBrush", true),
            TraceKind.End => (e.Text == "Done" ? "\uE73E" : "\uE71A", e.Text == "Done" ? "SystemFillColorSuccessBrush" : null, true),
            TraceKind.Note => ("\uE946", null, false),
            _ => e.Status switch
            {
                TraceStatus.Failed => ("\uE711", "SystemFillColorCriticalBrush", false), TraceStatus.Skipped => ("\uE738", null, false),
                TraceStatus.Running => ("\uE768", "SystemFillColorAttentionBrush", false), _ => ("\uE73E", "SystemFillColorSuccessBrush", false),
            },
        };
        var mark = new TextBlock { Text = icon, FontFamily = Theme.Icons, FontSize = 14, Width = 30, Margin = new(0, 3, 0, 0), VerticalAlignment = VerticalAlignment.Top, Opacity = color is null ? 0.7 : 1 };
        if (color is not null) mark.SetResourceReference(TextBlock.ForegroundProperty, color);
        string outcome = e.Status switch { TraceStatus.Failed => "failed", TraceStatus.Skipped => "skipped", TraceStatus.Running => e.Kind == TraceKind.Question ? "waiting for you" : "running", TraceStatus.Approved => "you said yes", TraceStatus.Declined => "you said no", _ => "" };
        var text = new TextBlock { Text = e.Text, TextWrapping = TextWrapping.Wrap, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, FontStyle = e.Kind == TraceKind.Why ? FontStyles.Italic : FontStyles.Normal };
        var right = new TextBlock { Text = string.Join("  ", new[] { outcome, Time(e) }.Where(x => x.Length > 0)), FontSize = 12, Opacity = 0.7, Margin = new(12, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        var body = Column(text);
        if (e.Detail is not null) body.Children.Add(new TextBlock { Text = e.Detail, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Opacity = 0.75, Margin = new(0, 2, 0, 0) });
        var row = new DockPanel { Margin = new(0, e.Kind is TraceKind.Look or TraceKind.Instruction ? 14 : 4, 0, 4), Tag = State(e) };
        DockPanel.SetDock(mark, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(mark);
        row.Children.Add(right);
        row.Children.Add(body);
        AutomationProperties.SetName(row, $"{e.Text} {outcome}");
        return row;
    }

    private static string Time(TraceEntry e) => e.Ms is not { } ms ? "" : ms < 1000 ? $"{ms} ms" : ms < 60_000 ? $"{ms / 1000.0:0.0} s" : $"{ms / 60_000}:{ms / 1000 % 60:00} min";

    private static StackPanel Column(params UIElement[] items)
    {
        var p = new StackPanel();
        foreach (var i in items) p.Children.Add(i);
        return p;
    }
}
