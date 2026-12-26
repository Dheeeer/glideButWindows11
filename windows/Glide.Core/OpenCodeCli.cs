using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glide.Core;

public enum OpenCodeErrorKind { NotInstalled, LaunchFailed, Failed }

/// `Message` is shown to the user as is.
public sealed class OpenCodeException(OpenCodeErrorKind kind, string message) : Exception(message)
{
    public OpenCodeErrorKind Kind { get; } = kind;
    public static OpenCodeException NotInstalled() => new(OpenCodeErrorKind.NotInstalled,
        "OpenCode isn't installed. Install it from opencode.ai (npm install -g opencode-ai), then try again.");
    public static OpenCodeException LaunchFailed(string detail) => new(OpenCodeErrorKind.LaunchFailed,
        $"OpenCode didn't start{(detail.Length == 0 ? "" : ": " + detail)}. Run `opencode serve` in a terminal to see why.");
    public static OpenCodeException Failed(string message) => new(OpenCodeErrorKind.Failed, message);
}

/// Finds the OpenCode CLI (opencode.ai) and builds what `opencode serve` needs the way Glide runs it:
/// bound to 127.0.0.1 with a random password; its own empty config folder with external skills, plugins and
/// project config off, so none of the user's OpenCode setup slows the first step down or ends up in the
/// prompt (sign-ins are kept); and a "glide" agent with every tool denied except `read`, which must ask.
public static class OpenCodeCli
{
    /// The agent Glide defines in the server's config and names in every message.
    public const string AgentName = "glide";
    /// The OpenCode provider of a model id without a provider.
    public const string DefaultProvider = "opencode";

    private static IReadOnlyList<string[]> ShimTargets
    {
        get
        {
            string[] archs = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? ["arm64", "x64", "x64-baseline"] : ["x64", "x64-baseline"];
            var targets = new List<string[]> { new[] { "node_modules", "opencode-ai", "bin", "opencode.exe" } };
            foreach (var arch in archs)
            {
                targets.Add(["node_modules", "opencode-ai", "node_modules", "opencode-windows-" + arch, "bin", "opencode.exe"]);
                targets.Add(["node_modules", "opencode-windows-" + arch, "bin", "opencode.exe"]);
            }
            targets.Add(["node_modules", "opencode-ai", "bin", "opencode"]); // A node script.
            return targets;
        }
    }

    /// Well-known install locations, most common first (install script, npm, scoop, Chocolatey, WinGet, bun).
    internal static IEnumerable<string> CandidatePaths(CliHost host)
    {
        var home = host.Home;
        if (!host.Windows)
        {
            if (home is not null) { yield return host.Join(home, ".opencode", "bin", "opencode"); yield return host.Join(home, ".local", "bin", "opencode"); }
            yield return "/usr/local/bin/opencode";
            yield break;
        }
        if (home is not null) yield return host.Join(home, ".opencode", "bin", "opencode.exe");
        if (host.Variable("APPDATA") is { } appData) yield return host.Join(appData, "npm", "opencode.cmd");
        if (home is not null)
        {
            yield return host.Join(home, "scoop", "shims", "opencode.exe");
            yield return host.Join(home, "scoop", "shims", "opencode.cmd");
        }
        var choco = host.Variable("ChocolateyInstall") ?? (host.Variable("ProgramData") is { } data ? host.Join(data, "chocolatey") : null);
        if (choco is not null) yield return host.Join(choco, "bin", "opencode.exe");
        if (host.Variable("LOCALAPPDATA") is { } local) yield return host.Join(local, "Microsoft", "WinGet", "Links", "opencode.exe");
        if (home is not null)
        {
            yield return host.Join(home, ".local", "bin", "opencode.exe");
            yield return host.Join(home, ".bun", "bin", "opencode.exe");
        }
    }

    internal static string? Locate(CliHost host) =>
        host.FirstTarget(CandidatePaths(host).Concat(host.OnPath("opencode")), ShimTargets, out _);

    public static string? Locate() => Locate(CliHost.Current);

    /// `Locate` off the UI thread.
    public static Task<string?> ResolveAsync() => Task.Run(Locate);

    /// "github-copilot/gpt-5.4-mini" → ("github-copilot", "gpt-5.4-mini"); no slash → the "opencode" provider.
    public static (string ProviderId, string ModelId) Split(string model)
    {
        var trimmed = model.Trim();
        int slash = trimmed.IndexOf('/');
        return slash < 0 ? (DefaultProvider, trimmed) : (trimmed[..slash], trimmed[(slash + 1)..]);
    }

    /// Where Glide keeps OpenCode's working folder, config folder and server pid.
    public static string SupportDirectory() => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Glide", "OpenCode");

    /// Glide's system prompt plus the example exchange (OpenCode keeps the conversation itself, so the
    /// example can't be sent as earlier messages).
    public static string AgentPrompt(string systemPrompt, string exampleUser, string exampleReply)
    {
        const string noTools = "\n\nYou have no tools here, and any working directory or environment details you are shown are "
            + "not part of the task: never read files or call a tool. Write every command as a plain line of text.";
        if (exampleUser.Length == 0 || exampleReply.Length == 0) return systemPrompt + noTools;
        return systemPrompt + noTools + $"\n\n# Example\nThis message:\n{exampleUser}\n\nis answered with exactly:\n{exampleReply}";
    }

    /// `OPENCODE_CONFIG_CONTENT`. Permissions: everything denied except `read`, which must ask, and Glide
    /// rejects every request, so no tool runs. Why not deny everything: OpenCode's free models answer a
    /// request that offers no tools with "Free usage exceeded". "*" must be written before "read" so the
    /// later, more specific rule wins.
    public static string ConfigContent(string agentPrompt, Func<string, string?>? environment = null)
    {
        var agent = new JsonObject
        {
            ["description"] = "Glide: controls the PC with line commands",
            ["mode"] = "primary",
            ["permission"] = new JsonObject { ["*"] = "deny", ["read"] = "ask" },
            ["prompt"] = agentPrompt,
        };
        var config = new JsonObject
        {
            ["$schema"] = "https://opencode.ai/config.json",
            ["agent"] = new JsonObject { [AgentName] = agent },
            ["autoupdate"] = false,
            ["share"] = "disabled",
        };
#if DEBUG
        environment ??= Environment.GetEnvironmentVariable;
        // Debug builds only: other permissions, to compare which tool the free models accept. Only "ask" and
        // "deny" are taken: an "allow" rule would run its tool without asking.
        if (environment("GLIDE_OPENCODE_PERMISSIONS") is { } raw && CliJson.ParseObject(raw) is { } parsed
            && parsed.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.String))
        {
            var permissions = new JsonObject();
            foreach (var p in parsed.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                if (p.Value.GetString() is "ask" or "deny") permissions[p.Name] = p.Value.GetString();
            if (permissions.Count > 0) agent["permission"] = permissions;
        }
        // Debug builds only: extra top-level config (e.g. a provider key for tests), never the agent.
        if (environment("GLIDE_OPENCODE_EXTRA_CONFIG") is { } extra && CliJson.ParseObject(extra) is { } more)
            foreach (var p in more.EnumerateObject())
                if (p.Name != "agent") config[p.Name] = JsonNode.Parse(p.Value.GetRawText());
#endif
        return config.ToJsonString(CliJson.Relaxed);
    }

    /// The user's environment (minus parent-session and OPENCODE_* variables), its own config folder, the
    /// switches that keep the user's OpenCode setup out, the password and the config.
    public static Dictionary<string, string> ServerEnvironment(IReadOnlyDictionary<string, string> baseEnv, string configHome,
        string password, string configContent, bool? windows = null)
    {
        var env = ClaudeLaunchConfig.SanitizedEnvironment(baseEnv, windows);
        foreach (var key in env.Keys.ToList())
            if (key.StartsWith("OPENCODE_", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("OPENCODE_GIT_BASH_PATH", StringComparison.OrdinalIgnoreCase)) env.Remove(key);
        env["XDG_CONFIG_HOME"] = configHome;
        env["OPENCODE_CONFIG_CONTENT"] = configContent;
        env["OPENCODE_SERVER_PASSWORD"] = password;
        foreach (var flag in new[] { "CLAUDE_CODE", "EXTERNAL_SKILLS", "DEFAULT_PLUGINS", "PROJECT_CONFIG", "LSP_DOWNLOAD", "AUTOUPDATE", "SHARE" })
            env["OPENCODE_DISABLE_" + flag] = "1";
        return env;
    }

    /// "opencode server listening on http://127.0.0.1:52811" → that URL (loopback only).
    public static Uri? ListeningUrl(string line)
    {
        int at = line.IndexOf("http://", StringComparison.Ordinal);
        if (at < 0) return null;
        var candidate = line[at..].Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return Uri.TryCreate(candidate, UriKind.Absolute, out var url) && url.Host is "127.0.0.1" or "localhost" && !url.IsDefaultPort
            ? url : null;
    }

    internal static string RandomPassword() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    /// The models OpenCode offers (`opencode models`), as Glide model names.
    public static async Task<IReadOnlyList<string>> ListModelsAsync()
    {
        var executable = await ResolveAsync() ?? throw OpenCodeException.NotInstalled();
        var configHome = Path.Combine(SupportDirectory(), "config");
        try { Directory.CreateDirectory(configHome); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var env = ServerEnvironment(ChildProcesses.CurrentEnvironment(), configHome, RandomPassword(), ConfigContent(""));
        var output = await Task.Run(() => ClaudeProcessRunner.Run(executable, ["models"], env,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), TimeSpan.FromSeconds(30)));
        if (output is not { TimedOut: false, Status: 0 })
            throw OpenCodeException.Failed("Couldn't list OpenCode's models. Run `opencode models` in a terminal to check OpenCode.");
        return ParseModelList(output.Stdout);
    }

    /// OpenCode's own models without their provider, free ones first, then others as "provider/model".
    internal static IReadOnlyList<string> ParseModelList(string text)
    {
        var ids = text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains('/') && !l.Contains(' ')).ToList();
        const string prefix = DefaultProvider + "/";
        var own = ids.Where(i => i.StartsWith(prefix, StringComparison.Ordinal)).Select(i => i[prefix.Length..]).ToList();
        return [.. own.Where(IsFree), .. own.Where(i => !IsFree(i)), .. ids.Where(i => !i.StartsWith(prefix, StringComparison.Ordinal))];
        static bool IsFree(string id) => id.EndsWith("-free", StringComparison.Ordinal);
    }
}

/// One `opencode serve` process. `LaunchAsync` returns once the server listens; the pid is written to a file
/// so a server left behind by a crash is stopped at the next launch.
internal sealed class OpenCodeServerProcess
{
    public Uri Url { get; }
    public string Password { get; }
    public string AgentPrompt { get; }
    private readonly Process process;
    private readonly string pidFile;

    private OpenCodeServerProcess(Uri url, string password, string agentPrompt, Process process, string pidFile) =>
        (Url, Password, AgentPrompt, this.process, this.pidFile) = (url, password, agentPrompt, process, pidFile);

    public bool IsRunning => !process.HasExited;
    public string Authorization => Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + Password));

    /// `onExit` (stderr tail) is called only for a server that had started listening.
    public static async Task<OpenCodeServerProcess> LaunchAsync(string executable, IReadOnlyList<string> leadingArguments,
        string supportDirectory, string agentPrompt, Action<string> onExit, CancellationToken ct)
    {
        var workDir = Path.Combine(supportDirectory, "workdir");
        var configHome = Path.Combine(supportDirectory, "config");
        var pidFile = Path.Combine(supportDirectory, "server.pid");
        var password = OpenCodeCli.RandomPassword();
        Process process;
        try
        {
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(configHome);
            StopLeftover(pidFile);
            process = ChildProcesses.Start(executable,
                [.. leadingArguments, "serve", "--hostname", "127.0.0.1", "--port", "0", "--pure"],
                OpenCodeCli.ServerEnvironment(ChildProcesses.CurrentEnvironment(), configHome, password, OpenCodeCli.ConfigContent(agentPrompt)),
                workDir);
            process.StandardInput.Close();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw OpenCodeException.LaunchFailed(e.Message);
        }

        var tail = new StringBuilder();
        var found = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                    if (OpenCodeCli.ListeningUrl(line) is { } url) found.TrySetResult(url);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
        var stderr = Task.Run(async () =>
        {
            var buffer = new char[4096];
            try
            {
                int n;
                while ((n = await process.StandardError.ReadAsync(buffer)) > 0)
                    lock (tail)
                    {
                        tail.Append(buffer, 0, n);
                        if (tail.Length > 2000) tail.Remove(0, tail.Length - 2000);
                    }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
        var exit = Task.Run(async () =>
        {
            await process.WaitForExitAsync();
            await Task.WhenAny(stderr, Task.Delay(500));
            string detail;
            lock (tail) detail = tail.ToString();
            return detail;
        });
        try
        {
            File.WriteAllText(pidFile, string.Create(CultureInfo.InvariantCulture, $"{process.Id} {process.StartTime.ToUniversalTime().Ticks}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception) { }

        try
        {
            var first = await Task.WhenAny(found.Task, exit).WaitAsync(TimeSpan.FromSeconds(20), ct);
            if (first != found.Task) throw OpenCodeException.LaunchFailed(LastLine(await exit));
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException or OpenCodeException)
        {
            ChildProcesses.Kill(process);
            if (e is TimeoutException) throw OpenCodeException.LaunchFailed("it didn't report a port within 20 seconds");
            throw;
        }
        var server = new OpenCodeServerProcess(await found.Task, password, agentPrompt, process, pidFile);
        _ = exit.ContinueWith(t => onExit(t.Result), TaskScheduler.Default);
        return server;
    }

    public void Stop()
    {
        if (process.HasExited) return;
        ChildProcesses.Kill(process);
        DeleteQuietly(pidFile);
    }

    /// Stops a server a previous run left behind. The start time proves the pid wasn't reused.
    private static void StopLeftover(string pidFile)
    {
        if (!File.Exists(pidFile)) return;
        var parts = File.ReadAllText(pidFile).Split(' ');
        DeleteQuietly(pidFile);
        if (parts.Length != 2 || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out int pid) || pid <= 1
            || !long.TryParse(parts[1], CultureInfo.InvariantCulture, out long ticks)) return;
        try
        {
            using var old = Process.GetProcessById(pid);
            if (Math.Abs(old.StartTime.ToUniversalTime().Ticks - ticks) < TimeSpan.TicksPerSecond) ChildProcesses.Kill(old);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
    }

    private static void DeleteQuietly(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static string LastLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        return line.Length <= 200 ? line : line[..(char.IsHighSurrogate(line[199]) ? 199 : 200)];
    }
}
