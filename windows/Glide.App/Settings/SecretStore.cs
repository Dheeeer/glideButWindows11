using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Glide.Core;

namespace Glide.App.Settings;

/// API keys per `ModelPreset` id, kept in Windows Credential Manager and cached after the first read.
/// UI thread only. Values are never logged.
public sealed class SecretStore
{
    public event Action? Changed;

    /// Values read successfully ("" = no credential). A failed read is never cached.
    private readonly Dictionary<string, string> cache = [];
    /// When reading last failed; retried after a few seconds, not on every request of one turn.
    private readonly Dictionary<string, long> readFailures = [];

    /// Debug builds only: a release build ignores the variable, so an inherited value can never quietly
    /// send real tasks to someone else's account.
#if DEBUG
    public static bool AllowsEnvironmentOverride => true;
#else
    public static bool AllowsEnvironmentOverride => false;
#endif

    /// GLIDE_<PRESET>_API_KEY, e.g. GLIDE_CUSTOM_OPENAI_API_KEY.
    public static string EnvironmentVariable(string presetId) => $"GLIDE_{presetId.ToUpperInvariant().Replace('-', '_')}_API_KEY";

    private static string? OverrideKey(string presetId) => AllowsEnvironmentOverride
        && Environment.GetEnvironmentVariable(EnvironmentVariable(presetId))?.Trim() is { Length: > 0 } v ? v : null;

    public string Key(string presetId)
    {
        if (OverrideKey(presetId) is { } env) return env;
        if (cache.TryGetValue(presetId, out var cached)) return cached;
        if (readFailures.TryGetValue(presetId, out var at) && Environment.TickCount64 - at < 5000) return "";
        if (Read(presetId) is not { } value)
        {
            readFailures[presetId] = Environment.TickCount64;
            return "";
        }
        readFailures.Remove(presetId);
        return cache[presetId] = value;
    }

    public bool HasKey(string presetId) => Key(presetId).Length > 0;
    public bool ReadFailed(string presetId) => OverrideKey(presetId) is null && !cache.ContainsKey(presetId) && readFailures.ContainsKey(presetId);
    public bool KeyIsFromEnvironment(string presetId) => OverrideKey(presetId) is not null;

    /// Saves (or, when empty, removes) the key. False if Windows refused.
    public bool SetKey(string value, string presetId)
    {
        var trimmed = value.Trim();
        bool ok = trimmed.Length == 0 ? Delete(presetId) : Write(presetId, trimmed);
        if (ok)
        {
            cache[presetId] = trimmed;
            readFailures.Remove(presetId);
        }
        Changed?.Invoke();
        return ok;
    }

    // ---- Credential Manager

    private const int Generic = 1, PersistLocalMachine = 2, NotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags, Type;
        public string TargetName;
        public string? Comment;
        public FILETIME LastWritten;
        public int CredentialBlobSize;
        public nint CredentialBlob;
        public int Persist, AttributeCount;
        public nint Attributes;
        public string? TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref Credential credential, int flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, int type, int flags, out nint credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, int type, int flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint buffer);

    private static string Target(string presetId) => "Glide/" + presetId;

    /// "" when there is no credential, null when the read failed.
    private static string? Read(string presetId)
    {
        if (!CredReadW(Target(presetId), Generic, 0, out var pointer))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == NotFound) return "";
            Log.Info("keys", $"Reading the {presetId} credential failed: {error}");
            return null;
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var bytes = new byte[credential.CredentialBlobSize];
            if (bytes.Length > 0) Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally { CredFree(pointer); }
    }

    private static bool Write(string presetId, string value)
    {
        var bytes = Encoding.Unicode.GetBytes(value);
        var blob = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = Generic, TargetName = Target(presetId), CredentialBlob = blob, CredentialBlobSize = bytes.Length,
                Persist = PersistLocalMachine, UserName = "Glide",
            };
            if (CredWriteW(ref credential, 0)) return true;
            Log.Info("keys", $"Saving the {presetId} credential failed: {Marshal.GetLastPInvokeError()}");
            return false;
        }
        finally
        {
            for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(blob, i, 0); // Not null-terminated.
            Array.Clear(bytes);
            Marshal.FreeCoTaskMem(blob);
        }
    }

    private static bool Delete(string presetId) =>
        CredDeleteW(Target(presetId), Generic, 0) || Marshal.GetLastPInvokeError() == NotFound;
}
