using System.Windows;

namespace RazerLite;

/// <summary>WPF islemi: pencere (--ui) veya tek bir bildirim. Arka planda hic yuklenmez (bkz. Program).</summary>
public partial class App : Application
{
    private Action? _onStartup;

    private App()
    {
        // Ekran karti surucusu ve Direct3D bellege yuklenmesin.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        // Beklenmeyen hatalar sessizce kaybolmasin: dosyaya yaz ve goster.
        DispatcherUnhandledException += (_, args) =>
        {
            Program.WriteCrashLog(args.Exception);
            MessageBox.Show(args.Exception.Message, AppInfo.Title, MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
    }

    private void App_Startup(object sender, StartupEventArgs e) => _onStartup?.Invoke();

    /// <summary>Arka planin actigi kanala baglanir ve pencereyi gosterir.</summary>
    internal static int RunWindow(string channelName)
    {
        UiChannel channel;
        ChannelMessage? init;
        try
        {
            channel = UiChannel.Connect(channelName);
            init = Task.Run(channel.ReadAsync).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is System.IO.IOException or TimeoutException or UnauthorizedAccessException)
        {
            return 1;
        }

        if (init is not { Type: Msg.Init, Settings: { } settings })
        {
            return 1;
        }

        var app = new App { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app._onStartup = () =>
        {
            var window = new MainWindow(channel, settings, init);
            app.MainWindow = window;
            window.Show();
            window.Activate();
        };
        app.InitializeComponent();
        return app.Run();
    }

    internal static int RunToast(string title, string message, bool update)
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        System.Windows.Media.Color? accent = update ? System.Windows.Media.Color.FromRgb(0x44, 0xD6, 0x2C) : null;
        app._onStartup = () => ToastWindow.Run(title, message, update ? 30 : 15, accent, clickable: update,
            clicked => app.Shutdown(clicked ? Notify.ExitClicked : Notify.ExitDone));
        app.InitializeComponent();
        return app.Run();
    }
}
