using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RazerLite;

/// <summary>
/// Bildirim penceresi WPF ile cizilir. Arka plan WPF yuklemesin diye kisa omurlu ayri bir islemde gosterilir;
/// bildirim kapaninca o islem de biter.
/// </summary>
internal static class Notify
{
    public const string ToastArg = "--toast";
    public const string CheckUpdateArg = "--check-update";

    public const int ExitDone = 0;
    public const int ExitFailed = 1;
    public const int ExitClicked = 10;

    public static ProcessStartInfo ToastProcess(string title, string message) =>
        new(Environment.ProcessPath!, [ToastArg, title, message]) { UseShellExecute = false };

    public static ProcessStartInfo UpdateCheckProcess() =>
        new(Environment.ProcessPath!, [CheckUpdateArg]) { UseShellExecute = false };

    /// <summary>
    /// Guncelleme denetimi. Oturum acilirken ag henuz hazir olmayabilir; basarisiz denetim birkac kez
    /// tekrarlanir. Yeni surum varsa tam ekran oyun/sunum bitene kadar (en fazla 30 dk) beklenir.
    /// </summary>
    /// <returns>Gosterilecek surum; yoksa null. Checked: GitHub'a ulasilabildi mi.</returns>
    public static async Task<(bool Checked, Updater.Release? Release)> WaitForUpdateAsync()
    {
        foreach (var delaySeconds in new[] { 0, 30, 120 })
        {
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
            Updater.Release? release;
            try
            {
                release = await Updater.GetLatestAsync();
            }
            catch (Exception)
            {
                continue;
            }

            if (release is null || release.AssetUrl is null || !Updater.IsNewer(release.Version))
            {
                return (true, null);
            }

            for (int i = 0; i < 60 && !CanShowNow(); i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
            }

            return (true, CanShowNow() ? release : null);
        }

        return (false, null);
    }

    // QUERY_USER_NOTIFICATION_STATE: 2 BUSY, 3 D3D tam ekran, 4 sunum, 7 tam ekran UWP, 1 kilit ekrani.
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    /// <summary>Tam ekran oyun/sunum veya kilit ekrani yoksa true.</summary>
    public static bool CanShowNow()
    {
        if (SHQueryUserNotificationState(out int state) != 0)
        {
            return true;
        }

        return state is not (1 or 2 or 3 or 4 or 7);
    }
}
