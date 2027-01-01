using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RazerLite;

public partial class MainWindow : Window
{
    private static readonly string AppTitle = AppInfo.Title;

    private HidWin.Device? _device;
    private bool _busy;
    private bool _scanning;

    // Ek ozellikler
    private readonly Settings _settings;
    private readonly UiChannel _channel;   // tepsi, gorev cubugu seridi ve bildirimler arka plan isleminde
    private readonly string _startPage;
    private readonly TaskCompletionSource<DeviceState> _granted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _mutexDone = new();
    private string? _restoredPath;         // kayitli ayarin geri yazildigi (veya devralinan) baglantinin yolu
    private bool _hiding;                  // pencere gizli; suren islem bitince arka plana devredilecek
    private bool _released;                // fare arka plana devredildi, islem kapaniyor
    private HotKeys? _hotkeys;
    private DpiButtonWatcher? _dpiButtons;
    private int _dpiStepBusy;
    private readonly DispatcherTimer _batteryTimer;
    private readonly DispatcherTimer _dpiTimer;
    private readonly DispatcherTimer _deviceChangeTimer;
    private HwndSource? _hwndSource;
    private bool _started;
    private bool _exiting;
    private bool _syncingUi;
    private int _lastDpi;
    private int _lastHz;
    private Protocol.BatteryInfo? _lastBattery;
    private byte? _linkQuality;
    private bool _needsFullRead;      // son cihaz okumasi eksik kaldi; fare yanit verince tamamla
    private bool _linkReady;          // bu oturumda DPI ve Hz bir kez okundu
    private bool _connectWaitLogged;  // ilk acilista telsiz beklerken logu tekrarlama
    private bool _batteryBusyLogged;  // arka plan pil okumasinda BUSY spam'ini onle
    private bool _dpiPollRunning;     // DPI tusu yoklamasi ust uste binmesin
    private int _capturingHotkey;     // 1..5: bu yuva icin yeni kisayol bekleniyor; 0 = yok
    private Button[] _hotkeyButtons = [];
    private bool _forceReconnect;     // uyku/uyanma sonrasi handle olmus olabilir; path ayni olsa bile yeniden ac
    private int _resumeRetries;       // uyanma sonrasi cihaz henuz yoksa kac kez daha denenecek
    private int _autoRestoreAttempts; // bu baglantida kayitli profil/ayar bir kez geri yazilir
    private long _pollingRestartTick; // Hz yazimi cihazi yeniden numaralandirir; o baglanti geri yukleme dongusu kurmasin
    private int? _lowBatteryWarnedAt; // son uyarinin yapildigi %; sarj/yukselince sifirlanir
    private DeviceProbe.Result? _probe; // son baglantidaki salt-okuma tarama (tanilama raporu icin)
    private bool _lowBatteryDeferLogged;

    private static readonly Brush GreenBrush = new SolidColorBrush(Color.FromRgb(0x6C, 0xC2, 0x5C));
    private static readonly Brush AmberBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0xB0, 0x40));
    private static readonly Brush RedBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x50, 0x50));
    private static readonly Brush DimBrush = new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77));

    internal MainWindow(UiChannel channel, Settings settings, ChannelMessage init)
    {
        InitializeComponent();
        _channel = channel;
        _settings = settings;
        _startPage = init.Text ?? "";
        Title = AppTitle;
        SidebarVersionText.Text = "v" + AppInfo.VersionText;
        AboutVersionText.Text = "Sürüm " + AppInfo.VersionText;

        _batteryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(120) };
        _batteryTimer.Tick += BatteryTimer_Tick;

        // Faredeki DPI tusu uygulamaya haber vermez; gosterge ve "Mevcut" satiri icin DPI'yi sik oku.
        _dpiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _dpiTimer.Tick += DpiTimer_Tick;

        // USB tak/cikar olaylarini toplayip 1 sn sonra tek seferde degerlendir.
        _deviceChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _deviceChangeTimer.Tick += DeviceChangeTimer_Tick;

        _firmwareStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _firmwareStatusTimer.Tick += (_, _) =>
        {
            _firmwareStatusTimer.Stop();
            ShowFirmwareStatus("");
        };

        // Windows kapanirken/oturum kapanirken tepsiye kucultme yerine gercekten kapan.
        Application.Current.SessionEnding += (_, _) => _exiting = true;

        if (init.Log is { Count: > 0 } log)
        {
            DebugBox.AppendText(string.Join(Environment.NewLine, log) + Environment.NewLine);
            DebugBox.ScrollToEnd();
        }

        InitHotkeysAndWatcher();
        BuildHotkeyRows();
        SyncSettingsUi();
        int activeSlot = _settings.ActiveProfile;
        int? active = activeSlot >= 1 && activeSlot <= _settings.Profiles.Count ? activeSlot - 1 : null;
        RefreshProfileUi(active);

        // Sag sutun: gorunen son cihaz karti sol sutunun boyuna kadar uzasin.
        var visibility = DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(UIElement));
        // Kart gizlenince dongle/sarj gorseli bir sonraki gosterimde gecis yapmadan dogru haliyle acilir.
        DongleLedPanel.IsVisibleChanged += (_, e) => _stickArtShown &= (bool)e.NewValue;
        foreach (var card in DeviceCards)
        {
            visibility.AddValueChanged(card, (_, _) => UpdateDeviceCardFill());
        }

        UpdateDeviceCardFill();
        SizeChanged += (_, _) => UpdateUiScale();

        ShowHandedState(init.State);
        RestorePlacement(init.Placement);
        OpenPage(_startPage);
        InitChannel();
    }

    // Tasarim olcusu: bu boyuttan buyuk pencerede (tam ekran) arayuz orantili buyur.
    private const double DesignWidth = 1200, DesignHeight = 930;

    private void UpdateUiScale()
    {
        double s = Math.Max(1, Math.Min(ActualWidth / DesignWidth, ActualHeight / DesignHeight));
        if (RootGrid.LayoutTransform is ScaleTransform current && Math.Abs(current.ScaleX - s) < 0.001)
        {
            return;
        }

        RootGrid.LayoutTransform = s > 1.001 ? new ScaleTransform(s, s) : Transform.Identity;
    }

    private void Log(string text)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {text}{Environment.NewLine}";
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() =>
            {
                DebugBox.AppendText(line);
                DebugBox.ScrollToEnd();
            });
            return;
        }

        DebugBox.AppendText(line);
        DebugBox.ScrollToEnd();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ApplyButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        DpiBox.IsEnabled = !busy;
        PollingBox.IsEnabled = !busy;
        ProfileBox.IsEnabled = !busy;
        SaveProfileButton.IsEnabled = !busy;
        DeleteProfileButton.IsEnabled = !busy;
        WriteStagesButton.IsEnabled = !busy;
        Cursor = busy ? Cursors.Wait : Cursors.Arrow;
    }

    /// <summary>Kablo takiliyken kablolu Hz, dongle ve kablosuzda kablosuz Hz.</summary>
    private bool WiredLink => _device?.Info.Mode == HidWin.LinkMode.Wired;

    private int SelectedHz()
    {
        if (PollingBox.SelectedItem is ComboBoxItem item && item.Tag is not null)
        {
            return Convert.ToInt32(item.Tag);
        }

        return 1000;
    }

    /// <summary>Cihazin bu baglantida destekledigi Hz secenekleri disindakileri pasiflestirir.</summary>
    private void UpdatePollingChoices()
    {
        var supported = _device is null
            ? (IReadOnlyCollection<int>)Protocol.PollToCode.Keys
            : Protocol.SupportedRates(_device);

        foreach (ComboBoxItem item in PollingBox.Items)
        {
            int hz = Convert.ToInt32(item.Tag);
            bool ok = supported.Contains(hz);
            item.IsEnabled = ok;
            item.Content = ok ? $"{hz} Hz" : $"{hz} Hz   (bu bağlantıda yok)";
        }

        if (_device is not null && _device.ExtendedPolling == false)
        {
            Log($"POLLING CAPS -> klasik komut: {string.Join("/", supported.OrderBy(h => h))} Hz");
        }
    }

    /// <summary>Istenen Hz bu baglantida yoksa en yakin desteklenen degeri verir.</summary>
    private int ClampHz(int hz, out int wanted)
    {
        wanted = hz;
        return MouseOps.ClampHz(_device, hz);
    }

    private void SelectHz(int hz)
    {
        foreach (ComboBoxItem item in PollingBox.Items)
        {
            if (Convert.ToInt32(item.Tag) == hz)
            {
                PollingBox.SelectedItem = item;
                return;
            }
        }
    }

    private static string? FindPollingTester()
    {
        var names = new[]
        {
            "PollingRateTesterApp_v1.00.01.exe",
            "PollingRateTesterApp_v1.00.01",
        };

        var dirs = new[]
        {
            AppContext.BaseDirectory,
            Path.GetDirectoryName(Environment.ProcessPath) ?? "",
            Directory.GetCurrentDirectory(),
        };

        foreach (var dir in dirs.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct())
        {
            foreach (var name in names)
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return ExtractEmbeddedTester();
    }

    /// <summary>Exe'ye gomulu test aracini %TEMP%\RazerLite'a cikarir; ayni boyutta kopya varsa onu kullanir.</summary>
    private static string? ExtractEmbeddedTester()
    {
        const string name = "PollingRateTesterApp_v1.00.01.exe";
        using var res = typeof(MainWindow).Assembly.GetManifestResourceStream(name);
        if (res is null)
        {
            return null;
        }

        var dir = Path.Combine(Path.GetTempPath(), "RazerLite");
        var path = Path.Combine(dir, name);
        if (File.Exists(path) && new FileInfo(path).Length == res.Length)
        {
            return path;
        }

        Directory.CreateDirectory(dir);
        using (var file = File.Create(path))
        {
            res.CopyTo(file);
        }
        return path;
    }

    // ------------------------------------------------------------------
    // Baslatma
    // ------------------------------------------------------------------

    private async void Window_ContentRendered(object sender, EventArgs e)
    {
        await StartupAsync();
    }

    private async Task StartupAsync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        Log("WINDOW -> pencere acildi, fare arka plandan devraliniyor");

        // Arka plan suren islemi bitirip fareyi birakana kadar bekle; iki islem ayni anda komut gondermez.
        _channel.Send(Msg.Take);
        var state = await _granted.Task;
        _autoRestoreAttempts = state.RestoreAttempts;
        _pollingRestartTick = state.PollingRestartTick;
        _lowBatteryWarnedAt = state.LowBatteryWarnedAt;
        _restoredPath = state.Path;
        ShowHandedState(state);
        RegisterProfileHotkeys();

        await ConnectAsync();
        MaybeAutoCheckForUpdate();
    }

    /// <summary>Uygun Razer cihazini (kablolu fare > dongle > kablosuz) acar ve okur. Cihaz yoksa bekleme durumuna gecer.</summary>
    private async Task ConnectAsync()
    {
        SetBusy(true);
        try
        {
            _device = await Task.Run(() => HidWin.Open());
            if (!string.Equals(_restoredPath, _device.Path, StringComparison.OrdinalIgnoreCase))
            {
                // Devir sirasinda baska baglantiya gecilmis: kayitli profil bu baglantida yeniden yazilir.
                _autoRestoreAttempts = 0;
                _restoredPath = _device.Path;
            }

            DeviceSubtitle.Text = _device.Info.Title;
            SetLinkIcon(_device.Info.Mode == HidWin.LinkMode.Wired);
            Log($"DEVICE -> {_device.Info.Title} (VID=1532 PID={_device.Pid:X4})");
            Log($"HID CONNECTION -> READY");
            Log($"PATH -> {_device.Path}");
            StartDpiButtons();

            // Salt-okuma tarama: transaction ID / arayuz dogru mu (bilinen cihazlarda tek okuma).
            _probe = await DeviceProbe.RunAsync(_device, Log);
            if (_probe.UsedFallback)
            {
                Log($"PATH -> {_device.Path}");
            }

            // Ilk okuma. Windows acilisinda dongle hemen gorunur, fare telsizi birkac saniye sonra gelir.
            // Synapse bu arada bekleyip kendisi tekrar dener; kullanicidan Yenile istemez.
            _linkReady = false;
            await ReadDeviceAsync(quiet: true);
            _batteryTimer.Interval = _linkReady ? TimeSpan.FromSeconds(120) : TimeSpan.FromSeconds(3);
            _batteryTimer.Start();
            SyncDpiTimer();
        }
        catch (Exception ex)
        {
            _device?.Dispose();
            _device = null;
            EnterWaitingState();
            Log("CONNECT -> " + ex.Message);
            Log("Dongle veya fare kablosu takildiginda otomatik baglanilacak.");
        }
        finally
        {
            SetBusy(false);
        }

        if (_linkReady)
        {
            await RestoreSavedSettingsAsync();
        }
    }

    private void EnterWaitingState()
    {
        _batteryTimer.Stop();
        _dpiTimer.Stop();
        StopDpiButtons();
        _probe = null;
        DeviceSubtitle.Text = "Cihaz bekleniyor…";
        SetLinkIcon(false);
        StatusText.Text = "Cihaz bulunamadı";
        CurrentText.Text = "Dongle'ı veya fare kablosunu tak; otomatik bağlanır.";
        BatteryText.Text = "";
        SetBatteryRing(null);
        LinkText.Text = "";
        _linkReady = false;
        _connectWaitLogged = false;
        _needsFullRead = false;
        StagesHeaderText.Text = "—";
        SleepPanel.Visibility = Visibility.Collapsed;
        _sleepMinutes = null;
        LowPowerPanel.Visibility = Visibility.Collapsed;
        _lowPowerPercent = null;
        SurfacePanel.Visibility = Visibility.Collapsed;
        DongleLedPanel.Visibility = Visibility.Collapsed;
        _firmwareGeneration++;
        _mouseFirmware = null;
        _dongleFirmware = null;
        FirmwareMouseText.Text = "—";
        FirmwareDongleText.Text = "—";
        ShowFirmwareStatus("");
        ResetFirmwareAction();
        FirmwareButton.IsEnabled = false;
        _lastBattery = null;
        _linkQuality = null;
        _lowBatteryWarnedAt = null;
        if (Environment.TickCount64 - _pollingRestartTick > 8000)
        {
            _autoRestoreAttempts = 0;
        }

        UpdateTrayToolTip();
    }

    // ------------------------------------------------------------------
    // USB tak/cikar + uyku/uyanma izleme
    // ------------------------------------------------------------------

    private const int WmDeviceChange = 0x0219;
    private const int WmPowerBroadcast = 0x0218;
    private const int DbtDevNodesChanged = 0x0007;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int PbtApmSuspend = 0x0004;
    private const int PbtApmResumeCritical = 0x0006;
    private const int PbtApmResumeSuspend = 0x0007;
    private const int PbtApmResumeAutomatic = 0x0012;

    private void InitDeviceWatcher()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(DeviceChangeHook);
    }

    private IntPtr DeviceChangeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_hotkeys?.HandleMessage(msg, wParam) == true)
        {
            handled = true;
            return IntPtr.Zero;
        }

        // Fare arka plandayken (devralmadan once, devrettikten sonra) USB ve guc olaylarini o izler.
        if (!OwnsDevice)
        {
            return IntPtr.Zero;
        }

        if (msg == WmPowerBroadcast)
        {
            int ev = wParam.ToInt32();
            if (ev == PbtApmSuspend)
            {
                // Uykuya girerken handle'i hemen birak; uyaninca taze acilir.
                Log("POWER -> uyku / bekletme");
                _batteryTimer.Stop();
                _dpiTimer.Stop();
                StopDpiButtons();
                // Islem suruyorsa tutamak altindan kapatilmaz; uyaninca zorla yeniden baglanilir.
                if (_device is not null && !_busy)
                {
                    _device.Dispose();
                    _device = null;
                }

                return IntPtr.Zero;
            }

            if (ev is PbtApmResumeAutomatic or PbtApmResumeSuspend or PbtApmResumeCritical)
            {
                // USB yigini uyanmadan hemen sonra hazir olmayabilir; 2 sn sonra zorla yeniden baglan.
                Log("POWER -> uyanma, cihaz yeniden baglanacak");
                _resumeRetries = 0;
                ScheduleDeviceScan(forceReconnect: true, delayMs: 2000);
            }

            return IntPtr.Zero;
        }

        if (msg == WmDeviceChange)
        {
            int ev = wParam.ToInt32();
            if (ev is DbtDevNodesChanged or DbtDeviceArrival or DbtDeviceRemoveComplete)
            {
                ScheduleDeviceScan(forceReconnect: false, delayMs: 1000);
            }
        }

        return IntPtr.Zero;
    }

    private void ScheduleDeviceScan(bool forceReconnect, int delayMs)
    {
        if (forceReconnect)
        {
            _forceReconnect = true;
        }

        _deviceChangeTimer.Stop();
        _deviceChangeTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _deviceChangeTimer.Start();
    }

    private async void DeviceChangeTimer_Tick(object? sender, EventArgs e)
    {
        _deviceChangeTimer.Stop();
        _deviceChangeTimer.Interval = TimeSpan.FromSeconds(1);
        if (!OwnsDevice || _exiting)
        {
            return;
        }

        if (_busy || _scanning)
        {
            // Hz degisimi vb. surerken gelen olaylar: bitince tekrar bak.
            _deviceChangeTimer.Start();
            return;
        }

        bool force = _forceReconnect;
        _forceReconnect = false;
        _scanning = true;
        try
        {
            await ScanDevicesAsync(force);
        }
        finally
        {
            _scanning = false;
        }
    }

    private async Task ScanDevicesAsync(bool force)
    {
        List<string> paths;
        try
        {
            paths = await Task.Run(() => HidWin.ListControlPaths());
        }
        catch (Exception ex)
        {
            Log("DEVICE SCAN ERROR -> " + ex.Message);
            if (force && _resumeRetries < 3)
            {
                _resumeRetries++;
                ScheduleDeviceScan(forceReconnect: true, delayMs: 2000);
            }

            return;
        }

        if (_exiting)
        {
            return;
        }

        if (_busy)
        {
            // Liste okunurken bir yazma basladi; cihaz onun altindan kapatilmasin.
            ScheduleDeviceScan(force, 1000);
            return;
        }

        var best = paths.FirstOrDefault();

        if (_device is not null)
        {
            // Hz yazimindan sonra yeniden baglanma zaman asimina ugradiysa tutamak kapali kalir; yol yine listede olur.
            force |= _device.Handle.IsClosed || _device.Handle.IsInvalid;
            bool present = paths.Any(p => string.Equals(p, _device.Path, StringComparison.OrdinalIgnoreCase));
            bool betterWired = best is not null
                && HidWin.Describe(HidWin.PidFromPath(best)).Mode == HidWin.LinkMode.Wired
                && _device.Info.Mode != HidWin.LinkMode.Wired;

            if (!force && present && !betterWired)
            {
                Log($"DEVICE SCAN -> {paths.Count} Razer cihazi, {_device.Info.Title} yerinde; degisiklik yok");
                return;
            }

            Log("========================================");
            if (force)
            {
                Log($"DEVICE CHANGE -> uyanma sonrasi yeniden baglaniyor ({_device.Info.Title})");
            }
            else
            {
                Log(present
                    ? $"DEVICE CHANGE -> kablo takildi, {_device.Info.Title} yerine kablolu fareye geciliyor"
                    : $"DEVICE CHANGE -> {_device.Info.Title} ayrildi");
            }

            _batteryTimer.Stop();
            _dpiTimer.Stop();
            StopDpiButtons();
            _device.Dispose();
            _device = null;
        }

        if (best is null)
        {
            EnterWaitingState();
            Log(force
                ? "DEVICE CHANGE -> uyanma: henuz Razer cihazi yok, bekleniyor"
                : "DEVICE CHANGE -> uygun Razer cihazi yok, bekleniyor");
            if (force && _resumeRetries < 3)
            {
                _resumeRetries++;
                ScheduleDeviceScan(forceReconnect: true, delayMs: 3000);
            }

            return;
        }

        _resumeRetries = 0;
        Log($"DEVICE CHANGE -> baglaniyor: {HidWin.Describe(HidWin.PidFromPath(best)).Title}");
        // Hz yazimi dongle'i yeniden numaralandirir. O olay kayitli profili tekrar tekrar yazmasin.
        bool pollingRestart = _pollingRestartTick != 0 && Environment.TickCount64 - _pollingRestartTick < 8000;
        _pollingRestartTick = 0;
        if (!pollingRestart)
        {
            _autoRestoreAttempts = 0;
        }
        else
        {
            _restoredPath = best;
        }

        await ConnectAsync();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_released)
        {
            return;
        }

        if (!_exiting && _settings.MinimizeToTray)
        {
            // X'e basildi: tepside arka plan kalir, bu islem biter.
            e.Cancel = true;
            _ = HideToTrayAsync();
            return;
        }

        _exiting = true;
        _released = true;
        StopDeviceWork();
        if (_device is not null)
        {
            try
            {
                MouseOps.LeaveDriverModeBlocking(_device);
            }
            catch (Exception ex)
            {
                Log("DEVICE MODE -> normal moda donulemedi: " + ex.Message);
            }
        }

        _device?.Dispose();
        _device = null;
        _channel.Send(Msg.Exit);
        _channel.Drain();
    }

    private void StopDeviceWork()
    {
        _batteryTimer.Stop();
        _dpiTimer.Stop();
        _deviceChangeTimer.Stop();
        _hwndSource?.RemoveHook(DeviceChangeHook);
        _hotkeys?.Dispose();
        _hotkeys = null;
        StopDpiButtons();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
        {
            _wasMaximized = WindowState == WindowState.Maximized;
        }

        if (WindowState == WindowState.Minimized && _settings.MinimizeToTray && IsVisible)
        {
            _ = HideToTrayAsync();
        }
    }

    // ------------------------------------------------------------------
    // Arka plan islemi (tepsi, gorev cubugu seridi) ve devir
    // ------------------------------------------------------------------

    /// <summary>Fare bu islemde mi.</summary>
    private bool OwnsDevice => _granted.Task.IsCompletedSuccessfully && !_released;

    private void InitHotkeysAndWatcher()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            _hotkeys = new HotKeys(hwnd, slot => _ = ApplyProfileAsync(slot, HotkeyLabel(slot)));
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(DeviceChangeHook);
        }
        catch (Exception ex)
        {
            Log("DEVICE WATCHER ERROR -> " + ex.Message);
        }
    }

    private void InitChannel()
    {
        // Guncelleme kilidi arka planda: birakilmasi istenir ve yanit beklenir. Yanit havuz is parcaciginda okunur.
        SingleInstance.RemoteRelease = () =>
        {
            _mutexDone.Reset();
            _channel.Send(Msg.MutexRelease);
            _mutexDone.Wait(5000);
        };
        SingleInstance.RemoteReacquire = () => _channel.Send(Msg.MutexReacquire);

        _channel.Listen(
            message =>
            {
                if (message.Type == Msg.MutexDone)
                {
                    _mutexDone.Set();
                    return;
                }

                Dispatcher.BeginInvoke(() => OnBackgroundMessage(message));
            },
            () => Dispatcher.BeginInvoke(() =>
            {
                // Arka plan beklenmedik bicimde kapandi: fareyi normal moda alip cik.
                if (!_released)
                {
                    ExitFromTray();
                }
            }));
    }

    private void OnBackgroundMessage(ChannelMessage message)
    {
        switch (message.Type)
        {
            case Msg.Granted:
                _granted.TrySetResult(message.State ?? new DeviceState());
                break;
            case Msg.Show:
                ShowFromTray();
                OpenPage(message.Text);
                break;
            case Msg.Profile:
                _ = ApplyProfileAsync(message.Value, "tepsi");
                break;
            case Msg.Autostart:
                SetAutostart(message.Value != 0);
                break;
            case Msg.MinimizeToTray:
                SetMinimizeToTray(message.Value != 0);
                break;
            case Msg.Widget:
                SetTaskbarWidget(message.Value != 0);
                break;
            case Msg.WidgetField:
                ToggleTaskbarField((TaskbarFields)message.Value);
                break;
            case Msg.Exit:
                ExitFromTray();
                break;
            case Msg.Log:
                DebugBox.AppendText(message.Text + Environment.NewLine);
                DebugBox.ScrollToEnd();
                break;
        }
    }

    /// <summary>Ayar dosyasini yazar ve arka plandaki tepsi menusunu / seridi gunceller.</summary>
    private void SaveSettings()
    {
        _settings.Save();
        SendSettings();
    }

    private void SendSettings() =>
        _channel.Send(new ChannelMessage { Type = Msg.Settings, Settings = _settings });

    private DeviceState CurrentState() => new()
    {
        Connected = _device is not null,
        Path = _device?.Path,
        Title = _device?.Info.Title,
        Dpi = _lastDpi,
        Hz = _lastHz,
        Battery = _lastBattery?.Percent,
        Charging = _lastBattery?.Charging == true,
        RestoreAttempts = _autoRestoreAttempts,
        PollingRestartTick = _pollingRestartTick,
        LowBatteryWarnedAt = _lowBatteryWarnedAt,
    };

    /// <summary>Arka planin son bildigi degerler; fare okunana kadar pencere bos gorunmesin.</summary>
    private void ShowHandedState(DeviceState? state)
    {
        if (state is not { Connected: true })
        {
            return;
        }

        DeviceSubtitle.Text = state.Title ?? "";
        _lastDpi = state.Dpi;
        _lastHz = state.Hz;
        if (state.Dpi > 0 && state.Hz > 0)
        {
            DpiBox.Text = state.Dpi.ToString();
            SelectHz(state.Hz);
            CurrentText.Text = $"Mevcut: {state.Dpi} DPI · {state.Hz} Hz";
        }

        if (state.Battery is int pct)
        {
            ShowBattery(new Protocol.BatteryInfo(pct, state.Charging, 0x02));
        }
    }

    private void RestorePlacement(WindowPlacement? placement)
    {
        if (placement is null)
        {
            return;
        }

        StagesExpander.IsExpanded = placement.StagesExpanded;
        OpenPage(placement.Page);

        // Ekran cikarilmis olabilir: baslik cubugu gorunur bir alanda degilse ortada ac.
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (placement.Width >= MinWidth && placement.Height > 0
            && screen.Contains(new Point(placement.Left + placement.Width / 2, placement.Top + 20)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = placement.Left;
            Top = placement.Top;
            Width = placement.Width;
            Height = placement.Height;
        }

        if (placement.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private WindowPlacement CurrentPlacement()
    {
        var bounds = RestoreBounds;
        if (bounds.IsEmpty)
        {
            bounds = new Rect(Left, Top, Width, Height);
        }

        return new WindowPlacement
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = _wasMaximized,
            Page = NavAbout.IsChecked == true ? "about" : NavSettings.IsChecked == true ? "settings" : "home",
            StagesExpanded = StagesExpander.IsExpanded,
        };
    }

    private bool _wasMaximized;

    private void OpenPage(string? page)
    {
        var nav = page switch { "about" => NavAbout, "settings" => NavSettings, "home" => NavHome, _ => null };
        if (nav is not null)
        {
            nav.IsChecked = true;
        }
    }

    /// <summary>
    /// Pencereyi hemen gizler. Suren yazma, indirme veya kaydirici beklemesi bitince fareyi arka plana
    /// birakir ve bu islem kapanir. O arada pencere yeniden istenirse kapanmaktan vazgecilir.
    /// </summary>
    private async Task HideToTrayAsync()
    {
        if (_hiding || _released)
        {
            return;
        }

        _hiding = true;
        Hide();
        if (_capturingHotkey != 0)
        {
            CancelHotkeyCapture();
        }

        // Kaydiricilar yazmadan once 250 ms bekler; bu kadar sure bos kalinca yazilacak bir sey yoktur.
        var idleSince = Environment.TickCount64;
        while (Environment.TickCount64 - idleSince < 350)
        {
            await Task.Delay(50);
            if (!_hiding || _exiting || _released)
            {
                return;
            }

            if (!OwnsDevice || _busy || _dpiStepBusy != 0 || _dpiPollRunning || _scanning || _firmwareBusy || _installingUpdate)
            {
                idleSince = Environment.TickCount64;
            }
        }

        Log("WINDOW -> kapatiliyor, fare arka plana birakiliyor");
        var state = CurrentState();
        if (_forceReconnect)
        {
            state.RestoreAttempts = 0;
        }

        _released = true;
        StopDeviceWork();
        _device?.Dispose();
        _device = null;
        var lines = DebugBox.Text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        _channel.Send(new ChannelMessage
        {
            Type = Msg.Release,
            Settings = _settings,
            State = state,
            Placement = CurrentPlacement(),
            Log = lines.TakeLast(400).ToList(),
        });
        _channel.Drain();
        Application.Current.Shutdown();
    }

    private void ShowFromTray()
    {
        if (_released)
        {
            return;
        }

        _hiding = false;
        // Once Normal: Minimized durumda Show() cagrilirsa StateChanged tetiklenir ve pencere tekrar gizlenir.
        if (WindowState == WindowState.Minimized)
        {
            WindowState = _wasMaximized ? WindowState.Maximized : WindowState.Normal;
        }

        Show();
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ExitFromTray()
    {
        _exiting = true;
        Close();
    }

    private void ToggleTaskbarField(TaskbarFields field)
    {
        var next = _settings.TaskbarWidgetFields ^ field;
        if (next == TaskbarFields.None)
        {
            // Son alan kapatilamaz; seridi kaldirmak icin "gizle" kullanilir.
            return;
        }

        _settings.TaskbarWidgetFields = next;
        SaveSettings();
        Log($"GOREV CUBUGU ALANLARI -> {next}");
    }

    private void SetTaskbarWidget(bool on)
    {
        _settings.ShowTaskbarWidget = on;
        SaveSettings();
        Log($"GOREV CUBUGU SERIDI -> {(on ? "ACIK" : "KAPALI")}");
        SyncSettingsUi();
    }

    /// <summary>Tepsi ipucu ve gorev cubugu seridi arka planda; yeni degerleri ona gonderir.</summary>
    private void UpdateTrayToolTip()
    {
        if (OwnsDevice)
        {
            _channel.Send(new ChannelMessage { Type = Msg.State, State = CurrentState() });
        }
    }

    // ------------------------------------------------------------------
    // Ayarlar (Windows ile baslat / tepsiye kucult)
    // ------------------------------------------------------------------

    private void SyncSettingsUi()
    {
        _syncingUi = true;
        try
        {
            AutostartCheck.IsChecked = _settings.StartWithWindows;
            TrayCheck.IsChecked = _settings.MinimizeToTray;
            TaskbarWidgetCheck.IsChecked = _settings.ShowTaskbarWidget;
            LowBatteryCheck.IsChecked = _settings.LowBatteryWarn;
            AutoUpdateCheck.IsChecked = _settings.AutoCheckUpdates;
            DebugLogSwitch.IsChecked = _settings.ShowDebugLog;
            ApplyDebugLogVisibility(_settings.ShowDebugLog);
            SendSettings();
            RefreshHotkeyUi();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void SetAutostart(bool on)
    {
        if (_syncingUi)
        {
            return;
        }

        try
        {
            Autostart.Set(on);
            _settings.StartWithWindows = on;
            SaveSettings();
            Log($"AUTOSTART -> {(on ? "ACIK" : "KAPALI")}");
        }
        catch (Exception ex)
        {
            Log("AUTOSTART ERROR -> " + ex.Message);
            MessageBox.Show(ex.Message, AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            _settings.StartWithWindows = Autostart.IsEnabled();
        }

        SyncSettingsUi();
    }

    private void SetMinimizeToTray(bool on)
    {
        if (_syncingUi)
        {
            return;
        }

        _settings.MinimizeToTray = on;
        SaveSettings();
        Log($"TEPSIYE KUCULT -> {(on ? "ACIK" : "KAPALI")}");
        SyncSettingsUi();
    }

    private void AutostartCheck_Changed(object sender, RoutedEventArgs e)
    {
        SetAutostart(AutostartCheck.IsChecked == true);
    }

    private void TrayCheck_Changed(object sender, RoutedEventArgs e)
    {
        SetMinimizeToTray(TrayCheck.IsChecked == true);
    }

    private void TaskbarWidgetCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi)
        {
            return;
        }

        SetTaskbarWidget(TaskbarWidgetCheck.IsChecked == true);
    }

    private void LowBatteryCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi)
        {
            return;
        }

        _settings.LowBatteryWarn = LowBatteryCheck.IsChecked == true;
        SaveSettings();
        if (!_settings.LowBatteryWarn)
        {
            _lowBatteryWarnedAt = null;
        }

        Log($"DUSUK PIL UYARISI -> {(_settings.LowBatteryWarn ? "ACIK" : "KAPALI")} (esik %{_settings.LowBatteryPercent})");
    }

    private void DebugLogSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi)
        {
            return;
        }

        bool on = DebugLogSwitch.IsChecked == true;
        _settings.ShowDebugLog = on;
        SaveSettings();
        ApplyDebugLogVisibility(on);
        Log($"DEBUG LOG -> {(on ? "ACIK" : "KAPALI")}");
    }

    /// <summary>Ayarlar sayfasindaki log karti: acikken kalan yuksekligi doldurur.</summary>
    private void ApplyDebugLogVisibility(bool show)
    {
        DebugLogPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DebugSwitchLabel.Text = show ? "Açık" : "Kapalı";
        DebugGapRow.Height = show ? new GridLength(18) : new GridLength(0);
        DebugBodyRow.Height = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private int? _sleepMinutes;
    private int _sleepWriteGeneration;
    private int? _lowPowerPercent;
    private int _lowPowerWriteGeneration;
    private string? _mouseFirmware;
    private string? _dongleFirmware;
    private bool _firmwareBusy;
    private int _firmwareGeneration;
    private readonly DispatcherTimer _firmwareStatusTimer;
    private FirmwareNext _firmwareNext = FirmwareNext.Check;
    private string? _firmwareFileUrl;
    private string? _firmwareFileName;

    private enum FirmwareNext
    {
        Check,
        Download,
    }
    private int _surfaceMm = 2;
    private bool _surfaceAsymmetric;
    private int _surfaceLift = 13;
    private int _surfaceLand = 12;
    private int _surfaceWriteGeneration;

    /// <summary>
    /// Pencere boyutu sabittir (sayfalar arasinda ziplamaz); sadece kucuk ekranda calisma alanina sigdirilir.
    /// </summary>
    private void FitWindowToContent()
    {
        double available = SystemParameters.WorkArea.Height - 24;
        if (MinHeight > available)
        {
            MinHeight = available;
        }

        if (Height > available)
        {
            Height = available;
        }
    }

    /// <summary>
    /// Sayfa icerigi buyudugunde (uyari satiri, asimetrik kaydiricilar, sayfa degisimi) pencere calisma alanina
    /// kadar uzar. Yalnizca icerik buyuyunce tepki verir; kullanici pencereyi elle kucultuyorsa onunla
    /// cekismez, o durumda kaydirma cubugu cikar.
    /// </summary>
    private void PageScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange > 0 && PageScroller.ScrollableHeight > 0.5 && WindowState == WindowState.Normal)
        {
            GrowToFitPage();
        }
    }

    private void GrowToFitPage()
    {
        var work = SystemParameters.WorkArea;
        double target = Math.Min(Math.Ceiling(ActualHeight + PageScroller.ScrollableHeight), work.Height - 24);
        if (target <= ActualHeight + 0.5)
        {
            return;
        }

        Height = target;
        if (Top + Height > work.Bottom)
        {
            Top = Math.Max(work.Top, work.Bottom - Height);
        }
    }

    private FrameworkElement[] DeviceCards => [LowPowerPanel, SurfacePanel, DongleLedPanel];

    /// <summary>
    /// Sag sutundaki kartlardan gorunen son kart sol sutunun boyuna kadar uzar; boylece hangi kartlar
    /// gizli olursa olsun iki sutunun alt kenari ayni cizgide biter.
    /// </summary>
    private void UpdateDeviceCardFill()
    {
        var cards = DeviceCards;
        int last = Array.FindLastIndex(cards, c => c.Visibility == Visibility.Visible);
        for (int i = 0; i < cards.Length; i++)
        {
            bool fill = i == last;
            DeviceCardColumn.RowDefinitions[i].Height = fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            cards[i].VerticalAlignment = fill ? VerticalAlignment.Stretch : VerticalAlignment.Top;
            cards[i].Margin = fill ? new Thickness(0) : new Thickness(0, 0, 0, 16);
        }
    }

    /// <summary>Cihaz durumu kartindaki ikon: kabloluda fis, digerlerinde kablosuz sinyal.</summary>
    private void SetLinkIcon(bool wired)
    {
        LinkIconWired.Visibility = wired ? Visibility.Visible : Visibility.Collapsed;
        LinkIconWireless.Visibility = wired ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------
    // Tek parca ust cubuk
    // ------------------------------------------------------------------

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Windows 11: ozel ust cubuklu pencerede de yuvarlak kose (eski surumlerde etkisiz).</summary>
    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
        FitWindowToContent();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>Normal kapatma: Window_Closing tepsiye kucultme ayarini uygular.</summary>
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ------------------------------------------------------------------
    // Tanilama raporu (GitHub issue'ya yapistirmak icin)
    // ------------------------------------------------------------------

    private string BuildDiagnosticReport()
    {
        static string Shown(UIElement e) => e.Visibility == Visibility.Visible ? "var" : "yok";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("### RazerLite tanılama raporu");
        sb.AppendLine("```");
        sb.AppendLine($"Sürüm      : {AppTitle}");
        sb.AppendLine($"Windows    : {Environment.OSVersion.VersionString} ({(Environment.Is64BitOperatingSystem ? "64" : "32")}-bit)");
        sb.AppendLine($"Zaman      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        if (_device is null)
        {
            sb.AppendLine("Cihaz      : bağlı değil");
        }
        else
        {
            var known = HidWin.KnownDevices.ContainsKey(_device.Pid) ? "listede" : "listede değil";
            sb.AppendLine($"Cihaz      : {_device.Info.Title} (PID {_device.Pid:X4}, {_device.Info.ModeText}, {known})");
            sb.AppendLine($"Yol        : {_device.Path}");
            sb.AppendLine($"Arayüz     : {HidWin.InterfaceOf(_device.Path)}");
            sb.AppendLine($"Tx ID      : 0x{_device.TransactionId:X2}");
            sb.AppendLine($"Firmware   : {_probe?.Firmware ?? "okunamadı"}");
            sb.AppendLine($"Polling    : {(_device.ExtendedPolling switch { true => "genişletilmiş (0x00/0xC0)", false => "klasik (0x00/0x85)", _ => "bilinmiyor" })}");
            sb.AppendLine($"Sürücü modu: {(_device.DriverModeApplied ? "uygulandı" : "uygulanmadı")}");
        }

        sb.AppendLine($"Durum      : {StatusText.Text} | {CurrentText.Text}");
        sb.AppendLine($"Pil        : {BatteryText.Text} {LinkText.Text}".TrimEnd());
        sb.AppendLine($"Özellikler : uyku {Shown(SleepPanel)}, düşük güç {Shown(LowPowerPanel)}, yüzey {Shown(SurfacePanel)}, dongle LED {Shown(DongleLedPanel)}");

        sb.AppendLine();
        sb.AppendLine("Tarama (salt-okuma, firmware 0x00/0x81):");
        if (_probe is null || _probe.Attempts.Count == 0)
        {
            sb.AppendLine("  yapılmadı");
        }
        else
        {
            foreach (var a in _probe.Attempts)
            {
                sb.AppendLine($"  {a.Interface,-6} tx 0x{a.TransactionId:X2} -> {a.Result}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Razer HID yolları (VID 1532):");
        try
        {
            foreach (var path in HidWin.ListRazerPaths())
            {
                sb.AppendLine("  " + path);
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("  listelenemedi: " + ex.Message);
        }

        sb.AppendLine();
        sb.AppendLine("Son log satırları:");
        var lines = DebugBox.Text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines.Skip(Math.Max(0, lines.Length - 60)))
        {
            sb.AppendLine("  " + line);
        }

        sb.AppendLine("```");
        return sb.ToString();
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var report = BuildDiagnosticReport();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(report);
                StatusText.Text = "Tanılama raporu panoya kopyalandı";
                Log("DIAGNOSTICS -> panoya kopyalandi");
                return;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Thread.Sleep(80); // pano baska bir uygulamada kilitli olabilir
            }
        }

        StatusText.Text = "Pano kullanılamadı; tekrar dene";
        Log("DIAGNOSTICS ERROR -> pano kilitli");
    }

    // ------------------------------------------------------------------
    // Program guncellemesi (GitHub Releases, bkz. Updater)
    // ------------------------------------------------------------------

    private Updater.Release? _availableUpdate;
    private bool _updateBusy;
    private bool _installingUpdate;

    private bool _autoUpdateCheckRunning;

    /// <summary>
    /// Ayar aciksa pencere acilinca sessizce denetle; sonuc Hakkinda sayfasinda gorunur. Windows acilisindaki
    /// denetimi ve bildirimi arka plan yapar. Basarisiz denetim birkac kez tekrarlanir.
    /// </summary>
    private async void MaybeAutoCheckForUpdate()
    {
        if (!_settings.AutoCheckUpdates || _autoUpdateCheckRunning)
        {
            return;
        }

        _autoUpdateCheckRunning = true;
        try
        {
            foreach (var delaySeconds in new[] { 0, 30, 120 })
            {
                if (delaySeconds > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                }

                if (_exiting || !_settings.AutoCheckUpdates || await CheckForUpdateAsync(manual: false))
                {
                    return;
                }
            }
        }
        finally
        {
            _autoUpdateCheckRunning = false;
        }
    }

    /// <returns>Denetim tamamlandiysa (yeni surum olsun olmasin) true; ag hatasinda false.</returns>
    private async Task<bool> CheckForUpdateAsync(bool manual)
    {
        if (_updateBusy || _installingUpdate)
        {
            return true;
        }

        _updateBusy = true;
        UpdateCheckButton.IsEnabled = false;
        if (manual)
        {
            UpdateStatusText.Text = "Denetleniyor…";
        }

        try
        {
            var release = await Updater.GetLatestAsync();
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            SaveSettings();

            if (release is null)
            {
                Log("UPDATE -> yayinlanmis surum yok");
                ShowUpdate(null, "Henüz yayınlanmış bir sürüm yok.");
                return true;
            }

            Log($"UPDATE -> son surum {release.Tag}, bu surum {AppInfo.VersionText}");
            if (!Updater.IsNewer(release.Version))
            {
                ShowUpdate(null, $"Güncel: {AppInfo.VersionText} (son sürüm {release.Tag})");
                return true;
            }

            ShowUpdate(release, release.AssetUrl is null
                ? $"Yeni sürüm {release.Tag} var, ama release'e exe eklenmemiş."
                : $"Yeni sürüm mevcut: {release.Tag} (bu sürüm {AppInfo.VersionText})");
            return true;
        }
        catch (Exception ex)
        {
            Log("UPDATE ERROR -> " + ex.Message);
            if (manual)
            {
                UpdateStatusText.Text = "Denetlenemedi: " + ex.Message;
            }

            return false;
        }
        finally
        {
            _updateBusy = false;
            if (!_installingUpdate)
            {
                UpdateCheckButton.IsEnabled = true;
            }
        }
    }

    private void ShowUpdate(Updater.Release? release, string status)
    {
        if (_installingUpdate)
        {
            // Kurulumdan once baslayan denetim simdi bitti; indirme surerken butonu yeniden acmasin.
            return;
        }

        _availableUpdate = release;
        UpdateStatusText.Text = status;
        var shown = release is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateDot.Visibility = shown;
        UpdateActions.Visibility = shown;
        UpdateInstallButton.IsEnabled = release?.AssetUrl is not null;

        var notes = release?.Notes.Trim() ?? "";
        UpdateNotesText.Text = notes.Length > 600 ? notes[..600] + "…" : notes;
        UpdateNotesText.Visibility = notes.Length > 0 ? shown : Visibility.Collapsed;
    }

    private async void UpdateCheckButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdateAsync(manual: true);
    }

    private async void UpdateInstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is not { } release || _installingUpdate)
        {
            return;
        }

        // MessageBox mesaj dongusunu acar; bayrak dialogdan once konmazsa ikinci tiklama
        // ayni indirmeyi bastan baslatir.
        _installingUpdate = true;
        UpdateInstallButton.IsEnabled = false;
        UpdateCheckButton.IsEnabled = false;

        var answer = MessageBox.Show(
            this,
            $"RazerLite {release.Tag} indirilip kurulacak ve program yeniden açılacak.\n\nDevam edilsin mi?",
            AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            _installingUpdate = false;
            UpdateInstallButton.IsEnabled = release.AssetUrl is not null;
            UpdateCheckButton.IsEnabled = true;
            return;
        }

        try
        {
            var progress = new Progress<int>(p =>
            {
                if (!_exiting)
                {
                    UpdateInstallText.Text = $"İndiriliyor… %{p}";
                }
            });
            var path = await Updater.DownloadAsync(release, progress);
            Log($"UPDATE -> {release.Tag} indirildi ve dogrulandi, yeniden baslatiliyor");
            UpdateInstallText.Text = "Yeniden başlatılıyor…";
            _exiting = true;
            Updater.ReplaceAndRestart(path);
            _released = true;
            _channel.Send(Msg.Exit);
            _channel.Drain();
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            _exiting = false;
            _installingUpdate = false;
            Log("UPDATE ERROR -> " + ex.Message + " @ " + Environment.ProcessPath);
            UpdateStatusText.Text = "Güncelleme yapılamadı: " + ex.Message;
            UpdateInstallText.Text = "İndir ve yeniden başlat";
            UpdateInstallButton.IsEnabled = true;
            UpdateCheckButton.IsEnabled = true;
            MessageBox.Show(
                this,
                "Güncelleme kurulamadı.\n\n" + ex.Message,
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdatePageButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = _availableUpdate?.PageUrl ?? AppInfo.RepoUrl + "/releases";
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("LINK ERROR -> " + ex.Message);
        }
    }

    private void AutoUpdateCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi)
        {
            return;
        }

        _settings.AutoCheckUpdates = AutoUpdateCheck.IsChecked == true;
        SaveSettings();
        Log($"OTOMATIK GUNCELLEME DENETIMI -> {(_settings.AutoCheckUpdates ? "ACIK" : "KAPALI")}");
        MaybeAutoCheckForUpdate();
    }

    private void ProjectLinkButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppInfo.RepoUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("LINK ERROR -> " + ex.Message);
        }
    }

    private void StagesExpander_Expanded(object sender, RoutedEventArgs e) => FitWindowToContent();

    private void StagesExpander_Collapsed(object sender, RoutedEventArgs e) => FitWindowToContent();

    // ------------------------------------------------------------------
    // Profiller
    // ------------------------------------------------------------------

    private void RefreshProfileUi(int? selectIndex = null)
    {
        _syncingUi = true;
        try
        {
            ProfileBox.Items.Clear();
            for (int i = 0; i < _settings.Profiles.Count; i++)
            {
                var p = _settings.Profiles[i];
                ProfileBox.Items.Add(new ComboBoxItem
                {
                    Content = $"{i + 1}.  {p.Name}  —  {p.Dpi} DPI / {p.RatesText}",
                    Tag = i,
                    ToolTip = HotkeyLabel(i + 1),
                });
            }

            if (selectIndex is int idx && idx >= 0 && idx < ProfileBox.Items.Count)
            {
                ProfileBox.SelectedIndex = idx;
            }
            else
            {
                ProfileBox.SelectedIndex = -1;
            }

            DeleteProfileButton.IsEnabled = !_busy && ProfileBox.SelectedIndex >= 0;

            RegisterProfileHotkeys();
            RefreshHotkeyUi();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi)
        {
            return;
        }

        DeleteProfileButton.IsEnabled = !_busy && ProfileBox.SelectedIndex >= 0;

        if (ProfileBox.SelectedItem is ComboBoxItem { Tag: int idx } && idx < _settings.Profiles.Count)
        {
            var p = _settings.Profiles[idx];
            DpiBox.Text = p.Dpi.ToString();
            SelectHz(p.RateFor(WiredLink));
            Log($"PROFIL SECILDI -> {p.Name} ({p.Dpi} DPI / {p.RatesText}). Uygulamak icin UYGULA veya {HotkeyLabel(idx + 1)}.");
        }
    }

    private void SaveProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(DpiBox.Text.Trim(), out var dpi) || dpi is < 100 or > 45000)
        {
            MessageBox.Show("DPI 100 ile 45000 arasinda olmalidir.", AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var hz = SelectedHz();
        bool wired = WiredLink;
        int activeHz = ClampHz(hz, out _);

        // Kural: girilen ad mevcut bir profille aynıysa o profil güncellenir, yeni ad yeni profil olur.
        // Secili profil varsa adi varsayilan olarak gelir (Enter = guncelle); farkli ad yaz = yeni profil.
        int? selectedIdx = ProfileBox.SelectedItem is ComboBoxItem { Tag: int idx } && idx < _settings.Profiles.Count ? idx : null;
        bool full = _settings.Profiles.Count >= Settings.MaxProfiles;

        var initial = selectedIdx is int si
            ? _settings.Profiles[si].Name
            : full ? "" : $"Profil {_settings.Profiles.Count + 1}";

        string linkText = wired ? $"kablo {activeHz} Hz" : $"kablosuz {activeHz} Hz";
        var hint = full
            ? $"Profil adı ({dpi} DPI / {linkText}) — {Settings.MaxProfiles} profil dolu, mevcut bir adı yazarsan güncellenir:"
            : $"Profil adı ({dpi} DPI / {linkText}) — yeni ad = yeni profil, mevcut ad = güncelle:";

        var name = PromptWindow.Ask(this, AppTitle, hint, initial);
        if (name is null)
        {
            return;
        }

        int existing = _settings.Profiles.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        int selected;
        if (existing >= 0)
        {
            var kept = _settings.Profiles[existing];
            var updated = new Profile
            {
                Name = name,
                Dpi = dpi,
                Hz = wired ? activeHz : kept.Hz,
                HzWireless = wired ? kept.HzWireless : activeHz,
            };
            _settings.Profiles[existing] = updated;
            selected = existing;
            Log($"PROFIL GUNCELLENDI -> {selected + 1}. {name}: {dpi} DPI / {updated.RatesText}");
        }
        else
        {
            if (full)
            {
                MessageBox.Show(
                    $"En fazla {Settings.MaxProfiles} profil kaydedilebilir. Once bir profili silin veya mevcut bir profilin adini yazarak guncelleyin.",
                    AppTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var created = new Profile
            {
                Name = name,
                Dpi = dpi,
                Hz = wired ? activeHz : activeHz <= 1000 ? activeHz : 1000,
                HzWireless = wired ? 1000 : activeHz,
            };
            _settings.Profiles.Add(created);
            selected = _settings.Profiles.Count - 1;
            Log($"PROFIL KAYDEDILDI -> {selected + 1}. {name}: {dpi} DPI / {created.RatesText} ({HotkeyLabel(selected + 1)})");
        }

        SaveSettings();
        RefreshProfileUi(selected);
    }

    private void DeleteProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileBox.SelectedItem is not ComboBoxItem { Tag: int idx } || idx >= _settings.Profiles.Count)
        {
            return;
        }

        var p = _settings.Profiles[idx];
        var answer = MessageBox.Show(
            $"\"{p.Name}\" profili silinsin mi?",
            AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _settings.Profiles.RemoveAt(idx);
        int removed = idx + 1;
        if (_settings.ActiveProfile == removed)
        {
            _settings.ActiveProfile = 0;
        }
        else if (_settings.ActiveProfile > removed)
        {
            _settings.ActiveProfile--;
        }

        SaveSettings();
        Log($"PROFIL SILINDI -> {p.Name}");
        RefreshProfileUi();
    }

    private async Task ApplyProfileAsync(int slot, string source, bool quiet = false)
    {
        if (slot < 1 || slot > _settings.Profiles.Count)
        {
            return;
        }

        if (_device is null || _busy)
        {
            Log($"PROFIL {slot} ({source}) -> mesgul, atlandi");
            return;
        }

        var p = _settings.Profiles[slot - 1];
        int profileHz = ClampHz(p.RateFor(WiredLink), out _);
        Log($"PROFIL {slot} ({source}) -> {p.Name}: {p.Dpi} DPI / {p.RatesText}");

        DpiBox.Text = p.Dpi.ToString();
        SelectHz(profileHz);
        RefreshProfileUi(slot - 1);

        await ApplyAsync(quiet);

        if (!quiet && _lastDpi == p.Dpi && _lastHz == profileHz)
        {
            _channel.Send(Msg.Balloon, title: AppTitle, text: $"{p.Name} uygulandı: {p.Dpi} DPI · {profileHz} Hz");
        }
    }

    /// <summary>
    /// Fare acilista onboard bellegindeki hizla uyanir (V4 Pro'da sikca 2000 veya 4000).
    /// Son uygulanan profil veya son Uygula, baglanti hazir olunca bir kez yeniden yazilir.
    /// </summary>
    private async Task RestoreSavedSettingsAsync()
    {
        if (_autoRestoreAttempts >= 1 || _device is null || _busy)
        {
            return;
        }

        _autoRestoreAttempts = 1;

        int slot = _settings.ActiveProfile;
        if (slot >= 1 && slot <= _settings.Profiles.Count)
        {
            var p = _settings.Profiles[slot - 1];
            int hz = ClampHz(p.RateFor(WiredLink), out _);
            RefreshProfileUi(slot - 1);
            if (_lastDpi == p.Dpi && _lastHz == hz)
            {
                Log($"PROFIL {slot} -> fare zaten {p.Name}: {p.Dpi} DPI / {hz} Hz");
                return;
            }

            Log($"PROFIL {slot} -> acilista geri yukleniyor ({p.Name}: {p.Dpi} DPI / {hz} Hz)");
            await ApplyProfileAsync(slot, "acilista", quiet: true);
            return;
        }

        if (_settings.LastHz > 0
            && _settings.LastDpi > 0
            && _settings.LastLinkWired == WiredLink
            && (_lastDpi != _settings.LastDpi || _lastHz != _settings.LastHz))
        {
            Log($"SON AYAR -> acilista geri yukleniyor ({_settings.LastDpi} DPI / {_settings.LastHz} Hz)");
            DpiBox.Text = _settings.LastDpi.ToString();
            SelectHz(_settings.LastHz);
            await ApplyAsync(quiet: true);
        }
    }

    private void RememberSuccessfulApply(int dpi, int hz)
    {
        bool wired = WiredLink;
        int slot = 0;
        if (ProfileBox.SelectedItem is ComboBoxItem { Tag: int idx } && idx < _settings.Profiles.Count)
        {
            var p = _settings.Profiles[idx];
            if (p.Dpi == dpi && ClampHz(p.RateFor(wired), out _) == hz)
            {
                slot = idx + 1;
            }
        }

        if (_settings.ActiveProfile == slot
            && _settings.LastDpi == dpi
            && _settings.LastHz == hz
            && _settings.LastLinkWired == wired)
        {
            return;
        }

        _settings.ActiveProfile = slot;
        _settings.LastDpi = dpi;
        _settings.LastHz = hz;
        _settings.LastLinkWired = wired;
        SaveSettings();
        Log(slot > 0
            ? $"PROFIL {slot} -> sonraki acilista geri yuklenecek"
            : $"SON AYAR -> sonraki acilista geri yuklenecek ({dpi} DPI / {hz} Hz)");
    }

    // ------------------------------------------------------------------
    // Pil / baglanti
    // ------------------------------------------------------------------

    /// <param name="background">Zamanlayici okumasi: kisa butce, BUSY'de son deger korunur, log tekrarlanmaz.</param>
    private async Task<bool> ReadBatteryAsync(bool background = false)
    {
        if (_device is null)
        {
            return false;
        }

        try
        {
            var b = await Protocol.GetBatteryAsync(_device, background ? 800 : Protocol.DefaultBudgetMs);
            if (b.Percent is int pct)
            {
                _batteryBusyLogged = false;
                ShowBattery(b);
                Log($"BATTERY -> %{pct}{(b.Charging ? " (sarj)" : "")}");
                UpdateTrayToolTip();
                MaybeWarnLowBattery(pct, b.Charging);
                UpdateDongleArt();
                return true;
            }

            if (background && _lastBattery?.Percent is int keep)
            {
                // Fare o an hareket ediyor / uykuda: bilinen son degeri koru, bir kez logla.
                if (!_batteryBusyLogged)
                {
                    _batteryBusyLogged = true;
                    Log($"BATTERY -> {Protocol.StatusText(b.Status)}; fare mesgul, son deger (%{keep}) korunuyor");
                }

                return false;
            }

            _lastBattery = b;
            BatteryText.Text = "Pil —";
            BatteryText.Foreground = DimBrush;
            SetBatteryRing(null);
            LinkText.Text = "Yanıt vermiyor";
            Log($"BATTERY -> {Transient(b.Status)}");
        }
        catch (Exception ex)
        {
            BatteryText.Text = "Pil —";
            BatteryText.Foreground = DimBrush;
            SetBatteryRing(null);
            LinkText.Text = "Okunamadı";
            Log("BATTERY ERROR -> " + ex.Message);
        }

        UpdateTrayToolTip();
        UpdateDongleArt();
        return false;
    }

    private void ShowBattery(Protocol.BatteryInfo b)
    {
        int pct = b.Percent ?? 0;
        _lastBattery = b;
        BatteryText.Text = $"Pil %{pct}" + (b.Charging ? "  ⚡" : "");
        BatteryText.Foreground = pct >= 50 ? GreenBrush : pct >= _settings.LowBatteryPercent ? AmberBrush : RedBrush;
        SetBatteryRing(pct);
        LinkText.Text = b.Charging ? "Şarj oluyor" : "Bağlı";
    }

    /// <summary>
    /// Baslik karti pil halkasi: yay 12 yonunden saat yonunde yuzde kadar dolar; null = bos halka, "—".
    /// Rengi XAML'da BatteryText.Foreground'a bagli.
    /// </summary>
    private void SetBatteryRing(int? percent)
    {
        const double size = 42, stroke = 4;
        double r = (size - stroke) / 2, c = size / 2;
        BatteryRingText.Text = percent is int p ? p.ToString() : "—";

        if (percent is not int pct || pct <= 0)
        {
            BatteryRingArc.Data = Geometry.Empty;
            return;
        }

        if (pct >= 100)
        {
            BatteryRingArc.Data = new EllipseGeometry(new Point(c, c), r, r);
            return;
        }

        double angle = pct / 100.0 * 2 * Math.PI;
        var end = new Point(c + r * Math.Sin(angle), c - r * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = new Point(c, c - r) };
        figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, pct > 50, SweepDirection.Clockwise, true));
        BatteryRingArc.Data = new PathGeometry(new[] { figure });
    }

    /// <summary>
    /// Esik alti + sarj degil: esikte uyar, sonra her %5 dususte tekrar uyar (or. 20, 15, 10, 5).
    /// Windows bildirimleri kapali olabildigi icin kendi penceremiz kullanilir; tam ekran
    /// oyun/sunumda bir sonraki pil okumasina ertelenir. Sarj baslayinca veya esigin ustune
    /// cikinca sifirlanir.
    /// </summary>
    private void MaybeWarnLowBattery(int percent, bool charging)
    {
        int threshold = _settings.LowBatteryPercent;
        if (charging || percent > threshold)
        {
            _lowBatteryWarnedAt = null;
            return;
        }

        if (!_settings.LowBatteryWarn || (_lowBatteryWarnedAt is int last && percent > last - 5))
        {
            return;
        }

        if (!Notify.CanShowNow())
        {
            if (!_lowBatteryDeferLogged)
            {
                _lowBatteryDeferLogged = true;
                Log($"BATTERY WARN -> %{percent}; tam ekran/kilit ekrani, uyari ertelendi");
            }

            return;
        }

        _lowBatteryDeferLogged = false;
        _lowBatteryWarnedAt = percent;
        Log($"BATTERY WARN -> %{percent} (esik %{threshold})");
        StatusText.Text = $"Düşük pil: %{percent}";
        BatteryText.Foreground = RedBrush;
        _channel.Send(Msg.Toast, title: $"{AppTitle} · Düşük pil", text: $"Fare pili %{percent}. Şarja takmanı öneririm.");
    }

    private async Task ReadTimeToSleepAsync()
    {
        if (_device is null)
        {
            SleepPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var sleep = await Protocol.GetTimeToSleepAsync(_device);
        if (sleep.Seconds is not int seconds)
        {
            Log($"SLEEP -> {Protocol.StatusText(sleep.Status)}");
            SleepPanel.Visibility = Visibility.Collapsed;
            return;
        }

        int minutes = (int)Math.Round(seconds / 60.0);
        minutes = Math.Clamp(minutes, Protocol.SleepMinMinutes, Protocol.SleepMaxMinutes);
        Log(seconds == minutes * 60
            ? $"SLEEP -> {minutes} dk ({seconds} sn)"
            : $"SLEEP -> {seconds} sn (kaydirici {minutes} dk)");
        ShowSleep(minutes);
    }

    private void ShowSleep(int minutes)
    {
        bool wasHidden = SleepPanel.Visibility != Visibility.Visible;
        SleepPanel.Visibility = Visibility.Visible;
        _sleepMinutes = minutes;
        _syncingUi = true;
        try
        {
            SleepSlider.Value = minutes;
            SleepValueText.Text = $"{minutes} dk";
        }
        finally
        {
            _syncingUi = false;
        }

        if (wasHidden)
        {
            FitWindowToContent();
        }
    }

    private async void SleepSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int minutes = (int)Math.Round(SleepSlider.Value);
        if (SleepValueText is not null)
        {
            SleepValueText.Text = $"{minutes} dk";
        }

        if (_syncingUi || _device is null || _sleepMinutes == minutes)
        {
            return;
        }

        int generation = ++_sleepWriteGeneration;
        try
        {
            var started = Environment.TickCount64;
            while (generation == _sleepWriteGeneration)
            {
                await Task.Delay(250);
                if (generation != _sleepWriteGeneration || _syncingUi || _device is null)
                {
                    return;
                }

                if (_busy)
                {
                    if (Environment.TickCount64 - started > 4000)
                    {
                        return;
                    }

                    continue;
                }

                minutes = (int)Math.Round(SleepSlider.Value);
                if (_sleepMinutes == minutes)
                {
                    return;
                }

                await WriteSleepAsync(minutes);
                return;
            }
        }
        catch (Exception ex)
        {
            Log("SLEEP ERROR -> " + ex.Message);
            StatusText.Text = "Boşta uyku yazılamadı";
        }
    }

    private async Task WriteSleepAsync(int minutes)
    {
        if (_device is null)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await Protocol.EnsureDriverModeAsync(_device, Log);
            var status = await Protocol.SetTimeToSleepAsync(_device, minutes);
            Log($"SLEEP SET -> {minutes} dk {Protocol.StatusText(status)}");
            if (!Protocol.IsSuccess(status))
            {
                StatusText.Text = "Boşta uyku yazılamadı";
                await ReadTimeToSleepAsync();
                return;
            }

            var read = await Protocol.GetTimeToSleepAsync(_device);
            if (read.Seconds is int seconds)
            {
                int confirmed = Math.Clamp((int)Math.Round(seconds / 60.0), Protocol.SleepMinMinutes, Protocol.SleepMaxMinutes);
                Log($"SLEEP READBACK -> {seconds} sn");
                ShowSleep(confirmed);
            }
            else
            {
                _sleepMinutes = minutes;
            }

            StatusText.Text = "Boşta uyku uygulandı";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ReadLowPowerAsync()
    {
        if (_device is null)
        {
            LowPowerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var power = await Protocol.GetLowPowerAsync(_device);
        if (power.Percent is not int percent)
        {
            Log($"LOW POWER -> {Protocol.StatusText(power.Status)}");
            LowPowerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        int shown = SnapLowPower(percent);
        Log(shown == percent
            ? $"LOW POWER -> %{percent} (bayt {power.Raw})"
            : $"LOW POWER -> %{percent} (bayt {power.Raw}, kaydirici %{shown})");
        ShowLowPower(shown);
    }

    private static int SnapLowPower(int percent) =>
        Math.Clamp(
            (int)Math.Round(percent / (double)Protocol.LowPowerStep) * Protocol.LowPowerStep,
            Protocol.LowPowerMin,
            Protocol.LowPowerMax);

    private void ShowLowPower(int percent)
    {
        bool wasHidden = LowPowerPanel.Visibility != Visibility.Visible;
        LowPowerPanel.Visibility = Visibility.Visible;
        _lowPowerPercent = percent;
        _syncingUi = true;
        try
        {
            LowPowerSlider.Value = percent;
            LowPowerValueText.Text = $"%{percent}";
        }
        finally
        {
            _syncingUi = false;
        }

        UpdateLowPowerGate();
        if (wasHidden)
        {
            FitWindowToContent();
        }
    }

    private void UpdateLowPowerGate()
    {
        if (LowPowerPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        bool enabled = _lastHz <= 1000;
        LowPowerSlider.IsEnabled = enabled;
        LowPowerWarning.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void LowPowerSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int percent = SnapLowPower((int)Math.Round(LowPowerSlider.Value));
        if (LowPowerValueText is not null)
        {
            LowPowerValueText.Text = $"%{percent}";
        }

        if (_syncingUi || _device is null || !LowPowerSlider.IsEnabled || _lowPowerPercent == percent)
        {
            return;
        }

        int generation = ++_lowPowerWriteGeneration;
        try
        {
            var started = Environment.TickCount64;
            while (generation == _lowPowerWriteGeneration)
            {
                await Task.Delay(250);
                if (generation != _lowPowerWriteGeneration || _syncingUi || _device is null || !LowPowerSlider.IsEnabled)
                {
                    return;
                }

                if (_busy)
                {
                    if (Environment.TickCount64 - started > 4000)
                    {
                        return;
                    }

                    continue;
                }

                percent = SnapLowPower((int)Math.Round(LowPowerSlider.Value));
                if (_lowPowerPercent == percent)
                {
                    return;
                }

                await WriteLowPowerAsync(percent);
                return;
            }
        }
        catch (Exception ex)
        {
            Log("LOW POWER ERROR -> " + ex.Message);
            StatusText.Text = "Düşük güç eşiği yazılamadı";
        }
    }

    private async Task WriteLowPowerAsync(int percent)
    {
        if (_device is null)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await Protocol.EnsureDriverModeAsync(_device, Log);
            var status = await Protocol.SetLowPowerAsync(_device, percent);
            Log($"LOW POWER SET -> %{percent} {Protocol.StatusText(status)}");
            if (!Protocol.IsSuccess(status))
            {
                StatusText.Text = "Düşük güç eşiği yazılamadı";
                await ReadLowPowerAsync();
                return;
            }

            var read = await Protocol.GetLowPowerAsync(_device);
            if (read.Percent is int confirmed)
            {
                Log($"LOW POWER READBACK -> %{confirmed} (bayt {read.Raw})");
                ShowLowPower(SnapLowPower(confirmed));
            }
            else
            {
                _lowPowerPercent = percent;
            }

            StatusText.Text = "Düşük güç eşiği uygulandı";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ReadFirmwareAsync()
    {
        var device = _device;
        if (device is null)
        {
            return;
        }

        int generation = _firmwareGeneration;
        var mouse = await Protocol.GetExtendedFirmwareAsync(device);
        if (generation != _firmwareGeneration)
        {
            return;
        }

        var dock = await Protocol.GetDockFirmwareAsync(device);
        if (generation != _firmwareGeneration)
        {
            return;
        }

        _mouseFirmware = mouse.Version is Protocol.FirmwareVersion mouseVersion ? mouseVersion.Text : null;
        _dongleFirmware = dock.Version is Protocol.FirmwareVersion dockVersion ? dockVersion.Text : null;
        Log(_mouseFirmware is null
            ? $"FIRMWARE -> fare {Protocol.StatusText(mouse.Status)}"
            : $"FIRMWARE -> fare {_mouseFirmware}");
        Log(_dongleFirmware is null
            ? $"FIRMWARE -> dongle {Protocol.StatusText(dock.Status)}"
            : $"FIRMWARE -> dongle {_dongleFirmware}");

        FirmwareMouseText.Text = _mouseFirmware ?? "—";
        FirmwareDongleText.Text = _dongleFirmware ?? "—";
        FirmwareButton.IsEnabled = !_firmwareBusy && (_mouseFirmware is not null || _dongleFirmware is not null);
    }

    private async void FirmwareButton_Click(object sender, RoutedEventArgs e)
    {
        if (_firmwareBusy)
        {
            return;
        }

        if (_firmwareNext == FirmwareNext.Download)
        {
            await DownloadFirmwareAsync();
            return;
        }

        if (_mouseFirmware is null && _dongleFirmware is null)
        {
            return;
        }

        int generation = _firmwareGeneration;
        var mouse = _mouseFirmware;
        var dock = _dongleFirmware;
        var device = _device;
        _firmwareBusy = true;
        FirmwareButton.IsEnabled = false;
        ShowFirmwareStatus("Güncelleme listesi okunuyor…", autoHide: false);
        try
        {
            var offer = await FindFirmwareOfferAsync(device, mouse, dock);
            if (generation != _firmwareGeneration)
            {
                return;
            }

            ApplyFirmwareOffer(mouse, dock, offer);
        }
        catch (Exception ex)
        {
            Log("FIRMWARE -> " + ex.Message);
            if (generation == _firmwareGeneration)
            {
                ResetFirmwareAction();
                ShowFirmwareStatus("Güncelleme listesi okunamadı.", autoHide: true);
            }
        }
        finally
        {
            _firmwareBusy = false;
            FirmwareButton.IsEnabled = _device is not null && (_mouseFirmware is not null || _dongleFirmware is not null);
        }
    }

    private static async Task<Protocol.FirmwareOffer?> FindFirmwareOfferAsync(
        HidWin.Device? device, string? mouse, string? dock)
    {
        if (device is null)
        {
            return null;
        }

        if (Protocol.FirmwareProductForPid(device.Pid) is int direct)
        {
            return await Protocol.GetOfficialFirmwareAsync(direct);
        }

        if (device.Pid != 0x00B3)
        {
            return null;
        }

        foreach (int product in Protocol.DongleMouseProducts)
        {
            var offer = await Protocol.GetOfficialFirmwareAsync(product);
            if (offer is null)
            {
                continue;
            }

            if (mouse is not null && Protocol.SameFirmwareLine(offer.Version, mouse))
            {
                return offer;
            }

            if (mouse is null && dock is not null && Protocol.SameFirmwareLine(offer.Version, dock))
            {
                return offer;
            }
        }

        return null;
    }

    private void ApplyFirmwareOffer(string? mouse, string? dock, Protocol.FirmwareOffer? offer)
    {
        ResetFirmwareAction();
        string? current = mouse;
        if (current is null && dock is not null && offer is not null
            && Protocol.SameFirmwareLine(offer.Version, dock))
        {
            current = dock;
        }

        if (offer is null || current is null)
        {
            Log("FIRMWARE -> yayinlanmis kurulum yok");
            ShowFirmwareStatus("Bu cihaz için sitede kurulum dosyası yok.", autoHide: true);
            return;
        }

        Log($"FIRMWARE -> cihaz {current} / kurulum {offer.Version} sayfa={(offer.SupportPageRead ? "okundu" : "yok")} dosya={(offer.FileUrl is null ? "yok" : "var")}");
        if (!offer.SupportPageRead)
        {
            ShowFirmwareStatus("Kurulum sayfası okunamadı.", autoHide: true);
            return;
        }

        bool newer = Protocol.FirmwareIsNewer(offer.Version, current);
        if (!newer)
        {
            ShowFirmwareStatus($"Cihaz {current}. Sitedeki kurulum {offer.Version}, güncel.", autoHide: true);
            return;
        }

        if (offer.FileUrl is null)
        {
            ShowFirmwareStatus($"Cihaz {current}. Sitedeki kurulum {offer.Version}. Dosya adresi alınamadı.", autoHide: true);
            return;
        }

        _firmwareNext = FirmwareNext.Download;
        _firmwareFileUrl = offer.FileUrl;
        _firmwareFileName = FirmwareFileName(offer.FileUrl);
        FirmwareButtonText.Text = "İndirilecek yeri seç";
        ShowFirmwareStatus(
            $"Cihaz {current}. Sitedeki kurulum {offer.Version}. İndirmeden önce kayıt yerini seçeceksin.",
            autoHide: false);
    }

    private async Task DownloadFirmwareAsync()
    {
        if (_firmwareFileUrl is null || _firmwareFileName is null)
        {
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Firmware kurulumunu kaydet",
            FileName = _firmwareFileName,
            Filter = "Kurulum dosyası|*.exe;*.zip",
            InitialDirectory = FirmwareSaveDirectory(),
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        string? folder = Path.GetDirectoryName(dialog.FileName);
        if (!string.IsNullOrEmpty(folder))
        {
            _settings.FirmwareDirectory = folder;
            SaveSettings();
        }

        int generation = _firmwareGeneration;
        string url = _firmwareFileUrl;
        _firmwareBusy = true;
        FirmwareButton.IsEnabled = false;
        ShowFirmwareStatus("İndiriliyor…", autoHide: false);
        try
        {
            await Protocol.DownloadFirmwarePackageAsync(url, dialog.FileName);
            Log("FIRMWARE -> kaydedildi " + Path.GetFileName(dialog.FileName));
            if (generation != _firmwareGeneration)
            {
                return;
            }

            ResetFirmwareAction();
            ShowFirmwareStatus("Kurulum kaydedildi. Dosya çalıştırılmadı: " + dialog.FileName, autoHide: true);
        }
        catch (Exception ex)
        {
            Log("FIRMWARE -> " + ex.Message);
            if (generation == _firmwareGeneration)
            {
                ShowFirmwareStatus("Kurulum indirilemedi.", autoHide: true);
            }
        }
        finally
        {
            _firmwareBusy = false;
            FirmwareButton.IsEnabled = _device is not null && (_mouseFirmware is not null || _dongleFirmware is not null);
        }
    }

    private void ResetFirmwareAction()
    {
        _firmwareNext = FirmwareNext.Check;
        _firmwareFileUrl = null;
        _firmwareFileName = null;
        FirmwareButtonText.Text = "Firmware güncellemesini kontrol et";
    }

    private string FirmwareSaveDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_settings.FirmwareDirectory)
            && System.IO.Directory.Exists(_settings.FirmwareDirectory))
        {
            return _settings.FirmwareDirectory;
        }

        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return System.IO.Directory.Exists(downloads)
            ? downloads
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static string FirmwareFileName(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string name = Path.GetFileName(uri.LocalPath);
            if (!string.IsNullOrEmpty(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                return name;
            }
        }

        return "FirmwareUpdater.exe";
    }

    private void ShowFirmwareStatus(string text, bool autoHide = false)
    {
        _firmwareStatusTimer.Stop();
        FirmwareStatusText.Text = text;
        FirmwareStatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        if (autoHide && text.Length > 0)
        {
            _firmwareStatusTimer.Start();
        }
    }

    private async Task ReadSurfaceAsync()
    {
        if (_device is null)
        {
            SurfacePanel.Visibility = Visibility.Collapsed;
            return;
        }

        var surface = await Protocol.GetSurfaceAsync(_device);
        if (surface.LiftMode is not byte mode || surface.LiftHeight is not byte height)
        {
            Log($"SURFACE -> {Protocol.StatusText(surface.Status)}");
            SurfacePanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (mode == Protocol.SurfaceLiftSmart && height <= Protocol.SurfaceMaxMm - 1)
        {
            int lift = surface.LiftOff ?? 13;
            int land = surface.Landing ?? 12;
            if (lift == 1 && land == 1)
            {
                lift = 13;
                land = 12;
            }

            Log($"SURFACE -> akilli {height + 1} mm");
            ShowSurface(height + 1, asymmetric: false, lift, land);
            return;
        }

        if (mode == Protocol.SurfaceLiftAsymmetric)
        {
            int lift = ClampStep(surface.LiftOff ?? _surfaceLift);
            int land = ClampStep(surface.Landing ?? _surfaceLand);
            Log($"SURFACE -> asimetrik kaldirma {lift} inis {land}");
            ShowSurface(_surfaceMm, asymmetric: true, lift, land);
            return;
        }

        Log($"SURFACE -> mod {mode} yukseklik {height}");
        SurfacePanel.Visibility = Visibility.Collapsed;
    }

    private static int ClampStep(int value) => Math.Clamp(value, Protocol.SurfaceMinStep, Protocol.SurfaceMaxStep);

    private void ShowSurface(int millimeters, bool asymmetric, int liftOff, int landing)
    {
        bool wasHidden = SurfacePanel.Visibility != Visibility.Visible;
        SurfacePanel.Visibility = Visibility.Visible;
        _surfaceMm = millimeters;
        _surfaceAsymmetric = asymmetric;
        _surfaceLift = ClampStep(liftOff);
        _surfaceLand = ClampStep(landing);
        _syncingUi = true;
        try
        {
            SurfaceLow.IsChecked = !asymmetric && millimeters == 1;
            SurfaceMid.IsChecked = !asymmetric && millimeters == 2;
            SurfaceHigh.IsChecked = !asymmetric && millimeters == 3;
            SurfaceDistanceRow.Visibility = asymmetric ? Visibility.Collapsed : Visibility.Visible;
            SurfaceAsymmetric.IsChecked = asymmetric;
            SurfaceAsymmetricPanel.Visibility = asymmetric ? Visibility.Visible : Visibility.Collapsed;
            SurfaceLiftSlider.Value = _surfaceLift;
            SurfaceLandSlider.Value = _surfaceLand;
            SurfaceLiftText.Text = _surfaceLift.ToString();
            SurfaceLandText.Text = _surfaceLand.ToString();
            SurfaceValueText.Text = asymmetric ? "Asimetrik" : SurfaceMmText(millimeters);
            SurfaceHint.Text = asymmetric
                ? "Kaldırma ve iniş ayrı. Fare bu eşiklerde izlemeyi bırakır ve yeniden başlar."
                : "Düşükte fare yüzeyden az kalkınca izlemeyi bırakır. Yüksekte daha yukarıda da izler.";
        }
        finally
        {
            _syncingUi = false;
        }

        if (wasHidden)
        {
            FitWindowToContent();
        }
    }

    private static string SurfaceMmText(int millimeters) => millimeters switch
    {
        1 => "1 mm",
        3 => "3 mm",
        _ => "2 mm",
    };

    private async void SurfaceDistance_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _busy || _device is null || _surfaceAsymmetric)
        {
            return;
        }

        int millimeters = sender == SurfaceHigh ? 3 : sender == SurfaceLow ? 1 : 2;
        if (_surfaceMm == millimeters)
        {
            return;
        }

        SurfaceValueText.Text = SurfaceMmText(millimeters);
        await WriteSurfaceAsync(millimeters, asymmetric: false, _surfaceLift, _surfaceLand);
    }

    private async void SurfaceAsymmetric_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _busy || _device is null || SurfaceAsymmetric.IsChecked is not bool asymmetric)
        {
            return;
        }

        if (asymmetric == _surfaceAsymmetric)
        {
            return;
        }

        await WriteSurfaceAsync(_surfaceMm, asymmetric, _surfaceLift, _surfaceLand);
    }

    private async void SurfaceStep_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Kaydirici olusurken deger ayari olayi tetikler; ikinci kaydirici henuz yoktur.
        if (SurfaceLiftSlider is null || SurfaceLandSlider is null)
        {
            return;
        }

        int lift = (int)Math.Round(SurfaceLiftSlider.Value);
        int land = (int)Math.Round(SurfaceLandSlider.Value);
        if (SurfaceLiftText is not null)
        {
            SurfaceLiftText.Text = lift.ToString();
        }

        if (SurfaceLandText is not null)
        {
            SurfaceLandText.Text = land.ToString();
        }

        if (_syncingUi || _device is null || !_surfaceAsymmetric || (lift == _surfaceLift && land == _surfaceLand))
        {
            return;
        }

        int generation = ++_surfaceWriteGeneration;
        try
        {
            var started = Environment.TickCount64;
            while (generation == _surfaceWriteGeneration)
            {
                await Task.Delay(250);
                if (generation != _surfaceWriteGeneration || _syncingUi || _device is null)
                {
                    return;
                }

                if (_busy)
                {
                    if (Environment.TickCount64 - started > 4000)
                    {
                        return;
                    }

                    continue;
                }

                lift = (int)Math.Round(SurfaceLiftSlider.Value);
                land = (int)Math.Round(SurfaceLandSlider.Value);
                if (!_surfaceAsymmetric || (lift == _surfaceLift && land == _surfaceLand))
                {
                    return;
                }

                await WriteSurfaceAsync(_surfaceMm, asymmetric: true, lift, land);
                return;
            }
        }
        catch (Exception ex)
        {
            Log("SURFACE ERROR -> " + ex.Message);
            StatusText.Text = "Yüzey kalibrasyonu yazılamadı";
        }
    }

    private async Task WriteSurfaceAsync(int millimeters, bool asymmetric, int liftOff, int landing)
    {
        if (_device is null)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await Protocol.EnsureDriverModeAsync(_device, Log);
            byte status = asymmetric
                ? await Protocol.SetSurfaceAsymmetricAsync(_device, liftOff, landing)
                : await Protocol.SetSurfaceSmartAsync(_device, millimeters);
            Log(asymmetric
                ? $"SURFACE SET -> asimetrik kaldirma {liftOff} inis {landing} {Protocol.StatusText(status)}"
                : $"SURFACE SET -> {millimeters} mm {Protocol.StatusText(status)}");
            if (!Protocol.IsSuccess(status))
            {
                StatusText.Text = "Yüzey kalibrasyonu yazılamadı";
                await ReadSurfaceAsync();
                return;
            }

            StatusText.Text = "Yüzey kalibrasyonu uygulandı";
            await ReadSurfaceAsync();
        }
        catch (Exception ex)
        {
            Log("SURFACE ERROR -> " + ex.Message);
            StatusText.Text = "Yüzey kalibrasyonu yazılamadı";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static string LedHintText(byte mode) => mode switch
    {
        Protocol.LedConnection => "Cihaz bağlıyken sürekli beyaz yanar.",
        Protocol.LedBattery => "Pile göre yeşil (%100), sarı (%50), turuncu (%25), kırmızı (%0).",
        Protocol.LedWarning => "Normalde kapalı. Şarj gerekirken kırmızı yanıp söner.",
        _ => "",
    };

    private const string LedTrioHint = "Her ışık yalnız seçtiğin bilgiyi gösterir.";

    private static string LedModeHelp(byte mode) => mode switch
    {
        Protocol.LedOff => "Sürekli kapalı. Bu ışık hiç yanmaz.",
        Protocol.LedBatteryLevel => "Pil seviyesi. Yüzdeye göre kırmızıdan yeşile kayar: %0 kırmızı, %50 sarı, %100 yeşil.",
        Protocol.LedConnectionQuality => "Bağlantı kalitesi. Mükemmel yeşil, iyi sarı, fena değil turuncu, zayıf kırmızı.",
        Protocol.LedPollingRate => "Polling Rate. 125 mor, 500 mavi, 1000 yeşil, 2000 sarı, 4000 turuncu, 8000 kırmızı.",
        Protocol.LedDpiStage => "DPI kademesi. 1 kırmızı, 2 yeşil, 3 mavi, 4 camgöbeği, 5 sarı.",
        _ => "",
    };

    private async Task ReadIndicatorLedAsync()
    {
        if (_device is null)
        {
            DongleLedPanel.Visibility = Visibility.Collapsed;
            return;
        }

        // Yarim kure dongle Windows'ta ayri cihaz acmaz; DeathAdder V4 Pro kablosuz 00BF
        // uzerinden konusur. Uc LED okumasi bu yuzden her baglantida denenir. Tek LED'li
        // eski kart yalnizca HyperPolling dongle'inda (00B3) kalir.
        var trio = await Protocol.GetIndicatorLedsAsync(_device);
        Log(trio.Modes is byte[] modes
            ? $"DONGLE LED3 -> {modes[0]},{modes[1]},{modes[2]}"
            : $"DONGLE LED3 -> {Protocol.StatusText(trio.Status)}");
        if (trio.Modes is byte[] found)
        {
            ShowDongleLeds(found);
            await ReadLinkQualityAsync(background: false);
            return;
        }

        if (_device.Pid != 0x00B3)
        {
            ShowRememberedDongleLeds();
            return;
        }

        var led = await Protocol.GetIndicatorLedAsync(_device);
        Log($"DONGLE LED -> {(led.Mode is byte m ? m.ToString() : Protocol.StatusText(led.Status))}");
        if (led.Mode is not byte mode)
        {
            DongleLedPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ShowDongleLed(mode);
    }

    /// <summary>
    /// Fare kabloyla takiliyken (sarj) dongle'a ulasilmaz. Kart gizlenmez: son okunan ayarla kalir,
    /// secimler pasif, isiklar sonuk ve sarj uyarisi gorunur. Daha once hic okunmadiysa kart gizlenir.
    /// </summary>
    private void ShowRememberedDongleLeds()
    {
        var last = _settings.LastDongleLeds;
        if (_device?.Info.Mode != HidWin.LinkMode.Wired || last is not { Count: 1 or 3 } || last.Any(v => v is < 0 or > 255))
        {
            DongleLedPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var modes = last.Select(v => (byte)v).ToArray();
        if (modes.Length == 3)
        {
            ShowDongleLeds(modes, live: false);
        }
        else
        {
            ShowDongleLed(modes[0], live: false);
        }
    }

    /// <summary>Okunan veya yazilan LED ayarini sakla (kabloyla sarjda kart bununla gosterilir).</summary>
    private void RememberDongleLeds(params byte[] modes)
    {
        var values = modes.Select(m => (int)m).ToList();
        if (_settings.LastDongleLeds is { } old && old.SequenceEqual(values))
        {
            return;
        }

        _settings.LastDongleLeds = values;
        SaveSettings();
    }

    private void ShowDongleLed(byte mode, bool live = true)
    {
        bool wasHidden = DongleLedPanel.Visibility != Visibility.Visible;
        DongleLedPanel.Visibility = Visibility.Visible;
        LedTrioPanel.Visibility = Visibility.Collapsed;
        LedClassicPanel.Visibility = Visibility.Visible;
        LedClassicPanel.IsEnabled = live;
        if (live)
        {
            RememberDongleLeds(mode);
        }

        _syncingUi = true;
        try
        {
            LedConnection.IsChecked = mode == Protocol.LedConnection;
            LedBattery.IsChecked = mode == Protocol.LedBattery;
            LedWarning.IsChecked = mode == Protocol.LedWarning;
            LedHint.Text = LedHintText(mode);
        }
        finally
        {
            _syncingUi = false;
        }

        UpdateDongleArt();
        if (wasHidden)
        {
            FitWindowToContent();
        }
    }

    private void ShowDongleLeds(byte[] modes, bool live = true)
    {
        bool wasHidden = DongleLedPanel.Visibility != Visibility.Visible || LedTrioPanel.Visibility != Visibility.Visible;
        if (live)
        {
            RememberDongleLeds(modes);
        }

        _syncingUi = true;
        try
        {
            DongleLedPanel.Visibility = Visibility.Visible;
            LedClassicPanel.Visibility = Visibility.Collapsed;
            LedTrioPanel.Visibility = Visibility.Visible;
            LedTrioPanel.IsEnabled = live;
            EnsureLedTrioItems();
            SelectLedMode(Led1Box, modes[0]);
            SelectLedMode(Led2Box, modes[1]);
            SelectLedMode(Led3Box, modes[2]);
            Led1Help.Text = "LED 1. " + LedModeHelp(modes[0]);
            Led2Help.Text = "LED 2. " + LedModeHelp(modes[1]);
            Led3Help.Text = "LED 3. " + LedModeHelp(modes[2]);
            LedHint.Text = LedTrioHint;
        }
        finally
        {
            _syncingUi = false;
        }

        UpdateDongleArt();
        if (wasHidden)
        {
            FitWindowToContent();
        }
    }

    // ------------------------------------------------------------------
    // Dongle cizimi: isiklar secilen moda ve cihazin o anki durumuna gore renklenir
    // ------------------------------------------------------------------

    // Cubuk dongle: baglanti beyaz. Pil yesil, sari, turuncu ve kirmizi arasinda kayar.
    private static readonly Color LedWhite = Color.FromRgb(0xF2, 0xF4, 0xF5);
    private static readonly Color LedRed = Color.FromRgb(0xFF, 0x00, 0x00);

    /// <summary>Fare sarjda (kablo takili veya pil sarj oluyor): dongle isigi soner.</summary>
    private bool DongleLedsDark =>
        _device?.Info.Mode == HidWin.LinkMode.Wired || _lastBattery?.Charging == true;

    /// <summary>
    /// Cubuk pil isigi. %100 yesil, %50 sari, %25 turuncu, %0 kirmizi; arasi duz kayar.
    /// %65 #B3FF00, %66 #ADFF00.
    /// </summary>
    private static Color BatteryLedColor(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        int red;
        int green;
        if (percent >= 50)
        {
            var factor = (100 - percent) / 50d;
            red = (int)Math.Round(255 * factor, MidpointRounding.AwayFromZero);
            green = 255;
        }
        else if (percent >= 25)
        {
            var factor = (50 - percent) / 25d;
            red = 255;
            green = (int)Math.Round(255 - (90 * factor), MidpointRounding.AwayFromZero);
        }
        else
        {
            var factor = (25 - percent) / 25d;
            red = 255;
            green = (int)Math.Round(165 * (1 - factor), MidpointRounding.AwayFromZero);
        }

        return Color.FromRgb((byte)red, (byte)green, 0);
    }

    /// <summary>Pil isigi Synapse onizlemesi: %0 kirmizi, %50 sari, %100 yesil; arasi duz gecis.</summary>
    private static Color TrioBatteryLedColor(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        int red;
        int green;
        if (percent <= 50)
        {
            red = 255;
            green = (int)Math.Round(percent / 50d * 255, MidpointRounding.AwayFromZero);
        }
        else
        {
            red = (int)Math.Round(255 - (percent - 50) / 50d * 255, MidpointRounding.AwayFromZero);
            green = 255;
        }

        return Color.FromRgb((byte)red, (byte)green, 0);
    }

    // Synapse polling tablosu: 125 #8B00FF, 500 #0000FF, 1000 #00FF00, 2000 #FFFF00, 4000 #FF7F00, 8000 #FF0000.
    private static Color? TrioPollingLedColor(int hz) => hz switch
    {
        125 => Color.FromRgb(0x8B, 0x00, 0xFF),
        500 => Color.FromRgb(0x00, 0x00, 0xFF),
        1000 => Color.FromRgb(0x00, 0xFF, 0x00),
        2000 => Color.FromRgb(0xFF, 0xFF, 0x00),
        4000 => Color.FromRgb(0xFF, 0x7F, 0x00),
        8000 => Color.FromRgb(0xFF, 0x00, 0x00),
        _ => null,
    };

    // Synapse baglanti tablosu: 1 #FF0000, 2 #FF7F00, 3 #FFFF00, 4 #00FF00.
    private static Color? TrioLinkLedColor(byte level) => level switch
    {
        Protocol.LinkRed => Color.FromRgb(0xFF, 0x00, 0x00),
        Protocol.LinkOrange => Color.FromRgb(0xFF, 0x7F, 0x00),
        Protocol.LinkYellow => Color.FromRgb(0xFF, 0xFF, 0x00),
        Protocol.LinkGreen => Color.FromRgb(0x00, 0xFF, 0x00),
        _ => null,
    };

    // Synapse kademe tablosu: 1 #FF0000, 2 #00FF00, 3 #007EF5, 4 #00FFFF, 5 #FFFF00.
    private static Color? StageLedColor(int stage) => stage switch
    {
        1 => Color.FromRgb(0xFF, 0x00, 0x00),
        2 => Color.FromRgb(0x00, 0xFF, 0x00),
        3 => Color.FromRgb(0x00, 0x7E, 0xF5),
        4 => Color.FromRgb(0x00, 0xFF, 0xFF),
        5 => Color.FromRgb(0xFF, 0xFF, 0x00),
        _ => null,
    };

    private int ActiveStage => Array.FindIndex(StageRadios, r => r.IsChecked == true) + 1;

    /// <summary>Tek LED'li HyperPolling dongle; null = sonuk.</summary>
    private Color? ClassicLedColor()
    {
        int? battery = _lastBattery?.Percent;
        if (LedConnection.IsChecked == true)
        {
            return LedWhite;
        }

        if (LedBattery.IsChecked == true)
        {
            return battery is int p ? BatteryLedColor(p) : null;
        }

        // Yalnizca dusuk pil: normalde kapali, esigin altinda kirmizi.
        return LedWarning.IsChecked == true && battery is int low && low <= _settings.LowBatteryPercent ? LedRed : null;
    }

    /// <summary>
    /// Uc LED'li yarim kure dongle. Baglanti seviyesi 0x07/0x96 ile okunur; cevap yokken
    /// Synapse gibi yesil (mukemmel) durur. Pil, polling ve kademe Synapse tablosundan boyanir.
    /// </summary>
    private Color? TrioLedColor(ComboBox box) => SelectedLedMode(box) switch
    {
        Protocol.LedBatteryLevel => _lastBattery?.Percent is int p ? TrioBatteryLedColor(p) : null,
        Protocol.LedConnectionQuality => _linkQuality is byte level
            ? TrioLinkLedColor(level)
            : _linkReady ? TrioLinkLedColor(Protocol.LinkGreen) : null,
        Protocol.LedPollingRate => _lastHz > 0 ? TrioPollingLedColor(_lastHz) : null,
        Protocol.LedDpiStage => StageLedColor(ActiveStage),
        _ => null,
    };

    private void UpdateDongleArt()
    {
        if (DongleLedPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        bool trio = LedTrioPanel.Visibility == Visibility.Visible;
        StickDongleArt.Visibility = trio ? Visibility.Collapsed : Visibility.Visible;
        DomeDongleArt.Visibility = trio ? Visibility.Visible : Visibility.Collapsed;

        bool dark = DongleLedsDark;
        if (trio)
        {
            PaintLed(DomeLed1, dark ? null : TrioLedColor(Led1Box), 18);
            PaintLed(DomeLed2, dark ? null : TrioLedColor(Led2Box), 18);
            PaintLed(DomeLed3, dark ? null : TrioLedColor(Led3Box), 18);
        }
        else
        {
            var stickColor = dark ? null : ClassicLedColor();
            PaintLed(StickLed, stickColor, 40);
            // Sonukken gri nokta cizilmez; gorseldeki bos (karanlik) isik deligi gorunur.
            StickLed.Visibility = stickColor is null ? Visibility.Hidden : Visibility.Visible;
            // Sarjdayken kablo fareye takili gorsel gosterilir. Kart ekrandayken yumusak gecis yapilir;
            // kart yeni aciliyorsa eski gorsel hic gorunmeden dogrudan dogru gorselle gelir.
            if (_stickArtShown && DongleLedPanel.IsVisible)
            {
                StickDongleDetached.BeginAnimation(OpacityProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(dark ? 1 : 0, TimeSpan.FromMilliseconds(250)));
            }
            else
            {
                StickDongleDetached.BeginAnimation(OpacityProperty, null);
                StickDongleDetached.Opacity = dark ? 1 : 0;
                _stickArtShown = true;
            }
            // Sarj notu acilip kapaninca dugmeler kayar; kart boyu degismese de cizim yeniden yerlesir.
            Dispatcher.BeginInvoke(LayoutStickDongle, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        bool wired = _device?.Info.Mode == HidWin.LinkMode.Wired;
        LedChargingNote.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
        LedChargingText.Text = wired && !(trio ? LedTrioPanel.IsEnabled : LedClassicPanel.IsEnabled)
            ? "Fare şarja takılı; dongle ışığı kapalı. Kablo çıkınca ayarı değiştirebilirsin."
            : "Fare şarja takılı; dongle ışığı kapalı.";
    }

    private async Task ReadLinkQualityAsync(bool background)
    {
        if (_device is null || LedTrioPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        try
        {
            var quality = await Protocol.GetDongleConnectionQualityAsync(
                _device, background ? 800 : Protocol.DefaultBudgetMs);
            if (quality.Level is byte level)
            {
                if (_linkQuality != level)
                {
                    _linkQuality = level;
                    Log($"DONGLE LINK -> {level}");
                }

                UpdateDongleArt();
                return;
            }

            if (!background)
            {
                Log($"DONGLE LINK -> {Protocol.StatusText(quality.Status)}");
            }
        }
        catch (Exception ex)
        {
            if (!background)
            {
                Log("DONGLE LINK -> " + ex.Message);
            }
        }
    }

    // razer_dongle_mid_empty.png, kenar cizgileri kirpilmis hali (1944x1200): isik deligi perspektiften yatay elips,
    // merkez (1324, 461), ~36x22 px. LED delikten biraz genis cizilir ki koyu kenar gorunmesin.
    // Dongle kablo dahil y 100..1080 arasinda; govdenin sag ucu ve tozu x ~1640'ta biter.
    private bool _stickArtShown;
    private const double StickArtW = 1944, StickArtH = 1200, StickLedX = 1324, StickLedY = 461, StickLedW = 40, StickLedH = 26;

    /// <summary>
    /// Gorsel kartin boyunu belirlemez: baslik ile dugmeler arasina payli sigar ve sola yaslanir (kablo sol kenardan cikar). LED ayni olcekle isik deliginin ustune konur.
    /// </summary>
    private void StickDongleArt_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutStickDongle();

    private void LayoutStickDongle()
    {
        double w = StickDongleArt.ActualWidth, h = StickDongleArt.ActualHeight;
        double top = LedHint.TranslatePoint(new Point(0, LedHint.ActualHeight), StickDongleArt).Y;
        // Sarj notu gorunurken cizim notun ustunde biter
        var below = LedChargingNote.Visibility == Visibility.Visible ? (FrameworkElement)LedChargingNote : LedClassicPanel;
        double bottom = below.TranslatePoint(new Point(0, 0), StickDongleArt).Y;
        if (w <= 0 || h <= 0 || bottom <= top)
        {
            return;
        }

        // Govde (gorselde y 105..905) bos alanin ~%72'si kadar; dongle kablosu gorselin sol alt kenarindan cikar,
        // o yuzden gorsel kartin sol kenarina yaslanir ve kablo karttan disari uzaniyor gibi durur.
        double s = Math.Min(w / 2400, (bottom - top) * 0.72 / 800);
        double ox = -8 * s;
        double oy = (top + bottom) / 2 - 520 * s;
        StickDongleFrame.Width = StickArtW * s;
        StickDongleFrame.Height = StickArtH * s;
        Canvas.SetLeft(StickDongleFrame, ox);
        Canvas.SetTop(StickDongleFrame, oy);
        StickLed.Width = StickLedW * s;
        StickLed.Height = StickLedH * s;
        Canvas.SetLeft(StickLed, ox + (StickLedX - StickLedW / 2) * s);
        Canvas.SetTop(StickLed, oy + (StickLedY - StickLedH / 2) * s);
        StickBgImage.Width = w;
        StickBgImage.Height = h;
        StickDongleArt.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 16, 16);
    }

    /// <summary>Isik: renk varsa parlayan nokta, yoksa sonuk gri.</summary>
    private static void PaintLed(System.Windows.Shapes.Shape led, Color? color, double glow)
    {
        if (color is not Color c)
        {
            led.Fill = new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x31));
            led.Stroke = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255));
            led.StrokeThickness = 1;
            led.Effect = null;
            return;
        }

        var hi = Color.FromRgb((byte)Math.Min(255, c.R + 70), (byte)Math.Min(255, c.G + 70), (byte)Math.Min(255, c.B + 70));
        led.Fill = new RadialGradientBrush(hi, c);
        led.StrokeThickness = 0;
        led.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = c, BlurRadius = glow, ShadowDepth = 0, Opacity = 0.95 };
    }

    private void EnsureLedTrioItems()
    {
        if (Led1Box.Items.Count > 0)
        {
            return;
        }

        (byte Mode, string Label)[] choices =
        [
            (Protocol.LedOff, "Kapalı"),
            (Protocol.LedBatteryLevel, "Pil seviyesi"),
            (Protocol.LedConnectionQuality, "Bağlantı"),
            (Protocol.LedPollingRate, "Polling Rate"),
            (Protocol.LedDpiStage, "Kademe"),
        ];
        foreach (var box in new[] { Led1Box, Led2Box, Led3Box })
        {
            foreach (var choice in choices)
            {
                box.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Mode });
            }
        }
    }

    private static void SelectLedMode(ComboBox box, byte mode)
    {
        foreach (ComboBoxItem item in box.Items)
        {
            if (item.Tag is byte value && value == mode)
            {
                box.SelectedItem = item;
                return;
            }
        }

        box.SelectedIndex = -1;
    }

    private static byte? SelectedLedMode(ComboBox box) =>
        box.SelectedItem is ComboBoxItem { Tag: byte mode } ? mode : null;

    private async void LedTrio_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _busy || _device is null || LedTrioPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        if (SelectedLedMode(Led1Box) is not byte first
            || SelectedLedMode(Led2Box) is not byte second
            || SelectedLedMode(Led3Box) is not byte third)
        {
            return;
        }

        Led1Help.Text = "LED 1. " + LedModeHelp(first);
        Led2Help.Text = "LED 2. " + LedModeHelp(second);
        Led3Help.Text = "LED 3. " + LedModeHelp(third);

        SetBusy(true);
        Led1Box.IsEnabled = false;
        Led2Box.IsEnabled = false;
        Led3Box.IsEnabled = false;
        try
        {
            await Protocol.EnsureDriverModeAsync(_device, Log);
            var modes = new[] { first, second, third };
            var status = await Protocol.SetIndicatorLedsAsync(_device, modes);
            Log($"DONGLE LED3 SET -> {first},{second},{third} {Protocol.StatusText(status)}");
            if (!Protocol.IsSuccess(status))
            {
                StatusText.Text = "Dongle LED yazılamadı";
                await ReadIndicatorLedAsync();
                return;
            }

            StatusText.Text = "Dongle LED uygulandı";
            RememberDongleLeds(modes);
            UpdateDongleArt();
        }
        catch (Exception ex)
        {
            Log("DONGLE LED ERROR -> " + ex.Message);
            StatusText.Text = "Dongle LED yazılamadı";
        }
        finally
        {
            Led1Box.IsEnabled = true;
            Led2Box.IsEnabled = true;
            Led3Box.IsEnabled = true;
            SetBusy(false);
        }
    }

    private async void DongleLed_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _busy || _device is null || _device.Pid != 0x00B3 || LedClassicPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        byte mode = sender == LedWarning ? Protocol.LedWarning
            : sender == LedBattery ? Protocol.LedBattery
            : Protocol.LedConnection;

        SetBusy(true);
        try
        {
            await Protocol.EnsureDriverModeAsync(_device, Log);
            var status = await Protocol.SetIndicatorLedAsync(_device, mode);
            Log($"DONGLE LED SET -> {mode} {Protocol.StatusText(status)}");
            if (!Protocol.IsSuccess(status))
            {
                StatusText.Text = "Dongle LED yazılamadı";
                await ReadIndicatorLedAsync();
                return;
            }

            LedHint.Text = LedHintText(mode);
            StatusText.Text = "Dongle LED uygulandı";
            RememberDongleLeds(mode);
            UpdateDongleArt();
        }
        catch (Exception ex)
        {
            Log("DONGLE LED ERROR -> " + ex.Message);
            StatusText.Text = "Dongle LED yazılamadı";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void BatteryTimer_Tick(object? sender, EventArgs e)
    {
        if (_busy || _device is null)
        {
            return;
        }

        // Ilk acilista telsiz henuz yokken pil okumasi da dusuyor. Yenile beklemeden
        // birkac saniyede bir tum okumayi tekrarla; baglaninca normal pil temposuna don.
        if (!_linkReady)
        {
            await ReadDeviceAsync(quiet: true);

            _batteryTimer.Interval = _linkReady ? TimeSpan.FromSeconds(120) : TimeSpan.FromSeconds(3);
            if (_linkReady)
            {
                await RestoreSavedSettingsAsync();
            }

            return;
        }

        // Kisa arka plan okumasi; UI kilitlenmez, sadece cakismayi onlemek icin bayrak kullanilir.
        _busy = true;
        bool ok;
        try
        {
            ok = await ReadBatteryAsync(background: true);
            if (LedTrioPanel.Visibility == Visibility.Visible)
            {
                await ReadLinkQualityAsync(background: true);
            }
        }
        finally
        {
            _busy = false;
        }

        // Dusuk pilde daha sik bak (2 dk -> 45 sn); normalde 2 dk.
        bool low = _lastBattery is { Percent: int p, Charging: false } && p <= _settings.LowBatteryPercent;
        _batteryTimer.Interval = TimeSpan.FromSeconds(low ? 45 : 120);

        // Bagli oturumda bir okuma eksik kaldiysa, fare yeniden ulasilinca tamamla.
        if (ok && _needsFullRead && _device is not null)
        {
            Log("DEVICE GET -> fare tekrar ulasilabilir, eksik okuma tamamlaniyor");
            await ReadDeviceAsync(quiet: true);
        }
    }

    private void SyncDpiTimer()
    {
        if (_linkReady && _device is not null && !_exiting)
        {
            _dpiTimer.Start();
        }
        else
        {
            _dpiTimer.Stop();
        }
    }

    /// <summary>
    /// DPI tusu ayri dinlenir. Bu yoklama, kademe program disindan degisirse
    /// gostergenin geride kalmamasi icindir. Fare hareket ediyorsa son deger kalir.
    /// </summary>
    private async void DpiTimer_Tick(object? sender, EventArgs e)
    {
        if (_dpiPollRunning || _busy || _dpiStepBusy != 0 || !_linkReady || _device is null || _exiting)
        {
            return;
        }

        _dpiPollRunning = true;
        try
        {
            var dpi = await Protocol.GetDpiAsync(_device, 500);
            if (!Protocol.IsSuccess(dpi.Status) || dpi.X is < 100 or > 45000 || dpi.X == _lastDpi)
            {
                return;
            }

            ApplyLiveDpi(dpi.X);
            Log($"DPI -> {dpi.X} (fare)");

            // Aktif kademe radyosu ve dongle LED'i de yeni DPI'ye uysun. Kullanici kademe
            // kutusunu duzenliyorsa tabloyu ezme.
            if (!StageBoxes.Any(b => b.IsKeyboardFocusWithin))
            {
                try
                {
                    var set = await Protocol.GetDpiStagesAsync(_device);
                    FillStagesUi(set);
                }
                catch (Exception ex)
                {
                    Log("DPI STAGES -> " + ex.Message);
                }
            }
        }
        catch (Exception)
        {
            // Fare mesgul veya uyuyor: sonraki turda yeniden dene.
        }
        finally
        {
            _dpiPollRunning = false;
        }
    }

    /// <summary>Canli DPI degisti: gosterge, tepsi ve "Mevcut" satiri. Kullanicinin yazdigi DPI kutusuna dokunma.</summary>
    private void ApplyLiveDpi(int dpi)
    {
        bool boxShowsLive = DpiBox.Text.Trim() == _lastDpi.ToString();
        _lastDpi = dpi;
        if (!DpiBox.IsKeyboardFocusWithin && boxShowsLive)
        {
            DpiBox.Text = dpi.ToString();
        }

        if (_lastHz > 0)
        {
            CurrentText.Text = $"Mevcut: {dpi} DPI · {_lastHz} Hz";
        }

        UpdateTrayToolTip();
    }

    // ------------------------------------------------------------------
    // Profil kisayollari
    // ------------------------------------------------------------------

    private string HotkeyLabel(int slot) => HotKeys.Label(_settings.ProfileHotkeys, slot);

    private void BuildHotkeyRows()
    {
        HotkeyRows.Children.Clear();
        _hotkeyButtons = new Button[Settings.MaxProfiles];
        for (int i = 0; i < Settings.MaxProfiles; i++)
        {
            int slot = i + 1;
            var button = new Button
            {
                Style = (Style)FindResource("DeepButton"),
                Height = 40,
                Margin = new Thickness(i == 0 ? 0 : 6, 0, 0, 0),
                Tag = slot,
                ToolTip = $"Profil {slot} kısayolu. Tıkla, yeni tuşlara bas. Delete ile kaldır.",
            };
            button.Click += HotkeyButton_Click;
            _hotkeyButtons[i] = button;

            var cell = new StackPanel { Margin = new Thickness(0, 0, i == Settings.MaxProfiles - 1 ? 0 : 6, 0) };
            cell.Children.Add(new TextBlock
            {
                Text = $"Profil {slot}",
                Style = (Style)FindResource("DeepSub"),
                Margin = new Thickness(0, 0, 0, 6),
            });
            cell.Children.Add(button);
            HotkeyRows.Children.Add(cell);
        }
    }

    private void RefreshHotkeyUi()
    {
        if (_hotkeyButtons.Length == 0)
        {
            return;
        }

        for (int i = 0; i < _hotkeyButtons.Length; i++)
        {
            int slot = i + 1;
            _hotkeyButtons[i].Content = _capturingHotkey == slot ? "Tuşlara bas…" : HotkeyLabel(slot);
        }

        var labels = Enumerable.Range(1, Settings.MaxProfiles).Select(HotkeyLabel).ToArray();
        bool defaults = labels.SequenceEqual(HotKeys.Defaults().Select(HotKeys.Label));
        QuickSwitchText.Text = defaults ? "Hızlı geçiş: Ctrl+Alt+1…5" : "Hızlı geçiş: Ayarlar’daki kısayollar";
        AboutHotkeyText.Text = defaults
            ? "Ctrl + Alt + 1…5"
            : string.Join("   ", labels.Select((label, i) => $"{i + 1}: {label}"));
    }

    private void RegisterProfileHotkeys()
    {
        if (_hotkeys is null || _capturingHotkey != 0 || !OwnsDevice)
        {
            return;
        }

        var failed = _hotkeys.RegisterAll(_settings.ProfileHotkeys, _settings.Profiles.Count);
        if (failed.Count > 0)
        {
            var text = string.Join(", ", failed.Select(s => $"{s} ({HotkeyLabel(s)})"));
            Log("HOTKEY -> kayit edilemedi: " + text);
            HotkeyStatusText.Text = "Şu kısayollar başka bir programda kullanılıyor: " + text;
        }
        else if (_capturingHotkey == 0 && HotkeyStatusText.Text.StartsWith("Şu kısayollar", StringComparison.Ordinal))
        {
            HotkeyStatusText.Text = "";
        }
    }

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int slot })
        {
            return;
        }

        _capturingHotkey = slot;
        _hotkeys?.UnregisterAll();
        HotkeyStatusText.Text = $"Profil {slot} için kısayola bas. Esc vazgeçer, Delete kaldırır.";
        RefreshHotkeyUi();
    }

    private void HotkeyResetButton_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = 0;
        _settings.ProfileHotkeys = HotKeys.Defaults();
        SaveSettings();
        HotkeyStatusText.Text = "Kısayollar Ctrl+Alt+1…5 oldu.";
        Log("HOTKEY -> varsayilan");
        RegisterProfileHotkeys();
        RefreshProfileUi(ProfileBox.SelectedIndex >= 0 ? ProfileBox.SelectedIndex : null);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingHotkey == 0)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;

        if (key == Key.Escape)
        {
            CancelHotkeyCapture();
            return;
        }

        if (key is Key.Delete or Key.Back)
        {
            SaveHotkey(_capturingHotkey, new HotkeyBinding());
            return;
        }

        if (!HotKeyCapture.TryFromKey(e, out var binding, out var error))
        {
            if (error is not null)
            {
                HotkeyStatusText.Text = error;
            }

            return;
        }

        for (int i = 0; i < _settings.ProfileHotkeys.Count; i++)
        {
            if (i != _capturingHotkey - 1 && _settings.ProfileHotkeys[i].SameAs(binding))
            {
                HotkeyStatusText.Text = $"{HotKeys.Label(binding)} zaten profil {i + 1} için kullanılıyor.";
                return;
            }
        }

        SaveHotkey(_capturingHotkey, binding);
    }

    private void SaveHotkey(int slot, HotkeyBinding binding)
    {
        _settings.ProfileHotkeys[slot - 1] = binding;
        SaveSettings();
        _capturingHotkey = 0;
        HotkeyStatusText.Text = binding.IsBound
            ? $"Profil {slot}: {HotKeys.Label(binding)}"
            : $"Profil {slot} kısayolu kaldırıldı.";
        Log($"HOTKEY -> profil {slot}: {HotKeys.Label(binding)}");
        RegisterProfileHotkeys();
        RefreshProfileUi(ProfileBox.SelectedIndex >= 0 ? ProfileBox.SelectedIndex : null);
    }

    private void CancelHotkeyCapture()
    {
        _capturingHotkey = 0;
        HotkeyStatusText.Text = "";
        RegisterProfileHotkeys();
        RefreshHotkeyUi();
    }

    // ------------------------------------------------------------------
    // DPI kademeleri
    // ------------------------------------------------------------------

    private TextBox[] StageBoxes => [Stage1Box, Stage2Box, Stage3Box, Stage4Box, Stage5Box];

    private RadioButton[] StageRadios => [Stage1Active, Stage2Active, Stage3Active, Stage4Active, Stage5Active];

    private void StartDpiButtons()
    {
        if (_device is null)
        {
            return;
        }

        _dpiButtons ??= CreateDpiButtons();
        _dpiButtons.Start(_device.Pid);
        Log($"DPI TUSU -> {_dpiButtons.OpenedCount} giris koleksiyonu dinleniyor");
    }

    private DpiButtonWatcher CreateDpiButtons()
    {
        var watcher = new DpiButtonWatcher();
        watcher.Stepped += step => Dispatcher.BeginInvoke(() => _ = CycleDpiStageAsync(step));
        watcher.ReportSeen += hex => Dispatcher.BeginInvoke(() => Log("DPI TUSU RAPOR -> " + hex));
        return watcher;
    }

    private void StopDpiButtons() => _dpiButtons?.Stop();

    /// <summary>
    /// DPI tusu surucu modunda kademeyi kendisi degistirmez. Cihazdaki tabloyu okuyup
    /// bir sonraki (veya onceki) kademeyi aktif yazar. Ekranda kaydedilmemis kademe
    /// duzenlemesi varsa ona dokunulmaz; yazilan degerler faredekilerdir.
    /// </summary>
    private async Task CycleDpiStageAsync(int step)
    {
        if (_device is null || _exiting)
        {
            return;
        }

        if (_busy || Interlocked.CompareExchange(ref _dpiStepBusy, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var result = await MouseOps.StepStageAsync(_device, step, Log);
            if (result is null)
            {
                return;
            }

            if (!StageBoxes.Any(b => b.IsKeyboardFocusWithin))
            {
                FillStagesUi(result);
            }

            var dpi = await Protocol.GetDpiAsync(_device);
            if (Protocol.IsSuccess(dpi.Status) && dpi.X is >= 100 and <= 45000)
            {
                ApplyLiveDpi(dpi.X);
                Log($"DPI -> {dpi.X} (fare tusu)");
            }
        }
        catch (Exception ex)
        {
            Log("DPI TUSU -> " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _dpiStepBusy, 0);
        }
    }

    private async Task ReadStagesAsync()
    {
        if (_device is null)
        {
            return;
        }

        try
        {
            var set = await Protocol.GetDpiStagesAsync(_device);
            FillStagesUi(set);
            Log($"DPI STAGES -> aktif {set.Active}: [{string.Join(", ", set.Stages.Select(s => s.X))}]");
        }
        catch (Exception ex)
        {
            StagesHeaderText.Text = "okunamadı";
            Log("DPI STAGES ERROR -> " + ex.Message);
        }
    }

    private void FillStagesUi(Protocol.DpiStageSet set)
    {
        var boxes = StageBoxes;
        var radios = StageRadios;
        _syncingUi = true;
        try
        {
            for (int i = 0; i < boxes.Length; i++)
            {
                var stage = set.Stages.FirstOrDefault(s => s.Index == i + 1);
                boxes[i].Text = stage is null ? "" : stage.X.ToString();
                radios[i].IsChecked = set.Active == i + 1;
            }
        }
        finally
        {
            _syncingUi = false;
        }

        var active = set.Stages.FirstOrDefault(s => s.Index == set.Active);
        StagesHeaderText.Text = active is null
            ? $"{set.Stages.Count} Kademe"
            : $"Aktif: {active.X} DPI  ·  {set.Stages.Count} Kademe";
        UpdateDongleArt();
    }

    private async void WriteStagesButton_Click(object sender, RoutedEventArgs e)
    {
        await WriteStagesAsync("buton");
    }

    /// <summary>
    /// Aktif kademe radyo dugmesi: secim aninda fareye uygulanir. Razer protokolunde
    /// "yalnizca aktif kademeyi degistir" komutu yok; tablo (0x04/0x06) butun olarak
    /// yazilir, degerler ekranda gorunenlerdir. Kullanici sadece secim yapiyorsa bu,
    /// farenin zaten sahip oldugu tabloyu farkli aktif indeksle yazmak demektir.
    /// </summary>
    private async void StageActive_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _busy || _device is null)
        {
            return;
        }

        await WriteStagesAsync("secim");
        UpdateDongleArt();
    }

    private async Task WriteStagesAsync(string source)
    {
        if (_device is null || _busy)
        {
            return;
        }

        var dpis = new List<int>();
        var boxes = StageBoxes;
        for (int i = 0; i < boxes.Length; i++)
        {
            var text = boxes[i].Text.Trim();
            if (text.Length == 0)
            {
                break;
            }

            if (!int.TryParse(text, out var v) || v is < 100 or > 45000)
            {
                MessageBox.Show($"Kademe {i + 1} gecersiz. 100 ile 45000 arasinda bir sayi girin.", AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            dpis.Add(v);
        }

        if (dpis.Count == 0)
        {
            MessageBox.Show("En az bir kademe girilmelidir (Kademe 1'den baslayarak).", AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        for (int i = dpis.Count; i < boxes.Length; i++)
        {
            if (boxes[i].Text.Trim().Length > 0)
            {
                MessageBox.Show("Kademeler bosluk birakilmadan sirayla doldurulmalidir.", AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        int active = Array.FindIndex(StageRadios, r => r.IsChecked == true) + 1;
        if (active < 1 || active > dpis.Count)
        {
            active = Math.Min(Math.Max(active, 1), dpis.Count);
        }

        SetBusy(true);
        try
        {
            Log("----------------------------------------");
            Log($"DPI STAGES SET ({source}) -> aktif {active}: [{string.Join(", ", dpis)}]");
            await Protocol.EnsureDriverModeAsync(_device, Log);
            var result = await Protocol.SetDpiStagesAsync(_device, active, dpis);
            FillStagesUi(result);
            Log($"DPI STAGES READBACK -> aktif {result.Active}: [{string.Join(", ", result.Stages.Select(s => s.X))}]");

            // Aktif kademe degistiyse canli DPI da degisebilir; guncel degeri goster.
            var dpi = await Protocol.GetDpiAsync(_device);
            if (Protocol.IsSuccess(dpi.Status))
            {
                _lastDpi = dpi.X;
                DpiBox.Text = dpi.X.ToString();
                CurrentText.Text = $"Mevcut: {dpi.X} DPI · {_lastHz} Hz";
                UpdateTrayToolTip();
            }
            Log($"DPI -> {DpiText(dpi)}");
            StatusText.Text = source == "secim" ? $"Aktif kademe {result.Active} uygulandı" : "Kademeler yazıldı";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Hata";
            Log("DPI STAGES ERROR -> " + ex.Message);
            MessageBox.Show(ex.Message, AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ------------------------------------------------------------------
    // Mevcut islevler
    // ------------------------------------------------------------------

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            // Arka plan pil okumasi suruyor; ayni tutamakta ikinci istek yanitlari karistirir.
            return;
        }

        await ReadDeviceAsync();
    }

    private void ClearDebugButton_Click(object sender, RoutedEventArgs e)
    {
        DebugBox.Clear();
        Log("Debug log temizlendi.");
    }

    private void TestButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = FindPollingTester();
            if (path is null)
            {
                MessageBox.Show(
                    "PollingRateTesterApp_v1.00.01.exe bu surume gomulu degil.\nRazerLite.exe ile ayni klasore koyabilirsin.",
                    AppTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                Log("TEST ERROR -> PollingRateTesterApp bulunamadi");
                return;
            }

            Log($"TEST -> {path}");
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path)!,
            });
        }
        catch (Exception ex)
        {
            Log("TEST ERROR -> " + ex.Message);
            MessageBox.Show(ex.Message, AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void DpiBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await ApplyAsync();
        }
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        await ApplyAsync();
    }

    /// <summary>Kablosuz baglantida BUSY/TIMEOUT: fare hareket ediyor veya uykuda. Log/durum metni icin.</summary>
    private static string Transient(byte status) => MouseOps.Transient(status);

    private static string DpiText((int X, int Y, byte Status) d) => MouseOps.DpiText(d);

    private static string HzText((int? Hz, byte Raw, byte Status) p) => MouseOps.HzText(p);

    /// <summary>
    /// Cihazi okur. Dongle uzerinden fare hareket ederken/uykudayken komutlar BUSY/TIMEOUT
    /// doner; bu durumda ekrana 0 yazilmaz, mevcut degerler korunur ve false doner.
    /// </summary>
    private async Task<bool> ReadDeviceAsync(bool quiet = false)
    {
        if (_device is null)
        {
            return false;
        }

        SetBusy(true);
        try
        {
            bool announce = _linkReady || !_connectWaitLogged;
            if (announce)
            {
                Log("----------------------------------------");
                Log("DEVICE GET BASLATILIYOR");
            }

            StatusText.Text = !_linkReady && _connectWaitLogged ? "Fare bağlanıyor…" : "Cihaz okunuyor...";

            await Protocol.EnsureDriverModeAsync(_device, Log);
            var poll = await Protocol.GetPollingAsync(_device);
            var dpi = await Protocol.GetDpiAsync(_device);

            if (announce)
            {
                Log($"POLLING -> {HzText(poll)}");
                Log($"DPI -> {DpiText(dpi)}");
            }
            UpdatePollingChoices();

            if (poll.Hz is int readHz)
            {
                SelectHz(readHz);
                _lastHz = readHz;
                UpdateLowPowerGate();
                UpdateDongleArt();
            }

            bool dpiOk = Protocol.IsSuccess(dpi.Status);
            if (dpiOk)
            {
                DpiBox.Text = dpi.X.ToString();
                _lastDpi = dpi.X;
            }

            if (!dpiOk || poll.Hz is null)
            {
                _needsFullRead = true;
                if (_linkReady)
                {
                    StatusText.Text = "Fare yanıt vermiyor";
                    CurrentText.Text = "Fareyi sabit tut (veya uyandır) ve Yenile'ye bas.";
                    Log("DEVICE GET INCOMPLETE -> fare yanit vermedi; pil/kademe okumasi atlandi");
                }
                else
                {
                    StatusText.Text = "Fare bağlanıyor…";
                    CurrentText.Text = "Dongle hazır. Fare telsizi birkaç saniye sürebilir.";
                    if (!_connectWaitLogged)
                    {
                        _connectWaitLogged = true;
                        Log("DEVICE GET -> fare telsizi henuz yok; baglaninca kendiliginden devam eder");
                    }
                }

                return false;
            }

            CurrentText.Text = $"Mevcut: {dpi.X} DPI · {poll.Hz.Value} Hz";
            StatusText.Text = "Hazır";
            Log("DEVICE GET SUCCESS");
            _needsFullRead = false;
            _linkReady = true;
            _connectWaitLogged = false;
            SyncDpiTimer();

            await ReadBatteryAsync();
            await ReadStagesAsync();
            await ReadTimeToSleepAsync();
            await ReadLowPowerAsync();
            await ReadSurfaceAsync();
            await ReadIndicatorLedAsync();
            await ReadFirmwareAsync();
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Hata";
            CurrentText.Text = "Cihaz okunamadi.";
            Log("DEVICE GET ERROR -> " + ex.Message);
            if (!quiet)
            {
                MessageBox.Show(
                    ex.Message + "\n\nDetaylari Debug / Device Log alaninda gorebilirsiniz.",
                    AppTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            return false;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task ApplyAsync(bool quiet = false)
    {
        if (_device is null || _busy)
        {
            return;
        }

        if (!int.TryParse(DpiBox.Text.Trim(), out var dpi) || dpi is < 100 or > 45000)
        {
            if (!quiet)
            {
                MessageBox.Show(
                    "DPI 100 ile 45000 arasinda olmalidir.",
                    AppTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            return;
        }

        SetBusy(true);

        try
        {
            var result = await MouseOps.ApplyAsync(_device, dpi, SelectedHz(), Log,
                text => StatusText.Text = text,
                () => _pollingRestartTick = Environment.TickCount64);
            _restoredPath = _device.Path;
            int hz = result.Hz;
            var verifyPoll = result.Poll;
            var verifyDpi = result.Dpi;
            bool dpiVerified = result.DpiVerified;
            bool pollVerified = result.PollVerified;

            if (dpiVerified)
            {
                DpiBox.Text = verifyDpi.X.ToString();
                _lastDpi = verifyDpi.X;
            }

            if (pollVerified)
            {
                SelectHz(verifyPoll.Hz!.Value);
                _lastHz = verifyPoll.Hz.Value;
                UpdateLowPowerGate();
                UpdateDongleArt();
            }

            StartDpiButtons();

            if (dpiVerified && pollVerified)
            {
                CurrentText.Text = $"Mevcut: {verifyDpi.X} DPI · {verifyPoll.Hz} Hz";
                bool matches = verifyDpi.X == dpi && verifyPoll.Hz == hz;
                if (matches)
                {
                    RememberSuccessfulApply(dpi, hz);
                }

                StatusText.Text = matches ? "Basariyla uygulandi" : "Uygulanamadı — fare meşguldü, tekrar dene";
                Log("========================================");
                Log(matches ? "APPLY SUCCESS" : "APPLY FAILED -> hedef ile okunan deger farkli (fare hareket ediyordu?)");
                Log($"FINAL -> DPI={verifyDpi.X} / POLLING={verifyPoll.Hz} Hz");
            }
            else
            {
                // Yazma basarili (aksi halde exception firlardi); yalnizca son okuma fare mesgul oldugu icin alinamadi.
                _needsFullRead = true;
                CurrentText.Text = "Uygulandı; fare sabitken Yenile ile doğrula.";
                StatusText.Text = "Uygulandı (doğrulama bekliyor)";
                Log("========================================");
                Log("APPLY DONE -> dogrulama okumasi fare mesgul oldugu icin alinamadi");
            }

            Log("HID CONNECTION -> STILL OPEN");
            Log("========================================");
            UpdateTrayToolTip();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Hata";
            Log("========================================");
            Log("APPLY ERROR");
            Log(ex.Message);
            Log("========================================");
            if (_device is { } device && (device.Handle.IsClosed || device.Handle.IsInvalid))
            {
                ScheduleDeviceScan(forceReconnect: true, delayMs: 1000);
            }

            if (!quiet)
            {
                MessageBox.Show(
                    ex.Message + "\n\nDetaylari Debug / Device Log alaninda gorebilirsiniz.",
                    AppTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }
}
