namespace RazerLite;

/// <summary>Hem arka planin hem pencerenin kullandigi fare islem dizileri; iki islem ayni komutlari ayni sirayla gonderir.</summary>
internal static class MouseOps
{
    public sealed record ApplyResult(int Hz, (int X, int Y, byte Status) Dpi, (int? Hz, byte Raw, byte Status) Poll)
    {
        public bool DpiVerified => Protocol.IsSuccess(Dpi.Status);
        public bool PollVerified => Protocol.IsSuccess(Poll.Status) && Poll.Hz is not null;
    }

    /// <summary>Istenen Hz bu baglantida yoksa en yakin desteklenen degeri verir.</summary>
    public static int ClampHz(HidWin.Device? device, int hz)
    {
        if (device is null)
        {
            return hz;
        }

        var supported = Protocol.SupportedRates(device);
        if (supported.Contains(hz))
        {
            return hz;
        }

        return supported.OrderBy(h => Math.Abs(h - hz)).ThenByDescending(h => h).First();
    }

    /// <summary>DPI ve Hz yazar, sonra geri okur. Yazma basarisizsa hata firlatir.</summary>
    /// <param name="onPollingWrite">Hz yazimindan hemen once; cihaz bu yuzden yeniden numaralanir.</param>
    public static async Task<ApplyResult> ApplyAsync(
        HidWin.Device device,
        int dpi,
        int wantedHz,
        Action<string> log,
        Action<string>? status,
        Action onPollingWrite)
    {
        int hz = ClampHz(device, wantedHz);
        log("========================================");
        log("APPLY BASLATILDI");
        if (hz != wantedHz)
        {
            log($"POLLING -> {wantedHz} Hz bu baglantida ({device.Info.ModeText}) desteklenmiyor, {hz} Hz uygulanacak");
        }
        log($"TARGET -> DPI={dpi} / POLLING={hz} Hz");
        await Protocol.EnsureDriverModeAsync(device, log);

        status?.Invoke($"DPI {dpi} uygulaniyor...");
        log($"DPI SET -> {dpi}");
        var dpiResult = await Protocol.SetDpiAsync(device, dpi);
        log($"DPI READBACK -> {DpiText(dpiResult)}");

        log("DEVICE SETTLE -> 150 ms");
        await Task.Delay(150);

        status?.Invoke($"Polling {hz} Hz uygulaniyor...");
        log($"POLLING SET -> {hz} Hz");
        onPollingWrite();
        var pollResult = await Protocol.SetPollingAsync(device, hz, log);
        log($"POLLING READBACK -> {HzText(pollResult)}");

        if (Protocol.IsSuccess(pollResult.Status) && pollResult.Hz is int got && got != hz)
        {
            // Dongle komutu kabul etti ama deger degismedi (genelde fare o an hareket ediyordu): bir kez daha dene.
            status?.Invoke($"Polling {hz} Hz tekrar deneniyor...");
            log($"POLLING RETRY -> okunan {got} Hz, hedef {hz} Hz; komut tekrarlaniyor");
            await Task.Delay(300);
            onPollingWrite();
            pollResult = await Protocol.SetPollingAsync(device, hz, log);
            log($"POLLING READBACK -> {HzText(pollResult)}");
        }

        status?.Invoke("Dogrulaniyor...");
        log("========================================");
        log("VERIFICATION BASLATILDI");
        // Hz yazimi dongle'i yeniden numaralandirir; mod bu tutamakta tekrar yazilir.
        await Protocol.EnsureDriverModeAsync(device, log);

        var verifyPoll = await Protocol.GetPollingAsync(device);
        var verifyDpi = await Protocol.GetDpiAsync(device);
        log($"VERIFY READBACK -> DPI={DpiText(verifyDpi)} / Polling={HzText(verifyPoll)}");
        return new ApplyResult(hz, verifyDpi, verifyPoll);
    }

    /// <summary>
    /// DPI tusu surucu modunda kademeyi kendisi degistirmez. Cihazdaki tabloyu okuyup
    /// bir sonraki (veya onceki) kademeyi aktif yazar. Kademe yoksa null.
    /// </summary>
    public static async Task<Protocol.DpiStageSet?> StepStageAsync(HidWin.Device device, int step, Action<string> log)
    {
        var set = await Protocol.GetDpiStagesAsync(device);
        if (set.Stages.Count == 0)
        {
            return null;
        }

        int count = set.Stages.Count;
        int next = set.Active + step;
        if (next > count) next = 1;
        if (next < 1) next = count;

        var dpis = set.Stages.OrderBy(s => s.Index).Select(s => s.X).ToList();
        log($"DPI TUSU -> kademe {set.Active} => {next}");
        return await Protocol.SetDpiStagesAsync(device, next, dpis);
    }

    /// <summary>
    /// Normal moda doner; arayuz is parcaciginda beklenebilir. Protocol devamlari cagiran is parcacigina
    /// dondugu icin dogrudan GetResult kilitlenir, bu yuzden havuzda calistirilir.
    /// </summary>
    public static void LeaveDriverModeBlocking(HidWin.Device device) =>
        Task.Run(() => Protocol.LeaveDriverModeAsync(device)).Wait(2500);

    /// <summary>Kablosuz baglantida BUSY/TIMEOUT: fare hareket ediyor veya uykuda. Log/durum metni icin.</summary>
    public static string Transient(byte status) =>
        $"{Protocol.StatusText(status)} (fare hareket ediyor / uykuda)";

    public static string DpiText((int X, int Y, byte Status) d) =>
        Protocol.IsSuccess(d.Status) ? $"{d.X} x {d.Y}" : Transient(d.Status);

    public static string HzText((int? Hz, byte Raw, byte Status) p) =>
        Protocol.IsSuccess(p.Status) && p.Hz is int hz ? $"{hz} Hz" : Transient(p.Status);
}
