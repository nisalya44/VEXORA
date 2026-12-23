using System.Windows;
namespace Vexora.App;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = $"VEXORA {AppInfo.Version}";
        EngineText.Text = $"Powered by {AppInfo.EngineVersion}";
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
