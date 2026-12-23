using System.Diagnostics;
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

    private void TmdbClicked(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://www.themoviedb.org") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
