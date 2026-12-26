using Glide.App.Voice;

namespace Glide.Tests;

public sealed class AudioChainTests
{
    /// Hears speech in anything with a clear 200 Hz tone, whatever its loudness: a stand-in for RNNoise.
    private sealed class ToneDetector : IDenoiser
    {
        public float Process(float[] input, float[] output)
        {
            input.CopyTo(output, 0);
            double a = 0, b = 0, total = 1;
            for (int i = 0; i < input.Length; i++)
            {
                a += input[i] * Math.Cos(2 * Math.PI * 200 * i / 48000);
                b += input[i] * Math.Sin(2 * Math.PI * 200 * i / 48000);
                total += (double)input[i] * input[i];
            }
            return (float)Math.Clamp((a * a + b * b) * 2 / input.Length / total, 0, 1);
        }
    }

    private static short[] Sound(double seconds, double tone, double hiss, int seed = 1)
    {
        var r = new Random(seed);
        return [.. Enumerable.Range(0, (int)(seconds * 48000)).Select(i =>
            (short)Math.Clamp(Math.Round(tone * Math.Sin(2 * Math.PI * 200 * i / 48000.0) + hiss * (r.NextDouble() * 2 - 1)), short.MinValue, short.MaxValue))];
    }

    private static (int Utterances, double Seconds, double Gain) Run(params short[][] parts)
    {
        var chain = new AudioChain(new ToneDetector(), () => true, () => true);
        var cut = new Segmenter(() => 0.7);
        int n = 0;
        double seconds = 0;
        foreach (short[] piece in parts.SelectMany(p => p).Chunk(2400))
        {
            var (s, speech, _) = chain.Process(piece);
            cut.Add(s, speech);
            if (cut.TakeFinished() is { } f) { n++; seconds += f.Length / 16000.0; }
        }
        return (n, seconds, chain.Gain);
    }

    /// The bug behind this: a voice below a fixed loudness was never heard.
    [Test] public void HearsAFaintVoice()
    {
        foreach (double loudness in new[] { 12000.0, 1000, 150, 50 })
        {
            var (n, seconds, _) = Run(Sound(1, 0, 4), Sound(2, loudness, 4), Sound(1.5, 0, 4));
            Check.Equal(1, n, $"at {loudness}");
            Check.True(seconds is > 2 and < 3.4, $"{seconds} s at {loudness}");
        }
    }

    [Test] public void BoostsQuietAndLowersLoud()
    {
        Check.True(Run(Sound(1, 0, 2), Sound(3, 100, 2)).Gain > 20);
        Check.True(Run(Sound(1, 0, 2), Sound(3, 25000, 2)).Gain < 0.6);
    }

    [Test] public void SteadyNoiseIsNotSpeech()
    {
        foreach (double hiss in new[] { 5.0, 200, 3000 }) Check.Equal(0, Run(Sound(4, 0, hiss)).Utterances, $"hiss {hiss}");
    }

    [Test] public void SplitsAtPauses() => Check.Equal(2, Run(Sound(1, 0, 3), Sound(1, 2000, 3), Sound(1, 0, 3), Sound(1, 2000, 3), Sound(1, 0, 3)).Utterances);

    [Test] public void NeverClipsAndKeepsTheLength()
    {
        var chain = new AudioChain(null, () => false, () => true);
        int got = 0;
        foreach (short[] piece in Sound(2, 60, 2).Concat(Sound(1, 32000, 0)).Chunk(2400))
        {
            var (s, _, _) = chain.Process(piece);
            got += s.Length;
            Check.True(s.All(v => Math.Abs((int)v) < 32700));
        }
        Check.True(Math.Abs(got - 3 * 16000) <= 1, $"{got}");
    }
}
