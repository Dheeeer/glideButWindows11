namespace Glide.App.Voice;

/// Voice input. Callbacks run on the UI thread.
internal interface IVoice : IDisposable
{
    bool IsListening { get; }
    /// Shown in Settings: "Ready", "Downloading… 42%", an error.
    string Status { get; }
    Action<string>? OnUtterance { get; set; }
    /// What is going on while you talk ("Listening…", "Getting the voice model… 42%").
    Action<string?>? OnPartial { get; set; }
    Action<double>? OnLevel { get; set; }
    /// Nobody has spoken for a while: time to turn the microphone off.
    Action? OnSilence { get; set; }
    Action<string>? OnError { get; set; }
    Task Start();
    /// Sends what has been said so far and turns the microphone off.
    void StopAndCommit();
}
