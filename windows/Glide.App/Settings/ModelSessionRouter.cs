using Glide.Core;

namespace Glide.App.Settings;

/// The one session AgentController talks to. It forwards to the backend of the selected model: the Claude
/// Code CLI, OpenCode, or an HTTP API. A model change takes effect at the next start or restart; only the
/// backend in use is running.
public sealed class ModelSessionRouter(GlideSettings settings, SecretStore keys) : IModelSession
{
    private readonly ReasoningEffortStore effortStore = new(new JsonEffortPersistence());
    private ClaudeSession? claude;
    private HttpModelSession? http;
    private OpenCodeSession? openCode;
    private IModelSession? active;
    private Action<ModelEvent>? eventHandler;
    private Action<string?>? terminationHandler;
    private bool isLaunching;
    private (string PresetId, HttpModelConfig Config)? launched;

    /// Set to `() => agent.Phase.IsBusy`: turns of a running task keep the model the conversation started with.
    public Func<bool> IsBusy { get; set; } = () => false;

    public Action<ModelEvent>? EventHandler
    {
        get => eventHandler;
        set
        {
            eventHandler = value;
            if (active is not null) active.EventHandler = value;
        }
    }

    public Action<string?>? TerminationHandler
    {
        get => terminationHandler;
        set
        {
            terminationHandler = value;
            if (active is not null) active.TerminationHandler = value;
        }
    }

    public bool IsRunning => active?.IsRunning ?? false;
    public bool KeepsEarlierScreens => active?.KeepsEarlierScreens ?? true;

    public void Start() => Launch(s => s.Start());
    public void Restart() => Launch(s => s.Restart());
    public void Send(string text, byte[]? imageJpeg) => (active ?? throw ModelSessionException.NotRunning()).Send(text, imageJpeg);
    public void Interrupt() => active?.Interrupt();
    public void Shutdown() => active?.Shutdown();

    /// Starts OpenCode's server or opens the API connection ahead of the next instruction. Claude Code
    /// keeps its own warm process.
    public void WarmUp()
    {
        if (settings.ApiPreset?.Backend == ModelBackend.OpenCode)
        {
            if (openCode is not null && active == openCode) openCode.WarmUp();
        }
        else if (settings.ApiPreset is not null && http is not null && active == http && http.IsRunning) http.WarmUp();
    }

    private void Launch(Action<IModelSession> body)
    {
        if (settings.ApiSetupProblem(keys.HasKey) is { } problem)
        {
            active?.Shutdown(); // It still runs the previous model.
            throw new ModelSessionException(ModelSessionErrorKind.Configuration, problem);
        }
        var target = Select();
        isLaunching = true;
        try { body(target); }
        finally { isLaunching = false; }
    }

    private IModelSession Select()
    {
        IModelSession target = settings.ApiPreset?.Backend switch
        {
            null => claude ??= new ClaudeSession(() => ClaudeCli.MakeLaunchConfig(settings.AgentSettings)),
            ModelBackend.OpenCode => openCode ??= new OpenCodeSession(ApiConfig),
            _ => http ??= new HttpModelSession(ApiConfig, effortStore: effortStore),
        };
        if (active != target)
        {
            if (active is not null)
            {
                active.EventHandler = null;
                active.TerminationHandler = null;
                active.Shutdown();
            }
            target.EventHandler = eventHandler;
            target.TerminationHandler = terminationHandler;
            active = target;
        }
        return target;
    }

    /// The API backends' configuration. A new conversation takes the selected model; turns of a running task
    /// keep the one it started with (the history belongs to it). Only the key is read again.
    private HttpModelConfig? ApiConfig()
    {
        var preset = settings.ApiPreset;
        var current = preset is null ? null : settings.ApiModelConfig(settings.Model, keys.Key(preset.Id));
        if (!isLaunching && launched is var (id, config) && IsBusy()
            && (preset?.Id != id || current?.Model != config.Model || current.BaseUrl != config.BaseUrl))
            return config with { ApiKey = keys.Key(id) };
        launched = current is null ? null : (preset!.Id, current);
        return current;
    }
}
