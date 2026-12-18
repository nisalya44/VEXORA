using System.Windows;
namespace Vexora.App;

public partial class SyncWindow : Window
{
    public SyncWindow(AvManager manager) { InitializeComponent(); DataContext = manager; }
}
