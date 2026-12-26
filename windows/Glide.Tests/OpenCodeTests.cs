using System.Text.Json;
using System.Text.Json.Nodes;
using Glide.Core;

namespace Glide.Tests;

public sealed class OpenCodeTests : IDisposable
{
    private const string Sid = "ses_abc";
    private OpenCodeSession? session;
    private DirectoryInfo? support;

    public void Dispose()
    {
        session?.Shutdown();
        try { support?.Delete(true); }
        catch (IOException) { }
    }

    private static string Line(string type, string properties) => $$"""data: {"id":"evt_1","type":"{{type}}","properties":{{properties}}}""";
    private static string Text(IEnumerable<OpenCodeTurnSignal> s) => string.Concat(s.OfType<OpenCodeTurnSignal.Text>().Select(t => t.Value));

    /// The sequence OpenCode 1.18 sent for "Open Calculator" (recorded, trimmed).
    [Test] public void ReplyTextSkipsUserMessageAndReasoning()
    {
        var reader = new OpenCodeTurnReader(Sid);
        string[] lines =
        [
            Line("server.connected", "{}"),
            Line("message.updated", """{"sessionID":"ses_abc","info":{"id":"msg_u","role":"user","sessionID":"ses_abc"}}"""),
            Line("message.part.updated", """{"sessionID":"ses_abc","part":{"id":"prt_u","type":"text","messageID":"msg_u","text":"<user>Open Calculator</user>"}}"""),
            Line("session.status", """{"sessionID":"ses_abc","status":{"type":"busy"}}"""),
            Line("message.updated", """{"sessionID":"ses_abc","info":{"id":"msg_a","role":"assistant","sessionID":"ses_abc"}}"""),
            Line("message.part.updated", """{"sessionID":"ses_abc","part":{"id":"prt_r","type":"reasoning","messageID":"msg_a","text":""}}"""),
            Line("message.part.delta", """{"sessionID":"ses_abc","messageID":"msg_a","partID":"prt_r","field":"text","delta":"The user wants"}"""),
            Line("message.part.updated", """{"sessionID":"ses_abc","part":{"id":"prt_t","type":"text","messageID":"msg_a","text":""}}"""),
            Line("message.part.delta", """{"sessionID":"ses_abc","messageID":"msg_a","partID":"prt_t","field":"text","delta":"open Calculator"}"""),
            Line("message.updated", """{"sessionID":"ses_abc","info":{"id":"msg_a","role":"assistant","finish":"stop","time":{"created":1,"completed":2},"tokens":{"input":185,"output":3,"cache":{"read":0,"write":0}}}}"""),
            Line("session.status", """{"sessionID":"ses_abc","status":{"type":"idle"}}"""),
        ];
        var all = lines.SelectMany(reader.Read).ToList();
        Check.Equal("open Calculator", Text(all));
        Check.True(all.Contains(new OpenCodeTurnSignal.Usage(185, 3, 0, "stop")));
        Check.True(all[^1] is OpenCodeTurnSignal.Idle);
    }

    [Test] public void OtherSessionsAreIgnored()
    {
        var reader = new OpenCodeTurnReader(Sid);
        Check.Equal(0, reader.Read(Line("session.status", """{"sessionID":"ses_other","status":{"type":"idle"}}""")).Count);
        Check.Equal(0, reader.Read(Line("message.part.delta", """{"sessionID":"ses_other","messageID":"m","partID":"p","field":"text","delta":"x"}""")).Count);
        Check.Equal(0, reader.Read(": comment").Count);
        Check.Equal(0, reader.Read("data: not json").Count);
    }

    [Test] public void HeldDeltasAndWholeText()
    {
        var reader = new OpenCodeTurnReader(Sid);
        string Delta(string part, string text) => Line("message.part.delta", $$"""{"sessionID":"ses_abc","messageID":"msg_a","partID":"{{part}}","field":"text","delta":"{{text}}"}""");
        string Part(string id, string type, string text) => Line("message.part.updated", "{\"sessionID\":\"ses_abc\",\"part\":{\"id\":\"" + id + "\",\"type\":\"" + type + "\",\"messageID\":\"msg_a\",\"text\":\"" + text + "\"}}");
        Check.Equal(0, reader.Read(Delta("prt_t", "key ")).Count);
        Check.Equal("key ", Text(reader.Read(Part("prt_t", "text", "key "))));
        reader.Read(Delta("prt_r", "thinking"));
        Check.Equal(0, reader.Read(Part("prt_r", "reasoning", "")).Count);
        Check.Equal("click #3\n", Text(reader.Read(Part("p", "text", "click #3\\n"))));
        Check.Equal("look", Text(reader.Read(Part("p", "text", "click #3\\nlook"))));
    }

    [Test] public void ErrorsAndRetries()
    {
        var reader = new OpenCodeTurnReader(Sid);
        OpenCodeTurnSignal? One(string type, string props) => reader.Read(Line(type, props)).FirstOrDefault();
        Check.Equal<OpenCodeTurnSignal?>(new OpenCodeTurnSignal.Retrying("Rate limited"), One("session.status", """{"sessionID":"ses_abc","status":{"type":"retry","message":"Rate limited"}}"""));
        Check.Equal<OpenCodeTurnSignal?>(new OpenCodeTurnSignal.Failed("boom"), One("session.error", """{"sessionID":"ses_abc","error":{"name":"APIError","data":{"message":" boom "}}}"""));
        Check.Equal<OpenCodeTurnSignal?>(new OpenCodeTurnSignal.Failed("APIError"), One("session.error", """{"sessionID":"ses_abc","error":{"name":"APIError"}}"""));
        Check.Null(One("session.error", """{"sessionID":"ses_abc","error":{"name":"MessageAbortedError","data":{}}}"""));
        Check.Equal<OpenCodeTurnSignal?>(new OpenCodeTurnSignal.Failed("sign in"), One("message.updated", """{"sessionID":"ses_abc","info":{"id":"m","role":"assistant","error":{"name":"ProviderAuthError","data":{"message":"sign in"}}}}"""));
    }

    [Test] public void PermissionRequestsAreReportedForThisSessionOnly()
    {
        var reader = new OpenCodeTurnReader(Sid);
        Check.Equal<OpenCodeTurnSignal>(new OpenCodeTurnSignal.PermissionAsked("per_1", "read"), reader.Read(Line("permission.asked", """{"id":"per_1","sessionID":"ses_abc","permission":"read"}"""))[0]);
        Check.Equal<OpenCodeTurnSignal>(new OpenCodeTurnSignal.PermissionAsked("per_2", "bash"), reader.Read(Line("permission.v2.asked", """{"id":"per_2","sessionID":"ses_abc","action":"bash"}"""))[0]);
        Check.Equal(0, reader.Read(Line("permission.asked", """{"id":"per_3","sessionID":"ses_other","permission":"read"}""")).Count);
        Check.Equal(0, reader.Read(Line("permission.asked", """{"sessionID":"ses_abc","permission":"read"}""")).Count);
        Check.Equal(0, reader.Read(Line("permission.replied", """{"sessionID":"ses_abc","requestID":"per_1"}""")).Count);
    }

    [Test] public void MessagesModelsAndUrls()
    {
        Check.Contains("free usage limit", OpenCodeSession.UserMessage("Free usage exceeded, subscribe to Go"));
        Check.Contains("Try again later", OpenCodeSession.UserMessage("Free usage limit reached. Free models work in OpenCode"));
        Check.Equal("OpenCode: invalid api key", OpenCodeSession.UserMessage("invalid api key"));
        Check.Equal("OpenCode is busy", OpenCodeSession.UserMessage("OpenCode is busy"));
        var placeholder = OpenCodeSession.ToolCallPlaceholder("read");
        Check.True(placeholder.StartsWith('#') && placeholder.EndsWith('\n'));
        Check.Equal(("opencode", "deepseek-v4.1-flash-free"), OpenCodeCli.Split("deepseek-v4.1-flash-free"));
        Check.Equal(("github-copilot", "gpt-5.4-mini"), OpenCodeCli.Split("github-copilot/gpt-5.4-mini"));
        Check.Equal(("opencode", "big-pickle"), OpenCodeCli.Split(" opencode/big-pickle "));
        Check.Seq(["deepseek-v4.1-flash-free", "gpt-5.4", "minimax/DeepSeek-Flash"],
            OpenCodeCli.ParseModelList("opencode/gpt-5.4\r\nopencode/deepseek-v4.1-flash-free\nminimax/DeepSeek-Flash\nnot a model\n"));
        Check.Equal(52811, OpenCodeCli.ListeningUrl("opencode server listening on http://127.0.0.1:52811")?.Port);
        Check.Null(OpenCodeCli.ListeningUrl("opencode server listening on http://10.0.0.5:52811"));
        Check.Null(OpenCodeCli.ListeningUrl("Warning: OPENCODE_SERVER_PASSWORD is not set"));
    }

    [Test] public void WindowsLocations()
    {
        CliHost Host(params string[] files)
        {
            var env = new Dictionary<string, string> { ["USERPROFILE"] = @"C:\u", ["APPDATA"] = @"C:\a", ["ProgramData"] = @"C:\pd", ["PATH"] = @"C:\node" };
            return new CliHost(true, k => env.GetValueOrDefault(k), new HashSet<string>(files, StringComparer.OrdinalIgnoreCase).Contains);
        }
        Check.Equal(@"C:\u\.opencode\bin\opencode.exe", OpenCodeCli.Locate(Host(@"C:\u\.opencode\bin\opencode.exe", @"C:\pd\chocolatey\bin\opencode.exe")));
        Check.Equal(@"C:\pd\chocolatey\bin\opencode.exe", OpenCodeCli.Locate(Host(@"C:\pd\chocolatey\bin\opencode.exe")));
        const string shim = @"C:\a\npm\opencode.cmd", bin = @"C:\a\npm\node_modules\opencode-ai\bin\";
        Check.Equal(bin + "opencode.exe", OpenCodeCli.Locate(Host(shim, bin + "opencode.exe")));
        Check.Equal(bin + "opencode", OpenCodeCli.Locate(Host(shim, bin + "opencode", @"C:\node\node.exe")));
        Check.Null(OpenCodeCli.Locate(Host(shim)));
    }

    [Test] public void ServerEnvironmentKeepsUserSetupOut()
    {
        var env = OpenCodeCli.ServerEnvironment(new Dictionary<string, string>
        {
            ["HOME"] = "/home/x", ["PATH"] = "/usr/bin", ["OPENCODE_CONFIG"] = "/oc.json", ["OPENCODE_SERVER_PASSWORD"] = "old",
        }, "/tmp/ff/config", "pw", "{}", windows: false);
        Check.Equal("/tmp/ff/config", env["XDG_CONFIG_HOME"]);
        Check.Equal("pw", env["OPENCODE_SERVER_PASSWORD"]);
        Check.False(env.ContainsKey("OPENCODE_CONFIG"));
        Check.Equal("1", env["OPENCODE_DISABLE_EXTERNAL_SKILLS"]);
        Check.Equal("1", env["OPENCODE_DISABLE_PROJECT_CONFIG"]);
    }

    private static JsonNode Agent(string json) => JsonNode.Parse(json)!["agent"]!["glide"]!;

    [Test] public void AgentConfigOnlyOffersReadAndItMustAsk()
    {
        var json = OpenCodeCli.ConfigContent("PROMPT", _ => null);
        Check.Equal("PROMPT", Agent(json)["prompt"]!.GetValue<string>());
        Check.Null(Agent(json)["tools"]);
        // OpenCode applies the last matching rule: "*" must come first.
        Check.Contains("""{"*":"deny","read":"ask"}""", json);
        Check.NotContains("allow", json);
        Check.Equal("disabled", JsonNode.Parse(json)!["share"]!.GetValue<string>());
        var prompt = OpenCodeCli.AgentPrompt("S", "U", "R");
        Check.True(prompt.StartsWith('S') && prompt.Contains('U') && prompt.EndsWith('R'));
        Check.Contains("never read files or call a tool", prompt);
        Check.Contains("never read files", OpenCodeCli.AgentPrompt("S", "", ""));
    }

    [Test] public void DebugPermissionOverrideChangesOnlyPermissionsAndNeverAllows()
    {
#if DEBUG
        var json = OpenCodeCli.ConfigContent("P", k => k == "GLIDE_OPENCODE_PERMISSIONS" ? """{"*":"deny","bash":"allow","glob":"ask"}""" : null);
        Check.NotContains("allow", json);
        Check.Contains("""{"*":"deny","glob":"ask"}""", json);
        Check.Equal("P", Agent(json)["prompt"]!.GetValue<string>());
#endif
    }

    private readonly List<ModelEvent> events = [];
    private IEnumerable<TurnResult> Results => events.OfType<ModelEvent.Result>().Select(r => r.Turn);

    private OpenCodeSession Make()
    {
        support = Directory.CreateTempSubdirectory("glide-oc-");
        var config = ModelPreset.OpenCode.MakeConfig(systemPrompt: "S");
        session = new OpenCodeSession(() => config, Fake, support.FullName) { EventHandler = events.Add };
        return session;
    }

    private static Task<(string, string[])?> Fake() => Task.FromResult<(string, string[])?>(
        (ClaudeCliTests.Python, [Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake-opencode.py")]));

    [Test] public async Task TurnsRunInOrderAgainstAServer()
    {
        var s = Make();
        s.Send("first", [1, 2, 3]);
        s.Send("TOOL second", null);
        await Check.Eventually(() => Results.Count() == 2);
        Check.True(Results.All(r => !r.IsError && r.Text == "done\n" && r.TerminalReason == "completed"));
        Check.Equal(7, Results.First().InputTokens);
        Check.True(events[0] is ModelEvent.Initialized);
        Check.Equal(2, events.OfType<ModelEvent.TextDelta>().Count());
    }

    [Test] public async Task InterruptCrashAndRelaunch()
    {
        var s = Make();
        s.Send("HANG", null);
        await Check.Eventually(() => events.Count > 0);
        s.Interrupt();
        await Check.Eventually(() => Results.Count() == 1);
        Check.Equal("interrupted", Results.First().Subtype);
        s.Send("DIE", null);
        await Check.Eventually(() => Results.Count() == 2);
        Check.True(Results.Last().IsError);
        s.Send("again", null);
        await Check.Eventually(() => Results.Count() == 3);
        Check.False(Results.Last().IsError);
    }

    [Test] public async Task MissingOpenCodeFailsTheTurnAndConnectionTestWorks()
    {
        var config = ModelPreset.OpenCode.MakeConfig();
        session = new OpenCodeSession(() => config, () => Task.FromResult<(string, string[])?>(null), Path.GetTempPath()) { EventHandler = events.Add };
        session.Send("x", null);
        await Check.Eventually(() => Results.Count() == 1);
        Check.Contains("OpenCode isn't installed", Results.First().Text);
        support = Directory.CreateTempSubdirectory("glide-oc-");
        var test = await OpenCodeSession.TestConnection(config, Fake, support.FullName);
        Check.True(test.Ok, test.Message);
    }
}
