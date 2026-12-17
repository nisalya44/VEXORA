namespace Vexora.Core;

public record MediaItem(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

public interface IPlayer : IDisposable
{
    bool IsPlaying { get; }
    long Time { get; }
    long Length { get; }
    float Position { get; set; }
    int Volume { get; set; }
    bool Mute { get; set; }
    float Rate { set; }
    event Action? Ended;
    event Action? Failed;
    void Play(string path);
    void TogglePause();
    void Stop();
    bool AddSubtitle(string path);
    bool Snapshot(string path);
    string ToggleSubtitles();
}
