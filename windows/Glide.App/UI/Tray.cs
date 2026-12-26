using System.Drawing;
using System.Windows.Forms;

namespace Glide.App.UI;

/// The notification-area icon and its menu.
internal sealed class Tray : IDisposable
{
    private readonly NotifyIcon icon;
    private readonly ToolStripMenuItem show, stop;
    private Icon idle = null!, busy = null!;
    private readonly ToolStripMenuItem quit;
    private bool working;

    public Tray(string hotKey, Action onShow, Action onStop, Action onNew, Action onSettings, Action onSetup, Action onQuit)
    {
        var menu = new ContextMenuStrip();
        quit = new("", null, (_, _) => onQuit());
        show = new("", null, (_, _) => onShow()) { ShortcutKeyDisplayString = hotKey };
        stop = new("Stop task", null, (_, _) => onStop()) { Enabled = false, ShortcutKeyDisplayString = "Esc, Esc" };
        menu.Items.AddRange([show, stop, new ToolStripMenuItem("New conversation", null, (_, _) => onNew()), new ToolStripSeparator(),
            new ToolStripMenuItem("Settings…", null, (_, _) => onSettings()), new ToolStripMenuItem("Setup guide…", null, (_, _) => onSetup()), new ToolStripSeparator(),
            quit]);
        icon = new NotifyIcon { ContextMenuStrip = menu };
        Rebrand();
        icon.Visible = true;
        Brand.Changed += Rebrand;
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) onShow(); };
    }

    public string HotKey { set => show.ShortcutKeyDisplayString = value; }

    public bool Busy
    {
        set
        {
            working = value;
            stop.Enabled = value;
            Update();
        }
    }

    private void Update()
    {
        icon.Icon = working ? busy : idle;
        icon.Text = working ? $"{Brand.Name} is working" : Brand.Name;
    }

    private void Rebrand()
    {
        show.Text = $"Show {Brand.Name}".Replace("&", "&&");
        quit.Text = $"Quit {Brand.Name}".Replace("&", "&&");
        using var bmp = Brand.SmallBitmap(SystemInformation.SmallIconSize.Width);
        idle = Icon.FromHandle(bmp.GetHicon());
        busy = Badge(bmp);
        Update();
    }

    private static Icon Badge(Bitmap bmp)
    {
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float r = bmp.Width * 0.44f;
            g.FillEllipse(Brushes.White, bmp.Width - r, bmp.Height - r, r, r);
            g.FillEllipse(Brushes.LimeGreen, bmp.Width - r + 1, bmp.Height - r + 1, r - 2, r - 2);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose() { Brand.Changed -= Rebrand; icon.Visible = false; icon.Dispose(); }
}
