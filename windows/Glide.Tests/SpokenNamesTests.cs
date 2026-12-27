using Glide.App.Voice;

namespace Glide.Tests;

public sealed class SpokenNamesTests
{
    private static readonly string[] Names = ["Discord", "Minecraft Launcher", "Minecraft", "Notepad", "Google Chrome", "Spotify", "Roblox", "Steam", "Visual Studio Code", "Word", "Paint", "Calculator", "OBS Studio", "Settings", "File Explorer"];
    private static string Fix(string s) => SpokenNames.Fix(s, Names);

    [Test] public void MisheardNamesAreCorrected()
    {
        foreach (var (said, meant) in new[]
        {
            ("Open this cord.", "Open Discord."), ("open disk cord", "open Discord"), ("Open mind craft", "Open Minecraft"), ("close mine craft, please", "close Minecraft, please"),
            ("switch to spot a fi", "switch to Spotify"), ("open row blocks and start a game", "open Roblox and start a game"), ("open crome", "open Chrome"), ("Open note pad and type hi", "Open Notepad and type hi"),
            ("open up visual studio coat", "open up Visual Studio Code"), ("close this cord and open mind craft", "close Discord and open Minecraft"), ("open the calculater", "open the Calculator"),
        }) Check.Equal(meant, Fix(said));
    }

    [Test] public void OtherWordsStay()
    {
        foreach (string s in new[] { "", "Open Discord", "open steam", "open the file on my desktop", "Pull this cord out", "start a new game", "open a new tab", "close the window", "open the world map", "play some music", "close it", "Open my email",
            "go to youtube.com", "start the download", "run the test again", "write that mind craft is one word", "open settings", "Open chrome." })
            Check.Equal(s, Fix(s));
        Check.Equal("open this cord", SpokenNames.Fix("open this cord", []));
    }

    [Test] public void HintIsShortAndInOrder()
    {
        Check.Equal("Zed, Discord", SpokenNames.Hint(["Zed", "Discord", "zed", "x", "A very long name of an app that nobody says"]));
        Check.True(SpokenNames.Hint(Enumerable.Range(0, 500).Select(i => "App " + i)).Length <= 420);
        Check.True(SpokenNames.IsUseful("Discord") && !SpokenNames.IsUseful("Uninstall Discord") && !SpokenNames.IsUseful("VLC media player - reset - Documentation"));
    }
}
