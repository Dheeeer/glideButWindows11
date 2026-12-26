using Glide.Core;

namespace Glide.App.Voice;

/// Reads the model's messages aloud with the Windows voice.
internal sealed class ReplySpeaker(Func<bool> enabled)
{
    private dynamic? voice;

    public void Say(string text)
    {
        if (!enabled()) return;
        try
        {
            voice ??= Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice")!);
            voice!.Speak(text, 1 | 16); // asynchronous, and never read as markup
        }
        catch (Exception e) { Log.Info("speech", "Couldn't speak: " + e.Message); }
    }

    public void Stop() { try { voice?.Speak("", 1 | 2); } catch (Exception) { } } // 2 = drop what is still queued
}
