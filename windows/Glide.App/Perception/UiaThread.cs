using System.Collections.Concurrent;
using Glide.Core;

namespace Glide.App.Perception;

/// Runs UI Automation calls off the UI thread, one at a time. Calls into a hung app can block for a long time and
/// can't be cancelled, so a call that misses its deadline is abandoned with its thread, and a fresh thread takes over.
internal static class UiaThread
{
    private sealed class Worker
    {
        public readonly BlockingCollection<Action> Queue = new();
        public Worker()
        {
            var t = new Thread(() => { foreach (var a in Queue.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "Glide UI Automation" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
        }
    }

    private static Worker worker = new();
    private static readonly Lock gate = new();

    /// The result, or `fallback` when the call failed or missed its deadline.
    public static async Task<T> Run<T>(Func<T> body, T fallback, int timeoutMs)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Worker w;
        lock (gate)
        {
            w = worker;
            w.Queue.Add(() =>
            {
                try { done.TrySetResult(body()); }
                catch (Exception e)
                {
                    if (e is not (System.Windows.Automation.ElementNotAvailableException or System.Runtime.InteropServices.COMException or TimeoutException or InvalidOperationException))
                        Log.Info("uia", e.GetType().Name + ": " + e.Message);
                    done.TrySetResult(fallback);
                }
            });
        }
        if (await Task.WhenAny(done.Task, Task.Delay(timeoutMs)) == done.Task) return await done.Task;
        lock (gate)
        {
            if (worker == w)
            {
                Log.Info("uia", "A window didn't answer in time; moving on");
                worker = new Worker();
                w.Queue.CompleteAdding();
            }
        }
        return fallback;
    }
}
