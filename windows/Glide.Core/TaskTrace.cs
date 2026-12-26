using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glide.Core;

public enum TraceKind { Instruction, Look, Thought, Why, Action, Say, Question, Note, Error, End }
public enum TraceStatus { None, Running, Ok, Failed, Skipped, Approved, Declined }

/// One line of a task's thought process.
public sealed class TraceEntry
{
    public TraceKind Kind { get; init; }
    public string Text { get; set; } = "";
    /// More about it: the full typed text, or why it failed.
    public string? Detail { get; set; }
    public TraceStatus Status { get; set; }
    public DateTime At { get; init; } = DateTime.Now;
    public int? Ms { get; set; }
}

/// Everything one task looked at, decided and did.
public sealed class TaskTrace
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Model { get; init; } = "";
    public DateTime Started { get; init; } = DateTime.Now;
    public DateTime? Ended { get; set; }
    /// "Done", "Stopped", or what went wrong. Null while the task runs.
    public string? Outcome { get; set; }
    public List<TraceEntry> Entries { get; init; } = [];
}

/// Records what the agent does, for the thought process window, and keeps the last tasks as one small JSON file each.
/// Nothing typed into password fields is recorded, and no screenshots. Used on the UI thread.
public sealed class TaskRecorder
{
    private const int MaxEntries = 3000;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, Converters = { new JsonStringEnumConverter() } };

    private readonly string folder;
    private readonly Func<int> limit;
    private readonly List<TaskTrace> tasks = [];
    private readonly Dictionary<string, long> sizes = [];
    private TraceEntry? running;
    private GlideAction? runningAction;
    private long runningSince, lastSave;

    /// Newest first.
    public IReadOnlyList<TaskTrace> Tasks => tasks;
    /// The task that is being recorded.
    public TaskTrace? Current { get; private set; }
    /// Bytes the saved tasks take on disk.
    public long Bytes => sizes.Values.Sum();
    /// The task whose content changed, or null when the list itself did.
    public event Action<TaskTrace?>? Changed;

    public TaskRecorder(string folder, Func<int> limit)
    {
        (this.folder, this.limit) = (folder, limit);
        try
        {
            if (Directory.Exists(folder))
                foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
                    try
                    {
                        if (JsonSerializer.Deserialize<TaskTrace>(File.ReadAllText(file), Json) is not { Id.Length: > 0 } t || t.Id != Path.GetFileNameWithoutExtension(file)) continue;
                        t.Outcome ??= "Interrupted";
                        tasks.Add(t);
                        sizes[t.Id] = new FileInfo(file).Length;
                    }
                    catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Info("trace", e.Message); }
        tasks.Sort((a, b) => b.Started.CompareTo(a.Started));
        Prune();
    }

    public void Begin(string instruction, string model)
    {
        End("Stopped");
        var now = DateTime.Now;
        string id = now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        while (sizes.ContainsKey(id)) id += "a";
        Current = new TaskTrace { Id = id, Title = instruction.TruncatedForDisplay(80), Model = model, Started = now };
        Current.Entries.Add(new() { Kind = TraceKind.Instruction, Text = instruction });
        tasks.Insert(0, Current);
        sizes[id] = 0;
        Save(Current, true);
        Prune();
        Changed?.Invoke(null);
    }

    public TraceEntry? Add(TraceKind kind, string text, string? detail = null, TraceStatus status = TraceStatus.None, int? ms = null)
    {
        if (Current is null || Current.Entries.Count >= MaxEntries) return null;
        var e = new TraceEntry { Kind = kind, Text = text, Detail = string.IsNullOrWhiteSpace(detail) ? null : detail, Status = status, Ms = ms };
        Current.Entries.Add(e);
        Touch();
        return e;
    }

    public void Update(TraceEntry? entry, TraceStatus status)
    {
        if (entry is null) return;
        entry.Status = status;
        Touch();
    }

    // ---- Actions

    /// An action starts. One that goes on in another field (text with Tabs in it) gets a line per field.
    public void ActionStarted(GlideAction action, string description)
    {
        if (action is GlideAction.Say or GlideAction.Confirm) return; // recorded as what they are
        Close(TraceStatus.Ok, null);
        string? full = action switch { GlideAction.TypeText t => t.Text, GlideAction.SetText t => t.Text, _ => null };
        // Only when the description itself shows the text: for a password field it doesn't.
        bool shown = description.StartsWith("Type “", StringComparison.Ordinal) || description.StartsWith("Set ", StringComparison.Ordinal);
        running = Add(TraceKind.Action, description, shown && full is { Length: > 32 } ? full : null, TraceStatus.Running);
        runningAction = action;
        runningSince = Environment.TickCount64;
    }

    public void ActionFinished(GlideAction action) { if (ReferenceEquals(action, runningAction)) Close(TraceStatus.Ok, null); }

    public void ActionFailed(GlideAction action, string error)
    {
        if (ReferenceEquals(action, runningAction)) Close(TraceStatus.Failed, error);
        else Add(TraceKind.Action, Safe(action), error, TraceStatus.Failed);
    }

    public void ActionSkipped(GlideAction action) { if (action is not GlideAction.Confirm) Add(TraceKind.Action, Safe(action), null, TraceStatus.Skipped); }

    /// What an action is, without its text: nobody checked yet whether it was meant for a password field.
    public static string Safe(GlideAction action) => action switch
    {
        GlideAction.TypeText => "Type text", GlideAction.SetText s => $"Set {s.Target.ShortDescription}", _ => action.ShortDescription,
    };

    private void Close(TraceStatus status, string? error)
    {
        if (running is null) return;
        running.Status = status;
        running.Ms = (int)(Environment.TickCount64 - runningSince);
        if (error is not null) running.Detail = error;
        running = null;
        runningAction = null;
        Touch();
    }

    public void End(string outcome)
    {
        if (Current is not { } t) return;
        Close(outcome == "Done" ? TraceStatus.Ok : TraceStatus.Skipped, null);
        t.Outcome = outcome;
        t.Ended = DateTime.Now;
        t.Entries.Add(new() { Kind = TraceKind.End, Text = outcome, Ms = (int)Math.Min(int.MaxValue, (t.Ended.Value - t.Started).TotalMilliseconds) });
        Current = null;
        Save(t, true);
        Changed?.Invoke(t);
    }

    // ---- Storage

    private void Touch()
    {
        if (Current is null) return;
        Save(Current, false);
        Changed?.Invoke(Current);
    }

    private void Save(TaskTrace t, bool now)
    {
        if (!now && Environment.TickCount64 - lastSave < 1500) return;
        lastSave = Environment.TickCount64;
        try
        {
            Directory.CreateDirectory(folder);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(t, Json);
            string path = Path.Combine(folder, t.Id + ".json");
            File.WriteAllBytes(path + ".tmp", json);
            File.Move(path + ".tmp", path, true);
            sizes[t.Id] = json.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Info("trace", "Couldn't save: " + e.Message); }
    }

    /// Deletes the oldest tasks above the limit. Call after the limit changed.
    public void Prune()
    {
        bool any = false;
        while (tasks.Count > Math.Max(1, limit()) && tasks[^1] != Current) { Delete(tasks[^1]); any = true; }
        if (any) Changed?.Invoke(null);
    }

    /// Deletes every saved task except the one that is running.
    public void DeleteAll()
    {
        foreach (var t in tasks.Where(t => t != Current).ToList()) Delete(t);
        Changed?.Invoke(null);
    }

    private void Delete(TaskTrace t)
    {
        try { File.Delete(Path.Combine(folder, t.Id + ".json")); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Info("trace", e.Message); }
        tasks.Remove(t);
        sizes.Remove(t.Id);
    }

    public static string SizeText(long bytes) => bytes < 1024 ? $"{bytes} bytes" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0} KB" : $"{bytes / 1024.0 / 1024:0.0} MB";
}
