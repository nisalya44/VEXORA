using System.Windows;
using Vexora.Core;
namespace Vexora.App;

/// <summary>The resume prompt: what was saved, how far along the file was, and Resume / Start over / Cancel. Escape or closing the window cancels.</summary>
public partial class ResumeDialog : Window
{
    public ResumePromptResult Choice { get; private set; } = ResumePromptResult.Cancel;

    public ResumeDialog(ResumePromptInfo info)
    {
        InitializeComponent();
        TitleText.Text = info.Title.Length > 0 ? info.Title : System.IO.Path.GetFileName(info.Path);
        TitleText.ToolTip = info.Path;
        ResumeAtText.Text = TimeFormat.Format(info.TimeMs);
        bool known = info.DurationMs > 0;
        DurationText.Text = known ? TimeFormat.Format(info.DurationMs) : "Unknown";
        double f = double.IsFinite(info.Fraction) ? Math.Clamp(info.Fraction, 0, 1) : 0;
        Bar.Value = f;
        Bar.Visibility = known || f > 0 ? Visibility.Visible : Visibility.Collapsed;
        PercentText.Text = known || f > 0 ? ResumeRules.PercentText(f) + " watched" : "Progress is not known for this file";
        WhenText.Text = "Last watched: " + ResumeRules.DescribeWhen(info.LastPlayed, DateTime.Now);
        if (info.FileChanged)
        {
            WarnText.Text = "This file looks different from when you last watched it (its size or date changed), so the saved position may no longer match. If its length changed, VEXORA will start it from the beginning.";
            WarnText.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) => ResumeBtn.Focus();
    }

    private void OnResume(object s, RoutedEventArgs e) { Choice = ResumePromptResult.Resume; DialogResult = true; }
    private void OnStartOver(object s, RoutedEventArgs e) { Choice = ResumePromptResult.StartOver; DialogResult = true; }
}
