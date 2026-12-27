namespace Glide.App.Settings;

/// What each setting does, when to change it and what that costs, keyed by the setting's name.
/// Shown when hovering over the name. A setting without an entry is reported in the log, which fails the desktop test.
internal static class SettingHelp
{
    public static readonly Dictionary<string, string> Texts = new()
    {
        // AI provider
        ["Provider"] = "Which AI service does the thinking. Claude Code uses the Claude subscription you already have. The others need a key from that company, or run on your own PC. You can switch at any time; each one keeps its own key and model.",
        ["Model"] = "Which AI from this provider to use. Bigger models understand hard tasks better, but answer slower and use more of your limit or cost more. If Wlide keeps getting things wrong, try a stronger one.",
        ["Effort"] = "How long Claude thinks before each step. Low is fastest and fine for everyday tasks. Go higher when it makes mistakes on tricky ones; it gets slower and uses more of your limit.",
        ["Status"] = "Whether Claude Code is installed and signed in on this PC. If it isn't, install it or run claude in a terminal to sign in, then click Check again.",
        ["CLI path"] = "Where the Claude Code program is. Leave it empty and Wlide finds it by itself. Only fill it in when the status above says it isn't installed although it is.",
        ["Base URL"] = "The web address of the AI server. Change it only if yours runs somewhere else, such as on another PC in your home or behind a company gateway. A wrong address means Wlide can't reach the AI.",
        ["API key"] = "The secret code that lets Wlide use your account with this provider. Get it from their website and paste it here. It is kept in Windows Credential Manager on this PC and only sent to that provider. Anyone who has it can use your account, so don't share it.",
        ["Image input"] = "Whether this model gets pictures of your screen. Automatic works out whether it can read them. Choose Never if you get errors about images; Wlide then relies on the names of buttons and boxes, so it is worse in games and drawing apps.",
        // Behaviour
        ["Mouse speed"] = "How quickly the pointer moves to what it clicks. Slower is easier to follow and to interrupt. Instant saves a little time on every click, but you see less of what happens.",
        ["Screenshots"] = "How often the AI gets a picture of your screen. Auto only sends one when it's needed. Always helps if it keeps missing things, but it's slower and uses more of your limit. Never is the most private, but it can't see pictures or games.",
        ["Screenshot width"] = "How sharp those pictures are. Go wider if the AI misreads small text or clicks slightly beside things. Wider pictures take longer and use more of your limit.",
        ["Max steps per task"] = "How many times the AI may look and act before a task stops by itself. Raise it if long tasks stop halfway. Lower it to stop a confused AI from using up your limit.",
        ["Run simple requests instantly (“open Edge”, “new tab”)"] = "Does very simple requests right away, without asking the AI. That is faster and uses none of your limit. Turn it off if Wlide takes something you said too literally.",
        ["Pause when I use the mouse or keyboard"] = "Stops for a moment when you touch the mouse or keyboard, so you don't fight over the pointer, and carries on when you let go. Turn it off if a shaky mouse keeps pausing it; it then won't make way for you, and only Esc twice stops it.",
        ["Keep drawings after a task"] = "Leaves the arrows and circles it drew on your screen, so you have time to follow them. Turn it off to have them fade as soon as the task is done.",
        ["Custom instructions"] = "Things the AI should always know, so you don't have to repeat them. Good for your favourite apps and how you like things done. Keep it short: it is sent with every task, and long texts slow it down.",
        // When Wlide asks you
        ["Count down after I click yes or no"] = "Waits a few seconds after you click an answer, so you can take your hand off the mouse before Wlide uses it. Without it, your last bit of movement can pause the task. Turn it off to go on right away.",
        ["Countdown"] = "How long that wait is. Make it longer if you are still moving the mouse when Wlide starts. Answers given with the keyboard never wait.",
        ["Key for yes"] = "Keys that approve what Wlide asks, from any app, without the mouse. They only work while a question is open; the rest of the time your other apps get them. Read the question first: some steps can't be undone.",
        ["Key for no"] = "Keys that refuse what Wlide asks, from any app. They also only work while a question is open.",
        // Voice
        ["Language"] = "The language you speak. Automatic works it out from your voice. Pick yours if it writes down the wrong language or strange words; other languages are then understood badly.",
        ["Send after a pause of"] = "How long you have to be quiet before your words are sent. Make it longer if you get cut off while thinking. Shorter feels quicker, but may send half a sentence.",
        ["Voice model"] = "What turns your speech into text on this PC. Tiny is fastest but makes more mistakes. Small is the most accurate, but slower on older PCs. A new one is downloaded the first time you use it: about 75, 142 or 466 MB.",
        ["After a command"] = "What the microphone does once your command is sent. Stop listening turns it off until you press the talk shortcut or the microphone button again. Keep listening lets you add more without pressing anything, but it may pick up other people or a video.",
        ["Voice isolation"] = "Removes background noise such as fans, typing and traffic, and only reacts to speech. Turn it off if your voice sounds chopped or is missed in a quiet room. Other people talking near you can still be heard.",
        ["Automatic volume"] = "Turns a faint voice up, and a loud one down. This helps when your headset's microphone is far from your mouth. Turn it off if your microphone or its own app already does this.",
        ["Microphone test"] = "Shows whether Wlide hears you, using the settings above. If the bar barely moves, check which microphone Windows uses, under Windows Settings > System > Sound.",
        ["Listen for wake phrases"] = "Turns the microphone on when you say one of your phrases, so you can start without touching anything. All of it happens on this PC: until a phrase is heard, no sound or text is saved or sent. The microphone stays on the whole time and each thing said near it takes some processor power, so laptops run down faster. The first time, it downloads the voice model.",
        ["Wake phrases"] = "What you say to wake Wlide. You can go on in the same breath: “Hey Wlide, open Edge”. Two or more words work best. It also accepts words that sound alike, so short or common phrases can wake it by mistake; press Esc then.",
        ["Words to know"] = "Names that get written down wrong when you say them, such as games, friends or places. Wlide already knows the names of your apps. Add only what it gets wrong: with many words, it may hear one where you said something else.",
        ["Speak replies"] = "Reads Wlide's answers out loud. Handy when you talk to it from a distance. Everyone in the room hears them too.",
        // Thought process
        ["Explain each step"] = "The AI adds a short reason to its steps, which you can read under Open thought process. Turn it off for slightly faster answers that use a little less of your limit. Every action is still listed.",
        ["Tasks to keep"] = "How many tasks you can look back at under Open thought process. When there are more, the oldest is deleted. They are small text files on this PC, without screenshots. Lowering this deletes the oldest ones right away.",
        // Memory
        ["Memories to keep"] = "How many things Wlide remembers for you. When there are more, the oldest goes first. Pinned ones never go and don't count. Memories stay on this PC, but the AI gets a list of their titles with each task, so keeping very many uses a little more of your limit.",
        ["Ask before deleting old memories"] = "Shows you which old memories would go, so you can keep or pin some. Turn it off to have the oldest ones deleted without asking.",
        // Name and icon
        ["Name"] = "What the app calls itself: in the bar, its windows, the taskbar and next to the clock. In File Explorer and Task Manager the program stays Wlide.exe.",
        ["Icon"] = "The picture for the bar, the taskbar and next to the clock. Square pictures look best. A shortcut on your desktop gets the name and icon you have at that moment, so make a new one after changing them.",
        // App
        ["Type to Wlide"] = "The keys that open the bar so you can type, from any app. Click the button and press the keys you want. Wlide checks that no other app uses them.",
        ["Talk to Wlide"] = "The keys that open the bar and start listening. Press them again to send what you said right away.",
        ["Start with Windows"] = "Opens Wlide when you sign in, so the shortcuts always work. It then uses a little memory all the time. If you move the Wlide folder, open Wlide once from its new place.",
        ["Hide Wlide from screenshots and screen sharing"] = "Keeps the bar and its windows out of screenshots, recordings and calls. Turn it off to show Wlide to someone; the AI then also sees the bar in its own pictures, which can distract it.",
        // Updates
        ["Version"] = "The version you have now. Check now looks for a newer one straight away, including one you skipped.",
        ["Check for updates when Wlide starts"] = "Looks on Wlide's GitHub page for a newer version each time it starts, and asks you before installing anything. If you turn it off, you only get fixes and new features when you click Check now.",
    };
}
