using System.Runtime.InteropServices;
using System.Windows.Threading;
using Glide.App.Native;
using static Glide.App.Native.Win32;

namespace Glide.App.Actuation;

/// Notices your own mouse and keyboard use while a task runs (to pause it) and a double Escape (to stop it). The
/// low-level hooks exist only while a task runs, on their own thread, and never block or change your input.
internal sealed class UserActivityMonitor : IDisposable
{
    public Action? OnUserTakeover, OnUserIdle, OnDoubleEscape;
    public bool PauseOnInput = true;

    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer idle = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private uint hookThread;
    private bool active, takenOver;
    private double movement;
    private long lastMove, lastInput, lastEscape;
    private POINT lastPoint;
    private const int IdleMs = 1200, DoubleEscapeMs = 1000;

    public UserActivityMonitor() => idle.Tick += (_, _) =>
    {
        if (!takenOver || Environment.TickCount64 - Interlocked.Read(ref lastInput) < IdleMs) return;
        takenOver = false;
        movement = 0;
        idle.Stop();
        OnUserIdle?.Invoke();
    };

    public bool AgentActive
    {
        get => active;
        set
        {
            if (active == value) return;
            active = value;
            takenOver = false;
            movement = 0;
            lastEscape = 0;
            idle.Stop();
            if (value) StartHooks(); else StopHooks();
        }
    }

    private void StartHooks()
    {
        using var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            hookThread = GetCurrentThreadId();
            HookProc mouse = (code, w, l) =>
            {
                if (code >= 0)
                {
                    var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
                    if (m.ExtraInfo != InputController.Tag) Mouse((int)w, m.Pt);
                    else lastPoint = m.Pt;
                }
                return CallNextHookEx(0, code, w, l);
            };
            HookProc keys = (code, w, l) =>
            {
                if (code >= 0 && w is 0x100 or 0x104)
                {
                    var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(l);
                    if (k.ExtraInfo != InputController.Tag) KeyDown(k.Vk);
                }
                return CallNextHookEx(0, code, w, l);
            };
            GetCursorPos(out lastPoint);
            nint module = GetModuleHandleW(null), a = SetWindowsHookExW(14, mouse, module, 0), b = SetWindowsHookExW(13, keys, module, 0);
            ready.Set();
            while (GetMessageW(out _, 0, 0, 0) > 0) { }
            UnhookWindowsHookEx(a);
            UnhookWindowsHookEx(b);
            GC.KeepAlive(mouse);
            GC.KeepAlive(keys);
        }) { IsBackground = true, Name = "Wlide input hooks", Priority = ThreadPriority.AboveNormal };
        t.Start();
        ready.Wait(1000);
    }

    private void StopHooks()
    {
        if (hookThread != 0) PostThreadMessageW(hookThread, 0x12, 0, 0); // WM_QUIT
        hookThread = 0;
    }

    private void KeyDown(uint vk)
    {
        long now = Environment.TickCount64;
        if (vk == 0x1B)
        {
            if (now - lastEscape is > 40 and <= DoubleEscapeMs) { lastEscape = 0; ui.BeginInvoke(() => OnDoubleEscape?.Invoke()); }
            else lastEscape = now;
        }
        RealInput(now);
    }

    private void Mouse(int message, POINT p)
    {
        long now = Environment.TickCount64;
        if (message == 0x200)
        {
            if (now - lastMove > 500) movement = 0;
            lastMove = now;
            movement += Math.Sqrt(Math.Pow(p.X - lastPoint.X, 2) + Math.Pow(p.Y - lastPoint.Y, 2));
            lastPoint = p;
            if (movement <= 8) return; // A nudged desk isn't a takeover.
        }
        RealInput(now);
    }

    private void RealInput(long now)
    {
        Interlocked.Exchange(ref lastInput, now);
        if (takenOver) return;
        ui.BeginInvoke(() =>
        {
            // Using Glide's own bar (to steer or stop) isn't a takeover.
            if (!active || takenOver || !PauseOnInput || WindowTools.OwnWindowInFront || WindowTools.IsOwn(WindowFromPoint(lastPoint))) return;
            takenOver = true;
            idle.Start();
            OnUserTakeover?.Invoke();
        });
    }

    public void Dispose() => AgentActive = false;
}
