using Glide.Core;

namespace Glide.Tests;

public sealed class ClaudeCliTests
{
    private const string Home = @"C:\Users\me";
    private const string AppData = @"C:\Users\me\AppData\Roaming";
    private const string Local = @"C:\Users\me\AppData\Local";
    private const string Npm = AppData + @"\npm";
    private const string Package = Npm + @"\node_modules\@anthropic-ai\claude-code\";

    private static CliHost Windows(string[] files, string path = "", string? storedPath = null)
    {
        var set = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = Home, ["APPDATA"] = AppData, ["LOCALAPPDATA"] = Local, ["PATH"] = path,
        };
        return new CliHost(true, k => env.GetValueOrDefault(k), set.Contains) { StoredPaths = () => [storedPath] };
    }

    private static string? Locate(CliHost host, string overridePath = "") => ClaudeCli.Locate(overridePath, host, out _);

    [Test] public void CandidateOrder()
    {
        var all = ClaudeCli.CandidatePaths(Windows([])).ToList();
        Check.Seq([
            Home + @"\.local\bin\claude.exe", Home + @"\.claude\local\claude.exe", Home + @"\.claude\local\claude.cmd",
            Npm + @"\claude.cmd", Local + @"\Programs\claude-code\claude.exe", Local + @"\Programs\claude-code\bin\claude.exe",
            Local + @"\Microsoft\WinGet\Links\claude.exe", Home + @"\scoop\shims\claude.exe", Home + @"\scoop\shims\claude.cmd",
        ], all);
        Check.Equal(all[0], Locate(Windows([all[6], all[0]])));
        Check.Equal(all[6], Locate(Windows([all[6]])));
    }

    [Test] public void PathPrefersExeAndReadsTheStoredPath()
    {
        var host = Windows([@"C:\a\claude.cmd", @"C:\b\claude.exe"], path: @"C:\a;C:\b");
        Check.Equal(@"C:\b\claude.exe", Locate(host));
        Check.Equal(@"D:\new\claude.exe", Locate(Windows([@"D:\new\claude.exe"], path: @"C:\a", storedPath: @"D:\new")));
        Check.Null(Locate(Windows([Local + @"\Microsoft\WindowsApps\claude.exe"], path: Local + @"\Microsoft\WindowsApps")));
    }

    [Test] public void NpmShimResolvesToTheRealProgram()
    {
        var shim = Npm + @"\claude.cmd";
        Check.Equal(Package + @"bin\claude.exe", Locate(Windows([shim, Package + @"bin\claude.exe", Package + "cli.js"])));
        Check.Equal(Package + "cli.js", Locate(Windows([shim, Package + "cli.js", Npm + @"\node.exe"])));
        var onPath = Windows([shim, Package + "cli.js", @"C:\node\node.exe"], path: @"C:\node");
        Check.Equal(Package + "cli.js", Locate(onPath));
        Check.Equal(@"C:\node\node.exe", onPath.FindNode(Package + "cli.js"));
        Check.Null(ClaudeCli.Locate("", Windows([shim, Package + "cli.js"]), out var noNode));
        Check.Equal(shim, noNode);
        Check.Null(ClaudeCli.Locate("", Windows([shim]), out var unresolved));
        Check.Equal(shim, unresolved);
        // A later usable install wins over a broken shim.
        Check.Equal(@"C:\b\claude.exe", Locate(Windows([shim, @"C:\b\claude.exe"], path: @"C:\b")));
    }

    [Test] public void Overrides()
    {
        var host = Windows([@"D:\tools\claude.exe", Home + @"\x\claude.exe", Home + @"\.local\bin\claude.exe", @"D:\tools\notes.txt"]);
        Check.Equal(@"D:\tools\claude.exe", Locate(host, "  \"D:\\tools\\claude.exe\"\n"));
        Check.Equal(Home + @"\x\claude.exe", Locate(host, @"~\x\claude.exe"));
        Check.Equal(Home + @"\.local\bin\claude.exe", Locate(host, @"D:\not\here\claude.exe"));
    }

    [Test] public async Task RealFilesResolveOffTheUiThreadAndMakeALaunchConfig()
    {
        var dir = Directory.CreateTempSubdirectory("glide-cli-");
        try
        {
            var path = Path.Combine(dir.FullName, "claude.exe");
            File.WriteAllText(path, "");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Check.Equal(path, await ClaudeCli.ResolveAsync(path));
            var settings = new AgentSettings { Model = "sonnet", Effort = "medium", CustomInstructions = "Be brief", ClaudePath = path };
            var config = Check.NotNull(ClaudeCli.MakeLaunchConfig(settings, () => "/tmp/ws"));
            Check.Equal(new ClaudeLaunchConfig(path, "sonnet", "medium", SystemPrompt.Build("Be brief"), "/tmp/ws"), config);
            var blank = Check.NotNull(ClaudeCli.MakeLaunchConfig(new AgentSettings { Model = " ", Effort = "", ClaudePath = path }, () => "/w"));
            Check.Equal("haiku", blank.Model);
            Check.Equal("low", blank.Effort);
        }
        finally { dir.Delete(true); }
    }

    private static ClaudeProcessOutput Out(string stdout, int status = 0, bool timedOut = false) => new(status, stdout, "", timedOut);
    private const string LoggedOut = """{"loggedIn": false, "authMethod": "none", "apiProvider": "firstParty"}""";

    [Test] public void Versions()
    {
        Check.Equal("2.1.337", ClaudeCli.ParseVersion("2.1.337 (Claude Code)\r\n"));
        Check.Equal("claude version v2", ClaudeCli.ParseVersion("\nclaude version v2\n"));
        Check.Null(ClaudeCli.ParseVersion("  \n"));
    }

    [Test] public void StatusInterpretation()
    {
        var s = ClaudeCli.InterpretStatus("/c", Out("2.1.337 (Claude Code)"), Out(LoggedOut, 1), false);
        Check.Equal(new ClaudeStatus("/c", "2.1.337", false, "none", "Claude Code isn't signed in. Run claude in a terminal once and sign in there."), s);
        Check.True(s.IsInstalled);
        s = ClaudeCli.InterpretStatus("/c", Out("2.1.337"), Out(LoggedOut, 1), false, hasSavedLogin: true);
        Check.Equal(new ClaudeStatus("/c", "2.1.337", true, "claude.ai", "Using your Claude Code sign-in"), s);
        s = ClaudeCli.InterpretStatus("/c", Out("2.1.337"), Out(LoggedOut), true);
        Check.Equal(new ClaudeStatus("/c", "2.1.337", true, "api_key", "Using an Anthropic API key"), s);
        s = ClaudeCli.InterpretStatus("/c", Out("2.1.337"), Out("Warning: update\n{\"loggedIn\": true, \"authMethod\": \"claude.ai\"}\n"), false);
        Check.Equal("Signed in with claude.ai", s.Detail);
        s = ClaudeCli.InterpretStatus("/c", null, Out("""{"loggedIn": true, "authMethod": "aws", "apiProvider": "bedrock"}"""), false);
        Check.Equal("Using Amazon Bedrock", s.Detail);
    }

    [Test] public void PlainTextTimeoutsAndBrokenBinary()
    {
        Check.Equal(new ClaudeCli.AuthInfo(false), ClaudeCli.ParseAuthStatus("Not logged in. Run claude auth login.", ""));
        Check.Equal(new ClaudeCli.AuthInfo(true), ClaudeCli.ParseAuthStatus("", "Logged in as someone"));
        Check.Null(ClaudeCli.ParseAuthStatus("¯\\_(ツ)_/¯", ""));
        Check.Contains("Couldn't check the sign-in status", ClaudeCli.InterpretStatus("/c", Out("1"), Out("???"), false).Detail);
        Check.Equal("Couldn't check the sign-in status (claude auth status timed out).",
            ClaudeCli.InterpretStatus("/c", Out("1"), Out("", -1, true), false).Detail);
        var broken = ClaudeCli.InterpretStatus("/c", null, null, false);
        Check.Null(broken.Version);
        Check.Equal("Found Claude Code at /c, but it didn't run. Try reinstalling it.", broken.Detail);
    }

    internal static string Python => CliHost.Current.OnPath(OperatingSystem.IsWindows() ? "python" : "python3")
        .First(CliHost.Current.FileExists);

    [Test] public void ProcessRunner()
    {
        var r = Check.NotNull(ClaudeProcessRunner.Run(Python, ["-c", "import sys; sys.stdout.write('out'); sys.stderr.write('err'); sys.exit(4)"]));
        Check.Equal(new ClaudeProcessOutput(4, "out", "err"), r);
        var started = Environment.TickCount64;
        r = Check.NotNull(ClaudeProcessRunner.Run(Python, ["-c", "import time; time.sleep(10)"], timeout: TimeSpan.FromMilliseconds(200)));
        Check.True(r.TimedOut);
        Check.True(Environment.TickCount64 - started < 3000);
        Check.Null(ClaudeProcessRunner.Run(Path.Combine(Path.GetTempPath(), OperatingSystem.IsWindows() ? "glide-missing.exe" : "glide-missing"), []));
    }
}
