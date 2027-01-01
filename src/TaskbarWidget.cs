using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace RazerLite;

[Flags]
public enum TaskbarFields
{
    None = 0,
    Dpi = 1,
    Polling = 2,
    Battery = 4,
    All = Dpi | Polling | Battery,
}

/// <summary>
/// Gorev cubugunda bildirim alaninin solunda ikon + DPI / polling gosteren saydam serit.
/// Explorer'in gorev cubuguna cocuk pencere olarak eklenir. Kendi is parcaciginda calisir:
/// capraz surec cocuk pencere iki surecin girdi kuyrugunu baglar, ana is parcacigi takilirsa gorev cubugu takilmasin.
/// </summary>
internal sealed class TaskbarWidget : IDisposable
{
    private const string ClassName = "RazerLiteTaskbarWidget";
    private const uint WmRedraw = 0x8001;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private readonly Icon _icon;
    private readonly object _gate = new();
    // Pencere sinifi surec basina bir kez kaydedilir ve bu isaretciyi tutar; delege surec boyunca yasamali,
    // yoksa serit kapatilip acildiginda Windows toplanmis delegeyi cagirir ve CLR sureci FailFast ile kapatir.
    private static readonly WndProcDelegate s_proc = StaticWndProc;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, TaskbarWidget> s_windows = new();
    private uint _threadId;
    private IntPtr _taskbar;
    private IntPtr _hwnd;
    private Values _values = new(false, null, null, null, false);
    private TaskbarFields _fields = TaskbarFields.All;
    private int _width;
    private int _height;
    private uint _paintedDpi;
    private bool _paintedLight;
    private int _paintedBarHeight;
    private bool _disposed;
    private readonly Thread _measureThread;
    private readonly CancellationTokenSource _cts = new();
    // Gorev cubugu dugmelerinin ekran x araliklari (sol, sag, ...); null = olculemedi.
    private volatile int[]? _buttons;
    private TaskbarButtons? _reader; // yalnizca olcum is parcaciginda
    private bool _compact;
    private int _fullWidth;
    private long _grewAt = long.MinValue / 2; // seridin son genisledigi an

    /// <summary>Seride sol tiklandi. Widget is parcaciginda tetiklenir.</summary>
    public event Action? Clicked;

    /// <summary>Seride sag tiklandi. Widget is parcaciginda tetiklenir.</summary>
    public event Action? MenuRequested;

    /// <summary>
    /// Serit ekranda gorunur oldu / gizlendi (dikey cubuk, Explorer yok). Ilk durum her zaman bildirilir.
    /// Widget is parcaciginda tetiklenir.
    /// </summary>
    public event Action<bool>? ShownChanged;

    private bool? _shown;

    private void SetShown(bool shown)
    {
        if (_shown == shown)
        {
            return;
        }

        _shown = shown;
        ShownChanged?.Invoke(shown);
    }

    public TaskbarWidget(Icon icon)
    {
        _icon = (Icon)icon.Clone();
        _thread = new Thread(Run) { IsBackground = true, Name = "TaskbarWidget" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _started.Wait(2000);

        // UI Automation capraz surec cagridir; pencere is parcacigini bekletmesin diye ayri MTA is parcacigi.
        _measureThread = new Thread(MeasureLoop) { IsBackground = true, Name = "TaskbarWidget.Measure" };
        _measureThread.SetApartmentState(ApartmentState.MTA);
        _measureThread.Start();
    }

    public void SetValues(bool connected, int? dpi, int? hz, int? battery, bool charging)
    {
        var values = new Values(connected, dpi, hz, battery, charging);
        lock (_gate)
        {
            if (_values == values)
            {
                return;
            }

            _values = values;
        }

        PostThreadMessage(_threadId, WmRedraw, IntPtr.Zero, IntPtr.Zero);
    }

    public void SetFields(TaskbarFields fields)
    {
        lock (_gate)
        {
            if (_fields == fields)
            {
                return;
            }

            _fields = fields;
        }

        PostThreadMessage(_threadId, WmRedraw, IntPtr.Zero, IntPtr.Zero);
    }

    private sealed record Values(bool Connected, int? Dpi, int? Hz, int? Battery, bool Charging);

    /// <summary>Satirdaki parca: metin (soluk = birim) ya da pil simgesi.</summary>
    private sealed record Seg(string? Text, bool Muted = false, int? BatteryPct = null, bool Charging = false, bool IsBattery = false);

    private sealed record Column(List<List<Seg>> Lines, bool Center);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        if (_threadId != 0)
        {
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(2000);
        }

        _measureThread.Join(2000);
        _icon.Dispose();
        _started.Dispose();
    }

    private void MeasureLoop()
    {
        SetThreadDpiAwarenessContext(new IntPtr(-4));
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                _buttons = MeasureButtons();
            }
            catch
            {
                _buttons = null;
            }

            _cts.Token.WaitHandle.WaitOne(1500);
        }
    }

    /// <summary>
    /// Baslat, arama ve uygulama dugmeleri (Win11'de XAML, kendi penceresi yok) ekranda nerede.
    /// Cok uygulama acilinca gorev listesi tepsiye kadar uzar; serit bu araliklara gore yer secer.
    /// </summary>
    private int[]? MeasureButtons()
    {
        var bar = _taskbar;
        if (bar == IntPtr.Zero || !IsWindow(bar) || !GetWindowRect(bar, out var br))
        {
            return null;
        }

        var tray = FindWindowEx(bar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(tray, out var tr))
        {
            return null;
        }

        _reader ??= new TaskbarButtons();
        var spans = new List<int>();
        foreach (var (left, top, width, height) in _reader.Read(bar))
        {
            double right = left + width;
            if (width <= 0 || height <= 0 || left < br.Left || right > tr.Left
                || top < br.Top - 1 || top + height > br.Bottom + 1 || width > (br.Right - br.Left) / 2)
            {
                continue;
            }

            spans.Add((int)Math.Floor(left));
            spans.Add((int)Math.Ceiling(right));
        }

        return spans.ToArray();
    }

    /// <summary>
    /// Seridin ekran x konumu: once tepsinin yani, sigmazsa dugmeler arasindaki en sagdaki bos alan
    /// (ortalanmis gorev cubugunda genelde Baslat'in solu).
    /// </summary>
    private int PlaceX(RECT bar, int trayEdge, int gap, int width, out bool fits)
    {
        int preferred = trayEdge - width - gap;
        var b = _buttons;
        if (b is null || b.Length == 0)
        {
            fits = true;
            return preferred;
        }

        var spans = new List<(int L, int R)>();
        for (int i = 0; i + 1 < b.Length; i += 2)
        {
            spans.Add((b[i], b[i + 1]));
        }

        spans.Sort((x, y) => x.L.CompareTo(y.L));
        var free = new List<(int L, int R)>();
        int cursor = bar.Left;
        foreach (var (l, r) in spans)
        {
            if (l > cursor)
            {
                free.Add((cursor, Math.Min(l, trayEdge)));
            }

            cursor = Math.Max(cursor, r);
        }

        if (trayEdge > cursor)
        {
            free.Add((cursor, trayEdge));
        }

        for (int i = free.Count - 1; i >= 0; i--)
        {
            var (l, r) = free[i];
            if (r - l >= width + 2 * gap)
            {
                fits = true;
                return r == trayEdge ? r - width - gap : l + gap;
            }
        }

        fits = false;
        return preferred;
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        // Gorev cubugu Per-Monitor V2'dir; cocuk pencere ayni farkindalikta olmazsa olcek ve konum kayar.
        SetThreadDpiAwarenessContext(new IntPtr(-4));
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_proc),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(IntPtr.Zero, IDC_ARROW),
            lpszClassName = ClassName,
        };
        RegisterClassEx(ref wc);
        _started.Set();

        Tick(true);

        var timer = SetTimer(IntPtr.Zero, IntPtr.Zero, 1000, IntPtr.Zero);
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.hwnd == IntPtr.Zero && msg.message is WM_TIMER or WmRedraw)
            {
                Tick(msg.message == WmRedraw);
                continue;
            }

            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        KillTimer(IntPtr.Zero, timer);
        if (_hwnd != IntPtr.Zero && IsWindow(_hwnd))
        {
            DestroyWindow(_hwnd);
        }

        s_windows.TryRemove(_hwnd, out _);
        _hwnd = IntPtr.Zero;
    }

    private void Tick(bool textChanged)
    {
        try
        {
            if (!Attach())
            {
                SetShown(false);
                return;
            }

            GetClientRect(_taskbar, out var client);
            if (textChanged
                || _paintedDpi != BarDpi()
                || _paintedLight != LightTaskbar()
                || _paintedBarHeight != client.Bottom - client.Top)
            {
                Paint();
            }

            Reposition();
        }
        catch
        {
            // Explorer yeniden baslarken pencereler kaybolabilir; bir sonraki tikte yeniden baglanilir.
        }
    }

    /// <summary>Gorev cubugunu bulur; Explorer yeniden baslamissa pencereyi yeni cubukta olusturur.</summary>
    private bool Attach()
    {
        if (_hwnd != IntPtr.Zero && IsWindow(_hwnd) && IsWindow(_taskbar))
        {
            return true;
        }

        s_windows.TryRemove(_hwnd, out _);
        _hwnd = IntPtr.Zero;
        _paintedDpi = 0;
        _taskbar = FindWindow("Shell_TrayWnd", null);
        if (_taskbar == IntPtr.Zero || FindWindowEx(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null) == IntPtr.Zero)
        {
            return false;
        }

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_NOACTIVATE,
            ClassName,
            "RazerLite",
            WS_CHILD | WS_CLIPSIBLINGS,
            0, 0, 1, 1,
            _taskbar,
            IntPtr.Zero,
            GetModuleHandle(null),
            IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            return false;
        }

        s_windows[_hwnd] = this;
        return true;
    }

    private uint BarDpi()
    {
        uint dpi = GetDpiForWindow(_taskbar);
        return dpi == 0 ? 96 : dpi;
    }

    private static bool LightTaskbar()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
    }

    private void Paint()
    {
        Values values;
        TaskbarFields fields;
        lock (_gate)
        {
            values = _values;
            fields = _fields;
        }

        uint dpi = BarDpi();
        bool light = LightTaskbar();
        float s = dpi / 96f;
        GetClientRect(_taskbar, out var client);
        int barHeight = client.Bottom - client.Top;
        int h = Math.Max(1, Math.Min(barHeight, (int)Math.Round(48 * s)));

        using var font = new Font("Segoe UI Semibold", 11f * s, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        int iconPx = (int)Math.Round(16 * s);
        int gap = (int)Math.Round(7 * s);
        int pad = (int)Math.Round(6 * s);
        float colGap = 10 * s;
        float segGap = 4 * s;
        var batterySize = new SizeF(15 * s, 8 * s);
        var columns = BuildColumns(values, fields, _compact);

        using var bmp = new Bitmap(1, 1);
        float[] colWidths;
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            colWidths = columns.Select(c => c.Lines.Max(l => LineWidth(g, Widest(l), font, format, batterySize, segGap))).ToArray();
        }

        int w = (int)Math.Ceiling(pad + iconPx + gap + colWidths.Sum() + colGap * (columns.Count - 1) + pad);

        using var canvas = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(canvas))
        {
            // Alfa 0 olan pikseller tiklamayi gecirir; serinin tamami tiklanabilsin diye neredeyse saydam zemin.
            g.Clear(Color.FromArgb(1, 0, 0, 0));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            using (var sized = new Icon(_icon, new Size(iconPx, iconPx)))
            using (var iconBmp = sized.ToBitmap())
            {
                g.DrawImage(iconBmp, new Rectangle(pad, (h - iconPx) / 2, iconPx, iconPx));
            }

            var fore = light ? Color.FromArgb(0x1A, 0x1A, 0x1A) : Color.White;
            var muted = Color.FromArgb(light ? 150 : 165, fore);
            float lineH = font.GetHeight(g);
            float x = pad + iconPx + gap;
            for (int c = 0; c < columns.Count; c++)
            {
                var col = columns[c];
                int n = col.Lines.Count;
                float top = h / 2f - lineH * n / 2f;
                for (int i = 0; i < n; i++)
                {
                    var line = col.Lines[i];
                    float lx = col.Center ? x + (colWidths[c] - LineWidth(g, line, font, format, batterySize, segGap)) / 2f : x;
                    DrawLine(g, line, font, format, lx, top + i * lineH, lineH, batterySize, segGap, fore, muted, s);
                }

                x += colWidths[c] + colGap;
            }
        }

        var bmpOut = canvas;

        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = CreateCompatibleDC(screen);
        IntPtr hbmp = bmpOut.GetHbitmap(Color.FromArgb(0));
        IntPtr old = SelectObject(mem, hbmp);
        try
        {
            var size = new SIZE { cx = w, cy = h };
            var src = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }

        if (w > _width && _shown == true)
        {
            _grewAt = Environment.TickCount64;
        }

        _width = w;
        _height = h;
        _paintedDpi = dpi;
        _paintedLight = light;
        _paintedBarHeight = barHeight;
        if (!_compact)
        {
            _fullWidth = w;
        }
    }

    private static List<Column> BuildColumns(Values v, TaskbarFields fields, bool compact)
    {
        if (!v.Connected)
        {
            return [new Column([[new Seg("RazerLite")], [new Seg("bağlı değil", Muted: true)]], false)];
        }

        var dpi = new List<Seg> { new(v.Dpi?.ToString() ?? "—") };
        var hz = new List<Seg> { new(v.Hz?.ToString() ?? "—") };
        if (!compact)
        {
            dpi.Add(new(" DPI"));
            hz.Add(new(" Hz"));
        }
        var battery = new List<Seg>
        {
            new(null, BatteryPct: v.Battery, Charging: v.Charging, IsBattery: true),
            new(v.Battery is int p ? $"%{p}" : "—"),
        };

        var lines = new List<List<Seg>>();
        if (fields.HasFlag(TaskbarFields.Dpi)) lines.Add(dpi);
        if (fields.HasFlag(TaskbarFields.Polling)) lines.Add(hz);
        bool showBattery = fields.HasFlag(TaskbarFields.Battery);

        if (lines.Count == 2 && showBattery)
        {
            // Uc alan: DPI / Hz ust uste, pil ayri sutunda simge ustte yuzde altta.
            return
            [
                new Column(lines, false),
                new Column([[battery[0]], [battery[1]]], true),
            ];
        }

        if (showBattery) lines.Add(battery);
        return [new Column(lines, false)];
    }

    /// <summary>
    /// Yer, sayi en az dort haneli ve hep sifirmis gibi ayrilir: 800, 1600 ve 6400 arasinda genislik
    /// ve konum degismez.
    /// </summary>
    private static List<Seg> Widest(List<Seg> line) =>
        line[0].Text is { Length: > 0 } number && number.All(char.IsAsciiDigit)
            ? [new Seg(new string('0', Math.Max(4, number.Length))), .. line.Skip(1)]
            : line;

    private static float LineWidth(Graphics g, List<Seg> line, Font font, StringFormat format, SizeF battery, float segGap)
    {
        float w = 0;
        for (int i = 0; i < line.Count; i++)
        {
            var seg = line[i];
            w += seg.IsBattery
                ? battery.Width + (i < line.Count - 1 ? segGap : 0)
                : g.MeasureString(seg.Text, font, int.MaxValue, format).Width;
        }

        return w;
    }

    private static void DrawLine(Graphics g, List<Seg> line, Font font, StringFormat format, float x, float y,
        float lineH, SizeF battery, float segGap, Color fore, Color muted, float s)
    {
        using var foreBrush = new SolidBrush(fore);
        using var mutedBrush = new SolidBrush(muted);
        for (int i = 0; i < line.Count; i++)
        {
            var seg = line[i];
            if (seg.IsBattery)
            {
                DrawBattery(g, new RectangleF(x, y + (lineH - battery.Height) / 2f + 0.5f * s, battery.Width, battery.Height),
                    seg.BatteryPct, seg.Charging, fore, s);
                x += battery.Width + (i < line.Count - 1 ? segGap : 0);
                continue;
            }

            g.DrawString(seg.Text, font, seg.Muted ? mutedBrush : foreBrush, x, y, format);
            x += g.MeasureString(seg.Text, font, int.MaxValue, format).Width;
        }
    }

    private static void DrawBattery(Graphics g, RectangleF r, int? pct, bool charging, Color fore, float s)
    {
        float nub = 1.6f * s;
        var body = new RectangleF(r.X, r.Y, r.Width - nub, r.Height);
        float stroke = Math.Max(1f, 1f * s);
        using (var pen = new Pen(fore, stroke))
        using (var path = RoundedRect(body, 2f * s))
        {
            g.DrawPath(pen, path);
        }

        using (var nubBrush = new SolidBrush(fore))
        {
            g.FillRectangle(nubBrush, body.Right + 0.4f * s, r.Y + r.Height * 0.3f, nub - 0.4f * s, r.Height * 0.4f);
        }

        if (pct is not int p)
        {
            return;
        }

        var fill = charging ? Color.FromArgb(0x3D, 0xD6, 0x5B)
            : p <= 20 ? Color.FromArgb(0xFF, 0x5A, 0x4F)
            : fore;
        float inset = stroke + 1f * s;
        var inner = RectangleF.Inflate(body, -inset, -inset);
        inner.Width = Math.Max(1f * s, inner.Width * Math.Clamp(p, 0, 100) / 100f);
        using var fillBrush = new SolidBrush(fill);
        g.FillRectangle(fillBrush, inner);
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void Reposition()
    {
        GetWindowRect(_taskbar, out var bar);
        var tray = FindWindowEx(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (bar.Bottom - bar.Top > bar.Right - bar.Left || tray == IntPtr.Zero || !GetWindowRect(tray, out var tr))
        {
            // Dikey gorev cubugu desteklenmiyor.
            ShowWindow(_hwnd, SW_HIDE);
            SetShown(false);
            return;
        }

        float s = BarDpi() / 96f;
        int gap = (int)Math.Round(2 * s);
        int edge = StepPastOtherWidgets(tr.Left, bar, gap);
        int x = PlaceX(bar, edge, gap, _width, out bool fits);
        if (!_compact && !fits)
        {
            // Hicbir bos alana sigmiyor: birimleri atip daralt.
            _compact = true;
            Paint();
            x = PlaceX(bar, edge, gap, _width, out _);
        }
        else if (_compact)
        {
            // Tam genislik bir miktar payla sigiyorsa geri don; pay olmazsa sinirda gidip gelir.
            PlaceX(bar, edge, gap, _fullWidth + (int)Math.Round(16 * s), out bool roomy);
            if (roomy)
            {
                _compact = false;
                Paint();
                x = PlaceX(bar, edge, gap, _width, out _);
            }
        }

        var p = new POINT { x = x, y = bar.Top };
        ScreenToClient(_taskbar, ref p);
        GetClientRect(_taskbar, out var client);
        int left = p.x;
        int top = Math.Max(0, (client.Bottom - client.Top - _height) / 2);
        if (left < 0)
        {
            ShowWindow(_hwnd, SW_HIDE);
            SetShown(false);
            return;
        }

        GetWindowRect(_hwnd, out var mine);
        var cur = new POINT { x = mine.Left, y = mine.Top };
        ScreenToClient(_taskbar, ref cur);
        bool moved = cur.x != left || cur.y != top || mine.Right - mine.Left != _width || mine.Bottom - mine.Top != _height;
        // Win11'de gorev cubugunun XAML penceresi tum cubugu kaplar; ustumuze gecerse geri one al.
        bool covered = GetWindow(_hwnd, GW_HWNDPREV) != IntPtr.Zero;
        if (moved || covered || !IsWindowVisible(_hwnd))
        {
            SetWindowPos(_hwnd, HWND_TOP, left, top, _width, _height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        SetShown(true);
    }

    /// <summary>
    /// Baska uygulamalarin gorev cubuguna ekledigi seritlerin (or. pil izleyiciler) soluna kayar.
    /// Solumuza yaslanan bir serit, biz genisleyince kisa sure ustumuze biner ve kendisi cekilir; o sirada
    /// onun soluna atlanmaz, yoksa iki serit yer degistirip geri doner. Cekilmezse sure sonunda atlanir.
    /// </summary>
    private int StepPastOtherWidgets(int edge, RECT bar, int gap)
    {
        GetWindowThreadProcessId(_taskbar, out uint explorerPid);
        bool waitForLeft = Environment.TickCount64 - _grewAt < 4000;
        GetWindowRect(_hwnd, out var mine);
        var others = new List<RECT>();
        for (var child = FindWindowEx(_taskbar, IntPtr.Zero, null, null);
             child != IntPtr.Zero;
             child = FindWindowEx(_taskbar, child, null, null))
        {
            if (child == _hwnd || !IsWindowVisible(child))
            {
                continue;
            }

            GetWindowThreadProcessId(child, out uint pid);
            if (pid == explorerPid || !GetWindowRect(child, out var r))
            {
                continue;
            }

            if (waitForLeft && r.Left < mine.Left)
            {
                continue;
            }

            if (r.Right > r.Left && r.Top < bar.Bottom && r.Bottom > bar.Top && r.Right <= bar.Right)
            {
                others.Add(r);
            }
        }

        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var r in others)
            {
                if (r.Left < edge && r.Right > edge - _width - gap)
                {
                    edge = r.Left;
                    changed = true;
                }
            }
        }

        return edge;
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        return s_windows.TryGetValue(hwnd, out var widget)
            ? widget.WndProc(hwnd, msg, wParam, lParam)
            : DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);
            case WM_LBUTTONUP:
                Clicked?.Invoke();
                return IntPtr.Zero;
            case WM_RBUTTONUP:
                MenuRequested?.Invoke();
                return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    // ------------------------------------------------------------------
    // Win32
    // ------------------------------------------------------------------

    private const uint WM_QUIT = 0x0012;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const int MA_NOACTIVATE = 3;
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint ULW_ALPHA = 0x00000002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_HIDE = 0;
    private const uint GW_HWNDPREV = 3;
    private const int IDC_ARROW = 32512;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr instance, int cursor);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hwnd, IntPtr id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, IntPtr pptDst, ref SIZE size,
        IntPtr src, ref POINT pptSrc, uint key, ref BLENDFUNCTION blend, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
}
