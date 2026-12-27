using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Glide.Core;

namespace Glide.App.Voice;

/// Language "" = detect it. Model: tiny, base or small.
internal sealed record VoiceOptions(string Language, double PauseSeconds, string Model, bool StopAfterCommand = true, bool Isolate = true, bool Boost = true)
{
    /// Empty when the microphone may only be on after a click or a shortcut.
    public IReadOnlyList<string> WakePhrases { get; init; } = [];
    /// Words and app names to expect, the most likely first.
    public Func<IReadOnlyList<string>> Names { get; init; } = () => [];
}

/// Turns speech into text on this PC with whisper.cpp. The program ships next to Glide.exe; its speech model is
/// downloaded once. Audio stays in memory and only ever goes to that local process.
internal sealed class WhisperVoice(Func<VoiceOptions> options) : IVoice
{
    private const int Rate = Segmenter.Rate, SilenceLimit = 12;

    // SHA-1 of the official files, from whisper.cpp's models/README.md.
    private static readonly Dictionary<string, (string Sha1, int Megabytes)> Models = new()
    {
        ["tiny"] = ("bd577a113a864445d4c299885e0cb97d4ba92b5f", 75),
        ["base"] = ("465707469ff3a37a2b9b8d8f89f2f99de7299dac", 142),
        ["small"] = ("55356645c2b361a969dfd0ef2c5a50d530afd8d5", 466),
    };
    private static readonly string ServerExe = Path.Combine(AppContext.BaseDirectory, "whisper", "whisper-server.exe");
    private static readonly string ModelFolder = Path.Combine(Program.DataFolder, "Models");
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private CleanMicrophone? microphone;
    private Process? server;
    private string serverModel = "", endpoint = "";
    private Task<bool>? preparing;
    private Task sending = Task.CompletedTask;
    private int session;

    public bool IsListening => microphone is not null && !IsWaiting;
    public string Status { get; private set; } = File.Exists(ServerExe) ? "Gets ready the first time you talk" : "Voice isn't included in this build";
    public Action<string>? OnUtterance { get; set; }
    public Action<string?>? OnPartial { get; set; }
    public Action<double>? OnLevel { get; set; }
    public Action? OnStopped { get; set; }
    public Action<string>? OnError { get; set; }
    public Action? OnWake { get; set; }
    public Action? OnWaitingChanged { get; set; }

    public async Task Start()
    {
        if (IsListening) return;
        if (IsWaiting) Close();
        if (!File.Exists(ServerExe)) throw new InvalidOperationException("Voice isn't included in this build. Download the full release, or type instead.");
        // The microphone opens right away, so nothing you say while the model loads is lost.
        int mine = ++session;
        Listen(mine, new Segmenter(() => options().PauseSeconds));
        bool ready = await (preparing ??= Prepare());
        if (!ready)
        {
            preparing = null; // The next try starts over.
            Close();
            wakeRetryAt = Environment.TickCount64 + 60_000;
            throw new InvalidOperationException(Status);
        }
        if (mine == session && IsListening) OnPartial?.Invoke(null);
    }

    private void Listen(int mine, Segmenter segmenter)
    {
        current = segmenter;
        microphone = new CleanMicrophone(() => options().Isolate, () => options().Boost, (samples, speech, level) => ui.BeginInvoke(() =>
        {
            if (mine != session || current != segmenter) return;
            lastSound = Environment.TickCount64;
            segmenter.Add(samples, speech);
            if (IsWaiting)
            {
                if (segmenter.TakeFinished() is { } heard) CheckForPhrase(heard, segmenter);
                return;
            }
            OnLevel?.Invoke(level);
            if (segmenter.TakeFinished() is { } finished)
            {
                bool stop = options().StopAfterCommand;
                if (stop) Close(); // The command is complete: whatever is said from here on isn't for us.
                Send(finished, mine, stop ? segmenter : null);
            }
            else if (Status != "Ready") segmenter.ForgetSilence(); // waiting for the voice model isn't silence
            // "Hey Wlide, open Edge" in one breath: that was the whole command.
            else if (spoken.Length > 0 && !segmenter.HasSpeech && segmenter.SilentSeconds >= options().PauseSeconds)
            {
                if (options().StopAfterCommand) Close();
                Send([], mine, null);
            }
            else if (segmenter.SilentSeconds > SilenceLimit) StopAndCommit();
        }));
    }

    private Segmenter? current;

    public void StopAndCommit()
    {
        var rest = current?.TakeRest();
        int mine = session;
        Close();
        if (rest is not null || spoken.Length > 0) Send(rest ?? [], mine, null); else if (sending.IsCompleted) OnStopped?.Invoke();
        RefreshWake();
    }

    public void Cancel()
    {
        session++;
        cancels++; // what is still being transcribed is dropped too
        spoken = "";
        Close();
        OnStopped?.Invoke();
        RefreshWake();
    }

    // ---- Wake phrases

    private const int MaxHeard = 3;
    private readonly DispatcherTimer watch = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Queue<short[]> heardNext = [];
    private bool checking;
    private int transcribing, cancels;
    private long lastSound, wakeRetryAt;
    /// The part of a command that came in the same breath as the wake phrase.
    private string spoken = "", wakeProblem = "";

    public bool IsWaiting { get; private set; }

    public string WakeStatus => options().WakePhrases.Count == 0 ? "" : IsWaiting ? "Waiting for your phrases. Nothing leaves this PC."
        : IsListening ? "Listening to you now." : wakeProblem.Length > 0 ? wakeProblem : Status == "Ready" ? "" : Status;

    /// Opens the microphone for the wake phrases when they are on and it isn't in use. Also tries again after a problem,
    /// and when a microphone was unplugged or the PC slept: `watch` calls this.
    public async void RefreshWake()
    {
        bool wanted = options().WakePhrases.Count > 0 && File.Exists(ServerExe);
        if (!wanted)
        {
            watch.Stop();
            wakeProblem = "";
            wakeRetryAt = 0;
            if (IsWaiting) Close();
            return;
        }
        if (!watch.IsEnabled)
        {
            watch.Tick -= Watch;
            watch.Tick += Watch;
            watch.Start();
        }
        if (IsWaiting && Environment.TickCount64 - lastSound > 6000) Close();
        if (microphone is not null || transcribing > 0 || Environment.TickCount64 < wakeRetryAt) return;
        if (server is null || server.HasExited)
        {
            if (server is not null) preparing = null; // it stopped by itself
            if (!await (preparing ??= Prepare())) { preparing = null; wakeProblem = Status; wakeRetryAt = Environment.TickCount64 + 60_000; return; }
            if (microphone is not null || transcribing > 0 || options().WakePhrases.Count == 0) return;
        }
        try
        {
            spoken = "";
            IsWaiting = true;
            lastSound = Environment.TickCount64;
            Listen(session, new Segmenter(() => IsWaiting ? 0.6 : options().PauseSeconds));
            wakeProblem = "";
        }
        catch (InvalidOperationException e)
        {
            current = null;
            IsWaiting = false;
            wakeProblem = e.Message;
            wakeRetryAt = Environment.TickCount64 + 10_000;
        }
        OnWaitingChanged?.Invoke();
    }

    private void Watch(object? sender, EventArgs e) => RefreshWake();

    /// Somebody spoke while waiting: is it one of the phrases? What isn't is forgotten; it is never logged or passed on.
    private async void CheckForPhrase(short[] speech, Segmenter from)
    {
        heardNext.Enqueue(speech);
        while (heardNext.Count > MaxHeard) heardNext.Dequeue(); // a slow PC and a long talk: the latest counts
        if (checking) return;
        checking = true;
        try
        {
            while (IsWaiting && current == from && heardNext.TryDequeue(out var next))
            {
                string text = await Transcribe(next, WakePhrases.Hint(options().WakePhrases));
                if (!IsWaiting || current != from) return;
                if (WakePhrases.CommandAfter(text, options().WakePhrases) is not { } command) continue;
                IsWaiting = false;
                spoken = command;
                if (command.Length == 0) from.ForgetSilence();
                OnWaitingChanged?.Invoke();
                OnWake?.Invoke();
                if (command.Length > 0) OnPartial?.Invoke(command);
                // You went on talking while the phrase was being recognized.
                if (heardNext.Count == 0) return;
                short[] more = [.. heardNext.SelectMany(s => s)];
                bool stop = options().StopAfterCommand && !from.HasSpeech;
                if (stop) Close();
                Send(more, session, stop ? from : null);
                return;
            }
        }
        catch (Exception e)
        {
            Log.Info("voice", "Wake phrases: " + e.GetType().Name);
            if (IsWaiting) Close();
            wakeProblem = "The voice program stopped. Trying again…";
            wakeRetryAt = Environment.TickCount64 + 10_000;
        }
        finally { checking = false; heardNext.Clear(); }
    }

    private void Close()
    {
        microphone?.Dispose();
        microphone = null;
        current = null;
        OnLevel?.Invoke(0);
        if (!IsWaiting) return;
        IsWaiting = false;
        OnWaitingChanged?.Invoke();
    }

    /// Utterances are transcribed and delivered in the order they were spoken. `reopen`: the microphone was turned off
    /// because a command seemed complete; when it turns out to be only noise, listening goes on.
    private void Send(short[] speech, int mine, Segmenter? reopen)
    {
        var before = sending;
        int kept = cancels;
        string first = spoken;
        spoken = "";
        sending = Work();
        async Task Work()
        {
            transcribing++;
            await before;
            try
            {
                if (kept != cancels) return;
                if (first.Length == 0 && mine == session) OnPartial?.Invoke("Transcribing…");
                if (!await (preparing ??= Prepare())) { preparing = null; throw new InvalidOperationException(Status); }
                var names = options().Names();
                string text = speech.Length == 0 ? "" : await Transcribe(speech, SpokenNames.Hint(names));
                if (kept != cancels) return;
                if (mine == session) OnPartial?.Invoke(null);
                text = SpokenNames.Fix($"{first} {text}".Trim(), names);
                if (text.Length > 0) OnUtterance?.Invoke(text);
                else if (reopen is not null && mine == session && !IsListening) Listen(mine, reopen);
                if (mine == session && !IsListening) OnStopped?.Invoke();
            }
            catch (Exception e)
            {
                Log.Info("voice", e.ToString());
                Close();
                OnError?.Invoke("Couldn't turn that into text: " + e.Message);
            }
            finally { transcribing--; RefreshWake(); }
        }
    }

    /// Opens the microphone only to show what it hears (the test in Settings). Dispose to stop.
    public IDisposable Test(Action<bool, double> heard)
        => new CleanMicrophone(() => options().Isolate, () => options().Boost, (_, speech, level) => ui.BeginInvoke(() => heard(speech, level)));

    /// `expect`: words that are likely, which helps the model with made-up names.
    private async Task<string> Transcribe(short[] speech, string expect = "")
    {
        if (server is null || server.HasExited || serverModel != ModelName) await StartServer();
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(Wav(speech)), "file", "speech.wav" }, { new StringContent("json"), "response_format" }, { new StringContent("0"), "temperature" },
            { new StringContent(options().Language is { Length: > 0 } l ? l.Split('-')[0].ToLowerInvariant() : "auto"), "language" },
        };
        if (expect.Length > 0) form.Add(new StringContent(expect + "."), "prompt");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var r = await Http.PostAsync(endpoint, form, timeout.Token);
        r.EnsureSuccessStatusCode();
        return Clean(JsonNode.Parse(await r.Content.ReadAsStringAsync(timeout.Token))?["text"]?.GetValue<string>() ?? "");
    }

    /// Whisper describes noises in brackets, and invents short sign-offs when it hears only noise.
    internal static string Clean(string text)
    {
        text = Regex.Replace(text, @"\[[^\]]*\]|\([^)]*\)|♪[^♪]*♪?|\*[^*]*\*", " ");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Trim('.', ' ', '-', '…').ToLowerInvariant() is "" or "you" or "thank you" or "thanks for watching" or "bye" ? "" : text;
    }

    private static byte[] Wav(short[] s)
    {
        using var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        w.Write("RIFF"u8); w.Write(36 + s.Length * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(s.Length * 2);
        w.Write(MemoryMarshal.AsBytes(s.AsSpan()));
        return m.ToArray();
    }

    // ---- Getting ready

    private string ModelName => Models.ContainsKey(options().Model) ? options().Model : "base";
    private string ModelPath => Path.Combine(ModelFolder, $"ggml-{ModelName}.bin");

    private async Task<bool> Prepare()
    {
        try
        {
            if (!File.Exists(ModelPath)) await Download(ModelName, ModelPath);
            SetStatus("Loading the voice model…");
            await StartServer();
            SetStatus("Ready");
            return true;
        }
        catch (Exception e)
        {
            Log.Info("voice", e.ToString());
            SetStatus("Voice couldn't get ready: " + e.Message);
            return false;
        }
    }

    private void SetStatus(string s) { Status = s; if (IsListening && s != "Ready") OnPartial?.Invoke(s); }

    private async Task Download(string name, string path)
    {
        Directory.CreateDirectory(ModelFolder);
        string part = path + ".part";
        using (var r = await Http.GetAsync($"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{name}.bin", HttpCompletionOption.ResponseHeadersRead))
        {
            r.EnsureSuccessStatusCode();
            double total = r.Content.Headers.ContentLength ?? Models[name].Megabytes * 1e6;
            await using var from = await r.Content.ReadAsStreamAsync();
            await using var to = File.Create(part);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var buffer = new byte[1 << 17];
            long got = 0;
            int shown = -1;
            while (true)
            {
                using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                int n = await from.ReadAsync(buffer, stall.Token);
                if (n == 0) break;
                await to.WriteAsync(buffer.AsMemory(0, n));
                hash.AppendData(buffer, 0, n);
                got += n;
                if ((int)(got * 100 / total) is var p && p != shown) SetStatus($"Getting the voice model… {shown = Math.Min(p, 100)}%");
            }
            if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(Models[name].Sha1)) throw new InvalidDataException("the downloaded voice model is damaged; try again");
        }
        File.Move(part, path, true);
    }

    private async Task StartServer()
    {
        if (!File.Exists(ModelPath)) await Download(ModelName, ModelPath);
        StopServer();
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        // An unguessable path, so web pages can't use the server.
        string secret = "/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var info = new ProcessStartInfo(ServerExe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(ServerExe)! };
        foreach (string a in new[] { "-m", ModelPath, "--host", "127.0.0.1", "--port", port.ToString(), "--request-path", secret, "-l", "auto", "-t", Math.Clamp(Environment.ProcessorCount / 2, 2, 8).ToString(), "-nt" }) info.ArgumentList.Add(a);
        server = Process.Start(info) ?? throw new InvalidOperationException("the voice program didn't start");
        KillOnCloseJob.Add(server);
        serverModel = ModelName;
        endpoint = $"http://127.0.0.1:{port}{secret}/inference";
        for (int i = 0; i < 300; i++)
        {
            if (server.HasExited) throw new InvalidOperationException($"the voice program stopped (code {server.ExitCode})");
            try { using var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, port); return; } catch (SocketException) { await Task.Delay(100); }
        }
        throw new TimeoutException("the voice model took too long to load");
    }

    private void StopServer()
    {
        try { if (server is { HasExited: false }) server.Kill(); } catch (Exception) { }
        server?.Dispose();
        server = null;
    }

    public void Dispose() { watch.Stop(); session++; Close(); StopServer(); }

    /// For testing without a microphone: a 16 kHz recording goes through the same steps as live sound. `volume` makes it
    /// fainter and `hiss` adds noise (RMS, 16-bit range).
    public static async Task<string> TranscribeFile(string path, double volume, double hiss, bool isolate, bool wake = false, string[]? names = null)
    {
        using var v = new WhisperVoice(() => new VoiceOptions("", 0.7, "base"));
        if (!await v.Prepare()) throw new InvalidOperationException(v.Status);
        var s = MemoryMarshal.Cast<byte, short>(File.ReadAllBytes(path).AsSpan(44)).ToArray();
        var random = new Random(1);
        double Noise() => hiss * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
        var live = new List<short>();
        void Quiet(int samples) { for (int i = 0; i < samples; i++) live.Add((short)Math.Round(Noise())); }
        Quiet(48_000);
        for (int i = 0; i + 1 < s.Length; i++)
            for (int k = 0; k < 3; k++) live.Add((short)Math.Clamp(Math.Round((s[i] + (s[i + 1] - s[i]) * k / 3.0) * volume + Noise()), short.MinValue, short.MaxValue));
        Quiet(96_000);
        using var denoiser = RnNoise.TryCreate();
        var chain = new AudioChain(denoiser, () => isolate, () => true);
        var cut = new Segmenter(() => 0.7);
        var parts = new List<string>();
        foreach (short[] piece in live.Chunk(2400))
        {
            var (samples, speech, _) = chain.Process(piece);
            cut.Add(samples, speech);
            if (cut.TakeFinished() is not { } finished) continue;
            if (!wake)
            {
                string plain = await v.Transcribe(finished, SpokenNames.Hint(names ?? []));
                parts.Add(names is null ? plain : $"{plain} => {SpokenNames.Fix(plain, names)}");
                continue;
            }
            string text = await v.Transcribe(finished, WakePhrases.Hint(WakePhrases.Defaults));
            parts.Add(WakePhrases.CommandAfter(text, WakePhrases.Defaults) is { } command ? $"{text} => WAKES <{command}>" : $"{text} => ignored");
        }
        return (denoiser is null ? "(no noise removal) " : "") + string.Join(" | ", parts);
    }

    /// The microphone with the sound already processed.
    private sealed class CleanMicrophone : IDisposable
    {
        private readonly Microphone microphone;
        public CleanMicrophone(Func<bool> isolate, Func<bool> boost, Action<short[], bool, double> samples)
        {
            var denoiser = RnNoise.TryCreate();
            var chain = new AudioChain(denoiser, isolate, boost);
            microphone = new Microphone(piece => { var (s, speech, level) = chain.Process(piece); samples(s, speech, level); }, () => denoiser?.Dispose());
        }
        public void Dispose() => microphone.Dispose();
    }

    /// 48 kHz mono from the default microphone, in 50 ms pieces (waveIn).
    private sealed class Microphone : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)] private struct Format { public short Tag, Channels; public int Rate, BytesPerSecond; public short Align, Bits, Extra; }
        [StructLayout(LayoutKind.Sequential)] private struct Header { public nint Data; public int Length, Recorded; public nint User; public int Flags, Loops; public nint Next, Reserved; }
        [DllImport("winmm.dll")] private static extern int waveInOpen(out nint h, int device, ref Format f, nint callback, nint instance, int flags);
        [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(nint h, nint header, int size);
        [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(nint h, nint header, int size);
        [DllImport("winmm.dll")] private static extern int waveInAddBuffer(nint h, nint header, int size);
        [DllImport("winmm.dll")] private static extern int waveInStart(nint h);
        [DllImport("winmm.dll")] private static extern int waveInReset(nint h);
        [DllImport("winmm.dll")] private static extern int waveInClose(nint h);

        private const int Rate = 48_000, Buffers = 6, Bytes = Rate / 20 * 2;
        private readonly AutoResetEvent signal = new(false);
        private readonly Thread thread;
        private volatile bool closing;

        /// samples and closed run on the microphone's own thread.
        public Microphone(Action<short[]> samples, Action closed)
        {
            var f = new Format { Tag = 1, Channels = 1, Rate = Rate, BytesPerSecond = Rate * 2, Align = 2, Bits = 16 };
            int error = waveInOpen(out nint h, -1, ref f, signal.SafeWaitHandle.DangerousGetHandle(), 0, 0x50000); // CALLBACK_EVENT
            if (error != 0) throw new InvalidOperationException(error is 2 or 6 ? "No microphone found. Plug one in, or check Settings > Privacy & security > Microphone." : $"Windows couldn't open the microphone (error {error}). Check Settings > Privacy & security > Microphone.");
            thread = new Thread(() =>
            {
                int size = Marshal.SizeOf<Header>();
                var headers = new nint[Buffers];
                for (int i = 0; i < Buffers; i++)
                {
                    headers[i] = Marshal.AllocHGlobal(size);
                    Marshal.StructureToPtr(new Header { Data = Marshal.AllocHGlobal(Bytes), Length = Bytes }, headers[i], false);
                    waveInPrepareHeader(h, headers[i], size);
                    waveInAddBuffer(h, headers[i], size);
                }
                waveInStart(h);
                int next = 0;
                while (!closing)
                {
                    signal.WaitOne(200);
                    while (!closing && Marshal.PtrToStructure<Header>(headers[next]) is var d && (d.Flags & 1) != 0) // WHDR_DONE
                    {
                        var s = new short[d.Recorded / 2];
                        Marshal.Copy(d.Data, s, 0, s.Length);
                        waveInAddBuffer(h, headers[next], size);
                        next = (next + 1) % Buffers;
                        if (s.Length > 0) samples(s);
                    }
                }
                waveInReset(h);
                foreach (nint p in headers)
                {
                    waveInUnprepareHeader(h, p, size);
                    Marshal.FreeHGlobal(Marshal.PtrToStructure<Header>(p).Data);
                    Marshal.FreeHGlobal(p);
                }
                waveInClose(h);
                closed();
            }) { IsBackground = true, Name = "Wlide microphone" };
            thread.Start();
        }

        public void Dispose() { closing = true; signal.Set(); }
    }
}
