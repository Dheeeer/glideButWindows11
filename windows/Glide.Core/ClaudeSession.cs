using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Glide.Core;

/// The model backend: a long-lived `claude -p --input-format stream-json` process, plus (optionally) a
/// pre-warmed standby so that starting a new conversation costs no CLI startup time.
///
/// Public API is UI-thread only. Stdout is read and decoded in the background; events reach `EventHandler`
/// on the constructing context, in order. Writes are queued per process, so a screenshot never blocks.
public sealed class ClaudeSession : IModelSession
{
    public Action<ModelEvent>? EventHandler { get; set; }
    public Action<string?>? TerminationHandler { get; set; }
    public bool IsRunning => active?.IsRunning ?? false;

    private readonly Func<ClaudeLaunchConfig?> configProvider;
    private readonly bool prewarmStandby;
    private readonly TimeSpan delayAfterInit, delayAfterPromotion;
    private readonly SynchronizationContext context = SynchronizationContext.Current ?? new SynchronizationContext();

    private ClaudeChildProcess? active, standby;
    private CancellationTokenSource? standbyLaunch;
    private int nextProcessId;
    /// Active processes that died and were replaced by `Start` before their exit was delivered.
    private readonly HashSet<int> unreportedExits = [];

    /// `configProvider` is called whenever a process must be launched; null means the CLI wasn't found.
    public ClaudeSession(Func<ClaudeLaunchConfig?> configProvider, bool prewarmStandby = true,
        TimeSpan? standbyDelayAfterInit = null, TimeSpan? standbyDelayAfterPromotion = null)
    {
        this.configProvider = configProvider;
        this.prewarmStandby = prewarmStandby;
        delayAfterInit = standbyDelayAfterInit ?? TimeSpan.FromSeconds(2);
        delayAfterPromotion = standbyDelayAfterPromotion ?? TimeSpan.FromMilliseconds(1500);
    }

    public void Start()
    {
        if (active is not null)
        {
            if (active.IsRunning) return;
            // It died; its exit notification may still be in flight. Report it when it lands.
            unreportedExits.Add(active.Id);
            active = null;
        }
        Activate(configProvider() ?? throw ModelSessionException.CliNotFound());
    }

    public void Send(string text, byte[]? imageJpeg) => Send(text, imageJpeg, null);

    public void Send(string text, byte[]? imageJpeg, MessagePriority? priority)
    {
        Start();
        var target = active ?? throw ModelSessionException.NotRunning();
        // Base64 + JSON encoding of a screenshot takes milliseconds: do it on the writer queue.
        target.Write(() => ClaudeStreamEncoder.UserMessage(text, imageJpeg, priority));
    }

    public void Interrupt()
    {
        if (active is not { IsRunning: true } target) return;
        var requestId = $"glide-interrupt-{Guid.NewGuid()}";
        target.Write(() => ClaudeStreamEncoder.Interrupt(requestId));
    }

    public void Restart() => Restart(null);

    public void Restart(ClaudeLaunchConfig? config)
    {
        var wanted = config ?? configProvider() ?? throw ModelSessionException.CliNotFound();
        var old = active;
        active = null;
        // Retire the old process only after its replacement is up, so the swap is as quick as possible.
        try { Activate(wanted); }
        finally { old?.Terminate(); }
    }

    public void Shutdown()
    {
        CancelStandbyLaunch();
        unreportedExits.Clear();
        var (a, s) = (active, standby);
        active = standby = null;
        a?.Terminate();
        s?.Terminate();
    }

    internal int? ActivePid => active?.Pid;
    internal int? StandbyPid => standby?.Pid;
    internal bool StandbyIsInitialized => standby?.InitInfo is not null;

    /// Makes a process running `config` the active one: promotes a matching standby or launches anew.
    private void Activate(ClaudeLaunchConfig config)
    {
        CancelStandbyLaunch();
        if (standby is { IsRunning: true } spare && spare.Config.Equals(config))
        {
            standby = null;
            active = spare;
            Log.Info("claude", $"Promoted standby claude (pid {spare.Pid})");
            if (spare.InitInfo is { } info)
            {
                // Its init was swallowed while it was a standby. Re-emit later (not from inside this call)
                // and only if it is still the active process by then.
                context.Post(_ => { if (active == spare) EventHandler?.Invoke(info); }, null);
            }
            // Don't let the next spare compete with the first turn of the promoted one.
            ScheduleStandby(delayAfterPromotion);
        }
        else
        {
            standby?.Terminate();
            standby = null;
            active = Launch(config);
            // The next standby is scheduled once this process reports `system/init`.
        }
    }

    private ClaudeChildProcess Launch(ClaudeLaunchConfig config)
    {
        int id = ++nextProcessId;
        var child = ClaudeChildProcess.Launch(id, config, context, events => Receive(events, id), (status, tail) => ProcessExited(id, status, tail));
        Log.Info("claude", $"Launched claude (pid {child.Pid}, model {config.Model})");
        return child;
    }

    private void CancelStandbyLaunch()
    {
        standbyLaunch?.Cancel();
        standbyLaunch = null;
    }

    private void ScheduleStandby(TimeSpan delay)
    {
        if (!prewarmStandby) return;
        CancelStandbyLaunch();
        var cts = standbyLaunch = new CancellationTokenSource();
        _ = Task.Delay(delay, cts.Token).ContinueWith(_ => context.Post(_ =>
        {
            if (!cts.IsCancellationRequested) LaunchStandbyIfNeeded();
        }, null), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void LaunchStandbyIfNeeded()
    {
        standbyLaunch = null;
        if (!prewarmStandby || standby is not null || active is not { IsRunning: true }) return;
        try { standby = Launch(active.Config); }
        catch (ModelSessionException e) { Log.Info("claude", $"Couldn't launch a standby claude: {e.Message}"); }
    }

    private void Receive(List<ModelEvent> events, int id)
    {
        foreach (var e in events)
        {
            if (active?.Id == id)
            {
                if (e is ModelEvent.Initialized init)
                {
                    active.InitInfo = init;
                    if (standby is null && standbyLaunch is null) ScheduleStandby(delayAfterInit);
                }
                // The handler may restart or shut down the session; re-checked for every event.
                EventHandler?.Invoke(e);
            }
            else if (standby?.Id == id)
            {
                // A standby's output is never forwarded; just note that it is ready.
                if (e is ModelEvent.Initialized init) standby.InitInfo = init;
            }
            else return; // A retired process.
        }
    }

    private void ProcessExited(int id, int status, string? stderrTail)
    {
        if (active?.Id == id)
        {
            active = null;
            Log.Info("claude", $"claude exited unexpectedly, status {status}");
            TerminationHandler?.Invoke(stderrTail);
        }
        else if (unreportedExits.Remove(id))
        {
            Log.Info("claude", $"claude exited unexpectedly, status {status}");
            TerminationHandler?.Invoke(stderrTail);
        }
        else if (standby?.Id == id)
        {
            standby = null;
            Log.Info("claude", $"Standby claude exited, status {status}");
        }
    }
}

/// One `claude` child process: a stdout reader that decodes events, a stderr reader that keeps the last
/// lines, and a serial writer for stdin.
internal sealed class ClaudeChildProcess
{
    /// Windows limits a command line to 32,767 characters; keep a margin.
    internal const int MaxCommandLine = 24_000;

    public int Id { get; }
    public ClaudeLaunchConfig Config { get; }
    public int Pid { get; }
    /// Set once the process reported `system/init` (UI thread only).
    public ModelEvent.Initialized? InitInfo { get; set; }
    public bool IsRunning => !process.HasExited;

    private readonly Process process;
    private readonly Lock writeLock = new();
    private Task writes = Task.CompletedTask;
    private bool stdinClosed;

    private ClaudeChildProcess(int id, ClaudeLaunchConfig config, Process process)
    {
        (Id, Config, this.process, Pid) = (id, config, process, process.Id);
    }

    /// Moves a system prompt that would overflow the command line into a temp file; returns its path.
    internal static string? FitCommandLine(List<string> arguments, string executable)
    {
        // Upper bound of the quoted length: quotes around each argument, escapes for quotes and backslashes.
        int length = executable.Length + 2 + arguments.Sum(a => a.Length + 3 + a.Count(c => c is '"' or '\\'));
        int i = arguments.IndexOf("--system-prompt");
        if (length <= MaxCommandLine || i < 0 || i + 1 >= arguments.Count) return null;
        var file = Path.Combine(Path.GetTempPath(), $"glide-prompt-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, arguments[i + 1], new UTF8Encoding(false));
        arguments[i] = "--system-prompt-file";
        arguments[i + 1] = file;
        return file;
    }

    public static ClaudeChildProcess Launch(int id, ClaudeLaunchConfig config, SynchronizationContext context,
        Action<List<ModelEvent>> onEvents, Action<int, string?> onExit)
    {
        if (!CliHost.Current.FileExists(config.ExecutablePath))
            throw ModelSessionException.LaunchFailed($"{config.ExecutablePath} is not an executable file");
        string? promptFile = null;
        Process process;
        try
        {
            var arguments = config.Arguments();
            promptFile = FitCommandLine(arguments, config.ExecutablePath);
            process = ChildProcesses.Start(config.ExecutablePath, arguments,
                ClaudeLaunchConfig.SanitizedEnvironment(ChildProcesses.CurrentEnvironment()), config.WorkingDirectory);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Delete(promptFile);
            throw ModelSessionException.LaunchFailed(e.Message);
        }

        var child = new ClaudeChildProcess(id, config, process);
        var stderrTail = new StderrTail(40);
        var stdout = Read($"glide.claude.stdout.{id}", process.StandardOutput.BaseStream, stream =>
        {
            var splitter = new ClaudeLineSplitter();
            void Deliver(IEnumerable<string> lines)
            {
                var events = new List<ModelEvent>();
                foreach (var line in lines)
                {
                    if (ClaudeStreamDecoder.Decode(line) is not { } e) continue;
                    // We run without tools, so nothing should ask; decline at once so the CLI never waits.
                    if (e is ModelEvent.ControlRequest request)
                        child.Write(() => ClaudeStreamEncoder.ControlError(request.RequestId,
                            $"Wlide doesn't support {(request.Subtype.Length == 0 ? "this request" : request.Subtype)}"));
                    events.Add(e);
                }
                if (events.Count > 0) context.Post(_ => onEvents(events), null);
            }
            var buffer = new byte[64 * 1024];
            int n;
            while ((n = stream.Read(buffer)) > 0) Deliver(splitter.Append(buffer.AsSpan(0, n)));
            if (splitter.Finish() is { } last) Deliver([last]);
        });
        var stderr = Read($"glide.claude.stderr.{id}", process.StandardError.BaseStream, stream =>
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var buffer = new byte[16 * 1024];
            var chars = new char[16 * 1024 + 4];
            int n;
            while ((n = stream.Read(buffer)) > 0) stderrTail.Append(new string(chars, 0, decoder.GetChars(buffer, 0, n, chars, 0)));
        });
        // Report the exit only after the readers delivered everything the process wrote.
        _ = Task.Run(async () =>
        {
            await process.WaitForExitAsync();
            await Task.WhenAny(stdout, Task.Delay(2000));
            await Task.WhenAny(stderr, Task.Delay(500));
            Delete(promptFile);
            var (status, tail) = (process.ExitCode, stderrTail.Text);
            context.Post(_ => onExit(status, tail), null);
        });
        return child;
    }

    private static Task Read(string name, Stream stream, Action<Stream> body)
    {
        var done = new TaskCompletionSource();
        new Thread(() =>
        {
            try { body(stream); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            finally { done.SetResult(); }
        }) { IsBackground = true, Name = name }.Start();
        return done.Task;
    }

    private static void Delete(string? file)
    {
        if (file is null) return;
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Enqueue(Action action)
    {
        lock (writeLock) writes = writes.ContinueWith(_ => action(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// Queues a line for stdin; `makeLine` runs in the background. Lines are written in queue order.
    public void Write(Func<string> makeLine) => Enqueue(() =>
    {
        if (stdinClosed) return;
        try
        {
            var stream = process.StandardInput.BaseStream;
            stream.Write(Encoding.UTF8.GetBytes(makeLine()));
            stream.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The process is gone or going; its exit is reported separately.
            Log.Info("claude", $"Writing to claude (pid {Pid}) failed: {e.Message}");
            CloseStdin();
        }
    });

    /// Ends the process (and what it started) now.
    public void Terminate()
    {
        ChildProcesses.Kill(process);
        Enqueue(CloseStdin);
    }

    private void CloseStdin()
    {
        if (stdinClosed) return;
        stdinClosed = true;
        try { process.StandardInput.BaseStream.Close(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }
}

/// The last N lines a process wrote to stderr (thread-safe).
internal sealed class StderrTail(int capacity)
{
    private readonly List<string> lines = [];
    private string partial = "";

    public void Append(string text)
    {
        lock (lines)
        {
            var pieces = (partial + text).Split('\n');
            partial = pieces[^1];
            lines.AddRange(pieces[..^1].Select(p => p.TrimEnd('\r')).Where(p => !string.IsNullOrWhiteSpace(p)));
            if (lines.Count > capacity) lines.RemoveRange(0, lines.Count - capacity);
            // Bound a runaway line without newlines.
            if (partial.Length > 4000) partial = partial[(partial.Length - (char.IsLowSurrogate(partial[^4000]) ? 3999 : 4000))..];
        }
    }

    /// Null if the process wrote nothing.
    public string? Text
    {
        get
        {
            lock (lines)
            {
                IEnumerable<string> all = string.IsNullOrWhiteSpace(partial) ? lines : lines.Append(partial);
                var joined = string.Join('\n', all.TakeLast(capacity));
                return joined.Length == 0 ? null : joined;
            }
        }
    }
}

/// Splits a byte stream into lines, scanning each byte once, so a line of several megabytes arriving in
/// many small reads costs linear time. Empty lines are dropped; a trailing CR is removed.
internal sealed class ClaudeLineSplitter
{
    private byte[] buffer = new byte[4096];
    private int count;

    public List<string> Append(ReadOnlySpan<byte> chunk)
    {
        var lines = new List<string>();
        if (chunk.IsEmpty) return lines;
        if (count + chunk.Length > buffer.Length) Array.Resize(ref buffer, Math.Max(count + chunk.Length, buffer.Length * 2));
        chunk.CopyTo(buffer.AsSpan(count));
        int searchFrom = count, lineStart = 0;
        count += chunk.Length;
        while (buffer.AsSpan(searchFrom, count - searchFrom).IndexOf((byte)'\n') is var hit and >= 0)
        {
            int newline = searchFrom + hit;
            if (Line(lineStart, newline) is { } line) lines.Add(line);
            lineStart = searchFrom = newline + 1;
        }
        if (lineStart > 0)
        {
            buffer.AsSpan(lineStart, count - lineStart).CopyTo(buffer);
            count -= lineStart;
        }
        return lines;
    }

    /// The unterminated remainder, if any (call at EOF).
    public string? Finish()
    {
        var line = Line(0, count);
        count = 0;
        return line;
    }

    private string? Line(int start, int end)
    {
        if (end > start && buffer[end - 1] == '\r') end--;
        return end > start ? Encoding.UTF8.GetString(buffer, start, end - start) : null;
    }
}
