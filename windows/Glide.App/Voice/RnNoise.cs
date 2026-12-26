using System.IO;
using System.Runtime.InteropServices;
using Glide.Core;

namespace Glide.App.Voice;

/// RNNoise, a small neural network that keeps speech and removes everything else. rnnoise.dll ships in the whisper folder.
internal sealed unsafe class RnNoise : IDenoiser, IDisposable
{
    private delegate nint Create(nint model);
    private delegate float ProcessFrame(nint state, float* output, float* input);
    private delegate void Destroy(nint state);

    private static readonly Lazy<(Create, ProcessFrame, Destroy)?> Library = new(() =>
    {
        try
        {
            nint h = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "whisper", "rnnoise.dll"));
            T Get<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(h, name));
            return (Get<Create>("rnnoise_create"), Get<ProcessFrame>("rnnoise_process_frame"), Get<Destroy>("rnnoise_destroy"));
        }
        catch (Exception e) { Log.Info("voice", "No noise removal: " + e.Message); return null; }
    });

    private nint state;
    private readonly ProcessFrame process;
    private readonly Destroy destroy;

    private RnNoise((Create Create, ProcessFrame Process, Destroy Destroy) f) => (state, process, destroy) = (f.Create(0), f.Process, f.Destroy);

    /// Null when the library is missing: speech is then told apart by loudness.
    public static RnNoise? TryCreate() => Library.Value is { } f ? new RnNoise(f) : null;

    public float Process(float[] input, float[] output)
    {
        fixed (float* i = input, o = output) return process(state, o, i);
    }

    public void Dispose()
    {
        if (state != 0) destroy(state);
        state = 0;
    }
}
