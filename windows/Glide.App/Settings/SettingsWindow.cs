using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Glide.App.Native;
using Glide.App.UI;
using Glide.Core;

namespace Glide.App.Settings;

/// The Settings window (and, with the intro panel, first-run setup). Changes apply as they are made.
public sealed class SettingsWindow : Window
{
    private static readonly (string Id, string Name)[] Languages =
    [
        ("", "Automatic"), ("en-US", "English (US)"), ("en-GB", "English (UK)"), ("es-ES", "Spanish"), ("fr-FR", "French"),
        ("de-DE", "German"), ("it-IT", "Italian"), ("pt-BR", "Portuguese (Brazil)"), ("ja-JP", "Japanese"), ("ko-KR", "Korean"),
        ("zh-CN", "Chinese (simplified)"), ("hi-IN", "Hindi"),
    ];

    private readonly GlideSettings settings;
    private readonly SecretStore keys;
    private readonly StackPanel provider = new();
    private ComboBox providerBox = null!;
    /// Saves pending text edits; those of the provider panel are dropped when it is rebuilt.
    private readonly List<Action> flushes = [], providerFlushes = [];
    /// What the provider panel was built for, to notice changes made elsewhere.
    private string shownModel = "";
    private int generation;
    private readonly ScrollViewer scroll;
    /// Stops what the current controls started, before they are rebuilt or closed.
    private readonly List<Action> cleanups = [];

    public SettingsWindow(GlideSettings settings, SecretStore keys, Func<string>? voiceStatus = null, Func<Action<bool, double>, IDisposable>? microphoneTest = null, Func<Task<string>>? checkForUpdates = null, Func<string>? wakeStatus = null) : this(settings, keys, voiceStatus, microphoneTest, checkForUpdates, wakeStatus, false) { }

    /// Shows the first-run window: the settings with a short introduction on top.
    public static SettingsWindow ShowSetup(GlideSettings settings, SecretStore keys, Func<string>? voiceStatus = null, Func<Action<bool, double>, IDisposable>? microphoneTest = null, Func<Task<string>>? checkForUpdates = null, Func<string>? wakeStatus = null)
    {
        var window = new SettingsWindow(settings, keys, voiceStatus, microphoneTest, checkForUpdates, wakeStatus, true);
        window.Show();
        window.Activate();
        return window;
    }

    private SettingsWindow(GlideSettings settings, SecretStore keys, Func<string>? voiceStatus, Func<Action<bool, double>, IDisposable>? microphoneTest, Func<Task<string>>? checkForUpdates, Func<string>? wakeStatus, bool setup)
    {
        (this.settings, this.keys) = (settings, keys);
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        FontFamily = new("Segoe UI Variable Text, Segoe UI");
        FontSize = 14;
        Width = 640;
        Height = Math.Min(780, SystemParameters.WorkArea.Height);
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(scroll, "Settings");
        void Build()
        {
            foreach (var c in cleanups) c();
            cleanups.Clear();
            flushes.Clear();
            Title = Brand.T(setup ? "Welcome to Wlide" : "Wlide settings");
            Brand.Apply(this);
            var body = new StackPanel { Margin = new(24, 8, 24, 24) };
            Fill(body);
            scroll.Content = body;
        }
        void Fill(StackPanel body)
        {
        if (setup) body.Children.Add(Intro());
        BuildProvider(body);
        BuildBehaviour(body);
        BuildQuestions(body);
        BuildVoice(body, voiceStatus, microphoneTest, wakeStatus);
        BuildThoughts(body);
        BuildName(body);
        BuildApp(body);
        BuildUpdates(body, checkForUpdates);
        }
        Build();
        Brand.Changed += Build;

        var done = Button("Done", "Done", Close);
        done.IsCancel = true;
        done.MinWidth = 96;
        var footer = new DockPanel { Margin = new(24, 12, 24, 12) };
        DockPanel.SetDock(done, Dock.Right);
        footer.Children.Add(done);
        footer.Children.Add(Note("Changes are saved as you make them."));
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(scroll);
        Content = root;

        settings.Changed += OnSettingsChanged;
        Closing += (_, _) => Flush();
        Closed += (_, _) =>
        {
            generation++;
            foreach (var c in cleanups) c();
            Brand.Changed -= Build;
            settings.Changed -= OnSettingsChanged;
            if (setup) settings.HasCompletedSetup = true;
        };
    }

    private void Flush()
    {
        foreach (var flush in flushes.Concat(providerFlushes).ToList()) flush();
    }

    private void OnSettingsChanged()
    {
        // The model can be picked in the command bar while this is open.
        if (settings.Model != shownModel) Dispatcher.BeginInvoke(() => { if (settings.Model != shownModel) ShowProvider(); });
    }

    private UIElement Intro()
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = Brand.T("Welcome to Wlide"), FontSize = 24, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(Note("Wlide lets an AI model use your PC with you. Type or talk; it clicks, types and points things out while you watch."));
        panel.Children.Add(Note($"Press {settings.HotKey.DisplayName} anywhere to type to Wlide{(settings.VoiceHotKey is { } talk ? $", or {talk.DisplayName} to talk" : "")}. Press Esc twice to stop it. Pick an AI below to get started."));
        var border = new Border { Child = panel, Padding = new(16), Margin = new(0, 8, 0, 0), CornerRadius = new(8), BorderThickness = new(1) };
        border.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
        border.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        return border;
    }

    // ---- AI provider

    private void BuildProvider(Panel body)
    {
        body.Children.Add(Header("AI provider"));
        var options = ModelPreset.All.Select(p => (p.Id, p.Title)).Prepend((GlideSettings.ClaudeProviderId, "Claude Code (subscription)"));
        providerBox = Combo("Provider", options, settings.ProviderId, id =>
        {
            if (id == settings.ProviderId) return; // Set by ShowProvider itself.
            Flush();
            settings.SelectProvider(id);
            settings.SetHidden(id, false); // picking it here brings it back in the bar's menu
            ShowProvider();
        });
        Row(body, "Provider", providerBox);
        (provider.Parent as Panel)?.Children.Remove(provider); // still in the old page when the window is rebuilt
        body.Children.Add(provider);
        ShowProvider();
    }

    /// Rebuilds the provider's rows, so drafts and results never carry over to another provider.
    private void ShowProvider()
    {
        generation++;
        providerFlushes.Clear();
        provider.Children.Clear();
        shownModel = settings.Model;
        providerBox.SelectedValue = settings.ProviderId;
        if (settings.ApiPreset is { } preset) BuildApi(preset);
        else BuildClaude();
    }

    private void SetModel(string model)
    {
        shownModel = model;
        settings.Model = model;
    }

    private void BuildClaude()
    {
        var models = ModelChoice.Claude.ToList();
        if (models.All(m => m.Id != settings.Model)) models.Add(ModelChoice.Named(settings.Model));
        Row(provider, "Model", Combo("Model", models.Select(m => (m.Id, m.MenuTitle)), settings.Model, SetModel));
        string[] efforts = ["low", "medium", "high"];
        Row(provider, "Effort", Combo("Effort", (efforts.Contains(settings.Effort) ? efforts : [.. efforts, settings.Effort])
            .Select(e => (e, e.Length == 0 ? e : char.ToUpperInvariant(e[0]) + e[1..])), settings.Effort, e => settings.Effort = e));

        var status = Note("Checking…");
        AutomationProperties.SetName(status, "Claude Code status");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        async void Check()
        {
            int current = generation;
            status.Text = "Checking…";
            try
            {
                var s = await ClaudeCli.StatusAsync(settings.ClaudePath);
                if (current != generation) return;
                var summary = !s.IsInstalled ? "Not installed" : !s.LoggedIn ? "Not signed in" : "Signed in";
                status.Text = string.Join("\n", new[] { summary, s.Detail, s.CliPath, s.Version is null ? null : "Version " + s.Version }.Where(l => !string.IsNullOrEmpty(l)));
            }
            catch (Exception e)
            {
                if (current == generation) status.Text = e.Message;
            }
        }
        Row(provider, "Status", Stack(status, Button("Check again", "Check Claude Code again", Check)));

        var path = new TextBox { Text = settings.ClaudePath };
        Debounced(path, providerFlushes, () =>
        {
            if (settings.ClaudePath == path.Text.Trim()) return;
            settings.ClaudePath = path.Text.Trim();
            Check();
        });
        var browse = Button("Browse…", "Browse for the Claude Code program", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Claude Code (claude.exe; claude.cmd)|claude.exe;claude.cmd|All files|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            path.Text = settings.ClaudePath = dialog.FileName;
            Check();
        });
        Row(provider, "CLI path", WithButton(Named(path, "CLI path"), browse));
        Row(provider, "", Note("Leave the path empty to find it automatically. Wlide uses the Claude Code you already use, with your subscription. If it isn't signed in, run claude in a terminal once and sign in."));
        Row(provider, "", Note("What Wlide sees on screen is sent to Anthropic; password fields never are."));
        Check();
    }

    private void BuildApi(ModelPreset preset)
    {
        var id = preset.Id;
        string CurrentModel() => settings.ApiPreset?.Id == id ? ModelChoice.ApiModel(settings.Model) : settings.LastModel(preset);
        HttpModelConfig Config() => settings.ApiModelConfig(ModelChoice.ApiId(preset, CurrentModel()), keys.Key(id))!;

        var privacy = Note("");
        var blocker = Note("");
        var result = Note("");
        var listStatus = Note("");
        AutomationProperties.SetName(result, "Connection test result");
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(listStatus, "Model list status");
        Button test = null!, refresh = null!;
        bool testing = false, refreshing = false;

        // Listing works without a key only where the list is public or the server is local.
        bool CanList() => !settings.NeedsBaseUrl(preset) && (keys.HasKey(id) || !settings.RequiresApiKey(preset) || preset.ModelsUrl is not null);
        string? Blocker() => settings.ProviderSetupProblem(preset, CurrentModel(), keys.HasKey(id))?.Replace(" in Wlide Settings", "");
        void Update()
        {
            privacy.Text = Brand.T(settings.PrivacyNote(preset));
            blocker.Text = Blocker() ?? "";
            test.IsEnabled = !testing && Blocker() is null;
            refresh.IsEnabled = !refreshing && CanList();
        }
        void Changed()
        {
            result.Text = "";
            Update();
        }

        async void Test()
        {
            Flush();
            if (testing || Blocker() is not null) return;
            int current = generation;
            testing = true;
            test.Content = "Testing…";
            result.Text = "";
            Update();
            ModelConnectionTest outcome;
            try
            {
                var config = Config();
                outcome = config.Backend == ModelBackend.OpenCode
                    ? await OpenCodeSession.TestConnection(config) : await HttpModelSession.TestConnection(config);
            }
            catch (Exception e) { outcome = new(false, null, null, e.Message); }
            if (current != generation) return;
            testing = false;
            test.Content = "Test connection";
            Update();
            result.Text = (outcome.Ok ? "✓ " : "⚠ ") + outcome.Message;
            result.Opacity = 1;
            result.SetResourceReference(TextBlock.ForegroundProperty, outcome.Ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        }

        if (preset.SetupNote.Length > 0) Row(provider, "", Note(preset.SetupNote));

        if (preset.AllowsCustomBaseUrl)
        {
            var url = new TextBox { Text = settings.BaseUrlText(preset), ToolTip = preset.BaseUrl.OriginalString };
            var problem = Note("");
            problem.Opacity = 1;
            problem.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
            Debounced(url, providerFlushes, () =>
            {
                var draft = url.Text.Trim();
                bool bad = draft.Length > 0 && GlideSettings.ParseBaseUrl(draft) is null;
                problem.Text = bad ? "Enter an http:// or https:// address." : "";
                if (bad || draft == settings.BaseUrlText(preset)) return;
                settings.SetBaseUrl(draft, preset);
                Changed();
            });
            Row(provider, "Base URL", Stack(Named(url, "Base URL"), Note("Default: " + preset.BaseUrl.OriginalString), problem));
        }

        if (!preset.IsLocal || settings.RequiresApiKey(preset) || keys.HasKey(id)) Row(provider, "API key", KeyRow(preset, Test, Flush));

        // Model
        List<string> fetched = [];
        var models = new ComboBox { IsEditable = true, IsTextSearchEnabled = false };
        Named(models, "Model");
        bool filling = false;
        void Fill()
        {
            filling = true;
            var current = CurrentModel();
            models.ItemsSource = preset.Models.Concat(fetched).Append(current).Where(m => m.Length > 0).Distinct().ToList();
            models.Text = current;
            filling = false;
        }
        int built = generation;
        void Use(string? name)
        {
            // A removed box losing focus must not switch back.
            if (built != generation || filling || name?.Trim() is not { Length: > 0 } model || model == CurrentModel()) return;
            SetModel(ModelChoice.ApiId(preset, model));
            Changed();
        }
        models.SelectionChanged += (_, _) => Use(models.SelectedItem as string);
        models.LostKeyboardFocus += (_, _) => { if (!models.IsKeyboardFocusWithin) Use(models.Text); };
        models.KeyDown += (_, e) => { if (e.Key == Key.Enter) Use(models.Text); };
        providerFlushes.Add(() => Use(models.Text));
        Fill();

        async void Refresh()
        {
            Flush();
            if (refreshing || !CanList()) return;
            int current = generation;
            refreshing = true;
            listStatus.Text = "Refreshing…";
            Update();
            try
            {
                var config = Config();
                var names = config.Backend == ModelBackend.OpenCode
                    ? await OpenCodeCli.ListModelsAsync() : await HttpModelSession.ListModels(config, preset.ModelsUrl);
                if (current != generation) return;
                fetched = [.. names];
                listStatus.Text = names.Count == 0 ? $"{config.ProviderName} listed no models. Type the model name instead."
                    : $"{names.Count} models from {preset.Title}.";
                // A local server with no model chosen yet: take the first one it serves.
                if (CurrentModel().Length == 0 && names.Count > 0) Use(names[0]);
                Fill();
            }
            catch (Exception e)
            {
                if (current != generation) return;
                listStatus.Text = e.Message;
            }
            refreshing = false;
            Update();
        }
        refresh = Button("Refresh models", "Refresh models", Refresh);
        Row(provider, "Model", Stack(models, refresh, listStatus));

        Row(provider, "Image input", Combo("Image input",
            Enum.GetValues<ProviderImageMode>().Select(m => (m, m.DisplayName())), settings.ImageMode(preset), m => settings.SetImageMode(m, preset)));
        Row(provider, "", Note(preset.IsTextOnly(CurrentModel())
            ? $"Automatic: {CurrentModel()} can't read images, so it gets the element list only."
            : "Automatic: screenshots are sent when needed; if the model rejects images, Wlide falls back to the element list."));

        test = Button("Test connection", "Test connection", Test);
        Row(provider, "", Stack(test, blocker, result));
        Row(provider, "", privacy);
        Update();
        if (preset.IsLocal) Refresh();
    }

    private UIElement KeyRow(ModelPreset preset, Action test, Action flush)
    {
        var id = preset.Id;
        if (preset.Backend == ModelBackend.OpenCode)
            return Stack(Note("No key needed. For other providers, sign in with opencode auth login in a terminal."), Link("Get OpenCode", preset.KeyHelpUrl));
        if (keys.KeyIsFromEnvironment(id)) return Note($"Using the key from {SecretStore.EnvironmentVariable(id)} in the environment.");

        var box = Named(new PasswordBox(), "API key");
        var error = Note(keys.ReadFailed(id) ? "Wlide couldn't read the key from Windows Credential Manager. Save the key again." : "");
        error.Opacity = 1;
        error.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        void Store(string value)
        {
            flush();
            if (!keys.SetKey(value, id))
            {
                error.Text = "Couldn't update the key in Windows Credential Manager.";
                return;
            }
            box.Clear();
            ShowProvider(); // The saved state, and what it unlocks.
        }
        void Save()
        {
            if (box.Password.Trim().Length == 0) return;
            Store(box.Password);
            // Check the new key right away (on the rebuilt panel).
            if (keys.HasKey(id)) RunTest();
        }
        var save = Button("Save", "Save API key", Save);
        save.IsEnabled = false;
        box.PasswordChanged += (_, _) => save.IsEnabled = box.Password.Trim().Length > 0;
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Save(); };

        var rows = Stack(WithButton(box, save));
        if (keys.HasKey(id))
        {
            rows.Children.Add(Note("Saved in Windows Credential Manager. Paste a new key to replace it."));
            rows.Children.Add(Button("Remove key", "Remove API key", () => Store("")));
        }
        else if (!settings.RequiresApiKey(preset)) rows.Children.Add(Note("Optional: only if the server asks for one."));
        if (preset.KeyHelpUrl is not null) rows.Children.Add(Link("Get a key", preset.KeyHelpUrl));
        rows.Children.Add(error);
        return rows;
    }

    /// Presses the current panel's Test button.
    private void RunTest()
    {
        var button = Descendants(provider).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b) == "Test connection");
        if (button is { IsEnabled: true }) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    // ---- Other sections

    private void BuildBehaviour(Panel body)
    {
        body.Children.Add(Header("Behaviour"));
        Row(body, "Mouse speed", Combo("Mouse speed", Enum.GetValues<MouseSpeed>().Select(s => (s, s.ToString())), settings.MouseSpeed, s => settings.MouseSpeed = s));
        Row(body, "Screenshots", Combo("Screenshots", Enum.GetValues<ScreenshotPolicy>().Select(s => (s, s.ToString())), settings.ScreenshotPolicy, s => settings.ScreenshotPolicy = s));
        Row(body, "Screenshot width", Combo("Screenshot width", new[] { 1024, 1280, 1568 }.Select(w => (w, $"{w} px")), settings.ScreenshotWidth, w => settings.ScreenshotWidth = w));
        Row(body, "Max steps per task", Slide("Max steps per task", 5, 200, 5, settings.MaxStepsPerTask, v => $"{v:0}", v => settings.MaxStepsPerTask = (int)v));
        Row(body, "", Check("Run simple requests instantly (“open Edge”, “new tab”)", settings.InstantCommands, v => settings.InstantCommands = v));
        Row(body, "", Check("Pause when I use the mouse or keyboard", settings.PauseOnUserInput, v => settings.PauseOnUserInput = v));
        Row(body, "", Check("Keep drawings after a task", settings.KeepDrawings, v => settings.KeepDrawings = v));
        var custom = new TextBox
        {
            Text = settings.CustomInstructions, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top,
        };
        Debounced(custom, flushes, () => settings.CustomInstructions = custom.Text);
        Row(body, "Custom instructions", Stack(Named(custom, "Custom instructions"),
            Note("Added to every task. For example: prefer keyboard shortcuts; my browser is Edge.")));
    }

    private void BuildQuestions(Panel body)
    {
        body.Children.Add(Header("When Wlide asks you"));
        Row(body, "", Check("Count down after I click yes or no", settings.AnswerCountdown, v => settings.AnswerCountdown = v));
        Row(body, "Countdown", Slide("Countdown", 1, 10, 1, settings.AnswerCountdownSeconds, v => $"{v:0} s", v => settings.AnswerCountdownSeconds = (int)v));
        Row(body, "Key for yes", ShortcutPicker("Change key for yes", "says yes when Wlide asks", Shortcut.ApproveSuggestions, () => settings.ApproveHotKey, s => settings.ApproveHotKey = s, optional: true));
        Row(body, "Key for no", ShortcutPicker("Change key for no", "says no when Wlide asks", Shortcut.DeclineSuggestions, () => settings.DeclineHotKey, s => settings.DeclineHotKey = s, optional: true));
    }

    private void BuildVoice(Panel body, Func<string>? voiceStatus, Func<Action<bool, double>, IDisposable>? microphoneTest, Func<string>? wakeStatus)
    {
        body.Children.Add(Header("Voice"));
        var languages = Languages.ToList();
        var chosen = settings.VoiceLanguage;
        if (languages.All(l => l.Id != chosen)) languages.Add((chosen, chosen));
        Row(body, "Language", Combo("Language", languages, chosen, l => settings.VoiceLanguage = l));
        Row(body, "Send after a pause of", Slide("Send after a pause of", 0.4, 3, 0.1, settings.VoiceCommitPause,
            v => v.ToString("0.00", CultureInfo.CurrentCulture) + " s", v => settings.VoiceCommitPause = Math.Round(v, 2)));
        var models = new[] { ("tiny", "Tiny (fastest)"), ("base", "Base"), ("small", "Small (most accurate)") };
        Row(body, "Voice model", Combo("Voice model", models, settings.VoiceModel, m => settings.VoiceModel = m));
        Row(body, "After a command", Combo("After a command", new[] { (AfterCommand.StopListening, "Stop listening"), (AfterCommand.KeepListening, "Keep listening") }, settings.AfterCommand, a => settings.AfterCommand = a));
        Row(body, "", Check("Voice isolation", settings.VoiceIsolation, v => settings.VoiceIsolation = v));
        Row(body, "", Check("Automatic volume", settings.AutomaticVolume, v => settings.AutomaticVolume = v));
        if (microphoneTest is not null) Row(body, "Microphone test", MicrophoneTest(microphoneTest));
        var waiting = Note(wakeStatus?.Invoke() ?? "");
        AutomationProperties.SetName(waiting, "Wake phrase status");
        Row(body, "", Check("Listen for wake phrases", settings.WakeListening, v => settings.WakeListening = v));
        Row(body, "Wake phrases", Stack(PhraseList(), waiting));
        Row(body, "Words to know", WordList());
        Row(body, "", Check("Speak replies", settings.SpeakReplies, v => settings.SpeakReplies = v));
        if (voiceStatus is null) return;
        var status = Note(voiceStatus());
        AutomationProperties.SetName(status, "Voice status");
        Row(body, "", status);
        // Downloads progress while the window is open.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { status.Text = voiceStatus(); waiting.Text = wakeStatus?.Invoke() ?? ""; };
        timer.Start();
        cleanups.Add(timer.Stop);
    }

    private UIElement PhraseList() => EditableList("wake phrase", Glide.App.Voice.WakePhrases.Max, Glide.App.Voice.WakePhrases.MaxLength, () => settings.WakePhrases, v => settings.WakePhrases = v,
        "No phrases, so nothing can wake it. Add one below.", p => p.Count(char.IsLetterOrDigit) < 6 ? "Added. It is short, so other words may wake Wlide by mistake." : "",
        Button("Reset phrases", "Reset wake phrases", () => settings.WakePhrases = Glide.App.Voice.WakePhrases.Defaults));

    private UIElement WordList() => EditableList("word", Glide.App.Voice.SpokenNames.Max, Glide.App.Voice.SpokenNames.MaxLength, () => settings.VoiceWords, v => settings.VoiceWords = v,
        "Your apps are known already. Add names of games, people or places.", _ => "", null);

    /// Entries, each with a button to remove it, and a box to add one.
    private UIElement EditableList(string what, int max, int maxLength, Func<IReadOnlyList<string>> get, Action<IReadOnlyList<string>> set, string empty, Func<string, string> remark, Button? reset)
    {
        var list = new StackPanel();
        var problem = Note("");
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Polite);
        var box = Named(new TextBox { MaxLength = maxLength }, "New " + what);
        void Show()
        {
            list.Children.Clear();
            foreach (string entry in get())
            {
                var remove = Button("Remove", "Remove " + entry, () => { set([.. get().Where(p => p != entry)]); problem.Text = ""; Show(); });
                list.Children.Add(WithButton(new TextBlock { Text = entry, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }, remove));
            }
            if (get().Count == 0) list.Children.Add(Note(empty));
        }
        void Add()
        {
            string entry = box.Text.Trim();
            if (entry.Length == 0) return;
            if (!entry.Any(char.IsLetterOrDigit)) { problem.Text = "Use at least one word."; return; }
            if (get().Contains(entry, StringComparer.OrdinalIgnoreCase)) { problem.Text = "That is already in the list."; return; }
            if (get().Count >= max) { problem.Text = $"{max} is the most. Remove one first."; return; }
            set([.. get(), entry]);
            problem.Text = Brand.T(remark(entry));
            box.Clear();
            Show();
        }
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Add(); };
        Show();
        var parts = new List<UIElement> { list, WithButton(box, Button("Add", "Add " + what, Add)), problem };
        if (reset is not null)
        {
            reset.Click += (_, _) => { problem.Text = ""; Show(); };
            parts.Add(reset);
        }
        return Stack([.. parts]);
    }

    /// A meter that shows whether the microphone hears you, with the settings above applied live.
    private UIElement MicrophoneTest(Func<Action<bool, double>, IDisposable> open)
    {
        var meter = Named(new ProgressBar { Maximum = 1, Height = 6, Margin = new(0, 8, 0, 4), Visibility = Visibility.Collapsed }, "Microphone level");
        var status = Note("Say something and see whether it is heard. Nothing is recorded or sent.");
        IDisposable? running = null;
        Button button = null!;
        long spoke = 0;
        void Stop()
        {
            running?.Dispose();
            running = null;
            button.Content = "Test microphone";
            meter.Visibility = Visibility.Collapsed;
        }
        button = Button("Test microphone", "Test microphone", () =>
        {
            if (running is not null) { Stop(); status.Text = ""; return; }
            try
            {
                running = open((speech, level) =>
                {
                    if (running is null) return;
                    meter.Value = Math.Max(level, meter.Value * 0.8);
                    if (speech) spoke = Environment.TickCount64;
                    status.Text = spoke > 0 && Environment.TickCount64 - spoke < 700 ? "Hearing you" : "Listening. Say something…";
                });
                spoke = 0;
                button.Content = "Stop test";
                meter.Visibility = Visibility.Visible;
            }
            catch (InvalidOperationException e) { status.Text = e.Message; }
        });
        cleanups.Add(Stop);
        return Stack(button, meter, status);
    }

    private void BuildThoughts(Panel body)
    {
        body.Children.Add(Header("Thought process"));
        Row(body, "", Check("Explain each step", settings.ExplainSteps, v => settings.ExplainSteps = v));
        Row(body, "Tasks to keep", Slide("Tasks to keep", 5, 200, 5, settings.SavedTasks, v => $"{v:0}", v => settings.SavedTasks = (int)v));
        body.Children.Add(Header("Memory"));
        Row(body, "Memories to keep", Slide("Memories to keep", 5, 200, 5, settings.SavedMemories, v => $"{v:0}", v => settings.SavedMemories = (int)v));
        Row(body, "", Check("Ask before deleting old memories", settings.AskBeforeForgetting, v => settings.AskBeforeForgetting = v));
    }

    private void BuildName(Panel body)
    {
        body.Children.Add(Header("Name and icon"));
        var name = new TextBox { Text = settings.AppName, MaxLength = 30 };
        // On Enter or when leaving the box, not on every letter: the whole window takes the new name.
        void Rename() { if (settings.AppName != name.Text.Trim()) { settings.AppName = name.Text; Brand.SetName(settings.AppName); } }
        name.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(Rename);
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) Rename(); };
        flushes.Add(Rename);
        Row(body, "Name", Named(name, "Name"));

        var preview = new Image { Source = Brand.Image, Width = 48, Height = 48, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 4, 0, 4) };
        var status = Note("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var buttons = new WrapPanel();
        void Add(string text, Action click) { var b = Button(text, text, click); b.Margin = new(0, 4, 8, 4); buttons.Children.Add(b); }
        Add("Choose picture…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Pictures|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.gif|All files|*.*" };
            if (dialog.ShowDialog(this) != true) return;
            try { Brand.SetIcon(dialog.FileName); } catch (InvalidOperationException e) { status.Text = e.Message; }
        });
        Add("Reset name and icon", () =>
        {
            name.Text = GlideSettings.DefaultName;
            Rename();
            if (Brand.HasOwnIcon) Brand.ResetIcon();
        });
        Add("Create desktop shortcut", () =>
        {
            Rename();
            try { status.Text = $"“{Brand.CreateShortcut()}” is on your desktop."; }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or System.IO.IOException or UnauthorizedAccessException) { status.Text = "Couldn't create the shortcut: " + e.Message; }
        });
        Row(body, "Icon", Stack(preview, buttons, status));
    }

    private void BuildUpdates(Panel body, Func<Task<string>>? checkNow)
    {
        body.Children.Add(Header("Updates"));
        var status = Note("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        Button button = null!;
        button = Button("Check now", "Check for updates now", async () =>
        {
            button.IsEnabled = false;
            status.Text = "Checking…";
            status.Text = await checkNow!();
            button.IsEnabled = true;
        });
        button.IsEnabled = checkNow is not null;
        Row(body, "Version", Stack(new TextBlock { Text = Program.Version, Margin = new(0, 7, 0, 4) }, button, status, Link("All versions", new Uri(Updater.ReleasesPage))));
        Row(body, "", Check("Check for updates when Wlide starts", settings.CheckForUpdates, v => settings.CheckForUpdates = v));
    }

    private void BuildApp(Panel body)
    {
        body.Children.Add(Header("App"));
        Row(body, "Type to Wlide", ShortcutPicker("Change typing shortcut", "opens Wlide to type", Shortcut.Suggestions, () => settings.HotKey, s => settings.HotKey = s ?? settings.HotKey));
        Row(body, "Talk to Wlide", ShortcutPicker("Change talking shortcut", "opens Wlide listening", Shortcut.VoiceSuggestions, () => settings.VoiceHotKey, s => settings.VoiceHotKey = s));
        Row(body, "", Check("Start with Windows", settings.StartWithWindows, v => settings.StartWithWindows = v));
        Row(body, "", Check("Hide Wlide from screenshots and screen sharing", settings.HideFromScreenCapture, v => settings.HideFromScreenCapture = v));
    }

    /// Shows the shortcut, records a new one, and offers ones that are free.
    private UIElement ShortcutPicker(string name, string does, IReadOnlyList<Shortcut> suggestions, Func<Shortcut?> get, Action<Shortcut?> set, bool optional = false)
    {
        string? Use(Shortcut s) => new (Shortcut?, string)[] { (settings.HotKey, "typing"), (settings.VoiceHotKey, "talking"), (settings.ApproveHotKey, "yes"), (settings.DeclineHotKey, "no") }
            .Where(o => o.Item1 == s && s != get()).Select(o => o.Item2).FirstOrDefault();
        string Shown() => get()?.DisplayName ?? "Not set";
        var status = Note("");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(status, System.Windows.Automation.AutomationLiveSetting.Polite);
        var free = new WrapPanel();
        ShortcutRecorder? recorder = null;
        Button change = null!;

        void Stop() { recorder?.Dispose(); recorder = null; change.Content = Shown(); }
        void Offer()
        {
            free.Children.Clear();
            if (optional && get() is not null)
            {
                var none = Button("No key", name + ": no key", () => { set(null); Stop(); status.Text = "No key set."; Offer(); });
                none.Margin = new Thickness(0, 6, 8, 0);
                free.Children.Add(none);
            }
            foreach (var s in suggestions.Where(s => s != get() && Use(s) is null && s.Problem() is null && HotKey.IsFree(s)).Take(3))
            {
                var b = Button(s.DisplayName, "Use " + s.DisplayName, () => Try(s));
                b.Margin = new Thickness(0, 6, 8, 0);
                free.Children.Add(b);
            }
        }
        // The message and the suggestions sit below the button, often past the window's edge.
        void Reveal() => Dispatcher.BeginInvoke(() => free.BringIntoView(), System.Windows.Threading.DispatcherPriority.Background);
        void Try(Shortcut s)
        {
            string? problem = s.Problem() ?? (Use(s) is { } use ? $"{s.DisplayName} is already your shortcut for {use}. Try another one." : null) ?? (HotKey.IsFree(s) ? null : $"{s.DisplayName} is used by another app or by Windows. Try another one.");
            if (problem is null) set(s);
            Stop();
            status.Text = problem ?? Brand.T($"{s.DisplayName} is free, and now {does}.");
            Offer();
            Reveal();
        }
        change = Button(Shown(), name, () =>
        {
            if (recorder is not null) { Stop(); return; }
            change.Content = "Press the keys you want…";
            status.Text = "Hold Ctrl, Alt, Shift or the Windows key and press another key. Esc cancels.";
            Reveal();
            recorder = new ShortcutRecorder(
                held => { if (recorder is not null) change.Content = held == 0 ? "Press the keys you want…" : new Shortcut(held, 0).DisplayName.Replace("Key0", "…"); },
                s => { if (s is { } pressed) Try(pressed); else { Stop(); status.Text = "Not changed."; } });
        });
        change.MinWidth = 220;
        change.HorizontalAlignment = HorizontalAlignment.Left;
        Deactivated += (_, _) => { if (recorder is not null) Stop(); };
        cleanups.Add(Stop);
        status.Text = get() is { } now && !HotKey.IsFree(now) ? $"{now.DisplayName} is used by another app. Click to set your own, or pick a free one:" : "Click to set your own.";
        Offer();
        return Stack(change, status, free);
    }

    // ---- Controls

    /// `ToString` is what the box shows and screen readers announce.
    private sealed record Option<T>(T Value, string Text)
    {
        public override string ToString() => Text;
    }

    private static T Named<T>(T control, string name) where T : DependencyObject
    {
        AutomationProperties.SetName(control, name);
        return control;
    }

    private static TextBlock Header(string text)
    {
        var header = new TextBlock { Text = text, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new(0, 24, 0, 8) };
        AutomationProperties.SetHeadingLevel(header, AutomationHeadingLevel.Level2);
        return header;
    }

    private static TextBlock Note(string text)
    {
        var note = new TextBlock { Text = Brand.T(text), TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Opacity = 0.75, Margin = new(0, 2, 0, 2) };
        // Empty notes take no room.
        var style = new Style(typeof(TextBlock));
        style.Triggers.Add(new Trigger { Property = TextBlock.TextProperty, Value = "", Setters = { new Setter(VisibilityProperty, Visibility.Collapsed) } });
        note.Style = style;
        return note;
    }

    /// A row with the label in a fixed left column.
    private static void Row(Panel parent, string label, UIElement control)
    {
        var grid = new Grid { Margin = new(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new() { Width = new(170) });
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        if (label.Length > 0)
        {
            var name = new TextBlock { Text = Brand.T(label), TextWrapping = TextWrapping.Wrap, Margin = new(0, 7, 12, 0) };
            Explain(name, label, control as FrameworkElement);
            grid.Children.Add(name);
        }
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        parent.Children.Add(grid);
    }

    /// Adds an ⓘ to a setting's name and explains the setting when hovering over it, or when Tab moves to its control.
    private static void Explain(TextBlock name, string setting, FrameworkElement? control)
    {
        if (!SettingHelp.Texts.TryGetValue(setting, out string? text)) { Log.Info("settings", "Unexplained setting: " + setting); return; }
        text = Brand.T(text);
        name.Inlines.Add(new Run("\u00A0\uE946") { FontFamily = Theme.Icons, FontSize = 11.5, Foreground = Theme.Muted });
        name.Background = System.Windows.Media.Brushes.Transparent; // the whole name reacts, not only its letters
        if (control is not CheckBox) name.HorizontalAlignment = HorizontalAlignment.Left;
        var tip = new ToolTip { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340, FontSize = 13 }, Padding = new(12, 9, 12, 10), PlacementTarget = name, Placement = PlacementMode.Bottom, VerticalOffset = 4 };
        name.ToolTip = tip;
        ToolTipService.SetInitialShowDelay(name, 250);
        ToolTipService.SetShowDuration(name, 60_000);
        AutomationProperties.SetHelpText(name, text);
        if (control is null) return;
        var target = control as Control ?? Descendants(control).OfType<Control>().FirstOrDefault();
        if (target is not null) AutomationProperties.SetHelpText(target, text);

        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        delay.Tick += (_, _) => { delay.Stop(); tip.IsOpen = control.IsKeyboardFocusWithin; };
        control.GotKeyboardFocus += (_, _) => { if (Keyboard.IsKeyDown(Key.Tab)) delay.Start(); };
        control.LostKeyboardFocus += (_, _) => { delay.Stop(); tip.IsOpen = false; };
        control.PreviewKeyDown += (_, e) => { if (e.Key != Key.Tab) { delay.Stop(); tip.IsOpen = false; } };
        control.Unloaded += (_, _) => { delay.Stop(); tip.IsOpen = false; };
    }

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static DockPanel WithButton(UIElement field, Button button)
    {
        var panel = new DockPanel();
        DockPanel.SetDock(button, Dock.Right);
        button.Margin = new(8, 0, 0, 0);
        panel.Children.Add(button);
        panel.Children.Add(field);
        return panel;
    }

    private static Button Button(string text, string name, Action click)
    {
        var button = Named(new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 4, 0, 4) }, name);
        button.Click += (_, _) => click();
        return button;
    }

    private static ComboBox Combo<T>(string name, IEnumerable<(T Value, string Text)> options, T selected, Action<T> changed)
    {
        var box = Named(new ComboBox { SelectedValuePath = "Value" }, name);
        box.ItemsSource = options.Select(o => new Option<T>(o.Value, o.Text)).ToList();
        box.SelectedValue = selected;
        box.SelectionChanged += (_, _) => { if (box.SelectedValue is T value) changed(value); };
        return box;
    }

    private static CheckBox Check(string text, bool on, Action<bool> changed)
    {
        var name = new TextBlock { Text = Brand.T(text), TextWrapping = TextWrapping.Wrap };
        var box = Named(new CheckBox { Content = name, IsChecked = on }, name.Text);
        Explain(name, text, box);
        box.Click += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    private static DockPanel Slide(string name, double min, double max, double step, double value, Func<double, string> format, Action<double> changed)
    {
        var slider = Named(new Slider
        {
            Minimum = min, Maximum = max, Value = value, TickFrequency = step, IsSnapToTickEnabled = true,
            SmallChange = step, LargeChange = step * 2, VerticalAlignment = VerticalAlignment.Center,
        }, name);
        var text = new TextBlock { Text = format(value), MinWidth = 52, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, e) =>
        {
            text.Text = format(e.NewValue);
            changed(e.NewValue);
        };
        var panel = new DockPanel { MinHeight = 32 };
        DockPanel.SetDock(text, Dock.Right);
        panel.Children.Add(text);
        panel.Children.Add(slider);
        return panel;
    }

    private static TextBlock Link(string text, Uri? url)
    {
        var link = new Hyperlink(new Run(text));
        AutomationProperties.SetName(link, text);
        link.Click += (_, _) =>
        {
            if (url is null) return;
            try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { Log.Info("settings", "Couldn't open the link: " + e.Message); }
        };
        return new TextBlock(link) { Margin = new(0, 2, 0, 2), Visibility = url is null ? Visibility.Collapsed : Visibility.Visible };
    }

    /// Saves text a moment after typing stops, on leaving the box, and when the window closes.
    private static void Debounced(TextBox box, List<Action> pending, Action save)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        void Commit()
        {
            timer.Stop();
            save();
        }
        timer.Tick += (_, _) => Commit();
        box.TextChanged += (_, _) =>
        {
            timer.Stop();
            timer.Start();
        };
        box.LostKeyboardFocus += (_, _) => Commit();
        pending.Add(Commit);
    }
}
