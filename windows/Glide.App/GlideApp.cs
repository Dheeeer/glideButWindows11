using System.IO;
using System.Windows.Threading;
using Glide.App.Actuation;
using Glide.App.Native;
using Glide.App.Perception;
using Glide.App.Settings;
using Glide.App.UI;
using Glide.App.Voice;
using Glide.Core;

namespace Glide.App;

/// Creates the parts and wires them together.
internal sealed class GlideApp : IDisposable
{
    private GlideSettings settings = null!;
    private SecretStore secrets = null!;
    private ModelSessionRouter session = null!;
    private AgentController agent = null!;
    private CommandBar bar = null!;
    private Overlay overlay = null!;
    private Tray tray = null!;
    /// The two system-wide shortcuts: one to type, one to talk.
    private sealed class Binding { public HotKey? Key; public Shortcut? Shortcut; public string? Problem; }
    private readonly Binding typing = new(), talking = new();
    private UserActivityMonitor activity = null!;
    private IVoice voice = null!;
    private ReplySpeaker speaker = null!;
    private SettingsWindow? settingsWindow;
    private ThoughtsWindow? thoughtsWindow;
    private TaskRecorder recorder = null!;
    private MemoryKeeper memory = null!;
    private MemoryWindow? memoryWindow;
    private bool askingToForget;
    private int keptAnyway;
    private readonly DispatcherTimer settingsDelay = new() { Interval = TimeSpan.FromMilliseconds(600) }, drawingsFade = new() { Interval = TimeSpan.FromSeconds(8) };
    private string lastInstruction = "", shownModel = "";
    private int hintCheck;
    private bool voiceFailed;

    /// Set when the app closes to be replaced by a new version.
    public string? UpdateFiles { get; private set; }
    private bool offering;

    public void Start(bool hidden, bool updateFailed)
    {
        settings = GlideSettings.Load();
        secrets = new SecretStore();
        settings.RepairStartup();
        Brand.Load(settings.AppName);
        LoadAppNotes();
        WindowTools.StartTracking();

        var perception = new PerceptionEngine(() => settings.ScreenshotWidth);
        overlay = new Overlay(() => settings.HideFromScreenCapture);
        var executor = new ActionExecutor(perception, overlay, () => settings.MouseSpeed.GlideSeconds());
        bar = new CommandBar(settings.BarAnchor, settings.HideFromScreenCapture);
        executor.PassThrough = points => Theme.LetThrough([bar, settingsWindow, thoughtsWindow, memoryWindow], points);
        session = new ModelSessionRouter(settings, secrets);
        speaker = new ReplySpeaker(() => settings.SpeakReplies);
        agent = new AgentController(session, perception, executor, new SpokenUI(bar, speaker), () => settings.AgentSettings)
        {
            FrontmostAppId = () => WindowTools.Describe(WindowTools.Target())?.AppId,
            LocateCli = async s => await ClaudeCli.ResolveAsync(s.ClaudePath) is not null,
            OnPhaseChange = PhaseChanged,
            Trace = recorder = new TaskRecorder(Path.Combine(Program.DataFolder, "Thoughts"), () => settings.SavedTasks),
        };
        executor.Memory = memory = new MemoryKeeper(new MemoryStore(Path.Combine(Program.DataFolder, "Memory")), executor.Launcher);
        agent.Memories = () => memory.Store.Summary();
        voice = new WhisperVoice(() => new VoiceOptions(settings.VoiceLanguage, settings.VoiceCommitPause, settings.VoiceModel, settings.AfterCommand == AfterCommand.StopListening, settings.VoiceIsolation, settings.AutomaticVolume) { WakePhrases = settings.WakeListening ? settings.WakePhrases : [], Names = () => NamesToExpect(executor) });
        activity = new UserActivityMonitor { PauseOnInput = settings.PauseOnUserInput, OnUserTakeover = agent.UserTookOver, OnUserIdle = agent.UserResumed, OnDoubleEscape = StopTask };
        tray = new Tray(settings.HotKey.DisplayName, ShowBar, StopTask, NewConversation, ShowSettings, () => ShowSetup(), CheckFromTray, () => System.Windows.Application.Current.Shutdown());

        bar.OnSubmit = t => Submit(t, InputSource.Typed);
        bar.OnStop = StopTask;
        bar.OnToggleVoice = ToggleVoice;
        bar.OnOpenSettings = ShowSettings;
        bar.OnOpenThoughts = ShowThoughts;
        bar.OnOpenMemory = ShowMemory;
        bar.OnRetry = () =>
        {
            // After a microphone problem this means the microphone, not the last task over again.
            if (voiceFailed) VoiceShortcut(); else if (lastInstruction.Length > 0) Submit(lastInstruction, InputSource.Typed);
        };
        bar.OnPickModel = id => settings.Model = id;
        bar.CurrentModel = () => settings.Model;
        bar.OnHideCompany = settings.SetHidden;
        bar.OnCancelVoice = () => voice.Cancel();
        bar.AnswerCountdown = () => settings.AnswerCountdown ? settings.AnswerCountdownSeconds : 0;
        bar.OnQuestion = HoldAnswerKeys;
        bar.ModelMenu = ModelMenu;
        bar.OnAnchorChanged = a => settings.BarAnchor = a;

        voice.OnPartial = bar.SetTranscript;
        voice.OnLevel = bar.SetLevel;
        voice.OnUtterance = t => { bar.SetTranscript(null); Submit(t, InputSource.Voice); };
        voice.OnStopped = () => { bar.SetListening(false); ReleaseEscape(); };
        voice.OnWake = Woken;
        voice.OnWaitingChanged = () => tray.Waiting = voice.IsWaiting;
        voice.OnError = VoiceProblem;

        settingsDelay.Tick += (_, _) => { settingsDelay.Stop(); ApplySettings(); };
        void Later() { settingsDelay.Stop(); settingsDelay.Start(); }
        settings.Changed += Later;
        secrets.Changed += Later;
        session.IsBusy = () => agent.Phase.IsBusy;
        drawingsFade.Tick += (_, _) => { drawingsFade.Stop(); overlay.ClearAnnotations(); };

        settings.VoiceHotKey ??= Shortcut.VoiceSuggestions.FirstOrDefault(s => s != settings.HotKey && Native.HotKey.IsFree(s), Shortcut.VoiceSuggestions[0]);
        RegisterHotKeys();
        ShowModel();
        _ = executor.Launcher.Prewarm();
        if (!hidden) bar.ShowBar();
        _ = RefreshHint();
        agent.Prewarm();
        if (!settings.HasCompletedSetup) ShowSetup();
        voice.RefreshWake();
        if (updateFailed) bar.AgentError("The new version didn't start, so Wlide went back to this one. You can keep using it.");
        else if (settings.CheckForUpdates) Run(CheckAtStart);
    }

    public void ShowBar()
    {
        bar.FocusInput();
        agent.Prewarm();
        session.WarmUp();
        _ = RefreshHint();
    }

    private void ToggleBar()
    {
        if (bar.IsVisible && bar.IsActive && !bar.HasPendingConfirmation) bar.Minimize(); else ShowBar();
    }

    private void Submit(string text, InputSource source)
    {
        voiceFailed = false;
        if (agent.Phase.IsBusy) bar.NoteSteer(text); else lastInstruction = text;
        speaker.Stop();
        // The keyboard goes back to your app right away, so the first look sees it in front.
        Run(async () =>
        {
            if (await WindowTools.HandBackFocus()) await Task.Delay(30);
            agent.Submit(text, source);
        });
    }

    private void StopTask()
    {
        if (!agent.Phase.IsBusy) return;
        bar.NoteStopRequested();
        agent.Stop();
    }

    private void NewConversation()
    {
        agent.NewConversation();
        overlay.ClearAnnotations();
        overlay.Working = false;
    }

    private void PhaseChanged(AgentPhase phase)
    {
        activity.AgentActive = phase.IsBusy;
        tray.Busy = phase.IsBusy;
        overlay.Working = phase.IsBusy && phase.Kind != AgentPhaseKind.Paused;
        drawingsFade.Stop();
        if (phase.Kind == AgentPhaseKind.Idle && !settings.KeepDrawings) drawingsFade.Start();
        if (phase.Kind == AgentPhaseKind.Error) _ = RefreshHint();
        if (!phase.IsBusy) Run(ForgetOld);
    }

    /// What the user may name aloud: their own words, then running apps, then installed ones.
    private IReadOnlyList<string> NamesToExpect(ActionExecutor executor)
        => [.. settings.VoiceWords.Append(Brand.Name).Concat(WindowTools.AppWindows().Select(h => WindowTools.Describe(h)?.Name ?? "")).Concat(executor.Launcher.Names.Where(SpokenNames.IsUseful))
            .Where(n => n.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// The talking shortcut: shows the bar and listens; pressed again, sends what you said and stops listening. The
    /// bar doesn't take the keyboard, so your app stays in front.
    private void VoiceShortcut()
    {
        if (!voice.IsListening) bar.ShowForVoice();
        ToggleVoice();
    }

    /// A wake phrase was heard. Your app keeps the keyboard; Esc takes it back.
    private void Woken()
    {
        voiceFailed = false;
        speaker.Stop();
        bar.ClearError();
        bar.ShowForVoice();
        bar.SetListening(true);
        ReleaseEscape();
        escape = new HotKey(new Shortcut(0, 0x1B), () => voice.Cancel());
        agent.Prewarm();
        session.WarmUp();
    }

    /// Esc, only while a wake phrase has the microphone on.
    private HotKey? escape;
    private void ReleaseEscape() { escape?.Dispose(); escape = null; }

    // ---- Answering a question from any app

    private HotKey? approve, decline;

    /// The two keys belong to Wlide only while it asks something.
    private void HoldAnswerKeys(bool asking)
    {
        approve?.Dispose();
        decline?.Dispose();
        approve = decline = null;
        string? yes = null, no = null;
        if (asking && settings.ApproveHotKey is { } a)
        {
            approve = new HotKey(a, () => bar.AnswerWithKey(true));
            if (approve.Registered) yes = a.DisplayName; else Log.Info("app", "The approve shortcut is taken");
        }
        if (asking && settings.DeclineHotKey is { } d)
        {
            decline = new HotKey(d, () => bar.AnswerWithKey(false));
            if (decline.Registered) no = d.DisplayName; else Log.Info("app", "The decline shortcut is taken");
        }
        if (asking) bar.ShowAnswerKeys(yes, no);
    }

    private void VoiceProblem(string message)
    {
        ReleaseEscape();
        voiceFailed = true;
        bar.SetListening(false);
        bar.AgentError(message);
    }

    private void ToggleVoice()
    {
        voiceFailed = false;
        bar.ClearError();
        if (voice.IsListening)
        {
            voice.StopAndCommit();
            return;
        }
        speaker.Stop();
        bar.SetListening(true);
        agent.Prewarm();
        session.WarmUp();
        Run(async () =>
        {
            try { await voice.Start(); }
            catch (Exception e) { VoiceProblem(e.Message); }
        });
    }

    // ---- Updates

    private async Task CheckAtStart()
    {
        await Task.Delay(3000); // starting up comes first
        Updater.Release? release;
        try { release = await Updater.Check(); }
        catch (Exception e) { Log.Info("update", "Couldn't check: " + e.Message); return; } // offline, most likely
        if (release is null || release.Version.ToString() == settings.SkippedVersion) return;
        // Never in the middle of a task or the first setup.
        while (agent.Phase.IsBusy || voice.IsListening || !settings.HasCompletedSetup) await Task.Delay(1000);
        Offer(release);
    }

    private void Offer(Updater.Release release)
    {
        if (offering) return;
        offering = true;
        var w = new UpdateWindow(release);
        w.Closed += (_, _) =>
        {
            offering = false;
            if (w.Skipped) settings.SkippedVersion = release.Version.ToString();
            if (w.NewFiles is null) return;
            UpdateFiles = w.NewFiles;
            System.Windows.Application.Current.Shutdown();
        };
        w.Show();
        w.Activate();
    }

    /// The same from the menu next to the clock: a new version opens its window, anything else is said in the bar.
    private void CheckFromTray() => Run(async () =>
    {
        string answer = await CheckNow();
        if (!offering) bar.Tell(answer);
    });

    /// The button in Settings. Returns what to tell the user.
    private async Task<string> CheckNow()
    {
        try
        {
            if (await Updater.Check() is not { } release) return "You have the newest version.";
            Offer(release);
            return $"Version {release.Version} is available.";
        }
        catch (Exception e)
        {
            Log.Info("update", e.Message);
            return "Couldn't reach GitHub. Check your internet connection and try again.";
        }
    }

    // ---- Settings

    private void ShowSettings()
    {
        if (settingsWindow is null)
        {
            settingsWindow = new SettingsWindow(settings, secrets, () => voice.Status, voice.Test, CheckNow, () => voice.WakeStatus);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
            Theme.PrepareLetThrough(settingsWindow, settings.HideFromScreenCapture);
            settingsWindow.Show();
        }
        settingsWindow.Activate();
    }

    private void ShowThoughts()
    {
        if (thoughtsWindow is null)
        {
            thoughtsWindow = new ThoughtsWindow(recorder);
            thoughtsWindow.Closed += (_, _) => thoughtsWindow = null;
            Theme.PrepareLetThrough(thoughtsWindow, settings.HideFromScreenCapture);
            thoughtsWindow.Show();
        }
        if (thoughtsWindow.WindowState == System.Windows.WindowState.Minimized) thoughtsWindow.WindowState = System.Windows.WindowState.Normal;
        thoughtsWindow.Activate();
    }

    private void ShowMemory()
    {
        if (memoryWindow is null)
        {
            memoryWindow = new MemoryWindow(memory.Store, m => Run(async () => bar.Tell(await memory.Reopen(m, CancellationToken.None))));
            memoryWindow.Closed += (_, _) => memoryWindow = null;
            Theme.PrepareLetThrough(memoryWindow, settings.HideFromScreenCapture);
            memoryWindow.Show();
        }
        if (memoryWindow.WindowState == System.Windows.WindowState.Minimized) memoryWindow.WindowState = System.Windows.WindowState.Normal;
        memoryWindow.Activate();
    }

    /// Deletes the oldest memories above the limit, after asking when the user wants that. Never in the middle of a task.
    private async Task ForgetOld()
    {
        await Task.Delay(700); // the answer to the user first
        if (askingToForget || agent.Phase.IsBusy) return;
        var old = memory.Store.Overdue(settings.SavedMemories);
        if (old.Count == 0) { keptAnyway = 0; return; }
        if (!settings.AskBeforeForgetting) { memory.Store.Delete(old); return; }
        if (old.Count <= keptAnyway) return; // "Keep for now" holds until there are more
        askingToForget = true;
        var w = new ForgetWindow(memory.Store, old, settings.SavedMemories);
        w.Closed += (_, _) =>
        {
            askingToForget = false;
            if (w.Delete) memory.Store.Delete(old.Where(m => !m.Pinned));
            keptAnyway = memory.Store.Overdue(settings.SavedMemories).Count;
        };
        w.Show();
        w.Activate();
    }

    private void ShowSetup()
    {
        var w = SettingsWindow.ShowSetup(settings, secrets, () => voice.Status, voice.Test, CheckNow, () => voice.WakeStatus);
        w.Closed += (_, _) =>
        {
            settings.HasCompletedSetup = true;
            ShowBar();
        };
    }

    private void ApplySettings()
    {
        activity.PauseOnInput = settings.PauseOnUserInput;
        recorder.Prune();
        Run(ForgetOld);
        voice.RefreshWake();
        foreach (var w in new System.Windows.Window?[] { settingsWindow, thoughtsWindow, memoryWindow }) if (w is not null) Theme.PrepareLetThrough(w, settings.HideFromScreenCapture);
        RegisterHotKeys();
        Theme.MakeAuxiliary(bar, false, settings.HideFromScreenCapture);
        ShowModel();
        agent.SettingsChanged();
        _ = RefreshHint();
    }

    private void RegisterHotKeys()
    {
        // Both go before either comes back, so the two can be swapped.
        if (typing.Shortcut != settings.HotKey) Release(typing);
        if (talking.Shortcut != settings.VoiceHotKey) Release(talking);
        Hold(typing, settings.HotKey, ToggleBar);
        Hold(talking, settings.VoiceHotKey, VoiceShortcut);
        tray.HotKey = settings.HotKey.DisplayName;

        static void Release(Binding b) { b.Key?.Dispose(); b.Key = null; b.Shortcut = null; }
        void Hold(Binding b, Shortcut? s, Action pressed)
        {
            if (b.Key is not null || s is not { } shortcut) return;
            b.Shortcut = shortcut;
            b.Key = new HotKey(shortcut, pressed);
            if (b.Problem is not null) bar.ClearError(b.Problem);
            b.Problem = b.Key.Registered ? null : $"The shortcut {shortcut.DisplayName} is used by another app. Set another one in Settings, under App.";
            if (b.Problem is not null) bar.AgentError(b.Problem);
        }
    }

    private void ShowModel()
    {
        if (shownModel == settings.Model) return;
        shownModel = settings.Model;
        bar.SetModelName(ModelChoice.Named(settings.Model).Name);
    }

    private IReadOnlyList<ModelMenuSection> ModelMenu()
    {
        var sections = new List<ModelMenuSection> { new(GlideSettings.ClaudeProviderId, "Claude Code", ModelChoice.Claude, settings.IsHidden(GlideSettings.ClaudeProviderId)) };
        foreach (var p in ModelPreset.All.Where(p => p.Backend != ModelBackend.ClaudeCode))
            if (settings.HasUsed(p) || secrets.HasKey(p.Id))
                sections.Add(new(p.Id, p.Title, ModelChoice.Choices(p, 5, [settings.Model, ModelChoice.ApiId(p, settings.LastModel(p))]), settings.IsHidden(p.Id)));
        return sections;
    }

    /// What still has to be set up before a task can run, shown in the bar.
    private async Task RefreshHint()
    {
        int check = ++hintCheck;
        string? hint = null;
        try
        {
            if (ModelChoice.ApiPreset(settings.Model) is { } preset)
            {
                hint = settings.ProviderSetupProblem(preset, ModelChoice.ApiModel(settings.Model), secrets.HasKey(preset.Id));
                if (hint is null && preset.Backend == ModelBackend.OpenCode && await OpenCodeCli.ResolveAsync() is null)
                    hint = "OpenCode isn't installed. Get it from opencode.ai, or pick another provider in Settings.";
            }
            else
            {
                var s = await ClaudeCli.StatusAsync(settings.ClaudePath);
                hint = !s.IsInstalled ? "Claude Code isn't installed. Install it from claude.com/claude-code, or pick another AI in Settings."
                    : !s.LoggedIn ? "Claude Code isn't signed in. Open a terminal, run claude once, and sign in there." : null;
            }
        }
        catch (Exception e) { Log.Info("app", "Status check failed: " + e.Message); }
        if (check == hintCheck) bar.SetHint(hint);
    }

    /// Your own tips per app, in %LOCALAPPDATA%\Glide\AppNotes.json: {"chrome": "I keep work tabs pinned on the left"}.
    internal static void LoadAppNotes()
    {
        try
        {
            string path = Path.Combine(Program.DataFolder, "AppNotes.json");
            if (File.Exists(path)) AppNotes.Custom = AppNotes.Parse(File.ReadAllBytes(path));
        }
        catch (Exception e) { Log.Info("app", "AppNotes.json: " + e.Message); }
    }

    private static async void Run(Func<Task> body)
    {
        try { await body(); } catch (Exception e) { Log.Info("app", e.ToString()); }
    }

    public void Dispose()
    {
        activity?.Dispose();
        recorder?.End("Interrupted");
        voice?.Dispose();
        speaker?.Stop();
        session?.Shutdown();
        ReleaseEscape();
        HoldAnswerKeys(false);
        typing.Key?.Dispose();
        talking.Key?.Dispose();
        tray?.Dispose();
    }

    /// Passes everything to the bar, and says the model's messages aloud.
    private sealed class SpokenUI(IAgentUI ui, ReplySpeaker speaker) : IAgentUI
    {
        public void AgentPhaseChanged(AgentPhase p) => ui.AgentPhaseChanged(p);
        public void AgentActivity(string? t) => ui.AgentActivity(t);
        public void AgentSaid(string t) { ui.AgentSaid(t); speaker.Say(t); }
        public void AgentError(string t) => ui.AgentError(t);
        public Task<bool> AgentConfirm(string q) { speaker.Say(q); return ui.AgentConfirm(q); }
        public void AgentMetrics(TurnMetrics m) => ui.AgentMetrics(m);
        public void AgentTaskStarted(string i) => ui.AgentTaskStarted(i);
    }
}
