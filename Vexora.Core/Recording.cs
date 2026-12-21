namespace Vexora.Core;

public enum RecordingState { Idle, Recording, Finalizing, Completed, Failed, Interrupted }
public sealed record RecordingResult(RecordingState State, string Path, long Bytes, string Message);

public interface IRecordingEngine : IDisposable
{
    bool Start(string url, string path);
    void Stop();                 // synchronous; never call from a VLC callback
    bool Failed { get; }         // the stream ended or errored
}

public static class RecordingOutput
{
    /// <summary>The only VLC option the recorder adds. The URL and channel metadata are never part of it.</summary>
    public static string Sout(string path) =>
        ":sout=#std{access=file,mux=ts,dst='" + path.Replace("\\", "\\\\").Replace("'", "\\'") + "'}";

    public static string SafeName(string? title)
    {
        const string bad = "<>:\"/\\|?*'{},";
        var s = new string((title ?? "").Select(c => char.IsControl(c) || bad.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (s.Length > 80) s = s[..80];
        return s.Length == 0 ? "Recording" : s;
    }

    public static string UniquePath(string folder, string? title, DateTime localStart)
    {
        var stem = $"{SafeName(title)}_{localStart:yyyyMMdd_HHmmss}";
        var path = Path.Combine(folder, stem + ".ts");
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{stem}_{i}.ts");
        return path;
    }
}
