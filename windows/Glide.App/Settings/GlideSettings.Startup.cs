using System.IO;
using System.Security;
using Glide.Core;
using Microsoft.Win32;

namespace Glide.App.Settings;

public sealed partial class GlideSettings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// Read from and written to the registry, not settings.json: the user can change it in Task Manager.
    public bool StartWithWindows
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue("Wlide") is string || key?.GetValue("Glide") is string;
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException) { return false; }
        }
        set
        {
            if (value == StartWithWindows || Environment.ProcessPath is not { } exe) return;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value) key.SetValue("Wlide", $"\"{exe}\"");
                else key.DeleteValue("Wlide", false);
                key.DeleteValue("Glide", false); // from before the rename
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
            {
                Log.Info("settings", "Couldn't change the startup entry: " + e.Message);
                return;
            }
            Changed?.Invoke();
        }
    }

    /// Points an existing startup entry at this program: it may have been moved, updated, or still be called Glide.
    public void RepairStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key is null || Environment.ProcessPath is not { } exe || (key.GetValue("Wlide") ?? key.GetValue("Glide")) is not string) return;
            key.SetValue("Wlide", $"\"{exe}\"");
            key.DeleteValue("Glide", false);
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException) { Log.Info("settings", e.Message); }
    }
}
