using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// Chapters of the playing media. The list comes from the engine (IChapterSource) and is empty when the file has none; nothing is made up.
/// LibVLC fills chapters in a moment after playback starts, so they are read a few times shortly after start, then left alone.
/// All engine calls happen on the UI thread.
/// </summary>
public sealed partial class ChapterManager : ObservableObject
{
    private readonly MainViewModel _vm;
    private readonly IChapterSource _source;
    private readonly DispatcherTimer _retry = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private int _attempt;

    [ObservableProperty] private IReadOnlyList<ChapterInfo> chapters = Array.Empty<ChapterInfo>();
    [ObservableProperty] private int currentIndex = -1;

    public ChapterManager(MainViewModel vm, IChapterSource source)
    {
        _vm = vm; _source = source;
        vm.PropertyChanged += OnVmChanged;
        _retry.Tick += (_, _) => Probe();
    }

    public bool IsSupported => _source.IsSupported;
    public bool HasChapters => Chapters.Count > 1;
    /// <summary>"Chapter 3: Name", or empty when the media has no chapters.</summary>
    public string CurrentText => HasChapters && CurrentIndex >= 0 && CurrentIndex < Chapters.Count ? $"Chapter {CurrentIndex + 1}: {Chapters[CurrentIndex].Name}" : "";

    partial void OnChaptersChanged(IReadOnlyList<ChapterInfo> value) { OnPropertyChanged(nameof(HasChapters)); UpdateCurrent(); }
    partial void OnCurrentIndexChanged(int value) => OnPropertyChanged(nameof(CurrentText));

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Selected)) Clear();         // never show the previous file's chapters
        else if (e.PropertyName == nameof(MainViewModel.Clock)) UpdateCurrent();
    }

    private void Clear() { _retry.Stop(); Chapters = Array.Empty<ChapterInfo>(); CurrentIndex = -1; }

    /// <summary>Call when playback of a file has started (from the UI thread).</summary>
    public void OnMediaStarted()
    {
        Clear();
        _attempt = 0;
        _retry.Start();
    }

    private void Probe()
    {
        _attempt++;
        var found = _source.GetChapters();
        if (found.Count > 1) { Chapters = found; _retry.Stop(); return; }
        if (_attempt >= 4) _retry.Stop();                                       // no chapters in this file: stop asking
    }

    private void UpdateCurrent()
    {
        int i = HasChapters ? ChapterRules.IndexAt(Chapters, _vm.CurrentTimeMs) : -1;
        if (i != CurrentIndex) CurrentIndex = i;
    }

    public void GoTo(int index)
    {
        if (index < 0 || index >= Chapters.Count) return;
        if (_vm.SeekToMs(Chapters[index].StartMs)) _vm.Status = $"Chapter {index + 1}: {Chapters[index].Name}";
    }

    public void Next()
    {
        if (!HasChapters) { _vm.Status = "This media has no chapters"; return; }
        long now = _vm.CurrentTimeMs;
        int i = Chapters.ToList().FindIndex(c => c.StartMs > now + 500);
        if (i < 0) { _vm.Status = "Last chapter"; return; }
        GoTo(i);
    }

    public void Previous()
    {
        if (!HasChapters) { _vm.Status = "This media has no chapters"; return; }
        long now = _vm.CurrentTimeMs;
        int cur = ChapterRules.IndexAt(Chapters, now);
        // More than 3 seconds into a chapter: restart it. Otherwise go to the one before.
        int target = cur >= 0 && now - Chapters[cur].StartMs > 3000 ? cur : cur - 1;
        if (target < 0) { _vm.Status = "First chapter"; GoTo(0); return; }
        GoTo(target);
    }
}
