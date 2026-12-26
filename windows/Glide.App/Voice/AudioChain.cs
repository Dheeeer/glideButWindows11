namespace Glide.App.Voice;

/// Removes noise from 10 ms of 48 kHz audio (480 samples in 16-bit range), and says how likely it holds speech (0 to 1).
public interface IDenoiser
{
    float Process(float[] input, float[] output);
}

/// What the microphone's sound goes through before it is turned into text: automatic volume, noise removal, and the
/// decision whether somebody is speaking. That decision goes by how the sound looks, not by how loud it is, so a
/// voice far from the microphone still counts. Takes 48 kHz, gives 16 kHz.
public sealed class AudioChain(IDenoiser? denoiser, Func<bool> isolate, Func<bool> boost)
{
    public const int Frame = 480;
    /// Speech is brought to about this loudness (RMS, 16-bit range); the boost stops at 30 times.
    private const double Target = 2800, MaxGain = 30, MinGain = 0.3;

    private readonly List<float> waiting = [];
    private readonly float[] cleaned = new float[Frame];
    private readonly float[] tail = new float[Taps.Length - 1];
    private double gain = 1, voice, noise = -1;
    private int phase;
    private bool speaking;

    public double Gain => gain;

    /// The piece at 16 kHz, whether it holds speech, and a level from 0 to 1 for the meter.
    public (short[] Samples, bool Speech, double Level) Process(ReadOnlySpan<short> samples)
    {
        foreach (short s in samples) waiting.Add(s);
        var result = new List<short>(samples.Length / 3 + 8);
        int frames = 0, voiced = 0;
        double level = 0;
        var x = new float[Frame];
        for (; waiting.Count >= (frames + 1) * Frame; frames++)
        {
            waiting.CopyTo(frames * Frame, x, 0, Frame);
            var (speech, loudness) = One(x);
            if (speech) voiced++;
            level = Math.Max(level, loudness);
            Decimate(isolate() && denoiser is not null ? cleaned : x, result);
        }
        waiting.RemoveRange(0, frames * Frame);
        return ([.. result], voiced * 5 >= frames * 2 && voiced > 0, level);
    }

    private (bool Speech, double Level) One(float[] x)
    {
        double raw = Rms(x);
        // The quietest sound of the last seconds is the room's noise.
        if (noise < 0) noise = raw; // Starting in the middle of a loud room must not look like a voice.
        noise = raw < noise ? noise * 0.8 + raw * 0.2 : Math.Min(noise * 1.004 + 0.02, 3000);
        if (!boost()) gain = 1;
        double peak = 1;
        foreach (float v in x) peak = Math.Max(peak, Math.Abs(v));
        double g = Math.Min(gain, 30_000 / peak); // never into clipping, however sudden
        for (int i = 0; i < x.Length; i++) x[i] = (float)(x[i] * g);

        double likely = denoiser?.Process(x, cleaned) ?? (raw > Math.Max(25, noise * 3) ? 1 : 0);
        speaking = raw > Math.Max(4, noise * 1.3) && likely >= (speaking ? 0.35 : 0.6);

        // Follow the voice's own loudness: quickly up to a louder one, slowly down between syllables. A sound that
        // stands out but isn't recognized yet is boosted too, because the recognizer needs some loudness itself.
        if (boost() && (speaking || raw > Math.Max(8, noise * 2.5)))
        {
            voice = voice == 0 ? raw : raw > voice ? voice * 0.7 + raw * 0.3 : voice * 0.985 + raw * 0.015;
            double wanted = Math.Clamp(Target / Math.Max(voice, 1), MinGain, MaxGain);
            gain += (wanted - gain) * (wanted < gain ? 0.25 : 0.08);
        }
        return (speaking, Math.Clamp(raw * g / 6000, 0, 1) * (speaking ? 1 : 0.35));
    }

    private static double Rms(float[] x)
    {
        double sum = 0;
        foreach (float v in x) sum += (double)v * v;
        return Math.Sqrt(sum / x.Length);
    }

    // ---- 48 kHz to 16 kHz: a low-pass at 7.2 kHz, then every third sample.

    private static readonly float[] Taps = MakeTaps(95, 7200.0 / 48000);

    private static float[] MakeTaps(int n, double cutoff)
    {
        var t = new double[n];
        for (int i = 0; i < n; i++)
        {
            double k = i - (n - 1) / 2.0, w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (n - 1));
            t[i] = (k == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * k) / (Math.PI * k)) * w;
        }
        double sum = t.Sum();
        return [.. t.Select(v => (float)(v / sum))];
    }

    private void Decimate(float[] x, List<short> into)
    {
        var line = new float[tail.Length + x.Length];
        tail.CopyTo(line, 0);
        x.CopyTo(line, tail.Length);
        for (; phase < x.Length; phase += 3)
        {
            float sum = 0;
            for (int k = 0; k < Taps.Length; k++) sum += Taps[k] * line[phase + k];
            into.Add((short)Math.Clamp(sum, short.MinValue, short.MaxValue));
        }
        phase -= x.Length;
        Array.Copy(line, x.Length, tail, 0, tail.Length);
    }
}

/// Splits 16 kHz audio into utterances at pauses.
public sealed class Segmenter(Func<double> pauseSeconds)
{
    public const int Rate = 16_000, MaxSeconds = 28;
    private const int PreRoll = Rate / 2, PostRoll = Rate * 3 / 10;
    private readonly List<short> audio = [];
    private int speechStart = -1, lastSpeech, voiced;
    private short[]? finished;
    private long silent;

    public double SilentSeconds => (double)silent / Rate;
    public void ForgetSilence() => silent = 0;
    /// Somebody is in the middle of a sentence.
    public bool HasSpeech => speechStart >= 0;

    public void Add(short[] samples, bool speech)
    {
        audio.AddRange(samples);
        silent += samples.Length;
        if (speech)
        {
            voiced += samples.Length;
            silent = 0;
            if (speechStart < 0) speechStart = Math.Max(0, audio.Count - samples.Length - PreRoll);
            lastSpeech = audio.Count;
        }
        else if (speechStart < 0 && audio.Count > PreRoll * 2) audio.RemoveRange(0, audio.Count - PreRoll);
        if (speechStart >= 0 && (audio.Count - lastSpeech > pauseSeconds() * Rate || audio.Count - speechStart > MaxSeconds * Rate)) finished = Cut();
    }

    private short[]? Cut()
    {
        // A click or a cough isn't speech.
        short[]? r = speechStart >= 0 && voiced >= Rate * 15 / 100 ? [.. audio.GetRange(speechStart, Math.Min(audio.Count, lastSpeech + PostRoll) - speechStart)] : null;
        audio.Clear();
        speechStart = -1;
        lastSpeech = voiced = 0;
        return r;
    }

    public short[]? TakeFinished() { var f = finished; finished = null; return f; }
    public short[]? TakeRest() => Cut();
}
