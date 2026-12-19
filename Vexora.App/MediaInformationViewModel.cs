using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// State of the Media Information window. One instance serves every file the user inspects: each new request cancels the previous one,
/// carries a version number, and a result whose version is no longer current is dropped, so a slow parse can never overwrite a newer file.
/// Nothing here touches the player: it only reads through <see cref="MediaInspectionService"/> and the optional live-context callback.
/// </summary>
public sealed partial class MediaInformationViewModel : ObservableObject
{
    private static readonly IReadOnlyList<InfoSection> NoSections = Array.Empty<InfoSection>();

    private readonly MediaInspectionService _service;
    private readonly Func<string, LiveContext?> _live;     // null result = this file is not the one playing
    private CancellationTokenSource? _cts;
    private int _version;
    private string? _loadingKey;

    public MediaInformationViewModel(MediaInspectionService service, Func<string, LiveContext?> live)
    {
        _service = service;
        _live = live;
    }

    [ObservableProperty] private string title = "Media Information";
    [ObservableProperty] private string pathText = "";
    [ObservableProperty] private bool isLoading;
    [ObservableProperty] private string loadingText = "";
    [ObservableProperty] private StatusBanner banner = StatusBanner.None;
    [ObservableProperty] private MediaReport? report;
    [ObservableProperty] private IReadOnlyList<InfoSection> overview = NoSections;
    [ObservableProperty] private IReadOnlyList<InfoSection> video = NoSections;
    [ObservableProperty] private IReadOnlyList<InfoSection> audio = NoSections;
    [ObservableProperty] private IReadOnlyList<InfoSection> subtitles = NoSections;
    [ObservableProperty] private IReadOnlyList<InfoSection> metadata = NoSections;
    [ObservableProperty] private IReadOnlyList<InfoSection> fileTab = NoSections;
    [ObservableProperty] private bool hasVideo;
    [ObservableProperty] private bool hasAudio;
    [ObservableProperty] private bool hasSubtitles;
    [ObservableProperty] private bool hasMetadata;

    public bool BannerVisible => Banner.Kind != BannerKind.None && Banner.Text.Length > 0;
    public bool CanCopy => Report != null && !Report.IsPending;
    partial void OnBannerChanged(StatusBanner value) => OnPropertyChanged(nameof(BannerVisible));
    partial void OnReportChanged(MediaReport? value) => OnPropertyChanged(nameof(CanCopy));

    /// <summary>The path of the file currently shown or being loaded (for Refresh).</summary>
    public string? CurrentPath { get; private set; }

    /// <summary>Inspects a file. Must be called on the UI thread. A duplicate request for a file that is already loading is ignored.</summary>
    public async Task LoadAsync(string path, bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var key = ResumeRules.NormalizePath(path);
        if (!forceRefresh && IsLoading && key == _loadingKey) return;     // same file already in flight

        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        int version = ++_version;
        _loadingKey = key;
        CurrentPath = path;
        IsLoading = true;
        LoadingText = "Reading media information…";
        Title = System.IO.Path.GetFileName(path) is { Length: > 0 } n ? n : path;
        PathText = path;

        try
        {
            var details = await _service.ReadFileAsync(path, cts.Token);
            if (version != _version) return;
            // File facts are real already; show them while the parse runs.
            Apply(new MediaReport(path, DateTime.Now, details, RawMediaScan.Empty(ParseOutcome.Pending)));

            var scan = await _service.ScanAsync(path, details, forceRefresh, cts.Token);
            if (version != _version) return;
            Apply(new MediaReport(path, DateTime.Now, details, scan, SafeLive(path)));
        }
        catch (OperationCanceledException) { /* superseded or the window closed: say nothing */ }
        catch (Exception ex)
        {
            if (version == _version)
                Apply(new MediaReport(path, DateTime.Now, FileDetails.Read(path), RawMediaScan.Empty(ParseOutcome.Unavailable, ex.Message)));
        }
        finally
        {
            if (version == _version) { IsLoading = false; _loadingKey = null; }
        }
    }

    public Task RefreshAsync() => CurrentPath is { } p ? LoadAsync(p, forceRefresh: true) : Task.CompletedTask;

    /// <summary>Cancels any running parse. Called when the window closes.</summary>
    public void Cancel()
    {
        _version++;                                  // anything still in flight is now stale
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        IsLoading = false;
        _loadingKey = null;
    }

    private LiveContext? SafeLive(string path)
    {
        try { return _live(path); } catch { return null; }
    }

    private void Apply(MediaReport r)
    {
        Report = r;
        Banner = MediaInfoPresenter.Status(r);
        Overview = MediaInfoPresenter.Overview(r);
        Video = MediaInfoPresenter.Video(r);
        Audio = MediaInfoPresenter.Audio(r);
        Subtitles = MediaInfoPresenter.Subtitles(r);
        Metadata = MediaInfoPresenter.Metadata(r);
        FileTab = MediaInfoPresenter.FileDetailsTab(r);
        HasVideo = MediaInfoPresenter.HasVideoTab(r);
        HasAudio = MediaInfoPresenter.HasAudioTab(r);
        HasSubtitles = MediaInfoPresenter.HasSubtitleTab(r);
        HasMetadata = MediaInfoPresenter.HasMetadataTab(r);
    }

    public string Generator => $"VEXORA {AppInfo.Version}";
    public string? SummaryText() => Report is { } r ? MediaInfoPresenter.Summary(r) : null;
    public string? FullText() => Report is { } r ? MediaInfoPresenter.FullText(r, Generator) : null;
    public string? JsonText() => Report is { } r ? MediaInfoPresenter.Json(r, Generator) : null;
}
