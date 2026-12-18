using System.Windows;
namespace Vexora.App;

public partial class EqualizerWindow : Window
{
    public EqualizerWindow(AvManager manager) { InitializeComponent(); DataContext = manager; }
}
