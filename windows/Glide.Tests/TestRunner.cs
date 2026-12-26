using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Glide.Tests;

/// A tiny dependency-free test runner. Mark public parameterless methods (void or async Task) with [Test].
/// Each test gets a fresh instance and runs on a single-threaded SynchronizationContext, like the app's UI thread.
/// Run: `dotnet run --project windows/Glide.Tests [-- filter]`.
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute;

public sealed class AssertException(string message) : Exception(message);

public static class Check
{
    public static void True(bool condition, string? note = null, [CallerArgumentExpression(nameof(condition))] string? expr = null)
    { if (!condition) throw new AssertException($"expected true: {expr} {note}"); }
    public static void False(bool condition, string? note = null, [CallerArgumentExpression(nameof(condition))] string? expr = null)
    { if (condition) throw new AssertException($"expected false: {expr} {note}"); }
    public static void Null(object? value, [CallerArgumentExpression(nameof(value))] string? expr = null)
    { if (value is not null) throw new AssertException($"expected null: {expr} was <{value}>"); }
    public static T NotNull<T>(T? value, [CallerArgumentExpression(nameof(value))] string? expr = null) where T : class
        => value ?? throw new AssertException($"expected non-null: {expr}");
    public static void Equal<T>(T expected, T actual, string? note = null, [CallerArgumentExpression(nameof(actual))] string? expr = null)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new AssertException($"{expr} {note}\n    expected <{expected}>\n    actual   <{actual}>"); }
    public static void Seq<T>(IEnumerable<T> expected, IEnumerable<T> actual, [CallerArgumentExpression(nameof(actual))] string? expr = null)
    { if (!expected.SequenceEqual(actual)) throw new AssertException($"{expr}\n    expected [{string.Join(" | ", expected)}]\n    actual   [{string.Join(" | ", actual)}]"); }
    public static void Contains(string part, string? text, [CallerArgumentExpression(nameof(text))] string? expr = null)
    { if (text is null || !text.Contains(part)) throw new AssertException($"{expr} should contain <{part}>\n    was <{text}>"); }
    public static void NotContains(string part, string? text, [CallerArgumentExpression(nameof(text))] string? expr = null)
    { if (text is not null && text.Contains(part)) throw new AssertException($"{expr} should not contain <{part}>\n    was <{text}>"); }
    public static T Throws<T>(Action body) where T : Exception
    {
        try { body(); } catch (T e) { return e; }
        throw new AssertException($"expected {typeof(T).Name}");
    }
    /// Polls until `condition` holds (default 5 s).
    public static async Task Eventually(Func<bool> condition, int timeoutMs = 5000, [CallerArgumentExpression(nameof(condition))] string? expr = null)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > until) throw new AssertException($"timed out waiting for {expr}");
            await Task.Delay(5);
        }
    }
}

internal sealed class SingleThreadContext : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback, object?)> queue = new();
    public override void Post(SendOrPostCallback d, object? state) { try { queue.Add((d, state)); } catch (InvalidOperationException) { } }
    public static void Run(Func<Task> body)
    {
        var old = Current;
        var ctx = new SingleThreadContext();
        SetSynchronizationContext(ctx);
        try
        {
            var task = body();
            task.ContinueWith(_ => ctx.queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (d, s) in ctx.queue.GetConsumingEnumerable()) d(s);
            task.GetAwaiter().GetResult();
        }
        finally { SetSynchronizationContext(old); }
    }
}

public static class TestRunner
{
    public static int Main(string[] args)
    {
        string? filter = args.FirstOrDefault();
        int passed = 0, failed = 0;
        foreach (var type in Assembly.GetExecutingAssembly().GetTypes().OrderBy(t => t.FullName))
        foreach (var m in type.GetMethods().Where(m => m.GetCustomAttribute<TestAttribute>() is not null))
        {
            string name = $"{type.Name}.{m.Name}";
            if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                SingleThreadContext.Run(async () =>
                {
                    object? instance = Activator.CreateInstance(type);
                    try
                    {
                        var run = m.Invoke(instance, BindingFlags.DoNotWrapExceptions, null, null, null) as Task ?? Task.CompletedTask;
                        if (await Task.WhenAny(run, Task.Delay(30_000)) != run) throw new AssertException("test timed out after 30 s");
                        await run;
                    }
                    finally { (instance as IDisposable)?.Dispose(); }
                });
                passed++;
            }
            catch (Exception e)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {(e is AssertException ? e.Message : e.ToString())}");
            }
        }
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 && passed > 0 ? 0 : 1;
    }
}
