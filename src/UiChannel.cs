using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RazerLite;

/// <summary>Cihazin iki islem arasinda devredilen son durumu.</summary>
public sealed class DeviceState
{
    public bool Connected { get; set; }
    public string? Path { get; set; }
    public string? Title { get; set; }
    public int Dpi { get; set; }
    public int Hz { get; set; }
    public int? Battery { get; set; }
    public bool Charging { get; set; }

    /// <summary>
    /// Bu baglantida kayitli profil geri yazildi mi. Devirde tasinmazsa pencere her acildiginda
    /// profil yeniden yazilir ve DPI tusuyla yapilan secim kaybolur.
    /// </summary>
    public int RestoreAttempts { get; set; }

    /// <summary>Son Hz yaziminin zamani (Environment.TickCount64; tum islemlerde ayni saat).</summary>
    public long PollingRestartTick { get; set; }

    public int? LowBatteryWarnedAt { get; set; }
}

/// <summary>Pencere kapanirken saklanir, yeniden acilinca ayni yerde gelir.</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    public string Page { get; set; } = "";
    public bool StagesExpanded { get; set; } = true;
}

public sealed class ChannelMessage
{
    public string Type { get; set; } = "";
    public string? Text { get; set; }
    public string? Title { get; set; }
    public int Value { get; set; }
    public Settings? Settings { get; set; }
    public DeviceState? State { get; set; }
    public WindowPlacement? Placement { get; set; }
    public List<string>? Log { get; set; }
}

/// <summary>Kanaldan gecen ileti turleri.</summary>
internal static class Msg
{
    // Arka plan -> pencere
    public const string Init = "init";
    public const string Granted = "granted";
    public const string Show = "show";
    public const string Profile = "profile";
    public const string Autostart = "autostart";
    public const string MinimizeToTray = "minimize-to-tray";
    public const string Widget = "widget";
    public const string WidgetField = "widget-field";
    public const string MutexDone = "mutex-done";

    // Pencere -> arka plan
    public const string Take = "take";
    public const string Settings = "settings";
    public const string State = "state";
    public const string Balloon = "balloon";
    public const string Toast = "toast";
    public const string Release = "release";
    public const string MutexRelease = "mutex-release";
    public const string MutexReacquire = "mutex-reacquire";

    // Iki yonde
    public const string Exit = "exit";
    public const string Log = "log";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ChannelMessage))]
internal sealed partial class ChannelJson : JsonSerializerContext;

/// <summary>Arka plan ile pencere islemi arasindaki adli kanal; satir basina bir JSON ileti.</summary>
internal sealed class UiChannel : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly PipeStream _stream;
    private readonly StreamReader _reader;
    private readonly object _writeGate = new();
    private volatile bool _closed;

    public UiChannel(PipeStream stream)
    {
        _stream = stream;
        _reader = new StreamReader(stream, Utf8);
    }

    public static NamedPipeServerStream CreateServer(string name) =>
        new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    public static UiChannel Connect(string name)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        client.Connect(10_000);
        return new UiChannel(client);
    }

    public void Send(string type, string? text = null, string? title = null, int value = 0) =>
        Send(new ChannelMessage { Type = type, Text = text, Title = title, Value = value });

    /// <summary>Karsi taraf kapandiysa sessiz gecilir; kapanmayi okuyucu bildirir.</summary>
    public void Send(ChannelMessage message)
    {
        var bytes = Utf8.GetBytes(JsonSerializer.Serialize(message, ChannelJson.Default.ChannelMessage) + "\n");
        lock (_writeGate)
        {
            if (_closed)
            {
                return;
            }

            try
            {
                _stream.Write(bytes);
                _stream.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _closed = true;
            }
        }
    }

    /// <summary>Islem kapanmadan once son iletilerin okunmasini bekler.</summary>
    public void Drain()
    {
        try
        {
            _stream.WaitForPipeDrain();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // karsi taraf kapanmis
        }
    }

    public async Task<ChannelMessage?> ReadAsync()
    {
        try
        {
            var line = await _reader.ReadLineAsync().ConfigureAwait(false);
            return line is null ? null : JsonSerializer.Deserialize(line, ChannelJson.Default.ChannelMessage);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Iletileri havuz is parcaciginda okur; arayuz is parcacigi beklerken de okuma surer.</summary>
    public void Listen(Action<ChannelMessage> onMessage, Action onClosed)
    {
        _ = Task.Run(async () =>
        {
            while (await ReadAsync().ConfigureAwait(false) is { } message)
            {
                onMessage(message);
            }

            _closed = true;
            onClosed();
        });
    }

    public void Dispose()
    {
        _closed = true;
        _stream.Dispose();
    }
}
