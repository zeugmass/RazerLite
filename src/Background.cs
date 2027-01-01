using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO.Pipes;
using WF = System.Windows.Forms;

namespace RazerLite;

/// <summary>
/// Surekli acik kalan kucuk islem: tepsi, gorev cubugu seridi, DPI tusu, kisayollar, pil ve yeniden baglanma.
/// WPF turlerine dokunmaz. Pencere acikken fareyi, kisayollari ve ayar dosyasini pencere islemi yonetir
/// (_owns = false); tepsi ve serit burada kalir ve pencerenin gonderdigi degerleri gosterir.
/// </summary>
internal sealed class Background : IDisposable
{
    private const int MaxLogLines = 400;

    private readonly SynchronizationContext _sync = SynchronizationContext.Current!;
    private readonly MessageWindow _window;
    private readonly TrayIcon _tray;
    private TaskbarWidget? _widget;
    private readonly HotKeys _hotkeys;
    private readonly DpiButtonWatcher _dpiButtons = new();
    private readonly WF.Timer _batteryTimer = new() { Interval = 120_000 };
    private readonly WF.Timer _dpiTimer = new() { Interval = 1200 };
    private readonly WF.Timer _deviceChangeTimer = new() { Interval = 1000 };
    private readonly WF.Timer _handoverTimer = new() { Interval = 50 };
    private readonly List<string> _log = new();

    private Settings _settings;
    private HidWin.Device? _device;
    private DeviceState _state = new();
    private WindowPlacement? _placement;

    private bool _owns;              // fare ve kisayollar bu islemde
    private bool _exiting;
    private bool _syncing;           // menu isaretleri programdan degisiyor
    private bool _trayHintShown;
    private bool _busy;
    private bool _dpiStepRunning;
    private bool _dpiPollRunning;
    private bool _scanning;
    private bool _forceReconnect;    // uyanma sonrasi handle olmus olabilir; path ayni olsa bile yeniden ac
    private bool _linkReady;         // bu baglantida DPI ve Hz bir kez okundu
    private bool _needsFullRead;     // son okuma eksik kaldi; fare yanit verince tamamla
    private bool _connectWaitLogged;
    private bool _batteryBusyLogged;
    private bool _lowBatteryDeferLogged;
    private int _resumeRetries;

    private WindowSession? _session;
    private Process? _toast;
    private Process? _updateCheck;

    public Background()
    {
        _settings = Settings.Load();
        // Kayit defteri gercek durumdur; ayar dosyasini ona esitle.
        _settings.StartWithWindows = Autostart.IsEnabled();

        _window = new MessageWindow(this);
        _hotkeys = new HotKeys(_window.Handle, slot => _ = ApplyProfileAsync(slot, HotKeys.Label(_settings.ProfileHotkeys, slot)));

        _tray = new TrayIcon(LoadIcon(), AppInfo.Title);
        _tray.ShowRequested += () => ShowWindow();
        _tray.ExitRequested += RequestExit;
        _tray.ProfileRequested += slot =>
        {
            if (!Forward(Msg.Profile, slot))
            {
                _ = ApplyProfileAsync(slot, "tepsi");
            }
        };
        _tray.AutostartToggled += SetAutostart;
        _tray.MinimizeToTrayToggled += SetMinimizeToTray;
        _tray.TaskbarWidgetToggled += SetTaskbarWidget;
        _tray.TaskbarFieldToggled += ToggleTaskbarField;

        _batteryTimer.Tick += BatteryTimer_Tick;
        _dpiTimer.Tick += DpiTimer_Tick;
        _deviceChangeTimer.Tick += DeviceChangeTimer_Tick;
        _handoverTimer.Tick += (_, _) => TryGrant();
        _dpiButtons.Stepped += step => _sync.Post(_ => _ = StepDpiStageAsync(step), null);
        _dpiButtons.ReportSeen += hex => _sync.Post(_ => Log("DPI TUSU RAPOR -> " + hex), null);

        ApplySettingsToTray();
    }

    private static Icon LoadIcon()
    {
        using var stream = typeof(Background).Assembly.GetManifestResourceStream("tray.ico")!;
        return new Icon(stream);
    }

    public void Start(bool openWindow)
    {
        Log("========================================");
        Log($"{AppInfo.Title} baslatiliyor.");
        Log("Mode -> WINDOWS HID");
        Log("Desteklenen: " + string.Join(", ", HidWin.KnownDevices.Values.Select(d => d.Title).Distinct()));
        Log("========================================");

        if (openWindow)
        {
            // Fareyi dogrudan pencere acar; acilamazsa islem bitince TakeOver devralir.
            ShowWindow();
        }

        if (_session is null)
        {
            _ = TakeOverAsync();
        }

        StartUpdateCheck();
    }

    private void Log(string text)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {text}";
        if (_session is { Ready: true } session)
        {
            session.Channel!.Send(Msg.Log, line);
            return;
        }

        _log.Add(line);
        if (_log.Count > MaxLogLines)
        {
            _log.RemoveRange(0, _log.Count - MaxLogLines);
        }
    }

    // ------------------------------------------------------------------
    // Pencere islemi ve devir
    // ------------------------------------------------------------------

    /// <summary>Bir pencere islemi ve onunla acik kanal.</summary>
    private sealed class WindowSession(Process process, NamedPipeServerStream pipe)
    {
        public Process Process { get; } = process;
        public NamedPipeServerStream Pipe { get; } = pipe;
        public UiChannel? Channel { get; set; }

        /// <summary>Init gonderildi: ayarlarin sahibi artik pencere.</summary>
        public bool Ready => Channel is not null;
        public long StartedAt { get; } = Environment.TickCount64;
    }

    public void PostShowWindow() => _sync.Post(_ => ShowWindow(), null);

    private void ShowWindow(string page = "")
    {
        if (_exiting)
        {
            return;
        }

        if (_session is { } current)
        {
            if (current.Ready)
            {
                Program.AllowSetForegroundWindow(current.Process.Id);
                current.Channel!.Send(Msg.Show, page);
                return;
            }

            if (Environment.TickCount64 - current.StartedAt < 20_000)
            {
                return;
            }

            // Pencere islemi acilamadi: birak, yenisini dene.
            EndSession(current);
            KillQuietly(current.Process);
        }

        var name = "RazerLite-" + Guid.NewGuid().ToString("N");
        NamedPipeServerStream? pipe = null;
        try
        {
            pipe = UiChannel.CreateServer(name);
            var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [Program.UiArg, name]) { UseShellExecute = false })
                ?? throw new InvalidOperationException("Pencere açılamadı.");
            var session = new WindowSession(process, pipe);
            _session = session;
            WatchExit(process, () => OnWindowProcessExited(session));
            _ = ServeWindowAsync(session, page);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.IO.IOException)
        {
            pipe?.Dispose();
            Log("WINDOW ERROR -> " + ex.Message);
            Program.ShowError(ex.Message);
        }
    }

    private void WatchExit(Process process, Action onExit)
    {
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => _sync.Post(_ =>
        {
            onExit();
            process.Dispose();
        }, null);
    }

    private async Task ServeWindowAsync(WindowSession session, string page)
    {
        try
        {
            await session.Pipe.WaitForConnectionAsync();
        }
        catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
        {
            return;
        }

        if (_session != session)
        {
            return;
        }

        var channel = new UiChannel(session.Pipe);
        var init = new ChannelMessage
        {
            Type = Msg.Init,
            Text = page,
            Settings = _settings,
            State = _state,
            Placement = _placement,
            Log = _log.ToList(),
        };
        channel.Send(init);
        _log.Clear();
        session.Channel = channel;
        channel.Listen(
            message => _sync.Post(_ => OnWindowMessage(session, message), null),
            () => { });
    }

    private void OnWindowMessage(WindowSession session, ChannelMessage message)
    {
        if (_session != session)
        {
            return;
        }

        switch (message.Type)
        {
            case Msg.Take:
                _handoverTimer.Start();
                TryGrant();
                break;
            case Msg.Settings when message.Settings is { } settings:
                _settings = settings;
                ApplySettingsToTray();
                break;
            case Msg.State when message.State is { } state:
                _state = state;
                UpdateTray();
                break;
            case Msg.Balloon:
                _tray.Balloon(message.Title ?? AppInfo.Title, message.Text ?? "");
                break;
            case Msg.Toast:
                ShowToast(message.Title ?? AppInfo.Title, message.Text ?? "");
                break;
            case Msg.Release:
                _settings = message.Settings ?? _settings;
                _state = message.State ?? _state;
                _placement = message.Placement;
                EndSession(session);
                _log.AddRange(message.Log ?? []);
                ApplySettingsToTray();
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    _tray.Balloon(AppInfo.Title, "Tepside çalışmaya devam ediyor. Çift tık: göster · Sağ tık: profiller / çıkış.");
                }

                _ = TakeOverAsync();
                break;
            case Msg.MutexRelease:
                SingleInstance.Release();
                session.Channel!.Send(Msg.MutexDone);
                break;
            case Msg.MutexReacquire:
                SingleInstance.Reacquire();
                break;
            case Msg.Exit:
                // Fare penceredeyse normal moda o aldi (veya yeni surum devraliyor).
                _ = LeaveAndQuitAsync();
                break;
        }
    }

    /// <summary>Suren islem bitince fareyi pencereye birakir; iki islem ayni anda komut gondermez.</summary>
    private void TryGrant()
    {
        if (_session is not { Ready: true } session)
        {
            _handoverTimer.Stop();
            return;
        }

        if (_owns && (_busy || _dpiStepRunning || _dpiPollRunning || _scanning))
        {
            return;
        }

        _handoverTimer.Stop();
        // Uyanma sonrasi bekleyen yeniden baglanma pencereye gecer; kayitli profil o baglantida geri yazilir.
        if (_forceReconnect)
        {
            _state.RestoreAttempts = 0;
        }

        ReleaseDevice();
        _owns = false;
        session.Channel!.Send(new ChannelMessage { Type = Msg.Granted, State = _state });
    }

    private void ReleaseDevice()
    {
        _batteryTimer.Stop();
        _dpiTimer.Stop();
        _deviceChangeTimer.Stop();
        _forceReconnect = false;
        _dpiButtons.Stop();
        _hotkeys.UnregisterAll();
        _device?.Dispose();
        _device = null;
        _linkReady = false;
    }

    private void EndSession(WindowSession session)
    {
        if (_session == session)
        {
            _session = null;
        }

        _handoverTimer.Stop();
        if (session.Channel is { } channel)
        {
            channel.Dispose();
        }
        else
        {
            session.Pipe.Dispose();
        }
    }

    private void OnWindowProcessExited(WindowSession session)
    {
        if (_session != session)
        {
            return;
        }

        // Cikis iletisi olmadan bitti (cokme veya zorla kapatma): fareyi geri al.
        EndSession(session);
        Log("WINDOW -> pencere islemi beklenmedik bicimde kapandi");
        if (!_exiting && !_owns)
        {
            _ = TakeOverAsync();
        }
    }

    private async Task TakeOverAsync()
    {
        if (_exiting || _owns)
        {
            return;
        }

        _owns = true;
        _resumeRetries = 0;
        RegisterHotkeys();
        await ConnectAsync();
    }

    /// <summary>Pencere acikken menu komutlarini ona iletir.</summary>
    private bool Forward(string type, int value)
    {
        if (_session is not { Ready: true } session)
        {
            return false;
        }

        session.Channel!.Send(type, value: value);
        return true;
    }

    // ------------------------------------------------------------------
    // Tepsi, serit ve ayarlar
    // ------------------------------------------------------------------

    private void ApplySettingsToTray()
    {
        if (_settings.TaskbarWidgetFields == TaskbarFields.None)
        {
            _settings.TaskbarWidgetFields = TaskbarFields.All;
        }

        _syncing = true;
        try
        {
            _tray.SetChecks(_settings.StartWithWindows, _settings.MinimizeToTray);
            _tray.SetTaskbarWidget(_settings.ShowTaskbarWidget, _settings.TaskbarWidgetFields);
            _tray.SetProfiles(_settings.Profiles, _settings.ProfileHotkeys);
        }
        finally
        {
            _syncing = false;
        }

        ApplyTaskbarWidget();
        if (!_settings.AutoCheckUpdates && _updateCheck is { } check)
        {
            _updateCheck = null;
            KillQuietly(check);
        }
    }

    private void ApplyTaskbarWidget()
    {
        if (!_settings.ShowTaskbarWidget)
        {
            _widget?.Dispose();
            _widget = null;
            _tray.SetIconVisible(true);
            return;
        }

        if (_widget is not null)
        {
            _widget.SetFields(_settings.TaskbarWidgetFields);
            return;
        }

        try
        {
            using var icon = LoadIcon();
            var widget = new TaskbarWidget(icon);
            _widget = widget;
            widget.Clicked += () => _sync.Post(_ => ShowWindow(), null);
            widget.MenuRequested += () => _sync.Post(_ => _tray.ShowMenu(WF.Cursor.Position), null);
            // Serit gorunurken tepsi ikonu gereksiz; gorunmezse (dikey cubuk, Explorer yok) programa tepsiden ulasilir.
            widget.ShownChanged += shown => _sync.Post(_ =>
            {
                if (ReferenceEquals(_widget, widget))
                {
                    _tray.SetIconVisible(!shown);
                }
            }, null);
            widget.SetFields(_settings.TaskbarWidgetFields);
            UpdateTray();
        }
        catch (Exception ex)
        {
            Log("TASKBAR WIDGET ERROR -> " + ex.Message);
            _tray.SetIconVisible(true);
        }
    }

    private void UpdateTray()
    {
        var s = _state;
        _widget?.SetValues(s.Connected, s.Dpi > 0 ? s.Dpi : null, s.Hz > 0 ? s.Hz : null, s.Battery, s.Charging);

        var parts = new List<string> { AppInfo.Title, s.Connected ? s.Title ?? "" : "cihaz bekleniyor" };
        if (s.Connected)
        {
            if (s.Dpi > 0) parts.Add($"{s.Dpi} DPI");
            if (s.Hz > 0) parts.Add($"{s.Hz} Hz");
            if (s.Battery is int pct) parts.Add($"Pil %{pct}" + (s.Charging ? " (şarj)" : ""));
        }

        _tray.SetToolTip(string.Join(" · ", parts));
    }

    private void SetAutostart(bool on)
    {
        if (_syncing || Forward(Msg.Autostart, on ? 1 : 0))
        {
            return;
        }

        try
        {
            Autostart.Set(on);
            _settings.StartWithWindows = on;
            _settings.Save();
            Log($"AUTOSTART -> {(on ? "ACIK" : "KAPALI")}");
        }
        catch (Exception ex)
        {
            Log("AUTOSTART ERROR -> " + ex.Message);
            Program.ShowError(ex.Message);
            _settings.StartWithWindows = Autostart.IsEnabled();
        }

        ApplySettingsToTray();
    }

    private void SetMinimizeToTray(bool on)
    {
        if (_syncing || Forward(Msg.MinimizeToTray, on ? 1 : 0))
        {
            return;
        }

        _settings.MinimizeToTray = on;
        _settings.Save();
        Log($"TEPSIYE KUCULT -> {(on ? "ACIK" : "KAPALI")}");
    }

    private void SetTaskbarWidget(bool on)
    {
        if (Forward(Msg.Widget, on ? 1 : 0))
        {
            return;
        }

        _settings.ShowTaskbarWidget = on;
        _settings.Save();
        Log($"GOREV CUBUGU SERIDI -> {(on ? "ACIK" : "KAPALI")}");
        ApplySettingsToTray();
    }

    private void ToggleTaskbarField(TaskbarFields field)
    {
        if (Forward(Msg.WidgetField, (int)field))
        {
            return;
        }

        var next = _settings.TaskbarWidgetFields ^ field;
        if (next == TaskbarFields.None)
        {
            // Son alan kapatilamaz; seridi kaldirmak icin "gizle" kullanilir.
            return;
        }

        _settings.TaskbarWidgetFields = next;
        _settings.Save();
        Log($"GOREV CUBUGU ALANLARI -> {next}");
        ApplySettingsToTray();
    }

    private void RegisterHotkeys()
    {
        var failed = _hotkeys.RegisterAll(_settings.ProfileHotkeys, _settings.Profiles.Count);
        if (failed.Count > 0)
        {
            Log("HOTKEY -> kayit edilemedi: "
                + string.Join(", ", failed.Select(s => $"{s} ({HotKeys.Label(_settings.ProfileHotkeys, s)})")));
        }
    }

    // ------------------------------------------------------------------
    // Bildirimler (ayri, kisa omurlu islem)
    // ------------------------------------------------------------------

    private void ShowToast(string title, string message)
    {
        if (_toast is { } old)
        {
            KillQuietly(old);
        }

        _toast = StartChild(Notify.ToastProcess(title, message), (process, _) =>
        {
            if (_toast == process)
            {
                _toast = null;
            }
        });
    }

    /// <summary>Her acilista (Windows ile baslarken dahil) ayar aciksa sessizce denetle.</summary>
    private void StartUpdateCheck()
    {
        if (!_settings.AutoCheckUpdates || _updateCheck is not null)
        {
            return;
        }

        _updateCheck = StartChild(Notify.UpdateCheckProcess(), (process, code) =>
        {
            if (_updateCheck != process)
            {
                return;
            }

            _updateCheck = null;
            Log(code == Notify.ExitFailed ? "UPDATE ERROR -> denetlenemedi" : "UPDATE -> denetlendi");
            if (code == Notify.ExitClicked)
            {
                ShowWindow("about");
            }
        });
    }

    private Process? StartChild(ProcessStartInfo start, Action<Process, int> onExit)
    {
        try
        {
            var process = Process.Start(start);
            if (process is not null)
            {
                WatchExit(process, () =>
                {
                    int code = process.ExitCode;
                    onExit(process, code);
                });
            }

            return process;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log("NOTIFY ERROR -> " + ex.Message);
            return null;
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // zaten kapanmis
        }
    }

    // ------------------------------------------------------------------
    // Cihaz
    // ------------------------------------------------------------------

    /// <summary>Uygun Razer cihazini (kablolu fare > dongle > kablosuz) acar ve okur. Cihaz yoksa bekleme durumuna gecer.</summary>
    private async Task ConnectAsync()
    {
        _busy = true;
        try
        {
            _linkReady = false;
            _device = await Task.Run(() => HidWin.Open());
            if (!string.Equals(_state.Path, _device.Path, StringComparison.OrdinalIgnoreCase))
            {
                // Devir sirasinda baska baglantiya gecilmis: kayitli profil bu baglantida yeniden yazilir.
                _state.RestoreAttempts = 0;
            }

            _state.Path = _device.Path;
            _state.Title = _device.Info.Title;
            Log($"DEVICE -> {_device.Info.Title} (VID=1532 PID={_device.Pid:X4})");
            Log($"PATH -> {_device.Path}");
            StartDpiButtons();
            await DeviceProbe.RunAsync(_device, Log);

            // Windows acilisinda dongle hemen gorunur, fare telsizi birkac saniye sonra gelir.
            await ReadDeviceAsync();
            _batteryTimer.Interval = _linkReady ? 120_000 : 3_000;
            _batteryTimer.Start();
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
            _busy = false;
        }

        UpdateTray();
        if (_linkReady)
        {
            await RestoreSavedSettingsAsync();
        }
    }

    private void EnterWaitingState()
    {
        _batteryTimer.Stop();
        _dpiTimer.Stop();
        _dpiButtons.Stop();
        _linkReady = false;
        _connectWaitLogged = false;
        _needsFullRead = false;
        _state.Connected = false;
        _state.Battery = null;
        _state.Charging = false;
        _state.LowBatteryWarnedAt = null;
        if (Environment.TickCount64 - _state.PollingRestartTick > 8000)
        {
            _state.RestoreAttempts = 0;
        }

        UpdateTray();
    }

    private bool WiredLink => _device?.Info.Mode == HidWin.LinkMode.Wired;

    private async Task ReadDeviceAsync()
    {
        if (_device is null)
        {
            return;
        }

        _busy = true;
        try
        {
            _state.Connected = true;
            await Protocol.EnsureDriverModeAsync(_device, Log);
            var poll = await Protocol.GetPollingAsync(_device);
            var dpi = await Protocol.GetDpiAsync(_device);
            if (_linkReady || !_connectWaitLogged)
            {
                Log($"POLLING -> {MouseOps.HzText(poll)}");
                Log($"DPI -> {MouseOps.DpiText(dpi)}");
            }

            if (poll.Hz is int hz)
            {
                _state.Hz = hz;
            }

            bool dpiOk = Protocol.IsSuccess(dpi.Status);
            if (dpiOk)
            {
                _state.Dpi = dpi.X;
            }

            if (!dpiOk || poll.Hz is null)
            {
                _needsFullRead = true;
                if (!_linkReady && !_connectWaitLogged)
                {
                    _connectWaitLogged = true;
                    Log("DEVICE GET -> fare telsizi henuz yok; baglaninca kendiliginden devam eder");
                }

                return;
            }

            _needsFullRead = false;
            _linkReady = true;
            _connectWaitLogged = false;
            _dpiTimer.Start();
            UpdateTray();
            await ReadBatteryAsync(background: false);
        }
        catch (Exception ex)
        {
            Log("DEVICE GET ERROR -> " + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private void StartDpiButtons()
    {
        if (_device is null)
        {
            return;
        }

        _dpiButtons.Start(_device.Pid);
        Log($"DPI TUSU -> {_dpiButtons.OpenedCount} giris koleksiyonu dinleniyor");
    }

    private async Task StepDpiStageAsync(int step)
    {
        if (!_owns || _device is null || _exiting || _busy || _dpiStepRunning)
        {
            return;
        }

        _dpiStepRunning = true;
        try
        {
            if (await MouseOps.StepStageAsync(_device, step, Log) is null)
            {
                return;
            }

            var dpi = await Protocol.GetDpiAsync(_device);
            if (Protocol.IsSuccess(dpi.Status) && dpi.X is >= 100 and <= 45000)
            {
                _state.Dpi = dpi.X;
                UpdateTray();
                Log($"DPI -> {dpi.X} (fare tusu)");
            }
        }
        catch (Exception ex)
        {
            Log("DPI TUSU -> " + ex.Message);
        }
        finally
        {
            _dpiStepRunning = false;
        }
    }

    /// <summary>DPI tusu ayri dinlenir. Bu yoklama, kademe program disindan degisirse gosterge geride kalmasin diyedir.</summary>
    private async void DpiTimer_Tick(object? sender, EventArgs e)
    {
        if (!_owns || _dpiPollRunning || _busy || _dpiStepRunning || !_linkReady || _device is null || _exiting)
        {
            return;
        }

        _dpiPollRunning = true;
        try
        {
            var dpi = await Protocol.GetDpiAsync(_device, 500);
            if (Protocol.IsSuccess(dpi.Status) && dpi.X is >= 100 and <= 45000 && dpi.X != _state.Dpi)
            {
                _state.Dpi = dpi.X;
                UpdateTray();
                Log($"DPI -> {dpi.X} (fare)");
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

    private async void BatteryTimer_Tick(object? sender, EventArgs e)
    {
        if (!_owns || _busy || _device is null || _exiting)
        {
            return;
        }

        if (!_linkReady)
        {
            await ReadDeviceAsync();
            _batteryTimer.Interval = _linkReady ? 120_000 : 3_000;
            if (_linkReady)
            {
                await RestoreSavedSettingsAsync();
            }

            return;
        }

        _busy = true;
        bool ok;
        try
        {
            ok = await ReadBatteryAsync(background: true);
        }
        finally
        {
            _busy = false;
        }

        // Dusuk pilde daha sik bak (2 dk -> 45 sn); normalde 2 dk.
        bool low = _state is { Battery: int p, Charging: false } && p <= _settings.LowBatteryPercent;
        _batteryTimer.Interval = low ? 45_000 : 120_000;

        if (ok && _needsFullRead && _device is not null)
        {
            Log("DEVICE GET -> fare tekrar ulasilabilir, eksik okuma tamamlaniyor");
            await ReadDeviceAsync();
        }
    }

    /// <param name="background">Zamanlayici okumasi: kisa butce, BUSY'de son deger korunur, log tekrarlanmaz.</param>
    private async Task<bool> ReadBatteryAsync(bool background)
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
                _state.Battery = pct;
                _state.Charging = b.Charging;
                _batteryBusyLogged = false;
                Log($"BATTERY -> %{pct}{(b.Charging ? " (sarj)" : "")}");
                UpdateTray();
                MaybeWarnLowBattery(pct, b.Charging);
                return true;
            }

            if (background && _state.Battery is int keep)
            {
                if (!_batteryBusyLogged)
                {
                    _batteryBusyLogged = true;
                    Log($"BATTERY -> {Protocol.StatusText(b.Status)}; fare mesgul, son deger (%{keep}) korunuyor");
                }

                return false;
            }

            _state.Battery = null;
            _state.Charging = b.Charging;
            Log($"BATTERY -> {MouseOps.Transient(b.Status)}");
        }
        catch (Exception ex)
        {
            Log("BATTERY ERROR -> " + ex.Message);
        }

        UpdateTray();
        return false;
    }

    /// <summary>
    /// Esik alti + sarj degil: esikte uyar, sonra her %5 dususte tekrar uyar (or. 20, 15, 10, 5).
    /// Tam ekran oyun/sunumda bir sonraki pil okumasina ertelenir. Sarj baslayinca veya esigin
    /// ustune cikinca sifirlanir.
    /// </summary>
    private void MaybeWarnLowBattery(int percent, bool charging)
    {
        int threshold = _settings.LowBatteryPercent;
        if (charging || percent > threshold)
        {
            _state.LowBatteryWarnedAt = null;
            return;
        }

        if (!_settings.LowBatteryWarn || (_state.LowBatteryWarnedAt is int last && percent > last - 5))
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
        _state.LowBatteryWarnedAt = percent;
        Log($"BATTERY WARN -> %{percent} (esik %{threshold})");
        ShowToast($"{AppInfo.Title} · Düşük pil", $"Fare pili %{percent}. Şarja takmanı öneririm.");
    }

    // ------------------------------------------------------------------
    // Profil uygulama ve geri yukleme
    // ------------------------------------------------------------------

    private async Task ApplyProfileAsync(int slot, string source, bool quiet = false)
    {
        if (!_owns || slot < 1 || slot > _settings.Profiles.Count)
        {
            return;
        }

        if (_device is null || _busy)
        {
            Log($"PROFIL {slot} ({source}) -> mesgul, atlandi");
            return;
        }

        var p = _settings.Profiles[slot - 1];
        int hz = MouseOps.ClampHz(_device, p.RateFor(WiredLink));
        Log($"PROFIL {slot} ({source}) -> {p.Name}: {p.Dpi} DPI / {p.RatesText}");
        await ApplyAsync(p.Dpi, hz, slot, quiet);

        if (!quiet && _state.Dpi == p.Dpi && _state.Hz == hz)
        {
            _tray.Balloon(AppInfo.Title, $"{p.Name} uygulandı: {p.Dpi} DPI · {hz} Hz");
        }
    }

    private async Task ApplyAsync(int dpi, int wantedHz, int slot, bool quiet)
    {
        if (_device is null || _busy)
        {
            return;
        }

        string? error = null;
        _busy = true;
        try
        {
            var result = await MouseOps.ApplyAsync(_device, dpi, wantedHz, Log, null,
                () => _state.PollingRestartTick = Environment.TickCount64);
            _state.Path = _device.Path;
            if (result.DpiVerified)
            {
                _state.Dpi = result.Dpi.X;
            }

            if (result.PollVerified)
            {
                _state.Hz = result.Poll.Hz!.Value;
            }

            StartDpiButtons();
            if (result.DpiVerified && result.PollVerified)
            {
                bool matches = result.Dpi.X == dpi && result.Poll.Hz == result.Hz;
                if (matches)
                {
                    RememberSuccessfulApply(dpi, result.Hz, slot);
                }

                Log(matches ? "APPLY SUCCESS" : "APPLY FAILED -> hedef ile okunan deger farkli (fare hareket ediyordu?)");
            }
            else
            {
                _needsFullRead = true;
                Log("APPLY DONE -> dogrulama okumasi fare mesgul oldugu icin alinamadi");
            }

            UpdateTray();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log("APPLY ERROR -> " + ex.Message);
            if (_device is { } device && (device.Handle.IsClosed || device.Handle.IsInvalid))
            {
                ScheduleDeviceScan(forceReconnect: true, delayMs: 1000);
            }
        }
        finally
        {
            _busy = false;
        }

        if (error is not null && !quiet)
        {
            Program.ShowError(error + "\n\nDetaylari Debug / Device Log alaninda gorebilirsiniz.");
        }
    }

    private void RememberSuccessfulApply(int dpi, int hz, int slot)
    {
        bool wired = WiredLink;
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
        _settings.Save();
    }

    /// <summary>
    /// Fare acilista onboard bellegindeki hizla uyanir (V4 Pro'da sikca 2000 veya 4000).
    /// Son uygulanan profil veya son Uygula, baglanti hazir olunca bir kez yeniden yazilir.
    /// Pencereden devralinan baglantida yazilmaz (RestoreAttempts tasinir).
    /// </summary>
    private async Task RestoreSavedSettingsAsync()
    {
        if (_state.RestoreAttempts >= 1 || _device is null || _busy)
        {
            return;
        }

        _state.RestoreAttempts = 1;
        int slot = _settings.ActiveProfile;
        if (slot >= 1 && slot <= _settings.Profiles.Count)
        {
            var p = _settings.Profiles[slot - 1];
            int hz = MouseOps.ClampHz(_device, p.RateFor(WiredLink));
            if (_state.Dpi == p.Dpi && _state.Hz == hz)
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
            && (_state.Dpi != _settings.LastDpi || _state.Hz != _settings.LastHz))
        {
            Log($"SON AYAR -> acilista geri yukleniyor ({_settings.LastDpi} DPI / {_settings.LastHz} Hz)");
            await ApplyAsync(_settings.LastDpi, _settings.LastHz, slot: 0, quiet: true);
        }
    }

    // ------------------------------------------------------------------
    // USB tak/cikar + uyku/uyanma izleme
    // ------------------------------------------------------------------

    private const int WmEndSession = 0x0016;
    private const int WmDeviceChange = 0x0219;
    private const int WmPowerBroadcast = 0x0218;
    private const int DbtDevNodesChanged = 0x0007;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int PbtApmSuspend = 0x0004;
    private const int PbtApmResumeCritical = 0x0006;
    private const int PbtApmResumeSuspend = 0x0007;
    private const int PbtApmResumeAutomatic = 0x0012;

    /// <summary>Gorunmez ust duzey pencere: kisayol, USB, guc ve oturum kapanisi yayinlarini alir.</summary>
    private sealed class MessageWindow : WF.NativeWindow
    {
        private readonly Background _owner;

        public MessageWindow(Background owner)
        {
            _owner = owner;
            CreateHandle(new WF.CreateParams { Caption = "RazerLite", Style = unchecked((int)0x80000000), ExStyle = 0x80 });
        }

        protected override void WndProc(ref WF.Message m)
        {
            _owner.OnWindowsMessage(m.Msg, m.WParam);
            base.WndProc(ref m);
        }
    }

    private void OnWindowsMessage(int msg, IntPtr wParam)
    {
        if (msg == WmEndSession && wParam != IntPtr.Zero)
        {
            // Windows bu ileti donunce sureci sonlandirabilir: fareyi beklemeden normal moda al.
            if (!_exiting && _owns && _device is { } device)
            {
                MouseOps.LeaveDriverModeBlocking(device);
            }

            Quit();
            return;
        }

        if (!_owns || _exiting)
        {
            return;
        }

        if (_hotkeys.HandleMessage(msg, wParam))
        {
            return;
        }

        int ev = (int)wParam.ToInt64();
        if (msg == WmPowerBroadcast)
        {
            if (ev == PbtApmSuspend)
            {
                // Uykuya girerken handle'i hemen birak; uyaninca taze acilir.
                Log("POWER -> uyku / bekletme");
                _batteryTimer.Stop();
                _dpiTimer.Stop();
                _dpiButtons.Stop();
                if (_device is not null && !_busy)
                {
                    _device.Dispose();
                    _device = null;
                }
            }
            else if (ev is PbtApmResumeAutomatic or PbtApmResumeSuspend or PbtApmResumeCritical)
            {
                Log("POWER -> uyanma, cihaz yeniden baglanacak");
                _resumeRetries = 0;
                ScheduleDeviceScan(forceReconnect: true, delayMs: 2000);
            }
        }
        else if (msg == WmDeviceChange && ev is DbtDevNodesChanged or DbtDeviceArrival or DbtDeviceRemoveComplete)
        {
            ScheduleDeviceScan(forceReconnect: false, delayMs: 1000);
        }
    }

    private void ScheduleDeviceScan(bool forceReconnect, int delayMs)
    {
        _forceReconnect |= forceReconnect;
        _deviceChangeTimer.Stop();
        _deviceChangeTimer.Interval = delayMs;
        _deviceChangeTimer.Start();
    }

    private async void DeviceChangeTimer_Tick(object? sender, EventArgs e)
    {
        _deviceChangeTimer.Stop();
        _deviceChangeTimer.Interval = 1000;
        if (!_owns || _exiting)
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
                return;
            }

            Log(force
                ? $"DEVICE CHANGE -> uyanma sonrasi yeniden baglaniyor ({_device.Info.Title})"
                : present
                    ? $"DEVICE CHANGE -> kablo takildi, {_device.Info.Title} yerine kablolu fareye geciliyor"
                    : $"DEVICE CHANGE -> {_device.Info.Title} ayrildi");
            _batteryTimer.Stop();
            _dpiTimer.Stop();
            _dpiButtons.Stop();
            _device.Dispose();
            _device = null;
        }

        if (best is null)
        {
            EnterWaitingState();
            Log("DEVICE CHANGE -> uygun Razer cihazi yok, bekleniyor");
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
        bool pollingRestart = _state.PollingRestartTick != 0 && Environment.TickCount64 - _state.PollingRestartTick < 8000;
        _state.PollingRestartTick = 0;
        if (!pollingRestart)
        {
            _state.RestoreAttempts = 0;
        }
        else
        {
            _state.Path = best;
        }

        await ConnectAsync();
    }

    // ------------------------------------------------------------------
    // Cikis
    // ------------------------------------------------------------------

    private async void RequestExit()
    {
        if (_exiting)
        {
            return;
        }

        if (_session is { Ready: true } session)
        {
            // Fare pencerede: o normal moda alip Exit gonderir. Yanit vermezse beklemeden cik.
            session.Channel!.Send(Msg.Exit);
            await Task.Delay(6000);
        }

        await LeaveAndQuitAsync();
    }

    /// <summary>Fare hala buradaysa normal moda alir (DPI tusu cihazda calissin), sonra kapanir.</summary>
    private async Task LeaveAndQuitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _batteryTimer.Stop();
        _dpiTimer.Stop();
        _deviceChangeTimer.Stop();
        _dpiButtons.Stop();
        if (_device is { } device)
        {
            await Task.WhenAny(Protocol.LeaveDriverModeAsync(device), Task.Delay(2500));
        }

        Quit();
    }

    private bool _quit;

    private void Quit()
    {
        if (_quit)
        {
            return;
        }

        _quit = true;
        _exiting = true;
        ReleaseDevice();
        foreach (var child in new[] { _toast, _updateCheck })
        {
            if (child is not null)
            {
                KillQuietly(child);
            }
        }

        _widget?.Dispose();
        _widget = null;
        _tray.Dispose();
        WF.Application.ExitThread();
    }

    public void Dispose()
    {
        Quit();
        _window.DestroyHandle();
    }
}
