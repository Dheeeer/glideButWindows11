using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glide.Core;

public enum WindowKind { App, Folder, File, Web }
public enum WindowState { Normal, Maximized, Minimized }

/// A window as it was when the user asked to remember it.
public sealed class RememberedWindow
{
    public string App { get; init; } = "";
    public string AppId { get; init; } = "";
    public string Title { get; init; } = "";
    public WindowKind Kind { get; init; }
    /// The folder, file or web address it showed. Null when only the app is known.
    public string? Target { get; init; }
    public string? Exe { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public WindowState State { get; init; }

    public string Description => Kind == WindowKind.App ? Title.Length > 0 && Title != App ? $"{App}: {Title}" : App : $"{App}: {Target}";
}

/// Something the user asked to remember: a note, or the open windows.
public sealed class MemoryEntry
{
    /// What the AI calls it.
    public int Number { get; init; }
    public DateTime Created { get; init; } = DateTime.Now;
    public string Title { get; init; } = "";
    public string Text { get; init; } = "";
    /// Never deleted automatically.
    public bool Pinned { get; set; }
    /// Front to back.
    public List<RememberedWindow> Windows { get; init; } = [];
}

/// What the user asked to remember, one small JSON file each, only on this PC. Used on the UI thread.
public sealed class MemoryStore
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly string folder;
    private readonly List<MemoryEntry> items = [];
    private readonly Dictionary<int, long> sizes = [];

    /// Newest first.
    public IReadOnlyList<MemoryEntry> Items => items;
    public long Bytes => sizes.Values.Sum();
    public event Action? Changed;

    public MemoryStore(string folder)
    {
        this.folder = folder;
        try
        {
            if (Directory.Exists(folder))
                foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
                    try
                    {
                        if (JsonSerializer.Deserialize<MemoryEntry>(File.ReadAllText(file), Json) is not { Number: > 0 } m || file != PathOf(m)) continue;
                        items.Add(m);
                        sizes[m.Number] = new FileInfo(file).Length;
                    }
                    catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Info("memory", e.Message); }
        items.Sort((a, b) => b.Created.CompareTo(a.Created) is not 0 and var c ? c : b.Number.CompareTo(a.Number));
    }

    private string PathOf(MemoryEntry m) => Path.Combine(folder, m.Number.ToString(CultureInfo.InvariantCulture) + ".json");
    public MemoryEntry? Get(int number) => items.FirstOrDefault(m => m.Number == number);

    /// Throws an IOException when it can't be saved: a memory that is gone after a restart is worse than none.
    public MemoryEntry Add(string text, string title = "", IReadOnlyList<RememberedWindow>? windows = null, DateTime? at = null)
    {
        if (title.Length == 0)
            title = windows is null ? text : $"{windows.Count} {(windows.Count == 1 ? "window" : "windows")}: {string.Join(", ", windows.Select(w => w.App).Distinct())}";
        var m = new MemoryEntry { Number = items.Count == 0 ? 1 : items.Max(i => i.Number) + 1, Created = at ?? DateTime.Now, Title = title.TruncatedForDisplay(100), Text = text, Windows = [.. windows ?? []] };
        Save(m);
        items.Insert(0, m);
        Changed?.Invoke();
        return m;
    }

    private void Save(MemoryEntry m)
    {
        try
        {
            Directory.CreateDirectory(folder);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(m, Json);
            File.WriteAllBytes(PathOf(m) + ".tmp", json);
            File.Move(PathOf(m) + ".tmp", PathOf(m), true);
            sizes[m.Number] = json.Length;
        }
        catch (UnauthorizedAccessException e) { throw new IOException(e.Message, e); }
    }

    public void SetPinned(MemoryEntry m, bool pinned)
    {
        if (m.Pinned == pinned || !items.Contains(m)) return;
        m.Pinned = pinned;
        try { Save(m); } catch (IOException e) { Log.Info("memory", "Couldn't save: " + e.Message); }
        Changed?.Invoke();
    }

    public void Delete(IEnumerable<MemoryEntry> which)
    {
        foreach (var m in which.ToList())
        {
            try { File.Delete(PathOf(m)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Info("memory", e.Message); continue; }
            items.Remove(m);
            sizes.Remove(m.Number);
        }
        Changed?.Invoke();
    }

    /// The oldest unpinned memories above the limit. Pinned ones don't count.
    public IReadOnlyList<MemoryEntry> Overdue(int limit) => [.. items.Where(m => !m.Pinned).Skip(Math.Max(1, limit))];

    /// Memories that contain all the words, newest first.
    public IReadOnlyList<MemoryEntry> Find(string words)
    {
        string[] w = words.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        return w.Length == 0 ? [] : [.. items.Where(m => w.All(x => (m.Title + " " + m.Text + " " + string.Join(" ", m.Windows.Select(v => v.Description))).Contains(x, StringComparison.CurrentCultureIgnoreCase)))];
    }

    // ---- For the AI

    private const int Listed = 20;

    private static string When(DateTime t, DateTime now) => (t.Date == now.Date ? "today" : t.Date == now.Date.AddDays(-1) ? "yesterday" : t.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture)) + t.ToString(" HH:mm", CultureInfo.InvariantCulture);

    /// The list a task starts with: titles only, pinned ones and the newest. "" without memories.
    public string Summary(DateTime? at = null)
    {
        if (items.Count == 0) return "";
        var now = at ?? DateTime.Now;
        var shown = items.Where(m => m.Pinned).Take(Listed).Concat(items.Where(m => !m.Pinned)).Take(Listed).OrderByDescending(m => m.Created).ToList();
        var lines = shown.Select(m => $"[{m.Number}] {When(m.Created, now)}: {(m.Windows.Count > 0 ? "windows: " : "")}{ObservationFormatter.Clean(m.Title, 100)}{(m.Text.Length > 100 ? " (more: recall it)" : "")}").ToList();
        if (items.Count > shown.Count) lines.Add($"and {items.Count - shown.Count} older ones: recall \"word\" finds them");
        return $"<memories today=\"{now.ToString("ddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}\">\n{string.Join("\n", lines)}\n</memories>";
    }

    /// Everything in one memory.
    public static string Details(MemoryEntry m, DateTime? at = null)
        => $"memory [{m.Number}], {When(m.Created, at ?? DateTime.Now)}: " + (m.Windows.Count == 0 ? $"\"{ObservationFormatter.Clean(m.Text, 2000)}\""
            : string.Join("; ", m.Windows.Take(30).Select(w => ObservationFormatter.Clean(w.Description, 120))) + $". `reopen {m.Number}` opens them all, where they were");
}
