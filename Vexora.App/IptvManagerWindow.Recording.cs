using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
namespace Vexora.App;

public partial class IptvManagerWindow
{
    private RecordingController? _recorder;

    public void AttachRecorder(RecordingController recorder)
    {
        _recorder = recorder;
        recorder.Changed += ShowRecording;
        Closed += (_, _) => recorder.Changed -= ShowRecording;
        ShowRecording();
    }

    private void ShowRecording() => RecText.Text = _recorder?.Status ?? "";

    private void RecordNow(object s, RoutedEventArgs e)
    {
        if (_recorder == null || One is not { } r) return;
        if (MessageBox.Show(this, $"Record \"{r.Title}\" ({r.Channel.SafeUrl}) to\n{RecordingController.Folder}\n\nRecording opens a second connection. Some providers reject it or may drop playback.",
                "Record Now", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        int minutes = int.Parse((string)((ComboBoxItem)RecLength.SelectedItem).Tag);
        _recorder.Start(r.Channel.Url, r.Title, minutes == 0 ? null : TimeSpan.FromMinutes(minutes));
    }

    private async void StopRecording(object s, RoutedEventArgs e) { if (_recorder != null) await _recorder.Stop(); }

    private void OpenRecordings(object s, RoutedEventArgs e)
    {
        Directory.CreateDirectory(RecordingController.Folder);
        Process.Start(new ProcessStartInfo(RecordingController.Folder) { UseShellExecute = true });
    }
}
