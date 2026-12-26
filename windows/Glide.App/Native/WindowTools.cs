using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using Glide.Core;
using static Glide.App.Native.Win32;

namespace Glide.App.Native;

/// The app that owns a window. AppId is the lowercase executable name without ".exe".
internal sealed record WindowApp(nint Hwnd, int Pid, string AppId, string Name, string Title, bool Elevated);

/// Finding out what is in front, and bringing windows to the front.
internal static class WindowTools
{
    public static readonly int OwnPid = Environment.ProcessId;
    /// The last window in front that isn't Glide's: where keys go once the command bar gives up the focus.
    public static nint LastExternal { get; private set; }
    private static nint foregroundHook;
    private static WinEventProc? foregroundProc; // keeps the delegate alive

    /// Call on the UI thread (the hook needs its message loop).
    public static void StartTracking()
    {
        Note(GetForegroundWindow());
        foregroundProc = (_, _, hwnd, _, _, _, _) => Note(hwnd);
        foregroundHook = SetWinEventHook(3, 3, 0, foregroundProc, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND, out of context
    }

    private static void Note(nint hwnd)
    {
        if (hwnd != 0 && !IsOwn(hwnd) && IsWindowVisible(hwnd) && ClassName(hwnd) is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland"))
            LastExternal = hwnd;
    }

    public static bool IsOwn(nint hwnd) { GetWindowThreadProcessId(hwnd, out int pid); return pid == OwnPid; }
    public static bool OwnWindowInFront => IsOwn(GetForegroundWindow());

    /// The front window that commands act on: the foreground window, or the last external one while Glide itself is in front.
    public static nint Target()
    {
        nint f = GetForegroundWindow();
        if (f != 0 && !IsOwn(f)) return f;
        if (LastExternal != 0 && IsWindow(LastExternal) && IsWindowVisible(LastExternal) && !IsIconic(LastExternal)) return LastExternal;
        nint found = 0; // The next visible app window in z-order.
        EnumWindows((h, _) => { if (IsAppWindow(h) && !IsIconic(h)) { found = h; return false; } return true; }, 0);
        return found;
    }

    /// Gives the keyboard back to the user's app when Glide has it. Returns whether anything changed.
    public static async Task<bool> HandBackFocus()
    {
        if (!OwnWindowInFront) return false;
        nint t = Target();
        return t != 0 && await Activate(t);
    }

    /// Brings a window to the front. Windows only lets the process with the latest input do that, so a tagged
    /// no-op mouse event comes first, and joining the input queues is the fallback.
    public static async Task<bool> Activate(nint hwnd, int timeoutMs = 400)
    {
        if (!IsWindow(hwnd)) return false;
        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9); // SW_RESTORE
        if (IsInFront(hwnd)) return true;
        Actuation.InputController.Nudge();
        SetForegroundWindow(hwnd);
        long until = Environment.TickCount64 + timeoutMs;
        bool forced = false;
        while (!IsInFront(hwnd))
        {
            if (Environment.TickCount64 > until) return false;
            if (!forced && Environment.TickCount64 > until - timeoutMs / 2)
            {
                forced = true;
                uint front = GetWindowThreadProcessId(GetForegroundWindow(), out _), me = GetCurrentThreadId();
                bool attached = front != 0 && front != me && AttachThreadInput(me, front, true);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                if (attached) AttachThreadInput(me, front, false);
            }
            await Task.Delay(15);
        }
        return true;
    }

    /// The window, or a dialog it owns, has the front.
    private static bool IsInFront(nint hwnd)
    {
        nint f = GetForegroundWindow();
        return f == hwnd || (f != 0 && GetAncestor(f, GA_ROOTOWNER) == hwnd);
    }

    public static WindowApp? Describe(nint hwnd)
    {
        if (hwnd == 0) return null;
        GetWindowThreadProcessId(hwnd, out int pid);
        string title = Title(hwnd);
        bool store = ClassName(hwnd) == "ApplicationFrameWindow";
        if (store) // Store apps live inside a frame host; the app itself owns a child window.
        {
            int host = pid, inner = 0;
            EnumChildWindows(hwnd, (c, _) => { GetWindowThreadProcessId(c, out int p); if (p != host) { inner = p; return false; } return true; }, 0);
            if (inner != 0) pid = inner;
        }
        var info = Process(pid);
        string name = store && title.Length > 0 ? title : info.Name;
        return new WindowApp(hwnd, pid, info.Id, name, title, info.Elevated);
    }

    private sealed record ProcessInfo(string Id, string Name, bool Elevated, DateTime At);
    private static readonly ConcurrentDictionary<int, ProcessInfo> Known = new();

    private static ProcessInfo Process(int pid)
    {
        if (Known.TryGetValue(pid, out var k) && DateTime.UtcNow - k.At < TimeSpan.FromSeconds(20)) return k;
        string? path = ImagePath(pid);
        string id = path is null ? "" : Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (id.Length == 0) try { using var p = System.Diagnostics.Process.GetProcessById(pid); id = p.ProcessName.ToLowerInvariant(); } catch { id = "unknown"; }
        string name = FriendlyNames.GetValueOrDefault(id) ?? "";
        if (name.Length == 0 && path is not null) try { name = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? ""; } catch { }
        if (name.Length is 0 or > 60) name = id.Length > 0 ? char.ToUpperInvariant(id[0]) + id[1..] : "Unknown app";
        return Known[pid] = new(id, name, IsElevated(pid) && !OwnElevated, DateTime.UtcNow);
    }

    private static readonly Dictionary<string, string> FriendlyNames = new()
    {
        ["explorer"] = "File Explorer", ["systemsettings"] = "Settings", ["windowsterminal"] = "Terminal", ["code"] = "Visual Studio Code",
        ["searchhost"] = "Windows Search", ["startmenuexperiencehost"] = "Start menu", ["shellexperiencehost"] = "Windows notification area",
        ["ms-teams"] = "Microsoft Teams", ["olk"] = "Outlook (new)", ["winword"] = "Word", ["excel"] = "Excel", ["powerpnt"] = "PowerPoint",
        ["consent"] = "User Account Control", ["snippingtool"] = "Snipping Tool", ["calculatorapp"] = "Calculator", ["cmd"] = "Command Prompt",
    };

    public static string? ImagePath(int pid)
    {
        nint h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == 0) return null;
        try
        {
            var s = new StringBuilder(1024);
            uint n = (uint)s.Capacity;
            return QueryFullProcessImageNameW(h, 0, s, ref n) ? s.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    private static readonly bool OwnElevated = IsElevated(OwnPid);

    /// Whether the process runs as administrator: Windows drops our input to it unless Glide does too.
    private static bool IsElevated(int pid)
    {
        nint p = OpenProcess(0x1000, false, pid);
        if (p == 0) return false;
        try
        {
            if (!OpenProcessToken(p, 8, out nint token)) return System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 5; // access denied: a higher-level process
            try { return GetTokenInformation(token, 20, out int e, 4, out _) && e != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(p); }
    }

    public static string Title(nint h) { var s = new StringBuilder(512); GetWindowTextW(h, s, s.Capacity); return s.ToString(); }
    public static string ClassName(nint h) { var s = new StringBuilder(256); GetClassNameW(h, s, s.Capacity); return s.ToString(); }

    /// The visible frame, without the invisible resize borders GetWindowRect includes.
    public static RectD Frame(nint h)
    {
        if (DwmGetWindowAttribute(h, 9, out RECT r, 16) != 0 || r.Right <= r.Left) GetWindowRect(h, out r);
        return ToRect(r);
    }
    public static RectD ToRect(RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    public static bool IsCloaked(nint h) => DwmGetWindowAttributeInt(h, 14, out int v, 4) == 0 && v != 0;

    /// A window that would have a taskbar button.
    public static bool IsAppWindow(nint h)
    {
        if (!IsWindowVisible(h) || IsOwn(h) || IsCloaked(h) || GetWindow(h, GW_OWNER) != 0) return false;
        if ((GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return false;
        return Title(h).Length > 0 && ClassName(h) is not ("Progman" or "WorkerW" or "Shell_TrayWnd");
    }

    /// App windows, front to back.
    public static List<nint> AppWindows()
    {
        var list = new List<nint>();
        EnumWindows((h, _) => { if (IsAppWindow(h)) list.Add(h); return true; }, 0);
        return list;
    }

    // ---- Displays

    public sealed record Display(nint Handle, RectD Bounds, RectD Work, double Scale);

    private static Display ToDisplay(nint m)
    {
        var i = new MONITORINFO { Size = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(m, ref i);
        uint dpi = 96;
        if (GetDpiForMonitor(m, 0, out uint x, out _) == 0) dpi = x;
        return new(m, ToRect(i.Monitor), ToRect(i.Work), dpi / 96.0);
    }
    public static Display DisplayOf(nint hwnd) => ToDisplay(MonitorFromWindow(hwnd, 2));
    public static Display DisplayAt(PointD p) => ToDisplay(MonitorFromPoint(new POINT { X = (int)p.X, Y = (int)p.Y }, 2));
    public static bool OnAnyDisplay(PointD p) => MonitorFromPoint(new POINT { X = (int)Math.Floor(p.X), Y = (int)Math.Floor(p.Y) }, 0) != 0;
    public static List<Display> Displays()
    {
        var list = new List<Display>();
        EnumDisplayMonitors(0, 0, (nint m, nint _, ref RECT _, nint _) => { list.Add(ToDisplay(m)); return true; }, 0);
        return list;
    }

    public static PointD Cursor { get { GetCursorPos(out POINT p); return new(p.X, p.Y); } }
}
