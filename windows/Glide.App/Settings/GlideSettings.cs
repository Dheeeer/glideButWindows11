// No WPF or Win32 here: Glide.Tests links this file. (The registry part is in GlideSettings.Startup.cs.)
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Glide.Core;

namespace Glide.App.Settings;

/// How quickly the agent glides the pointer before clicking.
public enum MouseSpeed { Instant, Fast, Balanced, Deliberate }

/// Global shortcut that shows/hides the Glide panel.
/// Whether the microphone stays on once a spoken command has been sent.
public enum AfterCommand { StopListening, KeepListening }

public enum BarAnchor { Left, Center, Right }

/// Whether screenshots go to an API model. Automatic sends them unless the preset lists the model as text-only.
public enum ProviderImageMode { Automatic, Always, Never }

public static class SettingNames
{
    /// Pointer glide duration before a click/drag.
    public static double GlideSeconds(this MouseSpeed speed) => speed switch
    {
        MouseSpeed.Instant => 0, MouseSpeed.Fast => 0.07, MouseSpeed.Balanced => 0.18, _ => 0.45,
    };

    public static string DisplayName(this ProviderImageMode mode) => mode switch
    {
        ProviderImageMode.Automatic => "Automatic", ProviderImageMode.Always => "On", _ => "Off",
    };
}

/// Model choices offered in the UI. For Claude Code, `Id` is passed to `claude --model`; API models use
/// "<preset id>/<model>", split at the first slash.
public sealed record ModelChoice(string Id, string Name, string Detail)
{
    public static readonly IReadOnlyList<ModelChoice> Claude =
    [
        new("haiku", "Fastest", "Claude Haiku 5.5 — lowest latency"),
        new("sonnet", "Balanced", "Claude Sonnet 5.5 — smarter, still quick"),
        new("opus", "Smartest", "Claude Opus 5.5 — best for hard tasks"),
    ];

    /// API models with a friendlier name than their model id.
    private static readonly IReadOnlyList<ModelChoice> Friendly =
    [
        new("minimax/DeepSeek-Flash", "DeepSeek Flash", "DeepSeek V4.1 Flash on MiniMax — fast, uses your API key"),
        new("minimax/MiniMax-M3.1-Flash", "MiniMax Flash", "MiniMax M3.1 Flash — uses your API key"),
        new("minimax/MiniMax-M3", "MiniMax M3", "MiniMax M3 — uses your API key"),
    ];

    public static string ApiId(ModelPreset preset, string model) => $"{preset.Id}/{model}";

    public static ModelChoice Named(string id)
    {
        if (Claude.Concat(Friendly).FirstOrDefault(c => c.Id == id) is { } known) return known;
        if (ApiPreset(id) is not { } preset) return new(id, id, id);
        var model = ApiModel(id);
        var cost = preset.Backend == ModelBackend.OpenCode
            ? model.EndsWith("-free", StringComparison.Ordinal) ? "free through OpenCode" : "through OpenCode"
            : preset.IsLocal ? "runs on this PC" : "uses your API key";
        return new(id, ShortName(model, preset), $"{(model.Length == 0 ? "No model chosen" : model)} on {preset.Title} — {cost}");
    }

    /// "Fastest — Claude Haiku 5.5" for Claude Code, the friendly name or full model id for API models.
    public string MenuTitle
    {
        get
        {
            if (ApiPreset(Id) is not null) return Friendly.Contains(this) ? Name : ApiModel(Id);
            var model = Detail.Split(" — ")[0];
            return model == Name ? Name : $"{Name} — {model}";
        }
    }

    /// The API provider for an id like "minimax/DeepSeek-Flash"; null for Claude Code models.
    public static ModelPreset? ApiPreset(string id) =>
        id.IndexOf('/') is var slash and >= 0 && ModelPreset.Preset(id[..slash]) is { Backend: not ModelBackend.ClaudeCode } p ? p : null;

    public static string ApiModel(string id) => id[(id.IndexOf('/') + 1)..];

    /// The command bar pill's label: the model id without its vendor folder, at most 24 characters.
    public static string ShortName(string model, ModelPreset preset)
    {
        var trimmed = model.Trim();
        if (trimmed.Length == 0) return preset.Title;
        var last = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? trimmed;
        return last.Length <= 24 ? last : last[..(char.IsHighSurrogate(last[22]) ? 22 : 23)] + "…";
    }

    /// Up to `limit` suggested models of a provider, followed by `extra` ids not already listed.
    public static IReadOnlyList<ModelChoice> Choices(ModelPreset preset, int limit = 5, IEnumerable<string>? extra = null)
    {
        var ids = preset.Models.Take(limit).Select(m => ApiId(preset, m)).ToList();
        foreach (var id in extra ?? [])
            if (!ids.Contains(id) && ApiPreset(id)?.Id == preset.Id && ApiModel(id).Length > 0) ids.Add(id);
        return ids.Select(Named).ToList();
    }
}

/// A titled group of models in the command bar's menu.
public sealed record ModelMenuSection(string Id, string Title, IReadOnlyList<ModelChoice> Choices, bool Hidden = false);

/// User preferences in %LOCALAPPDATA%\Glide\settings.json. Used on the UI thread; every change is saved at
/// once and raises `Changed`.
public sealed partial class GlideSettings
{
    /// The id the provider picker uses for Claude Code.
    public const string ClaudeProviderId = "claude";

    public event Action? Changed;
    /// What the app calls itself unless the user picks another name.
    public const string DefaultName = "Wlide";

    private readonly string path;

    private string model = "haiku", effort = "low", customInstructions = "", claudePath = "", voiceLanguage = "", voiceModel = "base";
    private MouseSpeed mouseSpeed = MouseSpeed.Fast;
    private ScreenshotPolicy screenshotPolicy = ScreenshotPolicy.Auto;
    private int screenshotWidth = 1280, maxStepsPerTask = 40;
    private double voiceCommitPause = DefaultPause;
    private const double DefaultPause = 1.2;
    private AfterCommand afterCommand = AfterCommand.StopListening;
    private bool voiceIsolation = true, automaticVolume = true;
    private bool speakReplies, keepDrawings = true, pauseOnUserInput = true, instantCommands = true, hideFromScreenCapture = true, hasCompletedSetup;
    private Shortcut hotKey = Shortcut.Default;
    private Shortcut? voiceHotKey;
    private string appName = DefaultName;
    private bool explainSteps = true;
    private int savedTasks = 20, savedMemories = 50;
    private bool askBeforeForgetting = true;
    private bool checkForUpdates = true;
    private string skippedVersion = "";
    private bool wakeListening, answerCountdown = true;
    private int answerCountdownSeconds = 3;
    private Shortcut? approveHotKey, declineHotKey;
    private List<string> wakePhrases = [.. Glide.App.Voice.WakePhrases.Defaults];
    private readonly HashSet<string> hiddenProviders = [];
    private List<string> voiceWords = [];
    private BarAnchor barAnchor = BarAnchor.Center;
    private readonly Dictionary<string, string> baseUrls = [], imageModes = [], providerModels = [];

    public static string DefaultDirectory => AppFolder.Path;

    public static GlideSettings Load() => new(null);

    public GlideSettings(string? path)
    {
        this.path = path ?? Path.Combine(DefaultDirectory, "settings.json");
        Read();
    }

    public string Model
    {
        get => model;
        set
        {
            if (model == value) return;
            model = value;
            // The last model used with each provider, so switching back and forth keeps the choice.
            var preset = ModelChoice.ApiPreset(value);
            providerModels[preset?.Id ?? ClaudeProviderId] = preset is null ? value : ModelChoice.ApiModel(value);
            Commit();
        }
    }
    public string Effort { get => effort; set => Set(ref effort, value); }
    public MouseSpeed MouseSpeed { get => mouseSpeed; set => Set(ref mouseSpeed, value); }
    public ScreenshotPolicy ScreenshotPolicy { get => screenshotPolicy; set => Set(ref screenshotPolicy, value); }
    /// Canvas / screenshot width in pixels (1024, 1280 or 1568).
    public int ScreenshotWidth { get => screenshotWidth; set => Set(ref screenshotWidth, ValidWidth(value)); }
    public int MaxStepsPerTask { get => maxStepsPerTask; set => Set(ref maxStepsPerTask, value > 0 ? value : 40); }
    public string CustomInstructions { get => customInstructions; set => Set(ref customInstructions, value); }
    /// Override for the `claude` path; empty = auto-detect.
    public string ClaudePath { get => claudePath; set => Set(ref claudePath, value); }
    /// BCP-47 tag for speech recognition; empty = automatic.
    public string VoiceLanguage { get => voiceLanguage; set => Set(ref voiceLanguage, value); }
    /// Seconds of silence after which spoken words are sent.
    public double VoiceCommitPause { get => voiceCommitPause; set => Set(ref voiceCommitPause, value > 0 ? value : DefaultPause); }
    public AfterCommand AfterCommand { get => afterCommand; set => Set(ref afterCommand, value); }
    /// Removes background noise from the microphone.
    public bool VoiceIsolation { get => voiceIsolation; set => Set(ref voiceIsolation, value); }
    /// Boosts a faint voice.
    public bool AutomaticVolume { get => automaticVolume; set => Set(ref automaticVolume, value); }
    /// "tiny", "base" or "small".
    public string VoiceModel { get => voiceModel; set => Set(ref voiceModel, value); }
    public bool SpeakReplies { get => speakReplies; set => Set(ref speakReplies, value); }
    /// Opens the bar to type.
    public Shortcut HotKey { get => hotKey; set => Set(ref hotKey, value); }
    /// Opens the bar listening. Null until Glide has picked a free one at first start.
    public Shortcut? VoiceHotKey { get => voiceHotKey; set => Set(ref voiceHotKey, value); }
    /// Keep drawings on screen after a task finishes.
    public bool KeepDrawings { get => keepDrawings; set => Set(ref keepDrawings, value); }
    public bool PauseOnUserInput { get => pauseOnUserInput; set => Set(ref pauseOnUserInput, value); }
    public bool InstantCommands { get => instantCommands; set => Set(ref instantCommands, value); }
    public bool HideFromScreenCapture { get => hideFromScreenCapture; set => Set(ref hideFromScreenCapture, value); }
    public bool HasCompletedSetup { get => hasCompletedSetup; set => Set(ref hasCompletedSetup, value); }
    /// The AI adds a short reason to each set of steps.
    public bool ExplainSteps { get => explainSteps; set => Set(ref explainSteps, value); }
    /// How many tasks' thought processes are kept.
    public int SavedTasks { get => savedTasks; set => Set(ref savedTasks, Math.Clamp(value, 1, 500)); }
    /// How many memories are kept, not counting pinned ones.
    public int SavedMemories { get => savedMemories; set => Set(ref savedMemories, Math.Clamp(value, 1, 500)); }
    /// Ask before old memories are deleted automatically.
    public bool AskBeforeForgetting { get => askBeforeForgetting; set => Set(ref askBeforeForgetting, value); }
    /// Look for a new version at every start.
    public bool CheckForUpdates { get => checkForUpdates; set => Set(ref checkForUpdates, value); }
    public string SkippedVersion { get => skippedVersion; set => Set(ref skippedVersion, value); }
    /// Listen on this PC for the wake phrases while the microphone is off.
    public bool WakeListening { get => wakeListening; set => Set(ref wakeListening, value); }
    public IReadOnlyList<string> WakePhrases
    {
        get => wakePhrases;
        set
        {
            var clean = CleanPhrases(value);
            if (clean.SequenceEqual(wakePhrases)) return;
            wakePhrases = clean;
            Commit();
        }
    }
    private static List<string> CleanPhrases(IEnumerable<string> phrases) =>
        [.. phrases.Select(p => p.Trim()).Where(p => p.Any(char.IsLetterOrDigit) && p.Length <= Glide.App.Voice.WakePhrases.MaxLength).Distinct(StringComparer.OrdinalIgnoreCase).Take(Glide.App.Voice.WakePhrases.Max)];

    /// Names and other words the speech model should know.
    public IReadOnlyList<string> VoiceWords
    {
        get => voiceWords;
        set
        {
            List<string> clean = [.. value.Select(w => w.Trim()).Where(w => w.Any(char.IsLetterOrDigit) && w.Length <= Glide.App.Voice.SpokenNames.MaxLength).Distinct(StringComparer.OrdinalIgnoreCase).Take(Glide.App.Voice.SpokenNames.Max)];
            if (clean.SequenceEqual(voiceWords)) return;
            voiceWords = clean;
            Commit();
        }
    }

    /// Wait a moment after a question was answered with the mouse, so you can let go of it.
    public bool AnswerCountdown { get => answerCountdown; set => Set(ref answerCountdown, value); }
    public int AnswerCountdownSeconds { get => answerCountdownSeconds; set => Set(ref answerCountdownSeconds, Math.Clamp(value, 1, 10)); }
    /// Answer a question from any app. Null: not set.
    public Shortcut? ApproveHotKey { get => approveHotKey; set => Set(ref approveHotKey, value); }
    public Shortcut? DeclineHotKey { get => declineHotKey; set => Set(ref declineHotKey, value); }

    /// Companies left out of the bar's AI menu. They keep working.
    public bool IsHidden(string providerId) => hiddenProviders.Contains(providerId);
    public void SetHidden(string providerId, bool hidden)
    {
        if (hidden ? hiddenProviders.Add(providerId) : hiddenProviders.Remove(providerId)) Commit();
    }
    /// The user's own name for the app, shown everywhere in it.
    public string AppName { get => appName; set => Set(ref appName, value.Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 30)] : DefaultName); }
    public BarAnchor BarAnchor { get => barAnchor; set => Set(ref barAnchor, value); }

    public AgentSettings AgentSettings => new()
    {
        Model = model, Effort = effort, MaxStepsPerTask = maxStepsPerTask, ScreenshotPolicy = screenshotPolicy,
        CustomInstructions = customInstructions, ClaudePath = claudePath, InstantCommands = instantCommands, ExplainSteps = explainSteps,
    };

    // ---- Providers

    /// The API provider of the selected model, or null when Claude Code runs it.
    public ModelPreset? ApiPreset => ModelChoice.ApiPreset(model);
    public string ProviderId => ApiPreset?.Id ?? ClaudeProviderId;

    /// Switches provider, restoring the model last used with it (else its default).
    public void SelectProvider(string id)
    {
        if (id == ProviderId) return;
        if (id == ClaudeProviderId)
        {
            var last = providerModels.GetValueOrDefault(ClaudeProviderId) ?? "";
            Model = ModelChoice.Claude.Any(c => c.Id == last) ? last : "haiku";
        }
        else if (ModelPreset.Preset(id) is { Backend: not ModelBackend.ClaudeCode } preset)
            Model = ModelChoice.ApiId(preset, LastModel(preset));
    }

    public string LastModel(ModelPreset preset) => providerModels.GetValueOrDefault(preset.Id) ?? preset.DefaultModel;
    public bool HasUsed(ModelPreset preset) => providerModels.ContainsKey(preset.Id);

    /// The base URL text the user saved for a preset, or "".
    public string BaseUrlText(ModelPreset preset) => baseUrls.GetValueOrDefault(preset.Id) ?? "";
    public Uri? CustomBaseUrl(ModelPreset preset) => preset.AllowsCustomBaseUrl ? ParseBaseUrl(BaseUrlText(preset)) : null;

    public void SetBaseUrl(string text, ModelPreset preset) => Put(baseUrls, preset.Id, text.Trim());

    /// The URL requests go to: the user's, else the preset's.
    public Uri BaseUrl(ModelPreset preset) => CustomBaseUrl(preset) ?? preset.BaseUrl;

    /// The generic presets ship with a placeholder URL: they need the user's.
    public bool NeedsBaseUrl(ModelPreset preset) =>
        (preset == ModelPreset.Custom || preset == ModelPreset.CustomOpenAI) && CustomBaseUrl(preset) is null;

    public ProviderImageMode ImageMode(ModelPreset preset) =>
        Enum.TryParse<ProviderImageMode>(imageModes.GetValueOrDefault(preset.Id), true, out var m) ? m : ProviderImageMode.Automatic;

    public void SetImageMode(ProviderImageMode mode, ModelPreset preset) =>
        Put(imageModes, preset.Id, mode == ProviderImageMode.Automatic ? "" : mode.ToString().ToLowerInvariant());

    /// False for Ollama, LM Studio and OpenAI-compatible servers on this PC or the local network.
    public bool RequiresApiKey(ModelPreset preset) => preset.MakeConfig("m", baseUrl: BaseUrl(preset)).RequiresApiKey;

    /// The configuration for an API model id, with Glide's system prompt and the user's base URL and
    /// screenshot choice. Null for Claude Code models.
    public HttpModelConfig? ApiModelConfig(string modelId, string apiKey, Uri? baseUrlOverride = null)
    {
        if (ModelChoice.ApiPreset(modelId) is not { } preset) return null;
        var config = preset.MakeConfig(ModelChoice.ApiModel(modelId), apiKey, SystemPrompt.Build(customInstructions, explainSteps),
            baseUrlOverride ?? CustomBaseUrl(preset));
        // The example exchange keeps models in the command format.
        config.ExampleUser = SystemPrompt.ExampleUser;
        config.ExampleReply = SystemPrompt.ExampleReplyFor(explainSteps);
        if (ImageMode(preset) is var mode and not ProviderImageMode.Automatic) config.SendsImages = mode == ProviderImageMode.Always;
        return config;
    }

    /// What keeps an API provider from working, as a sentence for the user, or null. Local checks only.
    public string? ProviderSetupProblem(ModelPreset preset, string model, bool hasKey)
    {
        if (NeedsBaseUrl(preset)) return $"Enter the base URL for {preset.Title} in Wlide Settings.";
        var name = preset.MakeConfig(model, baseUrl: BaseUrl(preset)).ProviderName;
        if (RequiresApiKey(preset) && !hasKey) return $"Add your {name} API key in Wlide Settings.";
        return model.Trim().Length == 0 ? $"Choose a model for {name} in Wlide Settings." : null;
    }

    /// What the selected API model still needs (null also for Claude Code models).
    public string? ApiSetupProblem(Func<string, bool> hasKey) =>
        ApiPreset is { } p ? ProviderSetupProblem(p, ModelChoice.ApiModel(model), hasKey(p.Id)) : null;

    public bool IsProviderUsable(ModelPreset preset, Func<string, bool> hasKey) =>
        !NeedsBaseUrl(preset) && (!RequiresApiKey(preset) || hasKey(preset.Id));

    /// The command bar's model menu: Claude Code, then each usable API provider. The selected model always appears.
    public IReadOnlyList<ModelMenuSection> ModelMenuSections(Func<string, bool> hasKey)
    {
        var claude = ModelChoice.Claude.ToList();
        if (ApiPreset is null && claude.All(c => c.Id != model)) claude.Add(ModelChoice.Named(model));
        List<ModelMenuSection> sections = [new(ClaudeProviderId, "Claude Code", claude)];
        foreach (var preset in ModelPreset.All.Where(p => p.Backend != ModelBackend.ClaudeCode))
        {
            bool selected = ApiPreset?.Id == preset.Id;
            // Keyless providers only once used, so an Ollama nobody installed doesn't show up.
            bool wanted = RequiresApiKey(preset) || HasUsed(preset);
            if (!selected && !(wanted && IsProviderUsable(preset, hasKey))) continue;
            List<string> extra = [ModelChoice.ApiId(preset, LastModel(preset))];
            if (selected) extra.Add(model);
            var choices = ModelChoice.Choices(preset, extra: extra);
            if (choices.Count > 0) sections.Add(new(preset.Id, preset.Title, choices));
        }
        return sections;
    }

    /// One sentence on where the screen goes with this provider.
    public string PrivacyNote(ModelPreset preset)
    {
        var url = BaseUrl(preset);
        if (preset.Backend == ModelBackend.OpenCode)
            return "With OpenCode, what Wlide sees on screen goes through OpenCode to the model's provider (for free models, OpenCode's partners); password fields never are.";
        bool loopback = HttpModelConfig.IsLoopback(url);
        if (preset.IsLocal && loopback) return "Runs on this PC: what Wlide sees on screen stays on your computer.";
        var keyNote = preset.IsLocal ? "" : "Keys are stored in Windows Credential Manager. ";
        var destination = NeedsBaseUrl(preset) ? "the server you enter above"
            : preset.IsLocal ? $"the {preset.Title} server at {url.Authority}"
            : preset.MakeConfig(LastModel(preset), baseUrl: url).ProviderName;
        var transport = url.Scheme == "http" && !loopback && !NeedsBaseUrl(preset) ? " over an unencrypted (http) connection" : "";
        return $"{keyNote}With this provider, what Wlide sees on screen is sent to {destination}{transport}; password fields never are.";
    }

    /// Accepts "host:port/path" too: http:// for this PC, the local network and bare host names, else
    /// https://. Null if not http(s).
    public static Uri? ParseBaseUrl(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            var provisional = Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out var p) ? p : null;
            bool plain = provisional is not null
                && (HttpModelConfig.IsLocalNetwork(provisional) || (provisional.Host.Length > 0 && !provisional.Host.Contains('.')));
            trimmed = (plain ? "http://" : "https://") + trimmed;
        }
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.Host.Length > 0 ? url : null;
    }

    // ---- Storage

    private static int ValidWidth(int width) => width is 1024 or 1280 or 1568 ? width : 1280;

    private void Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Commit();
    }

    private void Put(Dictionary<string, string> map, string key, string value)
    {
        if ((map.GetValueOrDefault(key) ?? "") == value) return;
        if (value.Length == 0) map.Remove(key);
        else map[key] = value;
        Commit();
    }

    private void Commit()
    {
        Save();
        Changed?.Invoke();
    }

    private void Read()
    {
        JsonObject json;
        try
        {
            if (!File.Exists(path)) return;
            var text = File.ReadAllText(path);
            try { json = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("not an object"); }
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                // Keep the broken file for the user; the next change writes a fresh one.
                File.Copy(path, path + ".bad", true);
                Log.Info("settings", "settings.json is corrupt; using defaults: " + e.Message);
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Info("settings", "Couldn't read settings.json: " + e.Message);
            return;
        }

        // A wrong type costs only that one setting.
        T Value<T>(string key, T fallback)
        {
            try { return json[key] is JsonValue v && v.TryGetValue<T>(out var t) ? t : fallback; }
            catch (ArgumentException) { return fallback; } // A duplicated key.
        }
        TEnum Choice<TEnum>(string key, TEnum fallback) where TEnum : struct, Enum =>
            Enum.TryParse<TEnum>(Value(key, ""), true, out var e) && Enum.IsDefined(e) ? e : fallback;
        List<string>? Strings(string key)
        {
            try { return json[key] is JsonArray a ? [.. a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0)] : null; }
            catch (ArgumentException) { return null; }
        }
        void Map(string key, Dictionary<string, string> into)
        {
            try
            {
                if (json[key] is JsonObject o)
                    foreach (var (k, v) in o)
                        if (v is JsonValue value && value.TryGetValue<string>(out var s)) into[k] = s;
            }
            catch (ArgumentException) { }
        }

        model = Value("model", model);
        effort = Value("effort", effort);
        mouseSpeed = Choice("mouseSpeed", mouseSpeed);
        screenshotPolicy = Choice("screenshotPolicy", screenshotPolicy);
        screenshotWidth = ValidWidth(Value("screenshotWidth", screenshotWidth));
        if (Value("maxStepsPerTask", 0) is > 0 and var steps) maxStepsPerTask = steps;
        customInstructions = Value("customInstructions", customInstructions);
        claudePath = Value("claudePath", claudePath);
        voiceLanguage = Value("voiceLanguage", voiceLanguage);
        if (Value("voiceCommitPause", 0.0) is > 0 and var pause) voiceCommitPause = pause;
        // 0.7 was the default before the microphone stopped after a command; every save wrote it down, chosen or not.
        if (voiceCommitPause == 0.7 && Value("afterCommand", "").Length == 0) voiceCommitPause = DefaultPause;
        afterCommand = Choice("afterCommand", afterCommand);
        voiceIsolation = Value("voiceIsolation", voiceIsolation);
        automaticVolume = Value("automaticVolume", automaticVolume);
        voiceModel = Value("voiceModel", voiceModel);
        speakReplies = Value("speakReplies", speakReplies);
        hotKey = Shortcut.Parse(Value("hotKey", "")) ?? hotKey;
        voiceHotKey = Shortcut.Parse(Value("voiceHotKey", ""));
        keepDrawings = Value("keepDrawings", keepDrawings);
        pauseOnUserInput = Value("pauseOnUserInput", pauseOnUserInput);
        instantCommands = Value("instantCommands", instantCommands);
        hideFromScreenCapture = Value("hideFromScreenCapture", hideFromScreenCapture);
        hasCompletedSetup = Value("hasCompletedSetup", hasCompletedSetup);
        barAnchor = Choice("barAnchor", barAnchor);
        explainSteps = Value("explainSteps", explainSteps);
        checkForUpdates = Value("checkForUpdates", checkForUpdates);
        skippedVersion = Value("skippedVersion", skippedVersion);
        wakeListening = Value("wakeListening", wakeListening);
        if (Strings("wakePhrases") is { } phrases) wakePhrases = CleanPhrases(phrases);
        voiceWords = Strings("voiceWords") ?? [];
        answerCountdown = Value("answerCountdown", answerCountdown);
        if (Value("answerCountdownSeconds", 0) is >= 1 and <= 10 and var seconds) answerCountdownSeconds = seconds;
        approveHotKey = Shortcut.Parse(Value("approveHotKey", ""));
        declineHotKey = Shortcut.Parse(Value("declineHotKey", ""));
        hiddenProviders.UnionWith(Strings("hiddenProviders") ?? []);
        askBeforeForgetting = Value("askBeforeForgetting", askBeforeForgetting);
        if (Value("savedMemories", 0) is > 0 and <= 500 and var memories) savedMemories = memories;
        if (Value("savedTasks", 0) is > 0 and <= 500 and var kept) savedTasks = kept;
        if (Value("appName", "").Trim() is { Length: > 0 and <= 30 } name) appName = name;
        Map("providerBaseURLs", baseUrls);
        Map("providerImageModes", imageModes);
        Map("providerModels", providerModels);
    }

    private void Save()
    {
        static JsonObject Object(Dictionary<string, string> map) =>
            new(map.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)));
        static JsonArray List(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode?)i)]);
        var json = new JsonObject
        {
            ["model"] = model, ["effort"] = effort, ["mouseSpeed"] = mouseSpeed.ToString(), ["screenshotPolicy"] = screenshotPolicy.ToString(),
            ["screenshotWidth"] = screenshotWidth, ["maxStepsPerTask"] = maxStepsPerTask, ["customInstructions"] = customInstructions,
            ["claudePath"] = claudePath, ["voiceLanguage"] = voiceLanguage, ["voiceCommitPause"] = voiceCommitPause, ["voiceModel"] = voiceModel,
            ["afterCommand"] = afterCommand.ToString(), ["voiceIsolation"] = voiceIsolation, ["automaticVolume"] = automaticVolume,
            ["speakReplies"] = speakReplies, ["hotKey"] = hotKey.ToString(), ["voiceHotKey"] = voiceHotKey?.ToString() ?? "", ["keepDrawings"] = keepDrawings,
            ["pauseOnUserInput"] = pauseOnUserInput, ["instantCommands"] = instantCommands, ["hideFromScreenCapture"] = hideFromScreenCapture,
            ["hasCompletedSetup"] = hasCompletedSetup, ["barAnchor"] = barAnchor.ToString(), ["appName"] = appName, ["explainSteps"] = explainSteps, ["savedTasks"] = savedTasks, ["savedMemories"] = savedMemories, ["askBeforeForgetting"] = askBeforeForgetting, ["checkForUpdates"] = checkForUpdates, ["skippedVersion"] = skippedVersion,
            ["wakeListening"] = wakeListening, ["wakePhrases"] = List(wakePhrases), ["voiceWords"] = List(voiceWords), ["answerCountdown"] = answerCountdown, ["answerCountdownSeconds"] = answerCountdownSeconds,
            ["approveHotKey"] = approveHotKey?.ToString() ?? "", ["declineHotKey"] = declineHotKey?.ToString() ?? "", ["hiddenProviders"] = List(hiddenProviders.Order()),
            ["providerBaseURLs"] = Object(baseUrls), ["providerImageModes"] = Object(imageModes), ["providerModels"] = Object(providerModels),
        };
        AtomicFile.Write(path, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}

internal static class AtomicFile
{
    /// Writes a temp file and renames it over `path`, so a crash never leaves half a file. Failures are logged.
    public static void Write(string path, string text)
    {
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Info("settings", $"Couldn't save {Path.GetFileName(path)}: {e.Message}");
        }
    }
}

/// The lowered `reasoning_effort` per server and model, in a small JSON file. Never holds keys.
public sealed class JsonEffortPersistence : IEffortPersistence
{
    private readonly string path;
    private readonly Dictionary<string, string> values = [];

    public JsonEffortPersistence(string? path = null)
    {
        this.path = path ?? Path.Combine(GlideSettings.DefaultDirectory, "reasoning-effort.json");
        try
        {
            if (File.Exists(this.path))
                values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(this.path)) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public string? Get(string key) { lock (values) return values.GetValueOrDefault(key); }

    public void Set(string key, string? value)
    {
        lock (values)
        {
            if (values.GetValueOrDefault(key) == value) return;
            if (value is null) values.Remove(key);
            else values[key] = value;
            AtomicFile.Write(path, JsonSerializer.Serialize(values));
        }
    }
}
