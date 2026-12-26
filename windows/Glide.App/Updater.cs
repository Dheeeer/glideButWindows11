using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Glide.Core;

namespace Glide.App;

/// Looks for a newer release on the project's GitHub page and installs it.
internal static class Updater
{
    public const string Repository = "Dheeeer/glideButWindows11";
    public const string ReleasesPage = $"https://github.com/{Repository}/releases";
    private const string AssetName = "Wlide-windows-x64.zip", ReadyEvent = @"Local\Wlide.UpdateReady", AfterUpdate = "--after-update";

    /// Where to ask. Tests point it at this PC; nothing else is accepted.
    private static string source = $"https://api.github.com/repos/{Repository}/releases/latest";

    public sealed record Release(Version Version, string Notes, Uri Zip, string Sha256, long Size);
    /// `Message` is shown to the user as is.
    public sealed class UpdateException(string message) : Exception(message);

    private static readonly HttpClient Http = MakeClient();
    private static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Wlide/" + Program.Version);
        return c;
    }

    public static Version Current => Version.Parse(Program.Version);

    public static void UseTestSource(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host == "127.0.0.1") source = url;
    }

    /// The newest release when it is newer than this version, else null.
    public static async Task<Release?> Check()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var r = await Http.GetAsync(source, timeout.Token);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // nothing released yet
        r.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await r.Content.ReadAsStringAsync(timeout.Token));
        if (!Version.TryParse(((string?)json?["tag_name"] ?? "").TrimStart('v'), out var version) || version <= Current) return null;
        var asset = (json!["assets"] as JsonArray)?.FirstOrDefault(a => (string?)a?["name"] == AssetName);
        string digest = (string?)asset?["digest"] ?? "";
        if (asset is null || !digest.StartsWith("sha256:") || !Uri.TryCreate((string?)asset["browser_download_url"], UriKind.Absolute, out var zip)) return null;
        return new(version, ((string?)json["body"] ?? "").Trim(), zip, digest[7..], (long?)asset["size"] ?? 0);
    }

    private static string InstallFolder => Path.GetDirectoryName(Environment.ProcessPath!)!;
    private static string WorkFolder => Path.Combine(Program.DataFolder, "Update");
    private static string OldFolder => Path.Combine(InstallFolder, ".previous");

    /// Downloads and checks the release. Returns the folder with the new files.
    public static async Task<string> Download(Release release, Action<string> progress, CancellationToken ct)
    {
        try
        {
            string probe = Path.Combine(InstallFolder, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException("Wlide can't change the folder it is in. Move it to a folder of your own, or install the new version by hand from the Releases page.");
        }
        try
        {
            if (Directory.Exists(WorkFolder)) Directory.Delete(WorkFolder, true);
            Directory.CreateDirectory(WorkFolder);
            string zip = Path.Combine(WorkFolder, AssetName), files = Path.Combine(WorkFolder, "new");
            using (var r = await Http.GetAsync(release.Zip, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                r.EnsureSuccessStatusCode();
                double total = r.Content.Headers.ContentLength ?? Math.Max(1, release.Size);
                await using var from = await r.Content.ReadAsStreamAsync(ct);
                await using var to = File.Create(zip);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 17];
                long got = 0;
                while (true)
                {
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stall.CancelAfter(TimeSpan.FromSeconds(60));
                    int n = await from.ReadAsync(buffer, stall.Token);
                    if (n == 0) break;
                    await to.WriteAsync(buffer.AsMemory(0, n), ct);
                    hash.AppendData(buffer, 0, n);
                    got += n;
                    progress($"Downloading… {Math.Min(100, (int)(got * 100 / total))}%");
                }
                if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("The download was damaged, so nothing was changed. Try again.");
            }
            progress("Checking the new version…");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, files), ct);
            File.Delete(zip);
            // The new program must at least start and be the version it claims to be.
            string exe = Path.Combine(files, "Wlide.exe");
            if (!File.Exists(exe) || await VersionOf(exe) != release.Version.ToString()) throw new UpdateException("The new version doesn't start on this PC, so nothing was changed.");
            return files;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Log.Info("update", e.ToString());
            throw new UpdateException("The download didn't work: " + (e is OperationCanceledException ? "it stopped making progress" : e.Message) + ". Nothing was changed.");
        }
    }

    private static async Task<string> VersionOf(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            if (p is null) return "";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // the first start is slow while Windows scans it
            try
            {
                string text = await p.StandardOutput.ReadToEndAsync(timeout.Token);
                await p.WaitForExitAsync(timeout.Token);
                return text.Trim();
            }
            catch (OperationCanceledException) { p.Kill(true); return ""; }
        }
        catch (System.ComponentModel.Win32Exception) { return ""; }
    }

    /// Swaps the files, starts the new version and waits until it runs. Call once the app has let go of everything.
    /// When anything goes wrong the old files come back and the old version starts again.
    public static void InstallAndRestart(string newFiles)
    {
        string exe = Environment.ProcessPath!;
        var moved = new List<string>();
        bool swapped = false;
        try
        {
            if (Directory.Exists(OldFolder)) Directory.Delete(OldFolder, true);
            Directory.CreateDirectory(OldFolder).Attributes |= FileAttributes.Hidden;
            // Windows lets a running program be moved, though not overwritten. Files of the user's own stay where they are.
            foreach (string entry in Directory.EnumerateFileSystemEntries(newFiles).Select(e => Path.GetFileName(e)!))
            {
                string here = Path.Combine(InstallFolder, entry);
                if (!Path.Exists(here)) { moved.Add(entry); continue; }
                Move(here, Path.Combine(OldFolder, entry));
                moved.Add(entry);
            }
            Copy(newFiles, InstallFolder);
            swapped = true;
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEvent);
            using var p = Process.Start(new ProcessStartInfo(exe, AfterUpdate) { UseShellExecute = false, WorkingDirectory = InstallFolder });
            for (int i = 0; i < 600 && p is { HasExited: false }; i++) if (ready.WaitOne(100)) return;
            try { p?.Kill(true); p?.WaitForExit(5000); } catch (InvalidOperationException) { }
            throw new IOException("the new version didn't start");
        }
        catch (Exception e)
        {
            Log.Info("update", (swapped ? "Going back: " : "Couldn't swap the files: ") + e);
            foreach (string entry in moved)
                try
                {
                    string here = Path.Combine(InstallFolder, entry), old = Path.Combine(OldFolder, entry);
                    if (Directory.Exists(here)) Directory.Delete(here, true); else File.Delete(here);
                    if (Path.Exists(old)) Move(old, here);
                }
                catch (Exception x) { Log.Info("update", $"Couldn't put back {entry}: {x.Message}"); }
            Process.Start(new ProcessStartInfo(exe, "--update-failed") { UseShellExecute = false, WorkingDirectory = InstallFolder })?.Dispose();
        }
    }

    private static void Move(string from, string to)
    {
        for (int i = 0; ; i++) // a virus scanner may hold a file for a moment
            try { if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to); return; }
            catch (Exception e) when (i < 20 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(150); }
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.EnumerateFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (string d in Directory.EnumerateDirectories(from)) Copy(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// The new version runs: tells the old one it can go.
    public static void ReportReady()
    {
        if (EventWaitHandle.TryOpenExisting(ReadyEvent, out var ready)) using (ready) ready.Set();
    }

    /// Removes what an update left behind, once this version has been running for a while.
    public static async void CleanUpLater()
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        await Task.Run(() =>
        {
            foreach (string f in new[] { OldFolder, WorkFolder })
                try { if (Directory.Exists(f)) Directory.Delete(f, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Info("update", e.Message); }
        });
    }
}
