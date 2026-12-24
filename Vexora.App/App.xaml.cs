using System.IO;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public partial class App : System.Windows.Application
{
    private ThemeManager? _theme;
    private MainWindow? _main;
    private SingleInstance? _instance;

    // Must match AppUserModelID in installer\vexora.iss.
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public App() => DispatcherUnhandledException += (_, e) =>
    {
        var text = Redactor.Clean(e.Exception.ToString());        // addresses and keys never reach the log or the screen
        try
        {
            // The install folder can be read-only (Program Files), so the log lives with the other user data.
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VEXORA");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "vexora-error.log"), text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        System.Windows.MessageBox.Show(text, "VEXORA error");
        e.Handled = true;
        if (_main == null) Shutdown(1);                           // startup failed: do not leave a windowless process behind
    };

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        SetCurrentProcessExplicitAppUserModelID("Nisalya.VEXORA");   // before any window exists
        base.OnStartup(e);
        var files = FilesFrom(e.Args);
        _instance = new SingleInstance();
        if (files.Length > 0 && !_instance.IsFirst && _instance.TrySend(files)) { Shutdown(); return; }
        // Listen before building the window, so files sent while we start are queued, not lost.
        _instance.Listen(f => Dispatcher.BeginInvoke(() => _main?.OpenFromShell(f)));
        SessionEnding += (_, _) => _main?.SaveBeforeExit();       // logoff / shutdown: keep the playback position even if the app is closed abruptly
        // Settings and theme come first so the very first frame already uses the saved look and window size.
        var store = new JsonLibraryStore();
        var settings = new SettingsService(store);
        settings.Load();
        // Plain addresses from earlier versions are encrypted before any store reads them.
        foreach (var file in new[] { IptvStore.FileName, Path.Combine("epg", "sources.json") })
            UrlVault.Default.Migrate(Path.Combine(settings.DataDirectory, file));
        _theme = new ThemeManager(settings);
        _theme.Apply();
        var window = new MainWindow(store, settings);
        MainWindow = window;
        _main = window;
        window.Show();
        window.OpenFromShell(files);
    }

    /// <summary>The existing files and folders on the command line, as full paths.</summary>
    private static string[] FilesFrom(string[] args) => args
        .Where(a => File.Exists(a) || Directory.Exists(a))
        .Select(Path.GetFullPath)
        .ToArray();

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _instance?.Dispose();
        _theme?.Dispose();
        base.OnExit(e);
    }
}
