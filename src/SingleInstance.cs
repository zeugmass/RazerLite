namespace RazerLite;

/// <summary>
/// Tek ornek kilidi. Kilidi arka plan islemi tutar; pencere islemi guncelleme sirasinda
/// birakilmasini kanal uzerinden ister (RemoteRelease / RemoteReacquire).
/// </summary>
internal static class SingleInstance
{
    private const string MutexName = @"Local\RazerLite-SingleInstance";

    private static Mutex? s_mutex;

    public static Action? RemoteRelease { get; set; }
    public static Action? RemoteReacquire { get; set; }

    /// <summary>Kilit createdNew ile degil WaitOne ile alinir; birakilan kilit hemen devralinir.</summary>
    public static bool Acquire(TimeSpan timeout)
    {
        var mutex = new Mutex(initiallyOwned: false, MutexName);
        bool owned;
        try
        {
            owned = mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            owned = true;
        }

        if (owned)
        {
            s_mutex = mutex;
        }
        else
        {
            mutex.Dispose();
        }

        return owned;
    }

    /// <summary>Yeni surum sureci acilmadan hemen once cagrilir. Kilit bizde kalirsa yeni kopya acilamaz.</summary>
    public static void Release()
    {
        if (RemoteRelease is { } remote)
        {
            remote();
            return;
        }

        var mutex = s_mutex;
        s_mutex = null;
        if (mutex is null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Bu is parcacigi sahibi degil; kapatmak yine de tutamagi birakir.
        }

        mutex.Dispose();
    }

    /// <summary>Yeni surec acilamazsa kilidi geri al; program acik kalsin.</summary>
    public static void Reacquire()
    {
        if (RemoteReacquire is { } remote)
        {
            remote();
            return;
        }

        if (s_mutex is null)
        {
            Acquire(TimeSpan.Zero);
        }
    }
}
