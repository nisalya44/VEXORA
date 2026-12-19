using System.IO;
using Vexora.Infrastructure;
namespace Vexora.App;

public partial class App : System.Windows.Application
{
    private ThemeManager? _theme;
    private MainWindow? _main;

    public App() => DispatcherUnhandledException += (_, e) =>
    {
        var text = e.Exception.ToString();
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "vexora-error.log"), text);
        System.Windows.MessageBox.Show(text, "VEXORA error");
        e.Handled = true;
    };

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        SessionEnding += (_, _) => _main?.SaveBeforeExit();       // logoff / shutdown: keep the playback position even if the app is closed abruptly
        // Settings and theme come first so the very first frame already uses the saved look and window size.
        var store = new JsonLibraryStore();
        var settings = new SettingsService(store);
        settings.Load();
        _theme = new ThemeManager(settings);
        _theme.Apply();
        var window = new MainWindow(store, settings);
        MainWindow = window;
        _main = window;
        window.Show();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _theme?.Dispose();
        base.OnExit(e);
    }
}
