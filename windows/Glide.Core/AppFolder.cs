namespace Glide.Core;

/// %LOCALAPPDATA%\Wlide: settings, logs, voice models. The app was called Glide first, so its folder is taken over once.
public static class AppFolder
{
    private static readonly Lazy<string> Folder = new(() => Find(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)));
    public static string Path => Folder.Value;

    internal static string Find(string root)
    {
        string now = System.IO.Path.Combine(root, "Wlide"), before = System.IO.Path.Combine(root, "Glide");
        // Only a real Glide folder is moved, and only while there is no settings file here yet.
        if (File.Exists(System.IO.Path.Combine(now, "settings.json")) || !File.Exists(System.IO.Path.Combine(before, "settings.json"))) return now;
        try
        {
            if (!Directory.Exists(now)) { Directory.Move(before, now); return now; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try // Something in it is in use: at least the settings come along.
        {
            Directory.CreateDirectory(now);
            foreach (string f in new[] { "settings.json", "reasoning-effort.json", "AppNotes.json" })
                if (File.Exists(System.IO.Path.Combine(before, f))) File.Copy(System.IO.Path.Combine(before, f), System.IO.Path.Combine(now, f), false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return now;
    }
}
