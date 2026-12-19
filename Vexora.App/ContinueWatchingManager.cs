using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
namespace Vexora.App;

public enum Availability { Checking, Available, Missing, Changed }

/// <summary>One row of the Continue Watching tab. Wraps a copy of the stored record; nothing here edits settings.</summary>
public sealed class ContinueItem : ObservableObject
{
    private ResumePoint _record;
    private Availability _availability = Availability.Checking;

    public ContinueItem(ResumePoint record) { _record = record; Path = record.Path; }

    public string Path { get; }
    public ResumePoint Record => _record;

    /// <summary>File name without extension: the primary title. The full path is only a tooltip.</summary>
    public string Title { get { var t = System.IO.Path.GetFileNameWithoutExtension(Path); return t.Length > 0 ? t : System.IO.Path.GetFileName(Path); } }
    public string FileName => System.IO.Path.GetFileName(Path);
    public long TimeMs => _record.TimeMs > 0 ? _record.TimeMs : (long)(_record.Position * DurationMs);
    public long DurationMs => ResumeRules.SavedDuration(_record);
    public double Progress => DurationMs > 0 ? Math.Clamp(TimeMs / (double)DurationMs, 0, 1) : Math.Clamp(_record.Position, 0, 1);
    public string TimeText => TimeFormat.Format(TimeMs);
    public string DurationText => DurationMs > 0 ? TimeFormat.Format(DurationMs) : "--:--:--";
    public string PercentText => ResumeRules.PercentText(Progress);
    public string Detail => TimeText + " / " + DurationText + "  -  " + PercentText;
    public string LastWatchedText => "Last watched: " + ResumeRules.DescribeWhen(_record.LastPlayedAt, DateTime.Now);

    public Availability Availability => _availability;
    public bool HasStatus => _availability is Availability.Missing or Availability.Changed;
    public string AvailabilityText => _availability switch
    {
        Availability.Missing => "File missing",
        Availability.Changed => "File changed",
        _ => "",
    };

    public void Update(ResumePoint record) { _record = record; OnPropertyChanged(string.Empty); }
    public void SetAvailability(Availability a) { if (_availability == a) return; _availability = a; OnPropertyChanged(nameof(Availability)); OnPropertyChanged(nameof(HasStatus)); OnPropertyChanged(nameof(AvailabilityText)); }
}

/// <summary>
/// The Continue Watching tab. It only shows and acts on SessionState.ResumePoints (resume records); bookmarks, recent history and playlists
/// are never read or changed. The list is updated in place when the records change (never on a playback tick), and file availability is checked
/// off the UI thread so a slow or disconnected drive can't freeze the window.
/// </summary>
public sealed partial class ContinueWatchingManager : ObservableObject
{
    private readonly MainViewModel _vm;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private long _lastAvailabilityCheck;

    public ObservableCollection<ContinueItem> Items { get; } = new();

    public ContinueWatchingManager(MainViewModel vm, SettingsService settings)
    {
        _vm = vm; _settings = settings;
        _debounce.Tick += (_, _) => { _debounce.Stop(); Reload(); };
        vm.ResumeChanged += Schedule;
        settings.Changed += OnSettingsChanged;
        Reload();
    }

    public bool HasItems => Items.Count > 0;
    public bool HasAnyRecords => _settings.Current.Session.ResumePoints.Count > 0;
    public string CountText => Items.Count == 0 ? "Nothing to continue" : Items.Count == 1 ? "1 unfinished" : Items.Count + " unfinished";
    public string EmptyText => !HasAnyRecords
        ? "No media to continue watching.\nResume information has not been saved yet: watch something for a little while and it will appear here."
        : "No unfinished media available.\nEverything you started has been watched to the end.";

    private void OnSettingsChanged(string section) { if (section == SettingsService.All) Schedule(); }

    /// <summary>Asks for a refresh. Several changes close together become one update.</summary>
    public void Schedule() { _debounce.Stop(); _debounce.Start(); }

    private void Reload()
    {
        var wanted = _settings.Current.Session.ContinueWatching();
        var keep = new HashSet<string>(wanted.Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
        for (int i = Items.Count - 1; i >= 0; i--) if (!keep.Contains(Items[i].Path)) Items.RemoveAt(i);

        var recheck = new List<ContinueItem>();
        for (int target = 0; target < wanted.Count; target++)
        {
            var r = wanted[target];
            int cur = IndexOf(r.Path);
            if (cur < 0)
            {
                var item = new ContinueItem(r);
                Items.Insert(target, item);
                recheck.Add(item);
                continue;
            }
            var existing = Items[cur];
            existing.Update(r);
            if (existing.Availability == Availability.Changed) recheck.Add(existing);   // a fresh checkpoint stores the file's new size and date
            if (cur != target) Items.Move(cur, target);
        }
        OnPropertyChanged(nameof(HasItems)); OnPropertyChanged(nameof(HasAnyRecords)); OnPropertyChanged(nameof(CountText)); OnPropertyChanged(nameof(EmptyText));
        if (recheck.Count > 0) CheckAvailability(recheck);
    }

    private int IndexOf(string path)
    {
        for (int i = 0; i < Items.Count; i++) if (string.Equals(Items[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Re-checks every row (called when the tab is shown, at most every few seconds).</summary>
    public void RefreshAvailability()
    {
        long now = Environment.TickCount64;
        if (Items.Count == 0 || now - _lastAvailabilityCheck < 4000) return;
        _lastAvailabilityCheck = now;
        CheckAvailability(Items.ToList());
    }

    private async void CheckAvailability(List<ContinueItem> items)
    {
        try
        {
            var jobs = items.Select(i => (Item: i, Record: i.Record)).ToList();
            var results = await Task.Run(() => jobs.Select(j => (j.Item, State: Evaluate(j.Record))).ToList());
            foreach (var (item, state) in results) item.SetAvailability(state);     // back on the UI thread
        }
        catch { /* availability is only a hint: never let it break the list */ }
    }

    private static Availability Evaluate(ResumePoint r)
    {
        var now = FileFingerprint.TryRead(r.Path);
        if (now == null) return Availability.Missing;
        return ResumeRules.CompareFile(r, now) == FileCheck.Changed ? Availability.Changed : Availability.Available;
    }

    // ---- actions (the window checks that the file exists first) ----
    public void Resume(ContinueItem item) => _vm.OpenPath(item.Path, ResumeIntent.Resume);
    public void StartOver(ContinueItem item) => _vm.OpenPath(item.Path, ResumeIntent.StartOver);
    public void Remove(ContinueItem item) { if (_vm.RemoveResume(item.Path)) _vm.Status = "Resume position removed: " + item.Title; }
    public void MarkFinished(ContinueItem item) { if (_vm.MarkResumeFinished(item.Path)) _vm.Status = "Marked as finished: " + item.Title; }
}
