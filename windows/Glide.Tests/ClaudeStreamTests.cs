using System.Text;
using System.Text.Json;
using Glide.Core;

namespace Glide.Tests;

public sealed class ClaudeStreamTests
{
    private static ModelEvent? D(string line) => ClaudeStreamDecoder.Decode(line);
    private static TurnResult R(string line) => Check.NotNull(D(line) as ModelEvent.Result).Turn;

    [Test] public void RealSamples()
    {
        Check.Equal<ModelEvent?>(new ModelEvent.Initialized("6ed7f3c0", "claude-haiku-5-5"),
            D("""{"type":"system","subtype":"init","cwd":"/tmp","session_id":"6ed7f3c0","tools":[],"model":"claude-haiku-5-5"}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.TextDelta("click #3\n"),
            D("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"click #3\n"}}}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.Assistant("Not logged in · Please run /login", true),
            D("""{"type":"assistant","message":{"model":"<synthetic>","content":[{"type":"text","text":"Not logged in · Please run /login"}]}}"""));
        var r = R("""{"type":"result","subtype":"success","is_error":true,"duration_ms":161,"duration_api_ms":0,"result":"Not logged in · Please run /login","total_cost_usd":0,"usage":{"input_tokens":0,"output_tokens":0,"cache_read_input_tokens":0},"terminal_reason":"api_error"}""");
        Check.Equal(new TurnResult
        {
            IsError = true, Subtype = "success", Text = "Not logged in · Please run /login", DurationMs = 161, ApiDurationMs = 0,
            CostUsd = 0, InputTokens = 0, OutputTokens = 0, CacheReadTokens = 0, TerminalReason = "api_error",
        }, r);
        Check.True(r.LooksLikeAuthError);
    }

    [Test] public void StreamControlAndJunk()
    {
        Check.True(D("""{"type":"stream_event","event":{"type":"message_start","message":{}}}""") is ModelEvent.MessageStart);
        Check.True(D("""{"type":"stream_event","event":{"type":"message_stop"}}""") is ModelEvent.MessageStop);
        Check.Equal<ModelEvent?>(new ModelEvent.BlockStart("thinking"), D("""{"type":"stream_event","event":{"type":"content_block_start","content_block":{"type":"thinking"}}}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.Other("stream_event/content_block_delta"), D("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"hm"}}}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.Other("stream_event/message_delta"), D("""{"type":"stream_event","event":{"type":"message_delta"}}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.Assistant("click #1\ndone", false),
            D("""{"type":"assistant","message":{"model":"m","content":[{"type":"thinking","thinking":"x"},{"type":"text","text":"click #1\n"},{"type":"text","text":"done"}]}}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.ControlResponse("r1", true, null), D("""{"type":"control_response","response":{"subtype":"success","request_id":"r1"}}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.ControlResponse("r2", false, "nope"), D("""{"type":"control_response","response":{"subtype":"error","request_id":"r2","error":"nope"}}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.ControlRequest("q1", "can_use_tool"), D("""{"type":"control_request","request_id":"q1","request":{"subtype":"can_use_tool"}}"""));
        foreach (var junk in new[] { "", "   \n", "Warning: something", "[1,2,3]", """{"no_type":1}""" }) Check.Null(D(junk));
        Check.Equal<ModelEvent?>(new ModelEvent.Other("rate_limit_event"), D("""{"type":"rate_limit_event"}"""));
        Check.Equal<ModelEvent?>(new ModelEvent.Other("system/status"), D("""{"type":"system","subtype":"status"}"""));
    }

    [Test] public void SuccessResultAndErrorsArray()
    {
        var r = R("""{"type":"result","subtype":"success","is_error":false,"duration_ms":1200.0,"result":"done","total_cost_usd":0.0021,"usage":{"input_tokens":12,"output_tokens":3,"cache_read_input_tokens":900}}""");
        Check.False(r.IsError);
        Check.Equal(1200, r.DurationMs);
        Check.Equal(0.0021, r.CostUsd);
        Check.Null(r.CacheCreationTokens);
        Check.Equal(915, r.ConversationTokens);
        Check.False(r.LooksLikeAuthError);
        var c = R("""{"type":"result","subtype":"success","usage":{"input_tokens":5,"output_tokens":10,"cache_read_input_tokens":100,"cache_creation_input_tokens":2000}}""");
        Check.Equal(2115, c.ConversationTokens);
        var i = R("""{"type":"result","subtype":"error_during_execution","errors":["aborted","by user"],"terminal_reason":"interrupted"}""");
        Check.True(i.IsError);
        Check.Equal("aborted; by user", i.Text);
        Check.Equal("interrupted", i.TerminalReason);
    }

    private static JsonElement Json(string line)
    {
        Check.True(line.EndsWith('\n'));
        Check.Equal(1, line.Count(c => c == '\n'));
        return JsonDocument.Parse(line).RootElement;
    }

    [Test] public void Encoder()
    {
        var o = Json(ClaudeStreamEncoder.UserMessage("line one\nline \"two\""));
        Check.Equal("user", o.GetProperty("type").GetString());
        Check.Equal(JsonValueKind.Null, o.GetProperty("parent_tool_use_id").ValueKind);
        Check.False(o.TryGetProperty("priority", out _));
        var content = o.GetProperty("message").GetProperty("content");
        Check.Equal(1, content.GetArrayLength());
        Check.Equal("line one\nline \"two\"", content[0].GetProperty("text").GetString());

        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0];
        o = Json(ClaudeStreamEncoder.UserMessage("look", jpeg, MessagePriority.Now));
        Check.Equal("now", o.GetProperty("priority").GetString());
        content = o.GetProperty("message").GetProperty("content");
        Check.Equal("image", content[0].GetProperty("type").GetString());
        Check.Equal("text", content[1].GetProperty("type").GetString());
        var source = content[0].GetProperty("source");
        Check.Equal("image/jpeg", source.GetProperty("media_type").GetString());
        Check.Equal(Convert.ToBase64String(jpeg), source.GetProperty("data").GetString());

        o = Json(ClaudeStreamEncoder.Interrupt("abc"));
        Check.Equal("interrupt", o.GetProperty("request").GetProperty("subtype").GetString());
        Check.Equal("abc", o.GetProperty("request_id").GetString());
        Check.Equal<ModelEvent?>(new ModelEvent.ControlResponse("q9", false, "x"), D(ClaudeStreamEncoder.ControlError("q9", "x")));
    }

    [Test] public void LaunchArguments()
    {
        var config = new ClaudeLaunchConfig("/x/claude", "haiku", "low", "PROMPT", "/tmp") { ExtraArguments = ["--debug"] };
        var args = config.Arguments();
        string After(string flag) => args[args.IndexOf(flag) + 1];
        Check.Equal("-p", args[0]);
        Check.Equal("stream-json", After("--input-format"));
        Check.Equal("stream-json", After("--output-format"));
        Check.True(args.Contains("--verbose") && args.Contains("--include-partial-messages") && args.Contains("--no-session-persistence"));
        Check.Equal("haiku", After("--model"));
        Check.Equal("low", After("--effort"));
        Check.Equal("", After("--tools"));
        Check.Equal("PROMPT", After("--system-prompt"));
        Check.Equal("--debug", args[^1]);
        Check.True(config.Equals(config with { ExtraArguments = ["--debug"] }));
        Check.False(config.Equals(config with { Model = "opus" }));
    }

    [Test] public void LongSystemPromptGoesToAFile()
    {
        var args = new ClaudeLaunchConfig("c", "m", "low", "short", "/").Arguments();
        Check.Null(ClaudeChildProcess.FitCommandLine(args, "claude"));
        var prompt = new string('x', 30_000);
        args = new ClaudeLaunchConfig("c", "m", "low", prompt, "/").Arguments();
        var file = Check.NotNull(ClaudeChildProcess.FitCommandLine(args, "claude"));
        Check.Equal(file, args[args.IndexOf("--system-prompt-file") + 1]);
        Check.False(args.Contains("--system-prompt"));
        Check.Equal(prompt, File.ReadAllText(file));
        File.Delete(file);
    }

    [Test] public void SanitizedEnvironment()
    {
        var env = ClaudeLaunchConfig.SanitizedEnvironment(new Dictionary<string, string>
        {
            ["HOME"] = "/home/me", ["PATH"] = "/usr/bin:/bin", ["CLAUDECODE"] = "1", ["CLAUDE_CODE_ENTRYPOINT"] = "cli",
            ["CLAUDE_AGENT_SDK_VERSION"] = "1", ["CLAUDE_EFFORT"] = "max", ["ANTHROPIC_API_KEY"] = "k", ["CLAUDE_CODE_SESSION_ID"] = "s",
        }, windows: false);
        foreach (var gone in new[] { "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_AGENT_SDK_VERSION", "CLAUDE_EFFORT", "CLAUDE_CODE_SESSION_ID" })
            Check.False(env.ContainsKey(gone), gone);
        Check.Equal("k", env["ANTHROPIC_API_KEY"]);
        Check.Equal("/home/me/.local/bin:/home/me/.claude/local:/usr/local/bin:/usr/bin:/bin", env["PATH"]);

        string[] kept = ["CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_SKIP_BEDROCK_AUTH", "CLAUDE_CODE_OAUTH_TOKEN",
            "CLAUDE_CODE_CLIENT_CERT", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "CLAUDE_CODE_GIT_BASH_PATH", "AWS_REGION"];
        var input = kept.ToDictionary(k => k, _ => "1");
        input["USERPROFILE"] = @"C:\Users\me";
        input["APPDATA"] = @"C:\Users\me\AppData\Roaming";
        input["Path"] = @"C:\Windows;c:\users\me\.local\bin";
        var win = ClaudeLaunchConfig.SanitizedEnvironment(input, windows: true);
        foreach (var key in kept) Check.True(win.ContainsKey(key), key);
        Check.Equal(@"C:\Users\me\.claude\local;C:\Users\me\AppData\Roaming\npm;C:\Windows;c:\users\me\.local\bin", win["PATH"]);
    }

    private static List<string> Feed(ClaudeLineSplitter s, string text) => s.Append(Encoding.UTF8.GetBytes(text));

    [Test] public void LineSplitter()
    {
        var s = new ClaudeLineSplitter();
        Check.Seq(["{\"a\":1}"], Feed(s, "{\"a\":1}\n{\"b\""));
        Check.Seq(["{\"b\":2}"], Feed(s, ":2}\r\n\n"));
        Check.Seq([], Feed(s, "tail"));
        Check.Equal("tail", s.Finish());
        Check.Null(s.Finish());

        var lines = new List<string>();
        foreach (var b in Encoding.UTF8.GetBytes("héllo · wörld\n")) lines.AddRange(s.Append([b]));
        Check.Seq(["héllo · wörld"], lines);

        var big = new string('x', 3 * 1024 * 1024);
        var data = Encoding.UTF8.GetBytes(big + "\nnext\n");
        lines = [];
        for (int i = 0; i < data.Length; i += 4096) lines.AddRange(s.Append(data.AsSpan(i, Math.Min(4096, data.Length - i))));
        Check.Equal(2, lines.Count);
        Check.Equal(big.Length, lines[0].Length);
        Check.Equal("next", lines[1]);
    }
}
