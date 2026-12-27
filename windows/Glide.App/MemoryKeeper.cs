using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Glide.App.Actuation;
using Glide.App.Native;
using Glide.App.Perception;
using Glide.Core;

namespace Glide.App;

/// Remembers the open windows and opens them again.
internal sealed class MemoryKeeper(MemoryStore store, AppLauncher launcher)
{
    public MemoryStore Store => store;

    private static readonly HashSet<string> Chromium = ["chrome", "msedge", "brave", "vivaldi", "opera", "chromium"];
    private static readonly string[] PrivateMarks = ["InPrivate", "Incognito", "Private Browsing", "Privater Modus", "Navegación privada", "Navigation privée"];
    /// Never opened again as a file: these run things.
    private static readonly HashSet<string> Runnable = new(StringComparer.OrdinalIgnoreCase) { ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".hta", ".scr", ".com", ".pif", ".reg", ".cpl", ".msc", ".lnk", ".url", ".jar", ".py" };

    /// Saves every open window. Returns what to tell the user.
    public async Task<string> RememberWindows(string title)
    {
        var (windows, skipped) = await Capture();
        if (windows.Count == 0) throw new IOException("no windows are open");
        var m = store.Add("", title, windows);
        return $"Remembered {Count(windows.Count, "window")}: {string.Join(", ", windows.Select(w => w.App).Distinct())}." + (skipped > 0 ? $" I left out {Count(skipped, "private browser window")}." : "");
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    // ---- Reading the windows

    private static async Task<(List<RememberedWindow> Windows, int Skipped)> Capture()
    {
        var folders = await OnSta(Folders) ?? [];
        var recent = await Task.Run(Recent);
        var list = new List<RememberedWindow>();
        int skipped = 0;
        foreach (nint h in WindowTools.AppWindows())
        {
            if (WindowTools.Describe(h) is not { } a) continue;
            bool browser = KnownApps.BrowserAppIds.Contains(a.AppId);
            if (browser && PrivateMarks.Any(p => a.Title.Contains(p, StringComparison.OrdinalIgnoreCase))) { skipped++; continue; }
            var paths = folders.Where(f => f.Window == h).Select(f => f.Path).ToList();
            if (paths.Count > 0) { list.AddRange(paths.Select(p => Make(h, a, WindowKind.Folder, p))); continue; }
            if (browser && await LiveReader.WebAddress(h) is { } url)
            {
                if (url.Scheme is "http" or "https") { list.Add(Make(h, a, WindowKind.Web, url.AbsoluteUri)); continue; }
                if (url.IsFile && File.Exists(url.LocalPath)) { list.Add(Make(h, a, WindowKind.File, url.LocalPath)); continue; }
            }
            string? file = browser ? null : await Task.Run(() => FileOf(a, recent));
            list.Add(file is null ? Make(h, a, WindowKind.App, null) : Make(h, a, WindowKind.File, file));
        }
        return (list, skipped);
    }

    private static RememberedWindow Make(nint h, WindowApp a, WindowKind kind, string? target)
    {
        var p = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        GetWindowPlacement(h, ref p);
        bool minimized = Win32.IsIconic(h), maximized = !minimized && IsZoomed(h);
        var r = p.Normal;
        // Snapped windows have another place than the one Windows would restore.
        if (!minimized && !maximized && GetWindowRect(h, out var now)) r = now;
        return new RememberedWindow
        {
            App = a.Name, AppId = a.AppId, Title = a.Title, Kind = kind, Target = target, Exe = WindowTools.ImagePath(a.Pid), X = r.Left, Y = r.Top, Width = r.Right - r.Left, Height = r.Bottom - r.Top,
            State = minimized ? WindowState.Minimized : maximized ? WindowState.Maximized : WindowState.Normal,
        };
    }

    /// What each File Explorer window shows; one entry per tab.
    private static List<(nint Window, string Path)> Folders()
    {
        var list = new List<(nint, string)>();
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        foreach (dynamic w in shell.Windows())
            try
            {
                string path = w.Document.Folder.Self.Path;
                if (path.Length > 0) list.Add(((nint)(long)w.HWND, path.StartsWith("::", StringComparison.Ordinal) ? "shell:" + path : path));
            }
            catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { } // not a folder window, or closing
        return list;
    }

    private static Task<T?> OnSta<T>(Func<T> body) where T : class
    {
        var done = new TaskCompletionSource<T?>();
        var t = new Thread(() =>
        {
            try { done.SetResult(body()); } catch (Exception e) { Log.Info("memory", "Couldn't read the folders: " + e.Message); done.SetResult(null); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }

    /// Recently used documents, newest first: their name and the shortcut to them.
    private static List<(string Name, string Link)> Recent()
    {
        try
        {
            return [.. new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.Recent)).EnumerateFiles("*.lnk").OrderByDescending(f => f.LastWriteTimeUtc).Take(200)
                .Select(f => (Path.GetFileNameWithoutExtension(f.Name), f.FullName))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    /// The document a window shows: a file its program was started with, or a recent one, whose name is in the title.
    private static string? FileOf(WindowApp a, List<(string Name, string Link)> recent)
    {
        bool Shown(string path)
        {
            string name = Path.GetFileName(path), bare = Path.GetFileNameWithoutExtension(path);
            return Path.HasExtension(path) && !Runnable.Contains(Path.GetExtension(path)) && bare.Length > 0
                && (Whole(a.Title, name) || (bare.Length > 2 && Whole(a.Title, bare))) && File.Exists(path);
        }
        foreach (string arg in Arguments(a.Pid).Skip(1)) if (Path.IsPathFullyQualified(arg) && Shown(arg)) return arg;
        foreach (var (name, link) in recent)
        {
            string bare = Path.GetFileNameWithoutExtension(name);
            if (!(Whole(a.Title, name) || (bare.Length > 2 && Whole(a.Title, bare)))) continue;
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                string target = shell.CreateShortcut(link).TargetPath;
                if (target.Length > 0 && Shown(target)) return target;
            }
            catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        }
        return null;
    }

    /// The name stands on its own in the title: "note" isn't in "Notepad".
    private static bool Whole(string title, string name)
    {
        for (int i = title.IndexOf(name, StringComparison.OrdinalIgnoreCase); i >= 0; i = title.IndexOf(name, i + 1, StringComparison.OrdinalIgnoreCase))
            if ((i == 0 || !char.IsLetterOrDigit(title[i - 1])) && (i + name.Length == title.Length || !char.IsLetterOrDigit(title[i + name.Length]))) return true;
        return false;
    }

    private static string[] Arguments(int pid)
    {
        nint p = Win32.OpenProcess(0x1000, false, pid);
        if (p == 0) return [];
        nint buffer = Marshal.AllocHGlobal(66_000);
        try
        {
            if (NtQueryInformationProcess(p, 60, buffer, 66_000, out _) != 0) return []; // ProcessCommandLineInformation
            string line = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, 8), (ushort)Marshal.ReadInt16(buffer) / 2);
            nint argv = CommandLineToArgvW(line, out int n);
            if (argv == 0) return [];
            try { return [.. Enumerable.Range(0, n).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * nint.Size)) ?? "")]; }
            finally { Marshal.FreeHGlobal(argv); }
        }
        finally { Marshal.FreeHGlobal(buffer); Win32.CloseHandle(p); }
    }

    // ---- Opening them again

    /// Opens what isn't open yet and puts every window back where it was. Returns what to tell the user.
    public async Task<string> Reopen(MemoryEntry m, CancellationToken ct)
    {
        var open = WindowTools.AppWindows().Zip(await Now()).ToList();
        var taken = new HashSet<nint>();
        int opened = 0, already = 0;
        List<string> failed = [], onlyApp = [];
        // Back to front, so the one in front comes last.
        foreach (var w in Enumerable.Reverse(m.Windows))
        {
            ct.ThrowIfCancellationRequested();
            nint window = open.FirstOrDefault(o => !taken.Contains(o.First) && Matches(w, o.Second)).First;
            if (window != 0) already++;
            else
            {
                try { window = await Launch(w, taken, ct); }
                catch (Exception e) when (e is AppLauncher.OpenException or System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
                {
                    failed.Add($"{w.App} ({e.Message})");
                    continue;
                }
                opened++;
                if (w.Kind == WindowKind.App && w.Title.Length > 0 && w.Title != w.App && Path.HasExtension(w.Title.Split(" - ")[0])) onlyApp.Add(w.Title.TruncatedForDisplay(40));
            }
            if (window == 0) continue; // still starting: Windows will place it
            taken.Add(window);
            Place(window, w);
        }
        string said = opened > 0 ? $"Opened {Count(opened, "window")} again." : "";
        if (already > 0) said += $" {Count(already, "window")} {(already == 1 ? "was" : "were")} open already.";
        if (onlyApp.Count > 0) said += $" I don't know where these files are, so only their app is open: {string.Join(", ", onlyApp)}.";
        if (failed.Count > 0) said += $" I couldn't open {string.Join(", ", failed)}.";
        return said.Trim();
    }

    private static async Task<List<RememberedWindow>> Now()
    {
        var folders = await OnSta(Folders) ?? [];
        var list = new List<RememberedWindow>();
        foreach (nint h in WindowTools.AppWindows())
        {
            var a = WindowTools.Describe(h);
            string? folder = folders.FirstOrDefault(f => f.Window == h).Path;
            list.Add(new RememberedWindow { App = a?.Name ?? "", AppId = a?.AppId ?? "", Title = a?.Title ?? "", Kind = folder is null ? WindowKind.App : WindowKind.Folder, Target = folder });
        }
        return list;
    }

    private static bool Matches(RememberedWindow saved, RememberedWindow open) => saved.AppId == open.AppId && (saved.Kind switch
    {
        WindowKind.Folder => string.Equals(saved.Target, open.Target, StringComparison.OrdinalIgnoreCase),
        WindowKind.File => Whole(open.Title, Path.GetFileName(saved.Target!)) || Whole(open.Title, Path.GetFileNameWithoutExtension(saved.Target!)),
        WindowKind.Web => saved.Title == open.Title,
        _ => true,
    });

    private async Task<nint> Launch(RememberedWindow w, HashSet<nint> taken, CancellationToken ct)
    {
        var before = WindowTools.AppWindows().ToHashSet();
        bool packaged = w.Exe is null || w.Exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) || !File.Exists(w.Exe);
        InputController.Nudge(); // so the new window may take the front
        switch (w.Kind)
        {
            case WindowKind.Folder:
                if (!w.Target!.StartsWith("shell:", StringComparison.Ordinal) && !Directory.Exists(w.Target)) throw new IOException("the folder is gone");
                Start(w.Target);
                break;
            case WindowKind.File:
                if (!File.Exists(w.Target)) throw new IOException("the file is gone");
                if (Runnable.Contains(Path.GetExtension(w.Target))) throw new IOException("it is a program");
                if (packaged) Start(w.Target); else Start(w.Exe!, w.Target);
                break;
            case WindowKind.Web when !packaged && Chromium.Contains(w.AppId): Start(w.Exe!, "--new-window", Web(w)); break;
            case WindowKind.Web when !packaged && w.AppId == "firefox": Start(w.Exe!, "-new-window", Web(w)); break;
            case WindowKind.Web: Start(Web(w)); break;
            default:
                try { await launcher.Open(w.App, _ => throw new AppLauncher.OpenException("it needs your approval"), ct); }
                catch (AppLauncher.OpenException) when (!packaged) { Start(w.Exe!); }
                break;
        }
        for (long until = Environment.TickCount64 + 10_000; Environment.TickCount64 < until; await Task.Delay(120, ct))
            foreach (nint h in WindowTools.AppWindows())
                if (!before.Contains(h) && !taken.Contains(h) && WindowTools.Describe(h) is { } a && (a.AppId == w.AppId || w.Kind != WindowKind.App))
                {
                    await Task.Delay(250, ct); // apps restore their own last place first
                    return h;
                }
        return 0;
    }

    private static string Web(RememberedWindow w) => Uri.TryCreate(w.Target, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.AbsoluteUri : throw new IOException("it isn't a web address");

    private static void Start(string what, params string[] arguments)
    {
        var info = new ProcessStartInfo(what) { UseShellExecute = arguments.Length == 0 };
        foreach (string a in arguments) info.ArgumentList.Add(a);
        using var p = Process.Start(info);
    }

    private static void Place(nint h, RememberedWindow w)
    {
        if (w.Width > 50 && w.Height > 50 && WindowTools.OnAnyDisplay(new(w.X + w.Width / 2.0, w.Y + 20)))
        {
            if (Win32.IsIconic(h) || IsZoomed(h)) Win32.ShowWindow(h, 4); // SW_SHOWNOACTIVATE restores
            Win32.SetWindowPos(h, 0, w.X, w.Y, w.Width, w.Height, 0x0004 | 0x0010); // no z-order, no activation
        }
        if (w.State != WindowState.Normal) Win32.ShowWindow(h, w.State == WindowState.Maximized ? 3 : 6);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT { public int Length, Flags, Show; public Win32.POINT Min, Max; public Win32.RECT Normal; }
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint h, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out Win32.RECT r);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint h);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint p, int what, nint buffer, int size, out int needed);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern nint CommandLineToArgvW(string line, out int count);
}
