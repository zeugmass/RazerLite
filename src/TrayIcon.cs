using System.Drawing;
using WF = System.Windows.Forms;

namespace RazerLite;

/// <summary>
/// Sistem tepsisi ikonu ve koyu temali sag tik menusu.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly WF.NotifyIcon _icon;
    private readonly WF.ContextMenuStrip _menu;
    private readonly WF.ToolStripMenuItem _profilesHeader;
    private readonly WF.ToolStripMenuItem _autostartItem;
    private readonly WF.ToolStripMenuItem _minimizeItem;
    private readonly WF.ToolStripMenuItem _widgetItem;
    private readonly WF.ToolStripMenuItem _widgetShowItem;
    private readonly List<WF.ToolStripItem> _profileItems = new();

    public event Action? ShowRequested;
    public event Action? ExitRequested;
    public event Action<int>? ProfileRequested;
    public event Action<bool>? AutostartToggled;
    public event Action<bool>? MinimizeToTrayToggled;
    public event Action<bool>? TaskbarWidgetToggled;
    public event Action<TaskbarFields>? TaskbarFieldToggled;

    public TrayIcon(Icon icon, string title)
    {
        _menu = new ToolWindowMenu
        {
            Renderer = new DarkRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Segoe UI", 9.5f),
        };

        var show = new WF.ToolStripMenuItem("Göster");
        show.Click += (_, _) => ShowRequested?.Invoke();
        _menu.Items.Add(show);
        _menu.Items.Add(new WF.ToolStripSeparator());

        _profilesHeader = new WF.ToolStripMenuItem("Profiller") { Enabled = false };
        _menu.Items.Add(_profilesHeader);
        _menu.Items.Add(new WF.ToolStripSeparator());

        var widgetMenu = new ToolWindowDropDownMenu
        {
            Renderer = new DarkRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = _menu.Font,
        };
        _widgetShowItem = new WF.ToolStripMenuItem("Görev çubuğunda göster");
        _widgetShowItem.Click += (_, _) => TaskbarWidgetToggled?.Invoke(!_widgetShowItem.Checked);
        widgetMenu.Items.Add(_widgetShowItem);
        widgetMenu.Items.Add(new WF.ToolStripSeparator());
        foreach (var (label, field) in new[]
                 {
                     ("DPI", TaskbarFields.Dpi),
                     ("Polling hızı", TaskbarFields.Polling),
                     ("Şarj", TaskbarFields.Battery),
                 })
        {
            var item = new WF.ToolStripMenuItem(label) { Tag = field };
            item.Click += (_, _) => TaskbarFieldToggled?.Invoke(field);
            widgetMenu.Items.Add(item);
        }

        _widgetItem = new WF.ToolStripMenuItem("Görev çubuğu göstergesi") { DropDown = widgetMenu };
        _menu.Items.Add(_widgetItem);

        _autostartItem = new WF.ToolStripMenuItem("Windows ile başlat") { CheckOnClick = true };
        _autostartItem.CheckedChanged += (_, _) => AutostartToggled?.Invoke(_autostartItem.Checked);
        _menu.Items.Add(_autostartItem);

        _minimizeItem = new WF.ToolStripMenuItem("Kapatınca tepsiye küçült") { CheckOnClick = true };
        _minimizeItem.CheckedChanged += (_, _) => MinimizeToTrayToggled?.Invoke(_minimizeItem.Checked);
        _menu.Items.Add(_minimizeItem);

        _menu.Items.Add(new WF.ToolStripSeparator());
        var exit = new WF.ToolStripMenuItem("Çıkış");
        exit.Click += (_, _) => ExitRequested?.Invoke();
        _menu.Items.Add(exit);

        _icon = new WF.NotifyIcon
        {
            Icon = icon,
            Text = title,
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _icon.DoubleClick += (_, _) => ShowRequested?.Invoke();
    }

    /// <summary>Gorev cubugu seridi gorunurken tepsi ikonu gizlenir; menuye seritten ulasilir.</summary>
    public void SetIconVisible(bool visible)
    {
        _icon.Visible = visible;
    }

    public void SetTaskbarWidget(bool shown, TaskbarFields fields)
    {
        _widgetShowItem.Checked = shown;
        foreach (var item in _widgetItem.DropDownItems.OfType<WF.ToolStripMenuItem>())
        {
            if (item.Tag is TaskbarFields field)
            {
                item.Checked = fields.HasFlag(field);
                item.Enabled = shown;
            }
        }
    }

    /// <summary>Menuyu gorev cubugu seridinden acar.</summary>
    public void ShowMenu(Point screen)
    {
        _menu.Show(screen);
        // Menu disari tiklaninca uygulamanin odak kaybindan kapanir; arka plandaki uygulama odagi hic almadigi icin kapanmaz.
        SetForegroundWindow(_menu.Handle);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    public void SetToolTip(string text)
    {
        // NotifyIcon.Text en fazla 127 karakter kabul eder.
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    public void SetChecks(bool autostart, bool minimizeToTray)
    {
        _autostartItem.Checked = autostart;
        _minimizeItem.Checked = minimizeToTray;
    }

    public void SetProfiles(IReadOnlyList<Profile> profiles, IReadOnlyList<HotkeyBinding>? hotkeys = null)
    {
        foreach (var item in _profileItems)
        {
            _menu.Items.Remove(item);
            item.Dispose();
        }

        _profileItems.Clear();

        int insertAt = _menu.Items.IndexOf(_profilesHeader) + 1;
        if (profiles.Count == 0)
        {
            var none = new WF.ToolStripMenuItem("(kayıtlı profil yok)") { Enabled = false };
            _menu.Items.Insert(insertAt, none);
            _profileItems.Add(none);
            return;
        }

        for (int i = 0; i < profiles.Count; i++)
        {
            int slot = i + 1;
            var p = profiles[i];
            var shortcut = hotkeys is null ? "" : HotKeys.Label(hotkeys, slot);
            var item = new WF.ToolStripMenuItem($"{p.Name}  ·  {p.Dpi} DPI / {p.RatesText}")
            {
                ShortcutKeyDisplayString = shortcut == "Yok" ? "" : shortcut,
            };
            item.Click += (_, _) => ProfileRequested?.Invoke(slot);
            _menu.Items.Insert(insertAt + i, item);
            _profileItems.Add(item);
        }
    }

    public void Balloon(string title, string text, int ms = 2500, WF.ToolTipIcon icon = WF.ToolTipIcon.None)
    {
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = text;
        _icon.BalloonTipIcon = icon;
        _icon.ShowBalloonTip(Math.Clamp(ms, 1000, 15000));
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }

    private const int WS_EX_TOOLWINDOW = 0x80;

    /// <summary>One getirilse bile gorev cubugunda dugme acmayan menu.</summary>
    private sealed class ToolWindowMenu : WF.ContextMenuStrip
    {
        protected override WF.CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW;
                return cp;
            }
        }
    }

    private sealed class ToolWindowDropDownMenu : WF.ToolStripDropDownMenu
    {
        protected override WF.CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW;
                return cp;
            }
        }
    }

    private sealed class DarkRenderer : WF.ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors())
        {
        }

        protected override void OnRenderArrow(WF.ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Enabled == false ? Color.FromArgb(140, 140, 140) : Color.White;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Color.White : Color.FromArgb(140, 140, 140);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(WF.ToolStripItemImageRenderEventArgs e)
        {
            using var pen = new Pen(Color.White, 2f);
            var r = e.ImageRectangle;
            e.Graphics.DrawLines(pen, new[]
            {
                new Point(r.Left + 3, r.Top + r.Height / 2),
                new Point(r.Left + r.Width / 2 - 1, r.Bottom - 4),
                new Point(r.Right - 3, r.Top + 3),
            });
        }
    }

    private sealed class DarkColors : WF.ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(0x1E, 0x1E, 0x1E);
        private static readonly Color Hover = Color.FromArgb(0x38, 0x38, 0x38);
        private static readonly Color Line = Color.FromArgb(0x44, 0x44, 0x44);

        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Bg;
        public override Color CheckBackground => Hover;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
    }
}
