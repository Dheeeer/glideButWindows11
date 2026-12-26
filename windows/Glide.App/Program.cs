using System.IO;
using System.Windows;
using Glide.App.Native;
using Glide.Core;

namespace Glide.App;

internal static class Program
{
    public static readonly string DataFolder = AppFolder.Path;

    private const string InstanceName = @"Local\Wlide.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        Win32.timeBeginPeriod(1); // smooth pointer movement and short waits
        int test = Array.IndexOf(args, "--update-source");
        if (test >= 0 && test + 1 < args.Length) Updater.UseTestSource(args[test + 1]);
        else if (args.Any(a => a.StartsWith("--") && a is not ("--hidden" or "--after-update" or "--update-failed"))) return DebugCommands.Run(args);

        // One Glide at a time: a second start just shows the bar of the first.
        var mutex = new Mutex(true, InstanceName, out bool first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Wlide.Show");
        // After an update the old version is still closing down: take over from it.
        if (!first && args.Any(a => a is "--after-update" or "--update-failed"))
            try { first = mutex.WaitOne(15_000); } catch (AbandonedMutexException) { first = true; }
        if (!first) { showSignal.Set(); return 0; }

        StartLog();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Info("app", "Unhandled: " + e.Exception);
            e.Handled = true; // A drawing glitch must not take a running task down with it.
        };
        var glide = new GlideApp();
        app.Startup += (_, _) => {
            glide.Start(hidden: args.Contains("--hidden"), updateFailed: args.Contains("--update-failed"));
            Updater.ReportReady();
            Updater.CleanUpLater();
        };
        app.Exit += (_, _) => glide.Dispose();
        var wait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => app.Dispatcher.BeginInvoke(glide.ShowBar), null, -1, false);
        int code;
        try { code = app.Run(); }
        finally { Actuation.InputController.ReleaseHeld(); }
        wait.Unregister(null);
        mutex.ReleaseMutex();
        mutex.Dispose();
        if (glide.UpdateFiles is { } files) Updater.InstallAndRestart(files);
        return code;
    }

    /// A small log for bug reports: no keys, no screen text, no typed text.
    private static void StartLog()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            string path = Path.Combine(DataFolder, "wlide.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, path + ".old", true);
            var gate = new Lock();
            Log.Sink = (category, message) =>
            {
                lock (gate) try { File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{category}] {message}{Environment.NewLine}"); } catch (IOException) { }
            };
            Log.Info("app", $"Wlide {Version} on {Environment.OSVersion.VersionString}");
        }
        catch (Exception) { }
    }

    public static string Version => typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";
}
