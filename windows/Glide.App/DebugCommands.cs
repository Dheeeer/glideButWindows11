using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Glide.App.Actuation;
using Glide.App.Native;
using Glide.App.Perception;
using Glide.App.Settings;
using Glide.App.UI;
using Glide.Core;

namespace Glide.App;

/// Modes for testing without the bar. Exit codes: 0 finished, 1 failed, 2 bad arguments, 3 timed out.
///   --version
///   --dump-screen [--delay seconds]          what the model would see for the front window
///   --run-task "…" [--model id] [--base-url url] [--timeout seconds]   really operates the PC; every question is declined
///   --bar-snapshot prefix                    pictures of the bar's states
///   --transcribe file.wav [--volume 0.01] [--hiss 15] [--no-isolation] [--wake] [--names Discord,Steam]   speech to text on a 16 kHz mono recording
///   --thoughts-snapshot folder               the thought process window with an example, for 12 seconds
///   --list-models provider [--base-url url]
internal static class DebugCommands
{
    public static int Run(string[] args)
    {
        Win32.AttachConsole(-1);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        string? Value(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        double Number(string name, double fallback) => double.TryParse(Value(name), System.Globalization.CultureInfo.InvariantCulture, out double n) ? n : fallback;
        if (args.Contains("--version")) { Console.WriteLine(Program.Version); return 0; }

        int code = 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                GlideApp.LoadAppNotes();
                WindowTools.StartTracking();
                if (args.Contains("--dump-screen")) code = await Dump(Value("--delay"));
                else if (Value("--run-task") is { } task) code = await RunTask(task, Value);
                else if (Value("--bar-snapshot") is { } prefix) code = await Snapshots(prefix);
                else if (Value("--transcribe") is { } wav) { Console.WriteLine("TEXT " + await Voice.WhisperVoice.TranscribeFile(wav, Number("--volume", 1), Number("--hiss", 0), !args.Contains("--no-isolation"), args.Contains("--wake"), Value("--names")?.Split(','))); code = 0; }
                else if (Value("--thoughts-snapshot") is { } to) code = await ThoughtsSnapshot(to);
                else if (Value("--list-models") is { } id) code = await ListModels(id, Value("--base-url"));
                else Console.WriteLine("Unknown option. Known: --version, --dump-screen, --run-task, --bar-snapshot, --list-models");
            }
            catch (Exception e) { Console.WriteLine(e); code = 1; }
            app.Shutdown();
        };
        app.Run();
        return code;
    }

    private static async Task<int> Dump(string? delay)
    {
        await Task.Delay(TimeSpan.FromSeconds(double.TryParse(delay, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0.2));
        var o = await new PerceptionEngine(() => 1280).Observe(true);
        Console.WriteLine(ObservationFormatter.Format(o));
        Console.WriteLine($"({o.Elements.Count} elements in {o.CaptureMilliseconds} ms, screenshot {(o.ScreenshotJpeg?.Length ?? 0) / 1024} KB)");
        return 0;
    }

    private static async Task<int> RunTask(string task, Func<string, string?> value)
    {
        // A throwaway settings file: the run must not change yours.
        string path = Path.Combine(Path.GetTempPath(), $"glide-run-{Environment.ProcessId}.json");
        var saved = GlideSettings.Load();
        var settings = new GlideSettings(path) { Model = value("--model") ?? saved.Model, ClaudePath = saved.ClaudePath, MouseSpeed = saved.MouseSpeed };
        if (value("--base-url") is { } url && ModelChoice.ApiPreset(settings.Model) is { } preset) settings.SetBaseUrl(url, preset);
        var perception = new PerceptionEngine(() => settings.ScreenshotWidth);
        var overlay = new Overlay(() => Environment.GetEnvironmentVariable("GLIDE_VISIBLE") is null);
        var executor = new ActionExecutor(perception, overlay, () => settings.MouseSpeed.GlideSeconds());
        var ui = new ConsoleUI();
        var session = new ModelSessionRouter(settings, new SecretStore());
        executor.Memory = new MemoryKeeper(new MemoryStore(Path.Combine(Program.DataFolder, "Memory")), executor.Launcher);
        var agent = new AgentController(session, perception, executor, ui, () => settings.AgentSettings)
        {
            Memories = () => executor.Memory.Store.Summary(),
            LocateCli = async s => await ClaudeCli.ResolveAsync(s.ClaudePath) is not null,
            FrontmostAppId = () => WindowTools.Describe(WindowTools.Target())?.AppId,
        };
        await executor.Launcher.Prewarm();
        agent.Submit(task);
        int timeout = int.TryParse(value("--timeout"), out int t) ? t : 120;
        long until = Environment.TickCount64 + timeout * 1000L;
        while (agent.Phase.IsBusy && Environment.TickCount64 < until) await Task.Delay(50);
        bool timedOut = agent.Phase.IsBusy;
        agent.Stop();
        session.Shutdown();
        overlay.ClearAnnotations();
        try { File.Delete(path); } catch (IOException) { }
        Console.WriteLine(timedOut ? "TIMED OUT" : ui.Failed ? "FAILED" : "FINISHED");
        return timedOut ? 3 : ui.Failed ? 1 : 0;
    }

    private sealed class ConsoleUI : IAgentUI
    {
        public bool Failed;
        public void AgentPhaseChanged(AgentPhase p) => Console.WriteLine($"[{p.Kind}]");
        public void AgentActivity(string? t) { if (t is not null) Console.WriteLine("  " + t); }
        public void AgentSaid(string t) => Console.WriteLine("SAID " + t);
        public void AgentError(string t) { Failed = true; Console.WriteLine("ERROR " + t); }
        public Task<bool> AgentConfirm(string q) { Console.WriteLine("DECLINED " + q); return Task.FromResult(false); }
        public void AgentMetrics(TurnMetrics m) => Console.WriteLine($"  first token {m.FirstTokenMs} ms, first action {m.FirstActionMs} ms, look {m.PerceptionMs} ms");
        public void AgentTaskStarted(string i) { }
    }

    private static async Task<int> ListModels(string id, string? baseUrl)
    {
        if (ModelPreset.Preset(id) is not { } preset) { Console.WriteLine($"Unknown provider {id}"); return 2; }
        var config = preset.MakeConfig(null, new SecretStore().Key(id), "", baseUrl is null ? null : new Uri(baseUrl));
        foreach (string m in await HttpModelSession.ListModels(config)) Console.WriteLine(m);
        return 0;
    }

    /// The thought process window with a made-up task, kept open for a while so a screenshot can be taken.
    private static async Task<int> ThoughtsSnapshot(string folder)
    {
        var r = new TaskRecorder(folder, () => 20);
        r.Begin("Where do I turn on dark mode?", "haiku");
        r.Add(TraceKind.Say, "Pick Dark in the list I circled.");
        r.End("Done");
        r.Begin("Reply to Sam saying I'll be ten minutes late", "haiku");
        r.Add(TraceKind.Look, "Looked at Slack: Sam Rivera", "64 items on screen, plus a screenshot", ms: 212);
        r.Add(TraceKind.Thought, "Decided what to do", ms: 840);
        r.Add(TraceKind.Why, "The conversation with Sam is open, so I can write in the message box.");
        var click = new GlideAction.Click(new Target.Element(4));
        r.ActionStarted(click, "Click “Message Sam”"); r.ActionFinished(click);
        var type = new GlideAction.TypeText("Hi Sam, I'm running about ten minutes late. See you soon!");
        r.ActionStarted(type, "Type “Hi Sam, I'm running about ten minutes l…”"); r.ActionFinished(type);
        r.Add(TraceKind.Question, "Send the message to Sam?", null, TraceStatus.Approved);
        r.ActionFailed(new GlideAction.Click(new Target.Element(9)), "#9 “Send” is no longer on screen; look again");
        r.Add(TraceKind.Look, "Looked at Slack: Sam Rivera", "61 items on screen", ms: 180);
        r.Add(TraceKind.Why, "The message is still in the box, so I'll send it with Enter.");
        r.ActionStarted(new GlideAction.Key(new KeyCombo("return")), "Press Enter");
        var w = new ThoughtsWindow(r);
        w.Show();
        w.Activate();
        await Task.Delay(12_000);
        return 0;
    }

    private static async Task<int> Snapshots(string prefix)
    {
        foreach (bool dark in new[] { false, true })
        {
            (Theme.ForceDark, Theme.ForceLight) = (dark, !dark);
            string suffix = dark ? "dark" : "light";
            async Task Shot(string name, Action<CommandBar> setup)
            {
                var bar = new CommandBar(BarAnchor.Center, false);
                bar.SetModelName("Haiku");
                bar.ShowBar();
                setup(bar);
                await Task.Delay(500);
                bar.Snapshot($"{prefix}-{name}-{suffix}.png");
                bar.Close();
            }
            await Shot("1rest", _ => { });
            await Shot("2typing", b => b.SetDraft("Open Notepad and write a shopping list"));
            await Shot("3working", b => { b.AgentTaskStarted("Reply to Sam saying I'll be ten minutes late"); b.AgentPhaseChanged(AgentPhase.Acting); b.AgentActivity("Click “Send”"); });
            await Shot("4confirm", b => { b.AgentTaskStarted("Reply to Sam saying I'll be ten minutes late"); b.AgentPhaseChanged(AgentPhase.Confirming); _ = b.AgentConfirm("Send the message to Sam?"); });
            await Shot("5done", b => { b.AgentTaskStarted("Where do I turn on dark mode?"); b.AgentPhaseChanged(AgentPhase.Thinking); b.AgentSaid("Pick Dark in the list I circled."); b.AgentPhaseChanged(AgentPhase.Idle); });
            await Shot("6error", b => { b.AgentTaskStarted("Open Spotify"); b.AgentError("Add your DeepSeek API key in Wlide Settings."); });
            await Shot("7voice", b => { b.SetListening(true); b.SetLevel(0.8); });
        }
        return 0;
    }
}
