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
                return key?.GetValue("Glide") is string;
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException) { return false; }
        }
        set
        {
            if (value == StartWithWindows || Environment.ProcessPath is not { } exe) return;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value) key.SetValue("Glide", $"\"{exe}\"");
                else key.DeleteValue("Glide", false);
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
            {
                Log.Info("settings", "Couldn't change the startup entry: " + e.Message);
                return;
            }
            Changed?.Invoke();
        }
    }
}
