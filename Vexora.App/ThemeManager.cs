using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// Applies theme, accent colour and density to the whole application at runtime.
/// The palette lives in Application.Resources under fixed keys (Bg, Surface, Accent ...). Every XAML file refers to those keys with
/// DynamicResource, so replacing the entries repaints every open window. Built-in controls follow Application.ThemeMode (Fluent).
/// </summary>
public sealed class ThemeManager : IDisposable
{
    private readonly SettingsService _settings;
    private bool _watching;

    public ThemeManager(SettingsService settings)
    {
        _settings = settings;
        settings.Changed += OnChanged;
    }

    private void OnChanged(string section)
    {
        if (section == "Appearance" || section == SettingsService.All) Apply();
    }

    public void Apply()
    {
        var a = _settings.Current.Appearance;
        var app = Application.Current;
        if (app == null) return;

        bool dark = a.Theme switch { AppearanceSettings.ThemeLight => false, AppearanceSettings.ThemeSystem => !SystemUsesLightTheme(), _ => true };
        app.ThemeMode = a.Theme switch { AppearanceSettings.ThemeLight => ThemeMode.Light, AppearanceSettings.ThemeSystem => ThemeMode.System, _ => ThemeMode.Dark };
        WatchSystemTheme(a.Theme == AppearanceSettings.ThemeSystem);

        Color bg, surface, surfaceHi, hover, line, text, muted;
        if (dark)
        {
            bg = Hex("#0B0C0F"); surface = Hex("#14161B"); surfaceHi = Hex("#1D2028"); hover = Hex("#2A2E39");
            line = Hex("#262A33"); text = Hex("#E8EAF0"); muted = Hex("#8A90A0");
        }
        else
        {
            bg = Hex("#F3F4F7"); surface = Hex("#FFFFFF"); surfaceHi = Hex("#ECEEF3"); hover = Hex("#E1E4EC");
            line = Hex("#D6DAE2"); text = Hex("#14161B"); muted = Hex("#5C6372");
        }

        var accent = Hex(a.AccentColor);
        Color hi, dim;
        if (dark && a.Accent == 0) { hi = Hex("#9479FF"); dim = Hex("#2A2350"); }       // the original violet look, unchanged
        else
        {
            hi = dark ? Mix(accent, Colors.White, 0.18) : Mix(accent, Colors.Black, 0.18);
            dim = dark ? Mix(surface, accent, 0.24) : Mix(surface, accent, 0.16);
        }
        var onAccent = Luminance(accent) > 0.6 ? Hex("#101114") : Colors.White;

        Set(app, "Bg", bg); Set(app, "Surface", surface); Set(app, "SurfaceHi", surfaceHi); Set(app, "Hover", hover);
        Set(app, "Line", line); Set(app, "Text", text); Set(app, "Muted", muted);
        Set(app, "Accent", accent); Set(app, "AccentHi", hi); Set(app, "AccentDim", dim); Set(app, "OnAccent", onAccent);

        app.Resources["VexoraLogo"] = Logo(accent, a.AccentColor);

        bool compact = a.Density == 1;
        app.Resources["IconBtnW"] = compact ? 30.0 : 36.0;
        app.Resources["IconBtnH"] = compact ? 26.0 : 32.0;
        app.Resources["PlayBtnW"] = compact ? 40.0 : 46.0;
        app.Resources["PlayBtnH"] = compact ? 32.0 : 38.0;
        app.Resources["PillPad"] = compact ? new Thickness(9, 3, 9, 3) : new Thickness(12, 5, 12, 5);
        app.Resources["ItemPad"] = compact ? new Thickness(10, 3, 10, 3) : new Thickness(12, 6, 12, 6);
        app.Resources["BarPad"] = compact ? new Thickness(10, 3, 10, 3) : new Thickness(14, 6, 14, 6);
        app.Resources["ControlPad"] = compact ? new Thickness(12, 6, 12, 6) : new Thickness(16, 10, 16, 10);
    }

    private BitmapSource? _originalLogo;

    private BitmapSource Logo(Color accent, string accentHex)
    {
        _originalLogo ??= new BitmapImage(new Uri("pack://application:,,,/Assets/vexora-logo.png"));
        if (string.Equals(accentHex, LogoTint.OriginalAccent, StringComparison.OrdinalIgnoreCase)) return _originalLogo;
        var source = new FormatConvertedBitmap(_originalLogo, PixelFormats.Bgra32, null, 0);
        int width = source.PixelWidth, height = source.PixelHeight, stride = width * 4;
        var pixels = new byte[stride * height];
        source.CopyPixels(pixels, stride, 0);
        LogoTint.Apply(pixels, accent.R, accent.G, accent.B);
        var tinted = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        tinted.Freeze();
        return tinted;
    }

    private static void Set(Application app, string key, Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        app.Resources[key] = b;
    }

    private static Color Hex(string s) => (Color)ColorConverter.ConvertFromString(s);

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    // Only listen to Windows while "Follow Windows" is selected, so nothing stays subscribed otherwise.
    private void WatchSystemTheme(bool on)
    {
        if (on == _watching) return;
        _watching = on;
        if (on) SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        else SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Apply));   // raised on another thread
    }

    public void Dispose()
    {
        _settings.Changed -= OnChanged;
        WatchSystemTheme(false);
    }
}
