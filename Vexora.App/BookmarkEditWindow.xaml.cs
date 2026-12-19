using System.Windows;
namespace Vexora.App;

public partial class BookmarkEditWindow : Window
{
    public string BookmarkName => NameBox.Text;
    public string BookmarkNote => NoteBox.Text;

    public BookmarkEditWindow(string name, string note, string timeText)
    {
        InitializeComponent();
        TimeText.Text = "At " + timeText;
        NameBox.Text = name; NoteBox.Text = note;
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    private void Save(object s, RoutedEventArgs e) => DialogResult = true;
}
