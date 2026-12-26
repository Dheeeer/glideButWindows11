using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Glide.Core;

namespace Glide.Tests;

/// A latch a stubbed response can wait on mid-stream.
internal sealed class Gate
{
    private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Open() => open.TrySetResult();
    public Task Wait(CancellationToken ct) => open.Task.WaitAsync(ct);
}

internal sealed class Stub
{
    public int Status = 200;
    public Dictionary<string, string> Headers = new() { ["Content-Type"] = "text/event-stream; charset=utf-8" };
    /// byte[] = data, Gate = wait, TimeSpan = pause, Exception = fail mid-stream.
    public List<object> Steps = [];
    public Func<Exception>? ConnectError;

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
    private static List<object> Chunks(string body, int size) =>
        size <= 0 ? [B(body)] : B(body).Chunk(size).Cast<object>().ToList();
    public static Stub Sse(string body, int chunk = 0) => new() { Steps = Chunks(body, chunk) };
    public static Stub Sse(string first, Gate gate, string rest) => new() { Steps = [B(first), gate, B(rest)] };
    public static Stub Ndjson(string body, int chunk = 0) =>
        new() { Headers = new() { ["Content-Type"] = "application/x-ndjson" }, Steps = Chunks(body, chunk) };
    public static Stub Json(int status, string body) =>
        new() { Status = status, Headers = new() { ["Content-Type"] = "application/json" }, Steps = [B(body)] };
    public static Stub Redirect(int status, string to) => new() { Status = status, Headers = new() { ["Location"] = to } };
    public static Stub Refused() => new() { ConnectError = () => new HttpRequestException(HttpRequestError.ConnectionError) };
    public static Stub TimedOut() => new() { ConnectError = () => new TaskCanceledException() };
    public static Stub Dropped() => new() { ConnectError = () => new HttpRequestException(HttpRequestError.ResponseEnded) };
    public static Stub Lost(string first) => new() { Steps = [B(first), TimeSpan.FromMilliseconds(60), new IOException("reset")] };
}

internal sealed record Recorded(string Method, Uri Url, Dictionary<string, string> Headers, string Body)
{
    public JsonNode Json => JsonNode.Parse(Body)!;
    public JsonArray Messages => Json["messages"]!.AsArray();
    public string? Header(string name) => Headers.GetValueOrDefault(name);
}

/// Chat requests get the queued responses in order; HEAD, /api/generate and /api/tags have defaults; other
/// GETs answer what `Gets` holds for their path.
internal sealed class StubServer : HttpMessageHandler
{
    private readonly List<Recorded> recorded = [];
    private readonly Queue<Stub> chat = new();
    public readonly Dictionary<string, Stub> Gets = [];
    public string Tags = """{"models":[]}""";
    public Stub? Everything;

    public void Enqueue(params Stub[] responses) { lock (recorded) foreach (var r in responses) chat.Enqueue(r); }
    public List<Recorded> Requests { get { lock (recorded) return [.. recorded]; } }
    private static bool IsChat(string path) =>
        path.EndsWith("/v1/messages") || path.EndsWith("/api/chat") || path.EndsWith("/chat/completions");
    public List<Recorded> Chats => Requests.Where(r => r.Method == "POST" && IsChat(r.Url.AbsolutePath)).ToList();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in request.Headers.NonValidated) headers[k] = v.ToString();
        if (request.Content is { } content)
            foreach (var (k, v) in content.Headers.NonValidated) headers[k] = v.ToString();
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var record = new Recorded(request.Method.Method, request.RequestUri!, headers, body);
        Stub stub;
        lock (recorded)
        {
            recorded.Add(record);
            stub = Route(record);
        }
        if (stub.ConnectError is { } error) throw error();
        var response = new HttpResponseMessage((HttpStatusCode)stub.Status) { Content = new StreamContent(new StepStream(stub.Steps)) };
        foreach (var (k, v) in stub.Headers)
            if (!response.Headers.TryAddWithoutValidation(k, v)) response.Content.Headers.TryAddWithoutValidation(k, v);
        return response;
    }

    private Stub Route(Recorded r)
    {
        var path = r.Url.AbsolutePath;
        if (Everything is not null) return Everything;
        if (r.Method == "HEAD") return new Stub { Status = 405, Headers = [] };
        if (path.EndsWith("/api/generate")) return Stub.Json(200, """{"response":"","done":true}""");
        if (r.Method == "GET" && Gets.TryGetValue(path, out var get)) return get;
        if (path.EndsWith("/api/tags")) return Stub.Json(200, Tags);
        if (r.Method == "POST" && IsChat(path))
        {
            if (chat.Count > 0) return chat.Dequeue();
            if (path.EndsWith("/api/chat")) return Stub.Ndjson(Ndjson.Reply("done"));
            return path.EndsWith("/chat/completions") ? Stub.Sse(Oai.Reply("done")) : Stub.Sse(Sse.Reply("done"));
        }
        return Stub.Json(404, """{"error":"not found"}""");
    }

    private sealed class StepStream(List<object> steps) : Stream
    {
        private int step, offset;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (step < steps.Count)
            {
                switch (steps[step])
                {
                    case byte[] data when offset < data.Length:
                        int n = Math.Min(buffer.Length, data.Length - offset);
                        data.AsMemory(offset, n).CopyTo(buffer);
                        offset += n;
                        return n;
                    case Gate gate: await gate.Wait(ct); break;
                    case TimeSpan pause: await Task.Delay(pause, ct); break;
                    case Exception e: throw e;
                }
                step++;
                offset = 0;
            }
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}

/// Anthropic stream builders.
internal static class Sse
{
    private static string J(object? o) => System.Text.Json.JsonSerializer.Serialize(o);
    public static string Event(string name, object data) => $"event: {name}\ndata: {J(data)}\n\n";
    public static string Start(int input = 120, int cacheRead = 0) => Event("message_start", new
        { type = "message_start", message = new { usage = new { input_tokens = input, cache_read_input_tokens = cacheRead, output_tokens = 1 } } });
    public static string BlockStart => Event("content_block_start", new { type = "content_block_start", content_block = new { type = "text", text = "" } });
    public static string Text(string text) => Event("content_block_delta", new { type = "content_block_delta", delta = new { type = "text_delta", text } });
    public static string Thinking(string thinking) => Event("content_block_delta", new { type = "content_block_delta", delta = new { type = "thinking_delta", thinking } });
    public static string End(int output = 9, string reason = "end_turn") =>
        Event("message_delta", new { type = "message_delta", delta = new { stop_reason = reason }, usage = new { output_tokens = output } })
        + Event("message_stop", new { type = "message_stop" });
    public static string Error(string type, string message) => Event("error", new { type = "error", error = new { type, message } });
    public static string Reply(params string[] texts) => Start() + BlockStart + string.Concat(texts.Select(Text)) + End();
}

internal static class Ndjson
{
    public static string Chunk(string content, string? thinking = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { message = new { role = "assistant", content, thinking }, done = false }) + "\n";
    public static string Done(int prompt = 200, int eval = 12) =>
        $$"""{"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":{{prompt}},"eval_count":{{eval}}}""" + "\n";
    public static string Reply(params string[] texts) => string.Concat(texts.Select(t => Chunk(t))) + Done();
}

/// OpenAI Chat Completions SSE chunks.
internal static class Oai
{
    private static string Data(object o) => $"data: {System.Text.Json.JsonSerializer.Serialize(o)}\n\n";
    private static string Chunk(object delta, string? finish = null) =>
        Data(new { @object = "chat.completion.chunk", choices = new[] { new { index = 0, delta, finish_reason = finish } } });
    public static string Role => Chunk(new { role = "assistant", content = "" });
    public static string Text(string content) => Chunk(new { content });
    public static string Reasoning(string text) => Chunk(new { reasoning_content = text }) + Chunk(new { reasoning = text });
    public static string Finish(string reason = "stop") => Chunk(new { }, reason);
    public static string Usage(int prompt = 100, int completion = 7, int cached = 0) => Data(new
        { choices = Array.Empty<int>(), usage = new { prompt_tokens = prompt, completion_tokens = completion, prompt_tokens_details = new { cached_tokens = cached } } });
    public const string Done = "data: [DONE]\n\n";
    public static string Reply(params string[] texts) => Role + string.Concat(texts.Select(Text)) + Finish() + Usage() + Done;
}

/// A session over a `StubServer`, recording its events.
public abstract class HttpSessionTestBase : IDisposable
{
    internal const string Key = "sk-test-KEY-0123456789abcdef";
    internal static readonly byte[] Jpeg1 = [0xFF, 0xD8, 0xFF, 0x01], Jpeg2 = [0xFF, 0xD8, 0xFF, 0x02];
    internal readonly StubServer Server = new();
    internal HttpModelConfig? Config = ModelPreset.MiniMax.MakeConfig(apiKey: Key, systemPrompt: "SYSTEM PROMPT");
    internal readonly List<ModelEvent> Events = [];
    private HttpModelSession? session;

    /// Retries are off unless a test turns them on.
    internal HttpModelSession Session => session ??= MakeSession();
    internal HttpModelSession MakeSession(ReasoningEffortStore? store = null)
    {
        session?.Shutdown();
        session = new HttpModelSession(() => Config, Server, store) { RetryPolicy = HttpRetryPolicy.None };
        session.EventHandler = Events.Add;
        return session;
    }
    public void Dispose() => session?.Shutdown();

    internal List<TurnResult> Results => Events.OfType<ModelEvent.Result>().Select(r => r.Turn).ToList();
    internal string Deltas => string.Concat(Events.OfType<ModelEvent.TextDelta>().Select(d => d.Text));
    internal List<ModelEvent> TurnEvents => Events.Where(e => e is not ModelEvent.Initialized).ToList();
    internal Task WaitResults(int n) => Check.Eventually(() => Results.Count >= n);
    internal static Task Settle(int ms = 40) => Task.Delay(ms);

    internal async Task<TurnResult> Turn(string text = "go", byte[]? jpeg = null)
    {
        int count = Results.Count;
        Session.Send(text, jpeg);
        await WaitResults(count + 1);
        return Results[^1];
    }

    /// Runs one turn that must fail; returns the notice.
    internal async Task<string> FailingTurn(Stub response)
    {
        Server.Enqueue(response);
        var result = await Turn();
        Check.True(result.IsError);
        Check.Equal("error", result.Subtype);
        Check.Equal(TurnResult.ModelApiErrorReason, result.TerminalReason);
        Check.Equal(new ModelEvent.Assistant(result.Text!, true), (ModelEvent.Assistant)Events[^2]);
        Check.NotContains("0123456789", result.Text);
        return result.Text!;
    }

    /// A message's text: its string content, or its text parts.
    internal static string TextOf(JsonNode? message) => message!["content"] is JsonArray parts
        ? string.Join("|", parts.Where(p => (string?)p!["type"] == "text").Select(p => (string?)p!["text"]))
        : (string)message["content"]!;
    internal static string[] Texts(Recorded r) => r.Messages.Select(TextOf).ToArray();
    internal static string[] Roles(Recorded r) => r.Messages.Select(m => (string)m!["role"]!).ToArray();
}
