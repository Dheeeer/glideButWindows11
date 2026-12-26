# Glide for Windows 11

The Windows version of Glide: tell an AI what you want, by typing or talking, and it clicks, types and scrolls for you while you watch. It is a native C# app; the original macOS app in this repository is unchanged.

## Get it

1. Open the [Windows workflow](../../../actions/workflows/windows.yml), click the newest run with a green check mark, and download **Glide-windows-x64** at the bottom (you must be signed in to GitHub).
2. Unzip it to a folder that will stay put, such as `C:\Users\you\Apps\Glide`, and run `Glide.exe`. Keep the `whisper` folder next to it: that is the voice part.
3. Windows may say it protected your PC, because the app isn't signed. Click **More info > Run anyway**.
4. Pick an AI in the setup window. Claude Code uses your Claude subscription; OpenCode's free models need no key; the other providers take an API key; Ollama and LM Studio run on your PC.

## Use it

| Keys | What it does |
| --- | --- |
| Ctrl+Alt+Space | Show the bar and type. Set your own keys in Settings, under App: Glide checks that no other app uses them |
| Ctrl+Alt+V | Show the bar and talk. Press it again to send right away; the microphone also turns off after 12 seconds of silence. If those keys are taken, Glide picks a free shortcut and shows it in Settings |
| Enter | Send an instruction, or add to a running task |
| Esc, Esc | Stop the task, from any app |
| Ctrl+D | Talk instead of typing, while the bar has the keyboard |

- Move the mouse or type while it works and Glide pauses; leave it alone for a moment and it carries on.
- It asks before it sends, buys or deletes something, runs a risky command, or closes an app. Nothing happens until you click **Continue**.
- Ask "where do I…" and it draws on the screen instead of clicking.

## Limits

- Windows blocks Glide from operating apps that run as administrator, and the User Account Control prompt.
- The checks for risky buttons recognize English labels only.
- Games and apps without accessibility support need a model that can read screenshots.
- Voice shows your words after each pause, not while you speak. The first use downloads a speech model (142 MB); your audio stays on the PC.

## Privacy

What a step sends goes straight to the provider you picked: your instruction, the names and values of the controls in the front window, the names of running apps, and sometimes a screenshot. Password fields are never read. API keys are kept in Windows Credential Manager. Settings and a small log (without keys, typed text or screen contents) are in `%LOCALAPPDATA%\Glide`.

## Build it

Needs the .NET 10 SDK. Voice also needs `whisper-server.exe` from whisper.cpp in a `whisper` folder next to `Glide.exe`; the workflow builds it.

```
dotnet run --project windows/Glide.Tests     # unit tests
dotnet run --project windows/Glide.App       # the app
Glide.exe --dump-screen --delay 3            # what the AI would see for the front window
Glide.exe --run-task "open Calculator"       # one task without the bar; every question is declined
```

- `Glide.Core`: the agent loop, action language, safety checks and AI providers, carried over from the Swift `GlideCore`.
- `Glide.App`: Windows only. `Perception` reads windows through UI Automation, `Actuation` moves the mouse and types, `UI` is the bar and drawings, plus `Settings` and `Voice`.
- `Glide.Tests`: a dependency-free test runner. `e2e`: a test that operates a real desktop with a scripted model.
