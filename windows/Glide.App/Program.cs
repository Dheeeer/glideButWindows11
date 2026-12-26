using System.IO;
using System.Windows;
using Glide.App.Native;
using Glide.Core;

namespace Glide.App;

internal static class Program
{
    public static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide");

    [STAThread]
    private static int Main(string[] args)
    {
        Win32.timeBeginPeriod(1); // smooth pointer movement and short waits
        if (args.Any(a => a.StartsWith("--") && a != "--hidden")) return DebugCommands.Run(args);

        // One Glide at a time: a second start just shows the bar of the first.
        using var mutex = new Mutex(true, @"Local\Glide.SingleInstance", out bool first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Glide.Show");
        if (!first) { showSignal.Set(); return 0; }

        StartLog();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Info("app", "Unhandled: " + e.Exception);
            e.Handled = true; // A drawing glitch must not take a running task down with it.
        };
        var glide = new GlideApp();
        app.Startup += (_, _) => glide.Start(hidden: args.Contains("--hidden"));
        app.Exit += (_, _) => glide.Dispose();
        var wait = ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => app.Dispatcher.BeginInvoke(glide.ShowBar), null, -1, false);
        int code = app.Run();
        wait.Unregister(null);
        GC.KeepAlive(mutex);
        return code;
    }

    /// A small log for bug reports: no keys, no screen text, no typed text.
    private static void StartLog()
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            string path = Path.Combine(DataFolder, "glide.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, path + ".old", true);
            var gate = new Lock();
            Log.Sink = (category, message) =>
            {
                lock (gate) try { File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{category}] {message}{Environment.NewLine}"); } catch (IOException) { }
            };
            Log.Info("app", $"Glide {Version} on {Environment.OSVersion.VersionString}");
        }
        catch (Exception) { }
    }

    public static string Version => typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";
}
