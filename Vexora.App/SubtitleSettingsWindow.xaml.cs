using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Vexora.Core;
namespace Vexora.App;

public partial class SubtitleSettingsWindow : Window
{
    private static readonly string[] Swatch = { "#FFFFFF", "#FFE600", "#00E5FF", "#7CFF6B", "#FFA83A", "#FF6FB5", "#CCCCCC", "#9479FF" };
    private readonly AvManager _mgr;
    private SubtitleStyle _draft;
    private bool _init = true;

    public SubtitleSettingsWindow(AvManager manager)
    {
        InitializeComponent();
        _mgr = manager;
        _draft = manager.Style.Clone();
        foreach (var hex in Swatch)
        {
            var sw = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand,
                Background = Solid(hex), BorderThickness = new Thickness(2), Tag = hex, ToolTip = hex
            };
            sw.MouseLeftButtonDown += (_, _) => { _draft.Color = hex; HexBox.Text = hex; Refresh(); };
            Swatches.Children.Add(sw);
        }
        Load();
        _init = false;
        Refresh();
    }

    private static SolidColorBrush Solid(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

    private void Load()
    {
        SizeSlider.Value = _draft.FontSize;
        HexBox.Text = _draft.Color;
        BoldBox.IsChecked = _draft.Bold;
        OutlineBox.SelectedIndex = _draft.Outline switch { 0 => 0, 2 => 1, 6 => 3, _ => 2 };
        ShadowBox.IsChecked = _draft.Shadow;
        BgSlider.Value = _draft.BackgroundOpacity;
        MarginSlider.Value = _draft.Margin;
    }

    private void Changed(object sender, RoutedEventArgs e)
    {
        if (_init) return;
        _draft.FontSize = (int)SizeSlider.Value;
        _draft.Bold = BoldBox.IsChecked == true;
        _draft.Outline = OutlineBox.SelectedItem is ComboBoxItem it && int.TryParse(it.Tag as string, out var o) ? o : 4;
        _draft.Shadow = ShadowBox.IsChecked == true;
        _draft.BackgroundOpacity = (int)BgSlider.Value;
        _draft.Margin = (int)MarginSlider.Value;
        Refresh();
    }

    private void HexChanged(object sender, TextChangedEventArgs e)
    {
        if (_init) return;
        var t = HexBox.Text.Trim();
        if (!Regex.IsMatch(t, "^#[0-9A-Fa-f]{6}$")) return;
        _draft.Color = t.ToUpperInvariant();
        Refresh();
    }

    private void Refresh()
    {
        SizeText.Text = _draft.FontSize == 0 ? "Auto" : _draft.FontSize + " px";
        BgText.Text = _draft.BackgroundOpacity == 0 ? "Off" : (_draft.BackgroundOpacity * 100 / 255) + " %";
        MarginText.Text = _draft.Margin + " px";
        foreach (Border b in Swatches.Children)
            b.BorderBrush = string.Equals(b.Tag as string, _draft.Color, StringComparison.OrdinalIgnoreCase) ? (Brush)FindResource("Accent") : (Brush)FindResource("Line");

        Preview.FontSize = _draft.FontSize == 0 ? 22 : Math.Max(10, _draft.FontSize * 0.6);
        Preview.Foreground = Solid(_draft.Color);
        Preview.FontWeight = _draft.Bold ? FontWeights.Bold : FontWeights.Normal;
        PreviewBox.Background = new SolidColorBrush(Color.FromArgb((byte)_draft.BackgroundOpacity, 0, 0, 0));
        PreviewBox.Margin = new Thickness(0, 0, 0, 10 + _draft.Margin * 0.4);
        Preview.Effect = _draft.Outline == 0 && !_draft.Shadow ? null
            : new DropShadowEffect { Color = Colors_Black, ShadowDepth = _draft.Shadow ? 3 : 0, Direction = 315, BlurRadius = _draft.Outline == 0 ? 2 : _draft.Outline * 1.2, Opacity = 1 };
    }
    private static readonly Color Colors_Black = Color.FromRgb(0, 0, 0);

    private void ApplyClick(object sender, RoutedEventArgs e) => _mgr.ApplyStyle(_draft);

    private void ResetClick(object sender, RoutedEventArgs e)
    {
        _draft = new SubtitleStyle();
        _init = true; Load(); _init = false;
        Refresh();
        _mgr.ApplyStyle(_draft);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
