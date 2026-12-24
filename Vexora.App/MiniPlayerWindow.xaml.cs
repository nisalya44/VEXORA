using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// The floating window that borrows the main window's video surface. It is created once and only hidden afterwards: LibVLCSharp's
/// overlay window closes for good if the window hosting the VideoView closes, so this one is closed only when VEXORA exits.
/// </summary>
public partial class MiniPlayerWindow : Window
{
    private const double ChromeW = 12, ChromeH = 34;
    private readonly SettingsService _settings;
    private bool _exiting;

    /// <summary>The close or return button, Alt+F4 or the taskbar's Close.</summary>
    public event Action? ReturnRequested;
    public event Action? PinChanged;
    /// <summary>Video width / height, or 0 for no fixed shape (music).</summary>
    public double Ratio { get; private set; }

    public MiniPlayerWindow(MainViewModel vm, SettingsService settings)
    {
        InitializeComponent();
        DataContext = vm;
        _settings = settings;
        // Subscribed here, before the video view subscribes, so it sees the cancel.
        Closing += OnClosingWindow;
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(Hook);
        BuildMenu();
        ApplyPin();
    }

    public void Present()
    {
        var w = _settings.Current.Session.MiniPlayerWindow;
        var area = SystemParameters.WorkArea;
        bool saved = w != null && w.IsValid() && _settings.Current.General.RememberWindowBounds;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = saved ? Math.Max(MinWidth, w!.Width) : MiniPlayerRules.DefaultWidth;
        Height = saved ? Math.Max(MinHeight, w!.Height) : MiniPlayerRules.DefaultHeight;
        Left = saved ? w!.Left : area.Right - Width - 24;
        Top = saved ? w!.Top : area.Bottom - Height - 24;
        ApplyPin();
        WindowState = WindowState.Normal;
        Show();
        KeepOnScreen();
        Activate();
    }

    public void SaveBounds()
    {
        if (!IsLoaded || !_settings.Current.General.RememberWindowBounds) return;
        Rect b = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        var snap = new WindowBounds { Left = b.Left, Top = b.Top, Width = b.Width, Height = b.Height };
        if (!snap.IsValid()) return;
        _settings.Current.Session.MiniPlayerWindow = snap;
        _settings.Save();
    }

    public void SetRatio(double ratio)
    {
        if (Math.Abs(ratio - Ratio) < 0.01) return;
        Ratio = ratio;
        if (ratio <= 0 || WindowState != WindowState.Normal) return;
        Height = Math.Max(MinHeight, (Width - ChromeW) / Math.Clamp(ratio, 0.5, 2.5) + ChromeH);
        KeepOnScreen();
    }

    public void CloseForExit() { _exiting = true; Close(); }

    private void OnClosingWindow(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        e.Cancel = true;
        ReturnRequested?.Invoke();
    }

    private void Return(object s, RoutedEventArgs e) => ReturnRequested?.Invoke();

    private void TogglePin(object s, RoutedEventArgs e)
    {
        _settings.Current.Playback.MiniPlayerTopmost = !_settings.Current.Playback.MiniPlayerTopmost;
        _settings.Save();
        ApplyPin();
        PinChanged?.Invoke();
    }

    private void ApplyPin()
    {
        Topmost = _settings.Current.Playback.MiniPlayerTopmost;
        PinIcon.Text = Topmost ? "\uE841" : "\uE718";
    }

    private void BuildMenu()
    {
        var menu = new ContextMenu();
        foreach (int seconds in new[] { 2, 3, 5, 10, 30 })
        {
            var item = new MenuItem { Header = $"Hide controls after {seconds} s", Tag = seconds };
            item.Click += (_, _) => { _settings.Current.Playback.MiniPlayerHideSeconds = seconds; _settings.Save(); };
            menu.Items.Add(item);
        }
        menu.Opened += (_, _) => { foreach (MenuItem m in menu.Items) m.IsChecked = (int)m.Tag == _settings.Current.Playback.MiniPlayerHideSeconds; };
        TitleBar.ContextMenu = menu;
    }

    // ---- native window: aspect ratio while resizing, and staying on a real screen ----
    private const int WmSizing = 0x0214, WmDisplayChange = 0x007E;
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private void KeepOnScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || WindowState != WindowState.Normal || !GetWindowRect(hwnd, out var r)) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2 /* nearest */), ref info)) return;
        var fit = MiniPlayerRules.Fit(new(r.Left, r.Top, r.Right, r.Bottom), new(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom));
        SetWindowPos(hwnd, IntPtr.Zero, (int)fit.Left, (int)fit.Top, (int)fit.Width, (int)fit.Height, 0x0014 /* no z-order, no activate */);
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmDisplayChange) Dispatcher.BeginInvoke(new Action(KeepOnScreen));
        if (message != WmSizing || Ratio <= 0) return IntPtr.Zero;
        var r = Marshal.PtrToStructure<NativeRect>(lParam);
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var k = MiniPlayerRules.KeepAspect(new(r.Left, r.Top, r.Right, r.Bottom), wParam.ToInt32(), Ratio,
            ChromeW * dpi.DpiScaleX, ChromeH * dpi.DpiScaleY, MinWidth * dpi.DpiScaleX, MinHeight * dpi.DpiScaleY);
        Marshal.StructureToPtr(new NativeRect { Left = (int)Math.Round(k.Left), Top = (int)Math.Round(k.Top), Right = (int)Math.Round(k.Right), Bottom = (int)Math.Round(k.Bottom) }, lParam, false);
        handled = true;
        return 1;
    }
}
