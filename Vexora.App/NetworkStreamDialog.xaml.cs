using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Asks for a stream address. It only validates: nothing connects and nothing changes until the dialog returns true.</summary>
public partial class NetworkStreamDialog : Window
{
    public string Url { get; private set; } = "";
    public string? StreamTitle => TitleBox.Text;
    public bool AddOnly { get; private set; }

    public NetworkStreamDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => UrlBox.Focus();
        Validate();
    }

    private void UrlChanged(object s, TextChangedEventArgs e) => Validate();

    private void Validate()
    {
        if (Result == null || PlayBtn == null || AddBtn == null) return;
        bool ok = MediaSource.TryParse(UrlBox.Text, out var url, out var error);
        Url = url;
        PlayBtn.IsEnabled = AddBtn.IsEnabled = ok;
        Result.Text = ok ? "Address looks good. It is checked for real when you play it." : UrlBox.Text.Trim().Length == 0 ? "" : error;
        Result.Foreground = ok ? (Brush)FindResource("AccentHi") : new SolidColorBrush(Color.FromRgb(0xE5, 0x53, 0x4B));
    }

    private void Paste(object s, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText()) { UrlBox.Text = Clipboard.GetText().Trim(); UrlBox.Focus(); UrlBox.CaretIndex = UrlBox.Text.Length; }
            else { Result.Text = "The clipboard has no text."; }
        }
        catch { Result.Text = "The clipboard is busy. Try again."; }       // another program can hold it open
    }

    private void OpenAndPlay(object s, RoutedEventArgs e) { if (Url.Length > 0) DialogResult = true; }
    private void AddToPlaylist(object s, RoutedEventArgs e) { if (Url.Length > 0) { AddOnly = true; DialogResult = true; } }
}
