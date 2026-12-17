using System.IO;
namespace Vexora.App;

public partial class App : System.Windows.Application
{
    public App() => DispatcherUnhandledException += (_, e) =>
    {
        var text = e.Exception.ToString();
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "vexora-error.log"), text);
        System.Windows.MessageBox.Show(text, "VEXORA error");
        e.Handled = true;
    };
}
