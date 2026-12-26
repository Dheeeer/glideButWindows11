namespace Glide.App.Voice;

/// Voice input. Callbacks run on the UI thread.
internal interface IVoice : IDisposable
{
    /// The microphone is on for a command. Waiting for a wake phrase doesn't count.
    bool IsListening { get; }
    /// Listening on this PC for a wake phrase, and nothing else.
    bool IsWaiting { get; }
    /// About the wake phrases, for Settings.
    string WakeStatus { get; }
    /// Shown in Settings: "Ready", "Downloading… 42%", an error.
    string Status { get; }
    Action<string>? OnUtterance { get; set; }
    /// What is going on while you talk ("Listening…", "Getting the voice model… 42%").
    Action<string?>? OnPartial { get; set; }
    Action<double>? OnLevel { get; set; }
    /// The microphone is off and everything said has been delivered.
    Action? OnStopped { get; set; }
    Action<string>? OnError { get; set; }
    /// A wake phrase was heard: the microphone now listens for the command.
    Action? OnWake { get; set; }
    Action? OnWaitingChanged { get; set; }
    /// Opens the microphone only to show what it hears: whether it is speech, and how loud. Dispose to stop.
    IDisposable Test(Action<bool, double> heard);
    Task Start();
    /// Sends what has been said so far and turns the microphone off.
    void StopAndCommit();
    /// Turns the microphone off and forgets what has been said.
    void Cancel();
    /// Starts or stops waiting for the wake phrases, after the settings changed.
    void RefreshWake();
}
