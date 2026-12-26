using Glide.App.Voice;

namespace Glide.Tests;

public sealed class WakePhrasesTests
{
    private static string? After(string text, params string[] phrases) => WakePhrases.CommandAfter(text, phrases.Length > 0 ? phrases : WakePhrases.Defaults);

    [Test] public void ThePhraseWakesHoweverItIsSpelled()
    {
        foreach (string t in new[] { "Hey Wlide", "hey, wlide.", "Hey, Wilde!", "Hey Glide.", "Hey, Clyde", "Hey, wide.", "Hey Slide", "Hey we lied.", "Hay Wlyde", "Okay, Wlide.", "OK Glide", "Okay, Wilde." })
            Check.Equal("", After(t), t);
    }

    [Test] public void OtherTalkDoesNot()
    {
        foreach (string t in new[] { "", "Hey, wait.", "Hey, what are you doing?", "Hey, like, I don't know.", "Okay, let's go.", "Okay, what's next?", "Hey, look at that", "Wlide", "the glide path", "Hey you.", "Okay, right.",
            "Hey, will you come?", "Hey, while you're up", "They glide over the ice.", "Okay, I'll do it with you.", "Hey Mike", "Hey, white is a nice color", "Okay, wild idea", "Hey, light it up", "Okay, well I'd say yes.", "Hey, well, I’d go", "Hey Claude, open Edge.", "Hey Siri" })
            Check.Equal<string?>(null, After(t), t);
    }

    [Test] public void WhatFollowsIsTheCommand()
    {
        Check.Equal("open Edge.", After("Hey Wlide, open Edge."));
        Check.Equal("Write \"hi, Sam\" to Sam.", After("Okay, Glide. Write \"hi, Sam\" to Sam."));
        Check.Equal("open the mail", After("I told him that already. Hey Wilde, open the mail"));
        Check.Equal("tell me about Hey Wlide", After("Hey Wlide, tell me about Hey Wlide"));
    }

    [Test] public void OnlyUnusualWordsAreHinted()
    {
        Check.Equal("Wlide", WakePhrases.Hint(WakePhrases.Defaults));
        Check.Equal("Computer, Bob", WakePhrases.Hint(["Computer", "Hey, Bob!"]));
        Check.Equal("", WakePhrases.Hint(["Hey"]));
    }

    [Test] public void OwnPhrases()
    {
        Check.Equal("open Edge", After("Computer, open Edge", "computer"));
        Check.Equal("on", After("White light on", "white light"));
        Check.Equal("mach die Tür zu", After("Hallo Jörg mach die Tür zu", "Hallo Jörg"));
        Check.Equal<string?>(null, After("Hey Wlide", "Computer"));
        Check.Equal<string?>(null, WakePhrases.CommandAfter("Hey Wlide", []));
        Check.Equal<string?>(null, After("Hello", " ", "!"));
    }
}
