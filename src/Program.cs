using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WF = System.Windows.Forms;

namespace RazerLite;

/// <summary>
/// Giris noktasi. Ayni exe uc bicimde calisir: surekli acik kalan kucuk arka plan (WPF yuklemez),
/// kullanici pencereyi acinca calisan WPF islemi (--ui) ve kisa omurlu bildirim islemleri.
/// </summary>
internal static class Program
{
    /// <summary>Pencere islemi: --ui &lt;kanal adi&gt;. Yalnizca arka plan baslatir.</summary>
    public const string UiArg = "--ui";

    private const string ShowEventName = @"Local\RazerLite-ShowWindow";

    [STAThread]
    private static int Main(string[] args)
    {
        if (HandleHelperArgs(args))
        {
            return 0;
        }

        if (args.Length >= 2 && args[0] == UiArg)
        {
            return RunWindow(args[1]);
        }

        if (args.Length >= 3 && args[0] == Notify.ToastArg)
        {
            return RunToast(args[1], args[2], update: false);
        }

        if (args.Length >= 1 && args[0] == Notify.CheckUpdateArg)
        {
            return RunUpdateCheck();
        }

        return RunBackground(args);
    }

    // WPF turlerine yalnizca bu yontemler dokunur; arka planda hic derlenmez ve WPF yuklenmez.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWindow(string channel) => App.RunWindow(channel);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunToast(string title, string message, bool update) => App.RunToast(title, message, update);

    private static int RunUpdateCheck()
    {
        var (done, release) = Notify.WaitForUpdateAsync().GetAwaiter().GetResult();
        if (release is null)
        {
            return done ? Notify.ExitDone : Notify.ExitFailed;
        }

        return RunToast(
            $"{AppInfo.Title} · Güncelleme mevcut",
            $"Yeni sürüm {release.Tag} yayında (bu sürüm {AppInfo.VersionText}). Güncellemek için tıkla.",
            update: true);
    }

    private static int RunBackground(string[] args)
    {
        // WPF surecindeki farkindaligin aynisi; tepsi menusunun olcusu degismesin.
        WF.Application.SetHighDpiMode(WF.HighDpiMode.SystemAware);
        WF.Application.SetUnhandledExceptionMode(WF.UnhandledExceptionMode.CatchException);
        WF.Application.ThreadException += (_, e) => ReportCrash(e.Exception);

        // Tek ornek: ikinci kopya acilirsa ilk kopyanin penceresini one getir ve cik.
        // Guncelleme (--updated) eski surec kilidi birakana kadar bekler.
        bool afterUpdate = HasArg(args, Updater.UpdatedArg);
        bool owned = SingleInstance.Acquire(afterUpdate ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!owned)
        {
            // Kullanicinin az once actigi islem bizden; one gelme hakkini pencereye birak.
            AllowSetForegroundWindow(-1);
            showEvent.Set();
            return 0;
        }

        Updater.CleanupOldExe();

        if (Autostart.RelocateAndExitCurrent(args))
        {
            return 0;
        }

        SynchronizationContext.SetSynchronizationContext(new WF.WindowsFormsSynchronizationContext());
        using var background = new Background();
        background.Start(openWindow: !HasArg(args, Autostart.MinimizedArg));
        var registration = ThreadPool.RegisterWaitForSingleObject(
            showEvent, (_, _) => background.PostShowWindow(), null, Timeout.Infinite, executeOnlyOnce: false);

        WF.Application.Run();
        registration.Unregister(null);
        SingleInstance.Release();
        return 0;
    }

    private static bool HasArg(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Beklenmeyen hatalar sessizce kaybolmasin: dosyaya yaz ve goster.</summary>
    private static void ReportCrash(Exception ex)
    {
        WriteCrashLog(ex);
        ShowError(ex.Message);
    }

    public static void WriteCrashLog(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Settings.Directory);
            File.AppendAllText(
                Path.Combine(Settings.Directory, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // gunluk yazilamazsa yine de kullaniciya goster
        }
    }

    public static void ShowError(string text) =>
        WF.MessageBox.Show(text, AppInfo.Title, WF.MessageBoxButtons.OK, WF.MessageBoxIcon.Error);

    /// <summary>Kurulum ve yonetici guncellemesi tek-ornek kilidinden once biter; yoksa kopyalama ikinci kopya sanilip atlanir.</summary>
    private static bool HandleHelperArgs(string[] args)
    {
        var installAt = Array.FindIndex(args, a => string.Equals(a, Autostart.InstallArg, StringComparison.OrdinalIgnoreCase));
        if (installAt >= 0)
        {
            var source = installAt + 1 < args.Length ? args[installAt + 1] : Environment.ProcessPath;
            RunHelper(() =>
            {
                if (string.IsNullOrWhiteSpace(source))
                {
                    throw new InvalidOperationException("Kopyalanacak program bulunamadı.");
                }

                Autostart.CopyToInstallFolder(source);
            });
            return true;
        }

        var updateAt = Array.FindIndex(args, a => string.Equals(a, Updater.ApplyUpdateArg, StringComparison.OrdinalIgnoreCase));
        if (updateAt >= 0 && updateAt + 1 < args.Length)
        {
            RunHelper(() => Updater.ReplaceAndRestart(args[updateAt + 1], allowElevate: false));
            return true;
        }

        return false;
    }

    private static void RunHelper(Action action)
    {
        try
        {
            action();
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            Environment.Exit(1);
        }
    }

    [DllImport("user32.dll")]
    public static extern bool AllowSetForegroundWindow(int processId);
}
