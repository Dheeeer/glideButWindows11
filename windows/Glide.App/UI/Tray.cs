using System.Drawing;
using System.Windows.Forms;

namespace Glide.App.UI;

/// The notification-area icon and its menu.
internal sealed class Tray : IDisposable
{
    private readonly NotifyIcon icon;
    private readonly ToolStripMenuItem show, stop;
    private readonly Icon idle, busy;

    public Tray(string hotKey, Action onShow, Action onStop, Action onNew, Action onSettings, Action onSetup, Action onQuit)
    {
        using var s = typeof(Tray).Assembly.GetManifestResourceStream("Glide.ico");
        idle = s is null ? SystemIcons.Application : new Icon(s, SystemInformation.SmallIconSize);
        busy = Badge(idle);
        var menu = new ContextMenuStrip();
        show = new("Show Glide", null, (_, _) => onShow()) { ShortcutKeyDisplayString = hotKey };
        stop = new("Stop task", null, (_, _) => onStop()) { Enabled = false, ShortcutKeyDisplayString = "Esc, Esc" };
        menu.Items.AddRange([show, stop, new ToolStripMenuItem("New conversation", null, (_, _) => onNew()), new ToolStripSeparator(),
            new ToolStripMenuItem("Settings…", null, (_, _) => onSettings()), new ToolStripMenuItem("Setup guide…", null, (_, _) => onSetup()), new ToolStripSeparator(),
            new ToolStripMenuItem("Quit Glide", null, (_, _) => onQuit())]);
        icon = new NotifyIcon { Icon = idle, Text = "Glide", ContextMenuStrip = menu, Visible = true };
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) onShow(); };
    }

    public string HotKey { set => show.ShortcutKeyDisplayString = value; }

    public bool Busy
    {
        set
        {
            icon.Icon = value ? busy : idle;
            icon.Text = value ? "Glide is working" : "Glide";
            stop.Enabled = value;
        }
    }

    private static Icon Badge(Icon b)
    {
        using var bmp = b.ToBitmap();
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float r = bmp.Width * 0.44f;
            g.FillEllipse(Brushes.White, bmp.Width - r, bmp.Height - r, r, r);
            g.FillEllipse(Brushes.LimeGreen, bmp.Width - r + 1, bmp.Height - r + 1, r - 2, r - 2);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose() { icon.Visible = false; icon.Dispose(); }
}
