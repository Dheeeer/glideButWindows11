using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Glide.App.Native;
using Glide.Core;

namespace Glide.App.Actuation;

/// Launches or switches to apps by name, and opens web addresses, Settings pages, files and folders.
internal sealed partial class AppLauncher
{
    /// NotInFront: the app is starting but another one still has the front.
    public sealed record OpenResult(string Message, int? Pid, bool NotInFront = false, string Name = "");
    public sealed class OpenException(string message) : Exception(message);
    private sealed record StartApp(string Name, string Id);

    private List<StartApp> apps = [];
    private Task? loading;

    /// Installed apps, as the Start menu calls them.
    public IEnumerable<string> Names => apps.Select(a => a.Name);

    /// Reads the Start menu's app list (desktop and Store apps) in the background.
    public Task Prewarm() => loading ??= Load();

    private Task Load()
    {
        var done = new TaskCompletionSource();
        var t = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
                var list = new List<StartApp>();
                foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items()) list.Add(new((string)item.Name, (string)item.Path));
                apps = list;
            }
            catch (Exception e) { Log.Info("launcher", "Couldn't read the app list: " + e.Message); }
            done.SetResult();
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,24}(:\d+)?([/?#]\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex BareAddress();

    /// The web address `target` names, or null.
    public static Uri? WebUrl(string target)
    {
        string t = target.Trim();
        if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u : null;
        if (t.Contains(' ') || t.Contains('\\') || !BareAddress().IsMatch(t)) return null;
        string last = t.Split('/', '?', '#')[0].Split(':')[0].Split('.')[^1].ToLowerInvariant();
        // "notes.txt" and "setup.exe" are files, not addresses.
        if (last is "exe" or "txt" or "pdf" or "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx" or "msi" or "bat" or "cmd" or "ps" or "lnk" or "zip" or "png" or "jpg" or "jpeg" or "gif" or "csv" or "md" or "json" or "html") return null;
        return Uri.TryCreate("https://" + t, UriKind.Absolute, out var b) ? b : null;
    }

    /// The browser in front, when it has a window whose current tab can load a page.
    public static WindowApp? FrontBrowser()
        => WindowTools.Describe(WindowTools.Target()) is { Elevated: false } a && KnownApps.BrowserAppIds.Contains(a.AppId) && WindowTools.IsAppWindow(a.Hwnd) ? a : null;

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["settings"] = "ms-settings:", ["windows settings"] = "ms-settings:", ["system settings"] = "ms-settings:", ["pc settings"] = "ms-settings:",
        ["explorer"] = "File Explorer", ["finder"] = "File Explorer", ["files"] = "File Explorer", ["windows explorer"] = "File Explorer", ["my computer"] = "File Explorer", ["this pc"] = "File Explorer",
        ["chrome"] = "Google Chrome", ["edge"] = "Microsoft Edge", ["vs code"] = "Visual Studio Code", ["vscode"] = "Visual Studio Code", ["code"] = "Visual Studio Code",
        ["terminal"] = "Terminal", ["windows terminal"] = "Terminal", ["cmd"] = "Command Prompt", ["powershell"] = "Windows PowerShell", ["teams"] = "Microsoft Teams",
        ["store"] = "Microsoft Store", ["paint"] = "Paint", ["ms paint"] = "Paint", ["calc"] = "Calculator", ["outlook"] = "Outlook", ["mail"] = "Outlook", ["snip"] = "Snipping Tool",
    };

    public async Task<OpenResult> Open(string raw, Func<string, Task> approve, CancellationToken ct)
    {
        string target = raw.Trim().Trim('"', '“', '”');
        if (target.Length == 0) throw new OpenException("nothing to open");
        if (WebUrl(target) is { } url) return await Shell(url.AbsoluteUri, $"opened {url.AbsoluteUri.TruncatedForDisplay(80)}", ct);
        target = Aliases.GetValueOrDefault(target, target);
        if (GuardedActions.OpenQuestion(target) is { } question)
        {
            string full = Environment.ExpandEnvironmentVariables(target.StartsWith('~') ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + target[1..] : target);
            bool isPath = full.Contains('\\') || full.Contains('/') && !full.Contains("://");
            if (isPath && !File.Exists(full) && !Directory.Exists(full) && !full.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                throw new OpenException($"there is no file or folder at “{target.TruncatedForDisplay(80)}”");
            await approve(question);
            return await Shell(full, $"opened {target.TruncatedForDisplay(80)}", ct);
        }
        if (target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)) return await Shell(target, "opened Settings", ct);

        if (await SwitchTo(target) is { } switched) return switched;
        await Prewarm();
        var app = Find(target);
        if (app is null) // Installed since the last look?
        {
            loading = null;
            await Prewarm();
            app = Find(target);
        }
        if (app is null) throw new OpenException($"no app named “{target.TruncatedForDisplay(40)}” is installed; check the name, or use the Start menu search (key win, type the name, look)");
        if (await SwitchTo(app.Name) is { } already) return already;
        return await Shell(@"shell:AppsFolder\" + app.Id, $"opened {app.Name}", ct, app.Name);
    }

    /// Brings a running app forward.
    private static async Task<OpenResult?> SwitchTo(string name)
    {
        foreach (nint h in WindowTools.AppWindows())
        {
            if (WindowTools.Describe(h) is not { } a || !Matches(name, a)) continue;
            bool front = await WindowTools.Activate(h, 800);
            return new($"switched to {a.Name}", a.Pid, !front, a.Name);
        }
        return null;
    }

    private static bool Matches(string name, WindowApp a)
    {
        string n = Normalize(name), app = Normalize(a.Name);
        return n == app || n == a.AppId || (n.Length >= 4 && (app.StartsWith(n + " ") || app.EndsWith(" " + n) || (app.Length >= 4 && n.EndsWith(" " + app))));
    }

    private static string Normalize(string s)
    {
        s = Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\p{N}+#. ]+", " ").Trim();
        return s.EndsWith(".exe") ? s[..^4] : Regex.Replace(s, @"\s+", " ");
    }

    /// The best match: the same name, then a name starting with it, then all its words; shorter names win.
    private StartApp? Find(string name)
    {
        string n = Normalize(name);
        string[] words = n.Split(' ');
        return apps.Select(a => (App: a, Name: Normalize(a.Name))).Select(x => (x.App, Score:
                x.Name == n ? 0 : x.Name.StartsWith(n + " ") ? 1 : x.Name.EndsWith(" " + n) ? 2
                : words.All(w => x.Name.Split(' ').Contains(w)) ? 3 : n.Length >= 4 && x.Name.StartsWith(n) ? 4 : 9))
            .Where(x => x.Score < 9 && !Regex.IsMatch(x.App.Name, @"(?i)\b(uninstall|readme|help|documentation|website)\b"))
            .OrderBy(x => x.Score).ThenBy(x => x.App.Name.Length).Select(x => x.App).FirstOrDefault();
    }

    /// Starts something through the shell and waits for its window to come to the front.
    private static async Task<OpenResult> Shell(string what, string message, CancellationToken ct, string? name = null)
    {
        nint before = Win32.GetForegroundWindow();
        var known = WindowTools.AppWindows().ToHashSet();
        InputController.Nudge(); // so the new window may take the front
        try { using var p = Process.Start(new ProcessStartInfo(what) { UseShellExecute = true }); }
        catch (Exception e) { throw new OpenException($"Windows couldn't open it: {e.Message}"); }
        long until = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < until)
        {
            await Task.Delay(60, ct);
            nint now = Win32.GetForegroundWindow();
            if (now != before && now != 0 && !WindowTools.IsOwn(now) && WindowTools.IsAppWindow(now) && WindowTools.Describe(now) is { } a)
            {
                await Task.Delay(120, ct); // let it draw
                return new($"{message}; {a.Name} is in front", a.Pid, false, a.Name);
            }
            // It opened behind (Windows refused it the front), or in a window that was already open.
            foreach (nint h in WindowTools.AppWindows())
            {
                if (WindowTools.Describe(h) is not { } w) continue;
                if (known.Contains(h) && !(name is not null && Matches(name, w) && Environment.TickCount64 > until - 4500)) continue;
                bool front = await WindowTools.Activate(h, 700);
                return new($"{message}; {w.Name} " + (front ? "is in front" : "opened behind another window"), w.Pid, !front, w.Name);
            }
            if (name is null && Environment.TickCount64 > until - 3500 && now == before && before != 0) // e.g. a page in the browser already in front
                return new(message, WindowTools.Describe(now)?.Pid);
        }
        return new(message + " (no window yet; it may still be starting)", null);
    }
}
