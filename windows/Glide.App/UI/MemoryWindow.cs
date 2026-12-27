using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Glide.Core;

namespace Glide.App.UI;

/// What Wlide remembers: the memories on the left, the chosen one on the right.
internal sealed class MemoryWindow : Window
{
    private readonly MemoryStore store;
    private readonly ListBox list = new() { BorderThickness = new(0), Background = Brushes.Transparent };
    private readonly StackPanel content = new() { Margin = new(24, 4, 24, 24) };
    private readonly TextBlock title = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }, about = new() { Opacity = 0.7, Margin = new(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock counter = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, Opacity = 0.8 };
    private readonly Button deleteAll, pin, reopen, delete;
    private readonly WrapPanel actions;
    private MemoryEntry? shown;
    private bool filling;

    public MemoryWindow(MemoryStore store, Action<MemoryEntry> openAgain)
    {
        this.store = store;
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        FontFamily = Theme.Font;
        FontSize = 14;
        (Width, Height, MinWidth, MinHeight) = (860, Math.Min(600, SystemParameters.WorkArea.Height), 560, 360);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        AutomationProperties.SetName(list, "Memories");
        AutomationProperties.SetName(counter, "Space used");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.SelectionChanged += (_, _) => { if (!filling && (list.SelectedItem as ListBoxItem)?.Tag is MemoryEntry m) Open(m); };
        deleteAll = Make("Delete all", "Delete all memories", DeleteAll);
        pin = Make("Pin", "Pin this memory", () => store.SetPinned(shown!, !shown!.Pinned));
        pin.ToolTip = "Pinned memories are never deleted automatically and don't count toward your limit.";
        reopen = Make("Open these windows", "Open these windows", () => openAgain(shown!));
        delete = Make("Delete", "Delete this memory", () =>
        {
            if (Ask($"Delete “{shown!.Title.TruncatedForDisplay(60)}”? This can't be undone.")) store.Delete([shown!]);
        });
        actions = new WrapPanel { Margin = new(0, 12, 0, 0) };
        foreach (var b in new[] { pin, reopen, delete }) { b.Margin = new(0, 0, 8, 0); actions.Children.Add(b); }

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
        var head = new StackPanel { Margin = new(24, 16, 24, 12) };
        foreach (UIElement e in new UIElement[] { title, about, actions }) head.Children.Add(e);
        var right = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        right.Children.Add(head);
        right.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var root = new Grid();
        root.ColumnDefinitions.Add(new() { Width = new(270) });
        root.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(right, 1);
        root.Children.Add(side);
        root.Children.Add(right);
        Content = root;

        void Rebrand() { Title = $"{Brand.Name} memory"; Brand.Apply(this); }
        Rebrand();
        store.Changed += Fill;
        Brand.Changed += Rebrand;
        Closed += (_, _) => { store.Changed -= Fill; Brand.Changed -= Rebrand; };
        Fill();
    }

    private static Button Make(string text, string name, Action click)
    {
        var b = new Button { Content = text };
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    private bool Ask(string question, MessageBoxButton buttons = MessageBoxButton.OKCancel)
        => MessageBox.Show(this, question, Title, buttons, MessageBoxImage.Question, buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel) is MessageBoxResult.OK or MessageBoxResult.Yes;

    private void DeleteAll()
    {
        int pinned = store.Items.Count(m => m.Pinned), others = store.Items.Count - pinned;
        if (others > 0 && !Ask($"Delete {(pinned > 0 ? $"all {others} memories that aren't pinned" : "all memories")}? This can't be undone.")) return;
        bool both = pinned > 0 && Ask($"Delete the {pinned} pinned {(pinned == 1 ? "memory" : "memories")} too?", MessageBoxButton.YesNo);
        store.Delete(store.Items.Where(m => both || !m.Pinned));
    }

    private void Fill()
    {
        int n = store.Items.Count;
        counter.Text = $"{n} {(n == 1 ? "memory" : "memories")}, {TaskRecorder.SizeText(store.Bytes)}";
        deleteAll.IsEnabled = n > 0;
        // Reading the newest follows along to the next one.
        bool follow = shown is null || !store.Items.Contains(shown) || (list.Items.Count > 0 && (list.Items[0] as ListBoxItem)?.Tag == shown);
        filling = true;
        list.Items.Clear();
        foreach (var m in store.Items)
        {
            var name = new TextBlock { Text = m.Title, TextTrimming = TextTrimming.CharacterEllipsis };
            var line = new DockPanel();
            if (m.Pinned)
            {
                var mark = new TextBlock { Text = "\uE840", FontFamily = Theme.Icons, FontSize = 12, Margin = new(6, 3, 0, 0), ToolTip = "Pinned" };
                DockPanel.SetDock(mark, Dock.Right);
                line.Children.Add(mark);
            }
            line.Children.Add(name);
            var item = new ListBoxItem { Tag = m, ToolTip = m.Title, Padding = new(12, 7, 8, 8), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Children = { line, new TextBlock { Text = When(m.Created), FontSize = 12, Opacity = 0.7 } } } };
            AutomationProperties.SetName(item, m.Title + (m.Pinned ? ", pinned" : ""));
            list.Items.Add(item);
        }
        filling = false;
        var target = follow ? store.Items.FirstOrDefault() : shown;
        Open(target);
        if (target is not null) { filling = true; list.SelectedItem = list.Items.Cast<ListBoxItem>().First(i => i.Tag == target); filling = false; }
    }

    private static string When(DateTime t) => t.Date == DateTime.Today ? "Today " + t.ToString("t") : t.Date == DateTime.Today.AddDays(-1) ? "Yesterday " + t.ToString("t") : t.ToString("d");

    private void Open(MemoryEntry? m)
    {
        shown = m;
        content.Children.Clear();
        actions.Visibility = m is null ? Visibility.Collapsed : Visibility.Visible;
        if (m is null)
        {
            title.Text = "Nothing remembered yet";
            about.Text = "Say “remember what windows I have open” or “remember that my work folder is D:\\Jobs”. It only remembers what you ask it to, and keeps it on this PC.";
            return;
        }
        title.Text = m.Windows.Count > 0 ? m.Title : "Note";
        about.Text = $"{m.Created:f}" + (m.Pinned ? ", pinned" : "");
        pin.Content = m.Pinned ? "Unpin" : "Pin";
        AutomationProperties.SetName(pin, m.Pinned ? "Unpin this memory" : "Pin this memory");
        reopen.Visibility = m.Windows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (m.Text.Length > 0) content.Children.Add(new TextBlock { Text = m.Text, TextWrapping = TextWrapping.Wrap });
        foreach (var w in m.Windows)
        {
            var icon = new TextBlock { Text = w.Kind switch { WindowKind.Folder => "\uE8B7", WindowKind.File => "\uE8A5", WindowKind.Web => "\uE774", _ => "\uE737" }, FontFamily = Theme.Icons, FontSize = 14, Width = 30, Margin = new(0, 3, 0, 0), Opacity = 0.7 };
            var text = new StackPanel { Children = { new TextBlock { Text = w.Title.Length > 0 ? w.Title : w.App, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = w.Target ?? w.App + ", only the app", FontSize = 12.5, Opacity = 0.75, TextWrapping = TextWrapping.Wrap } } };
            var row = new DockPanel { Margin = new(0, 5, 0, 5) };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(text);
            content.Children.Add(row);
        }
    }
}

/// Asks before old memories go: delete them, keep them for now, or pin some.
internal sealed class ForgetWindow : Window
{
    public bool Delete { get; private set; }

    public ForgetWindow(MemoryStore store, IReadOnlyList<MemoryEntry> old, int limit)
    {
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        FontFamily = Theme.Font;
        FontSize = 14;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = $"{Brand.Name} memory";
        Brand.Apply(this);
        var body = new StackPanel { Margin = new(24) };
        body.Children.Add(new TextBlock { Text = old.Count == 1 ? "Delete this old memory?" : $"Delete these {old.Count} old memories?", FontSize = 20, FontWeight = FontWeights.SemiBold });
        body.Children.Add(new TextBlock { Text = $"You keep {limit} memories, and there are more now. Pin one to keep it for good.", TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new(0, 6, 0, 10) });
        var rows = new StackPanel();
        foreach (var m in old)
        {
            var row = new DockPanel { Margin = new(0, 4, 0, 4) };
            var pin = new System.Windows.Controls.Primitives.ToggleButton { Content = "Pin", IsChecked = m.Pinned, Margin = new(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(pin, "Pin " + m.Title);
            pin.Checked += (_, _) => { store.SetPinned(m, true); pin.Content = "Pinned"; };
            pin.Unchecked += (_, _) => { store.SetPinned(m, false); pin.Content = "Pin"; };
            DockPanel.SetDock(pin, Dock.Right);
            row.Children.Add(pin);
            row.Children.Add(new StackPanel { Children = { new TextBlock { Text = m.Title, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = m.Title }, new TextBlock { Text = m.Created.ToString("f"), FontSize = 12, Opacity = 0.7 } } });
            rows.Children.Add(row);
        }
        body.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var delete = new Button { Content = "Delete", Margin = new(8, 0, 0, 0) };
        delete.Click += (_, _) => { Delete = true; Close(); };
        var keep = new Button { Content = "Keep for now", IsCancel = true };
        keep.Click += (_, _) => Close();
        body.Children.Add(new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 20, 0, 0), Children = { keep, delete } });
        Content = body;
    }
}
