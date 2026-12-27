# Wlide

Glide for Windows 11: tell an AI what you want, by typing or talking, and it clicks, types and scrolls for you while you watch. It is a native C# app; the original macOS app in this repository is unchanged.

## Get it

1. Download **Wlide-windows-x64.zip** from the [newest release](../../../releases/latest).
2. Unzip it to a folder that will stay put, such as `C:\Users\you\Apps\Wlide`, and run `Wlide.exe`. Keep the `whisper` folder next to it: that is the voice part.
3. Windows may say it protected your PC, because the app isn't signed. Click **More info > Run anyway**.
4. Pick an AI in the setup window. Claude Code uses your Claude subscription; OpenCode's free models need no key; the other providers take an API key; Ollama and LM Studio run on your PC.

After that, Wlide looks for a newer version each time it starts and offers to install it. The folder has to be one you may change, so not `Program Files`.

**Coming from the version called Glide?** Quit it first (right-click its icon next to the clock). Wlide takes over its settings, keys and voice model. Delete the old folder afterwards.

## Use it

| Keys | What it does |
| --- | --- |
| Ctrl+Alt+Space | Show the bar and type. Set your own keys in Settings, under App: Wlide checks that no other app uses them |
| Ctrl+Alt+V | Show the bar and talk. Press it again to send right away. If those keys are taken, Wlide picks a free shortcut and shows it in Settings |
| Enter | Send an instruction, or add to a running task |
| Esc, Esc | Stop the task, from any app |
| Ctrl+D | Talk instead of typing, while the bar has the keyboard |

- Move the mouse or type while it works and Wlide pauses; leave it alone for a moment and it carries on.
- It asks before it sends, buys or deletes something, runs a risky command, or closes an app. Nothing happens until you click **Continue**.
- Ask "where do I…" and it draws on the screen instead of clicking.
- **Open thought process**, in the bar, shows what it looked at, why, and every action, for this task and earlier ones.
- The microphone turns off after your first command, or after 12 seconds of silence. Settings can keep it on, remove background noise and turn up a faint voice.
- Say "remember what windows I have open", and another day "open my windows from yesterday". It remembers notes too. **Memory**, in the bar, shows everything; pinned memories are never deleted automatically.
- Turn on **Listen for wake phrases** in Settings to start by saying "Hey Wlide" or "Okay Wlide", or phrases of your own.
- After you click yes or no there is a short countdown, so your hand can leave the mouse. You can also set keys for yes and no.
- In the AI menu, the crossed-out eye hides a company you don't use.
- Hover over a setting's name to read what it does. You can also give the app your own name and icon.

## Limits

- Windows blocks Wlide from operating apps that run as administrator, and the User Account Control prompt.
- The checks for risky buttons recognize English labels only.
- Games and apps without accessibility support need a model that can read screenshots.
- In games it can hold keys and mouse buttons and turn the view, but it sees still pictures and thinks for seconds between steps, so it can't aim well or react quickly.
- Remembered windows open with their folder, file or web page when Wlide can find out which. Otherwise only the app opens. Of a browser window it remembers the tab in front, and it never saves private windows. Unsaved work can't come back.
- Voice shows your words after each pause, not while you speak. The first use downloads a speech model (142 MB); your audio stays on the PC.
- Voice isolation removes noise, not other people's voices.
- Wake phrases are matched by sound, so a similar one can wake it by mistake. Esc turns the microphone off again.

## Privacy

What a step sends goes straight to the provider you picked: your instruction, the names and values of the controls in the front window, the names of running apps, and sometimes a screenshot. Password fields are never read. API keys are kept in Windows Credential Manager.

In `%LOCALAPPDATA%\Wlide` are the settings, a small log (without keys, typed text or screen contents), and the saved thought processes. Those contain your requests and the text it typed, but no screenshots and nothing typed into password fields; delete them with **Delete all** in their window. Memories are there too: titles, addresses and file paths of the windows you asked it to remember, and your notes. Each task sends the AI a list of their titles, and a whole memory when it needs one.

With wake phrases on, the microphone stays on. What it hears is turned into text on the PC, compared with your phrases, and forgotten; it is never saved, logged or sent. Only what you say after a phrase goes to the AI, as text.

The update check asks GitHub for this repository's newest release and sends nothing about you.

## Build it

Needs the .NET 10 SDK. Voice also needs `whisper-server.exe` from whisper.cpp and `rnnoise.dll` in a `whisper` folder next to `Wlide.exe`; the workflow builds both.

```
dotnet run --project windows/Glide.Tests     # unit tests
dotnet run --project windows/Glide.App       # the app
Wlide.exe --dump-screen --delay 3            # what the AI would see for the front window
Wlide.exe --run-task "open Calculator"       # one task without the bar; every question is declined
```

- `Glide.Core`: the agent loop, action language, safety checks and AI providers, carried over from the Swift `GlideCore`.
- `Glide.App`: Windows only. `Perception` reads windows through UI Automation, `Actuation` moves the mouse and types, `UI` is the bar and drawings, plus `Settings`, `Voice` and `Updater`.
- `Glide.Tests`: a dependency-free test runner. `e2e`: a test that operates a real desktop with a scripted model, and updates an installed copy.

To release a version, raise it in `Directory.Build.props` and describe it in `CHANGELOG.md`. Once that push passes its tests, the workflow publishes it on the Releases page, where installed copies find it.
