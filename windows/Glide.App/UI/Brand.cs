using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Glide.App.Native;
using Glide.App.Settings;
using Glide.Core;

namespace Glide.App.UI;

/// The name and icon the app shows: its own, or the user's.
internal static partial class Brand
{
    private static readonly string IconFile = System.IO.Path.Combine(Program.DataFolder, "icon.png"), ShortcutIcon = System.IO.Path.Combine(Program.DataFolder, "icon.ico");

    public static string Name { get; private set; } = GlideSettings.DefaultName;
    public static bool HasOwnIcon { get; private set; }
    /// 256 pixels, square.
    public static BitmapSource Image { get; private set; } = BuiltIn();
    /// Raised on the UI thread after the name or icon changed.
    public static event Action? Changed;

    [GeneratedRegex(@"\bWlide\b")] private static partial Regex OwnName();

    /// Text written for "Wlide", with the user's name for it.
    public static string T(string text) => Name == GlideSettings.DefaultName ? text : OwnName().Replace(text, Name.Replace("$", "$$"));

    public static void Load(string name)
    {
        try
        {
            if (File.Exists(IconFile)) { Image = Read(IconFile); HasOwnIcon = true; if (!File.Exists(ShortcutIcon)) WriteIco(Image); }
        }
        catch (Exception e) { Log.Info("brand", "Couldn't read the icon: " + e.Message); }
        SetName(name);
    }

    public static void SetName(string name)
    {
        InstantCommands.AssistantName = name;
        if (Name == name) return;
        Name = name;
        Changed?.Invoke();
    }

    /// Uses a picture as the icon. Throws with a message for the user when it can't be read.
    public static void SetIcon(string path)
    {
        BitmapSource picture;
        try { picture = Square(Read(path)); }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or UnauthorizedAccessException or ArgumentException or COMException or OverflowException)
        {
            Log.Info("brand", e.Message);
            throw new InvalidOperationException("That file couldn't be opened as a picture. Pick a PNG, JPG or ICO file.");
        }
        Directory.CreateDirectory(Program.DataFolder);
        File.WriteAllBytes(IconFile, Png(picture));
        WriteIco(picture);
        Image = picture;
        HasOwnIcon = true;
        Changed?.Invoke();
    }

    public static void ResetIcon()
    {
        foreach (string f in new[] { IconFile, ShortcutIcon }) try { File.Delete(f); } catch (IOException) { }
        Image = BuiltIn();
        HasOwnIcon = false;
        Changed?.Invoke();
    }

    private static BitmapSource BuiltIn()
    {
        using var s = typeof(Brand).Assembly.GetManifestResourceStream("Wlide.ico")!;
        return Largest(s);
    }

    private static BitmapSource Read(string path)
    {
        if (new FileInfo(path).Length > 40_000_000) throw new IOException("too large");
        using var s = File.OpenRead(path);
        return Largest(s);
    }

    /// An ICO holds several sizes: the largest one is the best to scale.
    private static BitmapSource Largest(Stream s)
    {
        var f = BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames.MaxBy(f => (long)f.PixelWidth * f.PixelHeight)!;
        f.Freeze();
        return f;
    }

    private static BitmapSource Square(BitmapSource p, int size = 256)
    {
        double scale = Math.Min((double)size / p.PixelWidth, (double)size / p.PixelHeight), w = p.PixelWidth * scale, h = p.PixelHeight * scale;
        var v = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.HighQuality);
        using (var dc = v.RenderOpen()) dc.DrawImage(p, new Rect((size - w) / 2, (size - h) / 2, w, h));
        var r = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        r.Render(v);
        r.Freeze();
        return r;
    }

    private static byte[] Png(BitmapSource p)
    {
        var e = new PngBitmapEncoder();
        e.Frames.Add(BitmapFrame.Create(p));
        using var m = new MemoryStream();
        e.Save(m);
        return m.ToArray();
    }

    /// For the taskbar and the desktop shortcut, which need a file.
    private static void WriteIco(BitmapSource p)
    {
        int[] sizes = [16, 24, 32, 48, 256];
        var images = sizes.Select(s => Png(Square(p, s))).ToArray();
        using var w = new BinaryWriter(File.Create(ShortcutIcon));
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int at = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] % 256)); w.Write((byte)(sizes[i] % 256)); w.Write((short)0); w.Write((short)1); w.Write((short)32); w.Write(images[i].Length); w.Write(at);
            at += images[i].Length;
        }
        foreach (byte[] i in images) w.Write(i);
    }

    /// For the notification area.
    public static Bitmap SmallBitmap(int size)
    {
        using var m = new MemoryStream(Png(Square(Image, size)));
        using var b = new Bitmap(m);
        return new Bitmap(b);
    }

    // ---- The taskbar and the desktop shortcut

    private static string Exe => Environment.ProcessPath ?? "";
    /// Windows remembers names and icons per id, so a changed name or icon gets an id of its own.
    private static string AppUserModelId => Name == GlideSettings.DefaultName && !HasOwnIcon ? "Wlide.App"
        : "Wlide.App." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. System.Text.Encoding.UTF8.GetBytes(Name), .. HasOwnIcon ? Png(Image) : []]))[..12];
    private static string IconLocation => HasOwnIcon && File.Exists(ShortcutIcon) ? ShortcutIcon : Exe;

    /// Gives a window the icon and name, on the taskbar and in its right-click menu too.
    public static void Apply(Window w)
    {
        w.Icon = Image;
        nint h = Theme.Handle(w);
        try
        {
            var iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(h, ref iid, out var store) != 0) return;
            Set(store, 5, AppUserModelId);
            Set(store, 2, $"\"{Exe}\"");
            Set(store, 4, Name);
            Set(store, 3, IconLocation + ",0");
            store.Commit();
        }
        catch (COMException e) { Log.Info("brand", e.Message); }
    }

    /// Puts a shortcut with the name and icon on the desktop. Returns its file name.
    public static string CreateShortcut()
    {
        string name = string.Concat(Name.Split(System.IO.Path.GetInvalidFileNameChars())).Trim(' ', '.');
        if (name.Length == 0) name = GlideSettings.DefaultName;
        string file = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), name + ".lnk");
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(Exe);
        link.SetWorkingDirectory(System.IO.Path.GetDirectoryName(Exe)!);
        link.SetDescription(Name);
        link.SetIconLocation(IconLocation, 0);
        var store = (IPropertyStore)link;
        Set(store, 5, AppUserModelId);
        store.Commit();
        ((IPersistFile)link).Save(file, true);
        return name;
    }

    private static void Set(IPropertyStore store, uint id, string value)
    {
        var key = new PropertyKey { Format = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = id }; // System.AppUserModel.*
        var v = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(value) }; // VT_LPWSTR
        try { store.SetValue(ref key, ref v); } finally { Marshal.FreeCoTaskMem(v.Pointer); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort Type, R1, R2, R3; public nint Pointer, Extra; }
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(nint h, ref Guid iid, out IPropertyStore store);

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint n);
        void GetAt(uint i, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant v);
        void SetValue(ref PropertyKey key, ref PropVariant v);
        void Commit();
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(nint file, int max, nint data, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription(nint name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory(nint dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments(nint args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation(nint path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint h, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
