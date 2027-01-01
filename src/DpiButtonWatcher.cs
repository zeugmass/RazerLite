using Microsoft.Win32.SafeHandles;

namespace RazerLite;

/// <summary>
/// Surucu modunda fare DPI tusunu kendisi uygulamaz. Tus, klavye/uretici koleksiyonlarinda
/// rapor 4 olarak gelir: 0x20 DPI yukari, 0x21 DPI asagi, 0x52 dongu. Windows bu raporu
/// standart bir tusa cevirmez; ham okunmasi gerekir.
/// </summary>
internal sealed class DpiButtonWatcher : IDisposable
{
    private const byte ReportId = 0x04;
    private const byte DpiUp = 0x20;
    private const byte DpiDown = 0x21;
    private const byte DpiCycle = 0x52;

    private readonly object _gate = new();
    private readonly List<SafeFileHandle> _handles = new();
    private readonly HashSet<byte> _down = new();
    private long _lastFire;
    private bool _loggedReport;

    /// <summary>+1 sonraki kademe, -1 onceki kademe.</summary>
    public event Action<int>? Stepped;

    /// <summary>Ilk gorulen ham rapor; bicim beklenenden farkliysa gunluge yazilir.</summary>
    public event Action<string>? ReportSeen;

    public int OpenedCount
    {
        get
        {
            lock (_gate)
            {
                return _handles.Count;
            }
        }
    }

    public void Start(int pid)
    {
        Stop();
        _loggedReport = false;
        foreach (var path in HidWin.ListInputPaths(pid))
        {
            var handle = HidWin.OpenInput(path);
            if (handle is null)
            {
                continue;
            }

            lock (_gate)
            {
                _handles.Add(handle);
            }

            var thread = new Thread(() => ReadLoop(handle))
            {
                IsBackground = true,
                Name = "RazerLite DPI button",
            };
            thread.Start();
        }
    }

    public void Stop()
    {
        List<SafeFileHandle> handles;
        lock (_gate)
        {
            handles = _handles.ToList();
            _handles.Clear();
            _down.Clear();
        }

        foreach (var handle in handles)
        {
            // Bekleyen okuma iptal edilmezse is parcacigi bir sonraki tusa kadar acik kalir.
            HidWin.CancelRead(handle);
            handle.Dispose();
        }
    }

    public void Dispose() => Stop();

    private void ReadLoop(SafeFileHandle handle)
    {
        var buffer = new byte[64];
        while (!handle.IsClosed && !handle.IsInvalid)
        {
            int read;
            try
            {
                read = HidWin.ReadInputReport(handle, buffer);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (read <= 0)
            {
                return;
            }

            HandleReport(buffer, read);
        }
    }

    private void HandleReport(byte[] data, int length)
    {
        if (!_loggedReport)
        {
            _loggedReport = true;
            ReportSeen?.Invoke(Convert.ToHexString(data.AsSpan(0, length)));
        }

        int start = data[0] == ReportId ? 1 : 0;
        bool up = false, down = false, cycle = false;
        var now = new HashSet<byte>();
        for (int i = start; i < length; i++)
        {
            byte code = data[i];
            if (code is DpiUp or DpiDown or DpiCycle)
            {
                now.Add(code);
            }
        }

        int step = 0;
        lock (_gate)
        {
            up = now.Contains(DpiUp) && !_down.Contains(DpiUp);
            down = now.Contains(DpiDown) && !_down.Contains(DpiDown);
            cycle = now.Contains(DpiCycle) && !_down.Contains(DpiCycle);
            _down.Clear();
            foreach (var code in now)
            {
                _down.Add(code);
            }

            if (up || down || cycle)
            {
                long tick = Environment.TickCount64;
                if (tick - _lastFire < 180)
                {
                    return;
                }

                _lastFire = tick;
                step = down && !up && !cycle ? -1 : 1;
            }
        }

        if (step != 0)
        {
            Stepped?.Invoke(step);
        }
    }
}
