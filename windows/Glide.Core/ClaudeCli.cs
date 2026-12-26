using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Glide.Core;

/// What we know about the local Claude Code CLI.
public sealed record ClaudeStatus(string? CliPath = null, string? Version = null, bool LoggedIn = false,
    string? AuthMethod = null, string? Detail = null)
{
    public bool IsInstalled => CliPath is not null;
}

/// The parts of the machine that locating a CLI depends on, injectable for tests.
public sealed record CliHost(bool Windows, Func<string, string?> Variable, Func<string, bool> FileExists)
{
    /// The user's and machine's PATH as stored now: a running app's own PATH can be stale.
    public Func<IEnumerable<string?>> StoredPaths { get; init; } = () => [];

    public static CliHost Current { get; } = new(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable, IsExecutableFile)
    {
        StoredPaths = () => OperatingSystem.IsWindows()
            ? [Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
               Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)]
            : [],
    };

    private static bool IsExecutableFile(string path) =>
        File.Exists(path) && (OperatingSystem.IsWindows() || IsScript(path)
            || (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0);

    internal static bool IsScript(string path) => HasExtension(path, ".js", ".cjs", ".mjs");
    internal static bool IsShim(string path) => HasExtension(path, ".cmd", ".bat");
    internal static bool HasExtension(string path, params string[] extensions) =>
        extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    public string? Home => Variable(Windows ? "USERPROFILE" : "HOME");
    /// Joins with the host's separator (not necessarily this machine's).
    public string Join(string root, params string[] parts) =>
        string.Join(Windows ? '\\' : '/', [root.TrimEnd('\\', '/'), .. parts]);
    internal static string Parent(string path) => path.LastIndexOfAny(['\\', '/']) is var i and > 0 ? path[..i] : "";

    public IEnumerable<string> PathDirectories() =>
        new[] { Variable("PATH") }.Concat(StoredPaths())
            .SelectMany(p => (p ?? "").Split(Windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries))
            .Select(d => Environment.ExpandEnvironmentVariables(d.Trim().Trim('"')))
            .Where(d => d.Length > 0)
            .Distinct(Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// `name` in each PATH directory; on Windows every .exe is preferred over any .cmd.
    public IEnumerable<string> OnPath(string name)
    {
        var dirs = PathDirectories().ToList();
        string[] extensions = Windows ? [".exe", ".cmd"] : [""];
        // WindowsApps holds Store aliases, where "claude.exe" is the desktop app, not the CLI.
        return extensions.SelectMany(x => dirs
            .Where(d => !Windows || !d.TrimEnd('\\').EndsWith(@"\WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Select(d => Join(d, name + x)));
    }

    /// node next to the script or shim (any parent directory), else on PATH.
    public string? FindNode(string near)
    {
        var exe = Windows ? "node.exe" : "node";
        for (var dir = Parent(near); dir.Length > 0; dir = Parent(dir))
            if (Join(dir, exe) is var candidate && FileExists(candidate)) return candidate;
        return PathDirectories().Select(d => Join(d, exe)).FirstOrDefault(FileExists);
    }

    /// Whether `path` is started through node: a script, or (Windows) a shim target without ".exe".
    internal bool NeedsNode(string path) => IsScript(path) || (Windows && !HasExtension(path, ".exe") && !IsShim(path));

    /// What to actually run for `path`. A .cmd shim is never run: cmd.exe would parse the arguments, which
    /// breaks on quotes and newlines and allows injection, so the program it starts is used instead.
    public string? Target(string path, IReadOnlyList<string[]> shimTargets)
    {
        if (!FileExists(path)) return null;
        if (IsShim(path))
        {
            var dir = Parent(path);
            var real = shimTargets.Select(t => Join(dir, t)).FirstOrDefault(FileExists);
            return real is null || (NeedsNode(real) && FindNode(real) is null) ? null : real;
        }
        return NeedsNode(path) && FindNode(path) is null ? null : path;
    }

    /// First runnable candidate. `problem` names a shim that was found but couldn't be resolved.
    public string? FirstTarget(IEnumerable<string> candidates, IReadOnlyList<string[]> shimTargets, out string? problem)
    {
        problem = null;
        foreach (var candidate in candidates)
        {
            if (Target(candidate, shimTargets) is { } found) { problem = null; return found; }
            if (IsShim(candidate) && FileExists(candidate)) problem ??= candidate;
        }
        return null;
    }

    /// A user-entered path: quotes (Explorer's "Copy as path"), %VARS% and ~ expanded.
    public string ExpandUserPath(string path)
    {
        var p = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        return Home is { } home && (p == "~" || p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            ? home + p[1..] : p;
    }
}

/// Finds the user's Claude Code CLI, reports whether it is installed and signed in, and builds the launch
/// configuration for the agent's backend process.
public static class ClaudeCli
{
    private static readonly Lock cacheLock = new();
    private static string? cached;

    private static readonly IReadOnlyList<string[]> ShimTargets =
    [
        ["node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe"],
        ["node_modules", "@anthropic-ai", "claude-code", "cli.js"],
    ];

    /// Well-known install locations, most common first.
    internal static IEnumerable<string> CandidatePaths(CliHost host)
    {
        var home = host.Home;
        if (!host.Windows)
        {
            if (home is not null) { yield return host.Join(home, ".local", "bin", "claude"); yield return host.Join(home, ".claude", "local", "claude"); }
            yield return "/usr/local/bin/claude";
            yield break;
        }
        var appData = host.Variable("APPDATA");
        var local = host.Variable("LOCALAPPDATA");
        if (home is not null)
        {
            yield return host.Join(home, ".local", "bin", "claude.exe");
            yield return host.Join(home, ".claude", "local", "claude.exe");
            yield return host.Join(home, ".claude", "local", "claude.cmd");
        }
        if (appData is not null) yield return host.Join(appData, "npm", "claude.cmd");
        if (local is not null)
        {
            yield return host.Join(local, "Programs", "claude-code", "claude.exe");
            yield return host.Join(local, "Programs", "claude-code", "bin", "claude.exe");
            yield return host.Join(local, "Microsoft", "WinGet", "Links", "claude.exe");
        }
        if (home is not null)
        {
            yield return host.Join(home, "scoop", "shims", "claude.exe");
            yield return host.Join(home, "scoop", "shims", "claude.cmd");
        }
    }

    /// The program to run: `overridePath` when it names a usable CLI, else an auto-detected install.
    internal static string? Locate(string overridePath, CliHost host, out string? problem)
    {
        string? shim = null;
        if (overridePath.Trim().Length > 0)
        {
            var path = host.ExpandUserPath(overridePath);
            if (host.FirstTarget([path], ShimTargets, out shim) is { } chosen) { problem = null; return chosen; }
        }
        var found = host.FirstTarget(CandidatePaths(host).Concat(host.OnPath("claude")), ShimTargets, out problem);
        problem = found is null ? problem ?? shim : null;
        return found;
    }

    /// Cheap (file checks only); the auto-detected path is cached.
    public static string? Locate(string overridePath)
    {
        if (overridePath.Trim().Length > 0) return Locate(overridePath, CliHost.Current, out _);
        lock (cacheLock)
        {
            if (cached is not null && File.Exists(cached)) return cached;
            return cached = Locate("", CliHost.Current, out _);
        }
    }

    /// `Locate` off the UI thread.
    public static Task<string?> ResolveAsync(string overridePath) => Task.Run(() => Locate(overridePath));

    private const string NotInstalled = "Claude Code isn't installed. Install it, then run claude auth login in a terminal.";

    /// Whether the CLI is installed and signed in (5 s timeout per command). Never throws.
    public static Task<ClaudeStatus> StatusAsync(string overridePath) => Task.Run(async () =>
    {
        var path = Locate(overridePath, CliHost.Current, out var problem);
        if (path is null)
            return new ClaudeStatus(Detail: problem is null ? NotInstalled
                : $"Found {problem}, but not the program it starts (or Node.js is missing). Reinstall Claude Code with its native installer.");
        var cwd = DefaultWorkingDirectory();
        var env = ClaudeLaunchConfig.SanitizedEnvironment(ChildProcesses.CurrentEnvironment());
        var version = Task.Run(() => ClaudeProcessRunner.Run(path, ["--version"], env, cwd, TimeSpan.FromSeconds(5)));
        var auth = Task.Run(() => ClaudeProcessRunner.Run(path, ["auth", "status"], env, cwd, TimeSpan.FromSeconds(5)));
        bool apiKey = !string.IsNullOrWhiteSpace(env.GetValueOrDefault("ANTHROPIC_API_KEY"));
        return InterpretStatus(path, await version, await auth, apiKey, HasSavedLogin());
    });

    /// Whether Claude Code has a stored sign-in: its credentials file or an account in .claude.json. `claude auth
    /// status` can say "not logged in" from where it was started even though the CLI works in the user's terminal.
    /// A real auth failure still shows up as an error on the first request.
    internal static bool HasSavedLogin()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d ? d : Path.Combine(home, ".claude");
        if (File.Exists(Path.Combine(configDir, ".credentials.json"))) return true;
        try
        {
            var file = Path.Combine(home, ".claude.json");
            return File.Exists(file) && CliJson.ParseObject(File.ReadAllText(file)) is { } obj
                && ((System.Text.Json.JsonElement?)obj).Obj("oauthAccount") is { } account && account.EnumerateObject().Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static ClaudeStatus InterpretStatus(string path, ClaudeProcessOutput? version, ClaudeProcessOutput? auth,
        bool hasApiKey, bool hasSavedLogin = false)
    {
        var parsed = auth is { TimedOut: false } ? ParseAuthStatus(auth.Stdout, auth.Stderr) : null;
        var status = new ClaudeStatus(path,
            version is { TimedOut: false, Status: 0 } ? ParseVersion(version.Stdout) : null,
            parsed?.LoggedIn ?? false, parsed?.AuthMethod);
        if (!status.LoggedIn && hasApiKey) status = status with { LoggedIn = true, AuthMethod = "api_key" };
        if (!status.LoggedIn && hasSavedLogin)
            return status with { LoggedIn = true, AuthMethod = "claude.ai", Detail = "Using your Claude Code sign-in" };
        return status with
        {
            Detail = status.LoggedIn ? DescribeSignIn(status.AuthMethod, parsed?.ApiProvider)
                : parsed?.LoggedIn == false ? "Claude Code isn't signed in. Run claude in a terminal once and sign in there."
                : auth?.TimedOut == true ? "Couldn't check the sign-in status (claude auth status timed out)."
                : version is not { TimedOut: false, Status: 0 } ? $"Found Claude Code at {path}, but it didn't run. Try reinstalling it."
                : "Couldn't check the sign-in status. Run claude auth login in a terminal if Glide can't reach Claude.",
        };
    }

    /// "2.1.337 (Claude Code)" → "2.1.337". Falls back to the first line.
    internal static string? ParseVersion(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line is null) return null;
        return line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => char.IsAsciiDigit(t[0]))
            ?? (line.Length <= 40 ? line : line[..(char.IsHighSurrogate(line[39]) ? 39 : 40)]);
    }

    internal sealed record AuthInfo(bool? LoggedIn = null, string? AuthMethod = null, string? ApiProvider = null);

    /// `claude auth status` output: JSON (possibly surrounded by noise), else plain text.
    internal static AuthInfo? ParseAuthStatus(string stdout, string stderr)
    {
        int start = stdout.IndexOf('{'), end = stdout.LastIndexOf('}');
        if (start >= 0 && start < end && CliJson.ParseObject(stdout[start..(end + 1)]) is { } root)
        {
            System.Text.Json.JsonElement? obj = root;
            bool? loggedIn = obj.Bool("loggedIn") ?? (obj.Str("loggedIn") is { } s ? s.ToLowerInvariant() is "true" or "yes" or "1" : null);
            return new AuthInfo(loggedIn, obj.Str("authMethod") is { Length: > 0 } m ? m : null, obj.Str("apiProvider"));
        }
        var text = (stdout + "\n" + stderr).ToLowerInvariant();
        if (text.Contains("not logged in") || text.Contains("not signed in") || text.Contains("logged out")) return new AuthInfo(false);
        if (text.Contains("logged in") || text.Contains("signed in")) return new AuthInfo(true);
        return null;
    }

    internal static string DescribeSignIn(string? method, string? provider)
    {
        if (!string.IsNullOrEmpty(provider) && provider.ToLowerInvariant() != "firstparty")
            return "Using " + provider.ToLowerInvariant() switch
            {
                "bedrock" => "Amazon Bedrock", "vertex" => "Google Vertex AI", "foundry" => "Microsoft Foundry", _ => provider,
            };
        var m = (method ?? "").ToLowerInvariant();
        if (m.Contains("claude.ai") || m.Contains("claudeai") || m.Contains("oauth") || m.Contains("subscription")) return "Signed in with claude.ai";
        if (m.Contains("api")) return "Using an Anthropic API key";
        if (m.Contains("console")) return "Signed in with the Anthropic Console";
        return m is "" or "none" ? "Signed in" : $"Signed in ({method})";
    }

    /// %LOCALAPPDATA%\Glide\workspace, created on demand. The CLI runs here so it never picks up a
    /// project's CLAUDE.md or settings.
    public static string DefaultWorkingDirectory()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify), "Glide", "workspace");
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Info("claude", $"Couldn't create the workspace directory: {e.Message}");
            return Path.GetTempPath();
        }
    }

    /// The launch configuration for `settings`, or null when the CLI can't be found.
    public static ClaudeLaunchConfig? MakeLaunchConfig(AgentSettings settings) => MakeLaunchConfig(settings, DefaultWorkingDirectory);

    internal static ClaudeLaunchConfig? MakeLaunchConfig(AgentSettings settings, Func<string> workingDirectory)
    {
        if (Locate(settings.ClaudePath) is not { } path) return null;
        var model = settings.Model.Trim();
        var effort = settings.Effort.Trim();
        return new ClaudeLaunchConfig(path, model.Length == 0 ? "haiku" : model, effort.Length == 0 ? "low" : effort,
            SystemPrompt.Build(settings.CustomInstructions), workingDirectory());
    }
}

/// Starting CLI children: no shell, UTF-8 pipes, and (Windows) a job object so they die with the app.
internal static class ChildProcesses
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static Dictionary<string, string> CurrentEnvironment()
    {
        var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) env[(string)e.Key] = (string?)e.Value ?? "";
        // Pick up PATH entries added since the app started (the CLI needs git and friends).
        if (OperatingSystem.IsWindows()) env["PATH"] = string.Join(';', CliHost.Current.PathDirectories());
        return env;
    }

    /// Throws Win32Exception / InvalidOperationException when the program can't be started.
    public static Process Start(string executable, IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8,
        };
        var host = CliHost.Current;
        if (CliHost.IsShim(executable)) throw new InvalidOperationException($"{executable} is a command script; choose the program it starts");
        if (host.NeedsNode(executable))
        {
            info.FileName = host.FindNode(executable) ?? throw new InvalidOperationException("Node.js wasn't found");
            info.ArgumentList.Add(executable);
        }
        else info.FileName = executable;
        foreach (var a in arguments) info.ArgumentList.Add(a);
        if (workingDirectory is not null) info.WorkingDirectory = workingDirectory;
        if (environment is not null)
        {
            info.Environment.Clear();
            foreach (var (k, v) in environment) info.Environment[k] = v;
        }
        var process = Process.Start(info) ?? throw new InvalidOperationException("no process was started");
        if (OperatingSystem.IsWindows()) KillOnCloseJob.Add(process);
        return process;
    }

    public static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
    }
}

/// One job for all children. Its handle is never closed, so Windows closes it (and kills them) when we exit.
internal static class KillOnCloseJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, ref ExtendedLimits info, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    private static readonly Lazy<nint> Job = new(() =>
    {
        var job = CreateJobObjectW(0, null);
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
        if (job != 0 && !SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()))
            Log.Info("claude", $"Couldn't configure the job object: {Marshal.GetLastPInvokeError()}");
        return job;
    });

    public static void Add(Process process)
    {
        try
        {
            if (Job.Value == 0 || !AssignProcessToJobObject(Job.Value, process.Handle))
                Log.Info("claude", $"Couldn't add a child to the job object: {Marshal.GetLastPInvokeError()}");
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { } // Already exited.
    }
}

/// Output of a finished (or timed-out) command.
internal sealed record ClaudeProcessOutput(int Status, string Stdout, string Stderr = "", bool TimedOut = false);

/// Runs short helper commands (`claude --version`) with a hard timeout.
internal static class ClaudeProcessRunner
{
    /// Blocks for at most about `timeout` + 1.5 s; null if it couldn't be started.
    public static ClaudeProcessOutput? Run(string executable, IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null, TimeSpan? timeout = null)
    {
        Process process;
        try { process = ChildProcesses.Start(executable, arguments, environment, workingDirectory); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            Log.Info("claude", $"Couldn't run {executable}: {e.Message}");
            return null;
        }
        using (process)
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            var stdout = Collect(process.StandardOutput);
            var stderr = Collect(process.StandardError);
            bool timedOut = !process.WaitForExit(timeout ?? TimeSpan.FromSeconds(5));
            if (timedOut)
            {
                ChildProcesses.Kill(process);
                process.WaitForExit(1000);
            }
            // A grandchild could keep the pipes open; don't wait for EOF forever.
            Task.WaitAll([stdout.Done, stderr.Done], 250);
            return new ClaudeProcessOutput(process.HasExited ? process.ExitCode : -1, stdout.Text(), stderr.Text(), timedOut);
        }
    }

    private static (Task Done, Func<string> Text) Collect(StreamReader reader)
    {
        var text = new StringBuilder();
        var done = Task.Run(async () =>
        {
            var buffer = new char[4096];
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buffer)) > 0) lock (text) text.Append(buffer, 0, n);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
        return (done, () => { lock (text) return text.ToString(); });
    }
}
