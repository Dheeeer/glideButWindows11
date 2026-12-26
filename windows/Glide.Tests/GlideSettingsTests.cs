using Glide.App.Settings;
using Glide.Core;

namespace Glide.Tests;

public sealed class GlideSettingsTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("glide-settings-");
    private string Path_ => Path.Combine(dir.FullName, "settings.json");

    public void Dispose() => dir.Delete(true);

    [Test] public void DefaultsAndRoundTrip()
    {
        var s = new GlideSettings(Path_);
        Check.Equal("haiku", s.Model);
        Check.Equal(MouseSpeed.Fast, s.MouseSpeed);
        Check.Equal(1.2, s.VoiceCommitPause);
        Check.Equal(AfterCommand.StopListening, s.AfterCommand);
        Check.Equal("base", s.VoiceModel);
        Check.True(s.KeepDrawings && s.PauseOnUserInput && s.InstantCommands && s.HideFromScreenCapture && !s.HasCompletedSetup);
        int changes = 0;
        s.Changed += () => changes++;
        s.Effort = "high";
        s.Effort = "high";
        Check.Equal(1, changes);
        Check.True(s.VoiceHotKey is null);
        s.HotKey = new Shortcut(Shortcut.Ctrl | Shortcut.Alt, 'G');
        s.VoiceHotKey = new Shortcut(0, 0x79);
        s.BarAnchor = BarAnchor.Right;
        s.CustomInstructions = "Be \"brief\"\n";
        s.VoiceCommitPause = 0.7;
        s.AfterCommand = AfterCommand.KeepListening;
        s.ScreenshotWidth = 999;
        s.Model = "ollama/llama";
        s.SetBaseUrl(" box:11434 ", ModelPreset.Ollama);
        s.SetImageMode(ProviderImageMode.Never, ModelPreset.Ollama);
        var t = new GlideSettings(Path_);
        Check.Equal("high", t.Effort);
        Check.Equal(new Shortcut(Shortcut.Ctrl | Shortcut.Alt, 'G'), t.HotKey);
        Check.Equal<Shortcut?>(new Shortcut(0, 0x79), t.VoiceHotKey);
        Check.Equal(BarAnchor.Right, t.BarAnchor);
        Check.Equal("Be \"brief\"\n", t.CustomInstructions);
        Check.Equal(0.7, t.VoiceCommitPause);
        Check.Equal(AfterCommand.KeepListening, t.AfterCommand);
        Check.Equal(1280, t.ScreenshotWidth);
        Check.Equal("box:11434", t.BaseUrlText(ModelPreset.Ollama));
        Check.Equal(ProviderImageMode.Never, t.ImageMode(ModelPreset.Ollama));
        Check.Equal("ollama", t.ProviderId);
        t.SelectProvider("claude");
        Check.Equal("haiku", t.Model);
        t.SelectProvider("ollama");
        Check.Equal("ollama/llama", t.Model);
    }

    [Test] public void WakePhrasesAnswersAndHiddenCompanies()
    {
        var s = new GlideSettings(Path_);
        Check.True(!s.WakeListening && s.AnswerCountdown && s.AnswerCountdownSeconds == 3 && s.ApproveHotKey is null && s.DeclineHotKey is null && !s.IsHidden("claude"));
        Check.Seq(["Hey Wlide", "Okay Wlide"], s.WakePhrases);
        s.WakeListening = true;
        s.WakePhrases = [" Computer ", "computer", "", "!!", "Hey Bob"];
        s.AnswerCountdown = false;
        s.AnswerCountdownSeconds = 99;
        s.ApproveHotKey = new Shortcut(0, 0x77);
        s.SetHidden("claude", true);
        s.SetHidden("ollama", true);
        s.SetHidden("ollama", false);
        var t = new GlideSettings(Path_);
        Check.True(t.WakeListening && !t.AnswerCountdown && t.AnswerCountdownSeconds == 10 && t.IsHidden("claude") && !t.IsHidden("ollama") && t.DeclineHotKey is null);
        Check.Seq(["Computer", "Hey Bob"], t.WakePhrases);
        Check.Equal<Shortcut?>(new Shortcut(0, 0x77), t.ApproveHotKey);
        t.WakePhrases = [];
        Check.Equal(0, new GlideSettings(Path_).WakePhrases.Count);
        File.WriteAllText(Path_, "{\"wakePhrases\": 3, \"hiddenProviders\": [1, \"claude\"], \"answerCountdownSeconds\": 50}");
        var u = new GlideSettings(Path_);
        Check.True(u.WakePhrases.Count == 2 && u.IsHidden("claude") && u.AnswerCountdownSeconds == 3);
    }

    [Test] public void CorruptAndWrongTypesAreTolerated()
    {
        File.WriteAllText(Path_, "{ not json");
        Check.Equal("haiku", new GlideSettings(Path_).Model);
        Check.True(File.Exists(Path_ + ".bad"));
        File.WriteAllText(Path_, """{"model": 5, "effort": "medium", "mouseSpeed": "99", "maxStepsPerTask": -2, "providerModels": []}""");
        var s = new GlideSettings(Path_);
        Check.Equal("haiku", s.Model);
        Check.Equal("medium", s.Effort);
        Check.Equal(MouseSpeed.Fast, s.MouseSpeed);
        Check.Equal(40, s.MaxStepsPerTask);
    }

    [Test] public void BaseUrls()
    {
        string? Parse(string t) => GlideSettings.ParseBaseUrl(t)?.AbsoluteUri;
        Check.Equal("http://localhost:11434/", Parse(" localhost:11434 "));
        Check.Equal("http://macmini:11434/", Parse("macmini:11434"));
        Check.Equal("http://192.168.1.4/v1", Parse("192.168.1.4/v1"));
        Check.Equal("https://api.example.org/v1", Parse("api.example.org/v1"));
        Check.Equal("http://example.org/", Parse("http://example.org"));
        foreach (var bad in new[] { "", "   ", "ftp://x.org", "http://", "not a url" }) Check.Null(Parse(bad));
    }

    [Test] public void ProviderProblemsAndConfig()
    {
        var s = new GlideSettings(Path_);
        Check.Equal("Enter the base URL for Other OpenAI-compatible API in Wlide Settings.", s.ProviderSetupProblem(ModelPreset.CustomOpenAI, "m", false));
        Check.Equal("Add your OpenAI API key in Wlide Settings.", s.ProviderSetupProblem(ModelPreset.OpenAI, "m", false));
        Check.Equal("Choose a model for Ollama in Wlide Settings.", s.ProviderSetupProblem(ModelPreset.Ollama, " ", false));
        Check.Null(s.ProviderSetupProblem(ModelPreset.OpenCode, "m", false));
        Check.Null(s.ApiSetupProblem(_ => false));
        Check.Null(s.ApiModelConfig("haiku", ""));
        s.CustomInstructions = "Be brief";
        var c = s.ApiModelConfig("openai/gpt-x", "k")!;
        Check.Equal("gpt-x", c.Model);
        Check.Equal(SystemPrompt.Build("Be brief", true), c.SystemPrompt);
        Check.Equal(SystemPrompt.ExampleReplyFor(true), c.ExampleReply);
        Check.True(c.SendsImages);
        s.SetImageMode(ProviderImageMode.Never, ModelPreset.OpenAI);
        Check.False(s.ApiModelConfig("openai/gpt-x", "k")!.SendsImages);
    }

    [Test] public void ModelChoicesAndMenu()
    {
        Check.Equal("Fastest — Claude Haiku 5.5", ModelChoice.Named("haiku").MenuTitle);
        Check.Equal("deepseek/deepseek-v4.1-flash", ModelChoice.ApiModel("openrouter/deepseek/deepseek-v4.1-flash"));
        Check.Equal("deepseek-v4.1-flash", ModelChoice.Named("openrouter/deepseek/deepseek-v4.1-flash").Name);
        Check.Null(ModelChoice.ApiPreset("claude/x"));
        var s = new GlideSettings(Path_);
        Check.Seq(["claude"], s.ModelMenuSections(_ => false).Select(x => x.Id));
        Check.Seq(["claude", "openai"], s.ModelMenuSections(id => id == "openai").Select(x => x.Id));
    }

    [Test] public void EffortPersistence()
    {
        var path = Path.Combine(dir.FullName, "effort.json");
        new JsonEffortPersistence(path).Set("a", "low");
        Check.Equal("low", new JsonEffortPersistence(path).Get("a"));
        new JsonEffortPersistence(path).Set("a", null);
        Check.Null(new JsonEffortPersistence(path).Get("a"));
    }
}
