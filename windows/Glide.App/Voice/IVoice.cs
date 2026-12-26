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
    /// The microphone is off and everything said has been delivered.
    Action? OnStopped { get; set; }
    Action<string>? OnError { get; set; }
    /// Opens the microphone only to show what it hears: whether it is speech, and how loud. Dispose to stop.
    IDisposable Test(Action<bool, double> heard);
    Task Start();
    /// Sends what has been said so far and turns the microphone off.
    void StopAndCommit();
}
