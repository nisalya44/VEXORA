using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

/// <summary>Phase 7J: event batching, scan concurrency, folder watching and catalog integrity across automatic rescans.</summary>
public sealed class LibraryMonitoringTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vexora-watch-" + Guid.NewGuid().ToString("N"));

    public LibraryMonitoringTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());
    private string Dir(params string[] parts) => Directory.CreateDirectory(P(parts)).FullName;
    private string Put(params string[] parts) { var p = P(parts); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, "x"); return p; }

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    private static async Task<bool> Within(Func<bool> done, int ms = 5000)
    {
        for (int i = 0; i < ms / 20 && !done(); i++) await Task.Delay(20);
        return done();
    }

    // ------------------------------------------------------------------ batching

    [Fact]
    public async Task Many_events_become_one_callback()
    {
        int fired = 0;
        using var b = new ChangeBatcher(() => Interlocked.Increment(ref fired), quiet: Ms(150), maxWait: Ms(5000));
        for (int i = 0; i < 50; i++) b.Signal();
        Assert.True(await Within(() => fired == 1));
        await Task.Delay(300);
        Assert.Equal(1, fired);
    }

    [Fact]
    public async Task Continuous_events_still_fire()
    {
        int fired = 0;
        using var b = new ChangeBatcher(() => Interlocked.Increment(ref fired), quiet: Ms(300), maxWait: Ms(600));
        for (int i = 0; i < 40; i++) { b.Signal(); await Task.Delay(50); }
        Assert.True(fired >= 1);
    }

    [Fact]
    public async Task Cancelled_or_disposed_batches_never_fire()
    {
        int fired = 0;
        var b = new ChangeBatcher(() => Interlocked.Increment(ref fired), quiet: Ms(100), maxWait: Ms(500));
        b.Signal(); b.Cancel();
        await Task.Delay(250);
        b.Signal(); b.Dispose(); b.Signal();
        await Task.Delay(250);
        Assert.Equal(0, fired);
    }

    // ------------------------------------------------------------------ scan concurrency

    [Fact]
    public async Task Requests_during_a_scan_give_exactly_one_follow_up_and_never_overlap()
    {
        int started = 0, running = 0, most = 0;
        var gate = new SemaphoreSlim(0);
        var c = new ScanCoordinator(async _ =>
        {
            started++; most = Math.Max(most, ++running);
            await gate.WaitAsync();
            running--;
        });
        var first = c.RequestAsync();
        for (int i = 0; i < 5; i++) _ = c.RequestAsync();
        gate.Release();
        Assert.True(await Within(() => started == 2));
        _ = c.RequestAsync();                                  // arrives during the follow-up
        gate.Release(2);
        await first;
        Assert.Equal(3, started);
        Assert.Equal(1, most);
        Assert.False(c.IsRunning);
    }

    [Fact]
    public async Task Stopping_cancels_and_later_requests_scan_again()
    {
        int started = 0;
        var c = new ScanCoordinator(async ct => { if (++started == 1) await Task.Delay(Timeout.Infinite, ct); });
        _ = c.RequestAsync();
        _ = c.RequestAsync();
        await c.StopAsync();
        Assert.False(c.IsRunning);
        Assert.Equal(1, started);
        await c.RequestAsync();
        Assert.Equal(2, started);
    }

    // ------------------------------------------------------------------ monitor with fake watchers

    private sealed class Fake : IDisposable
    {
        public string Folder = ""; public bool Recursive, Disposed;
        public Action<FolderChange> Change = _ => { }; public Action<Exception> Fail = _ => { };
        public void Dispose() => Disposed = true;
    }

    private static (LibraryFolderMonitor Monitor, List<Fake> Watchers) FakeMonitor()
    {
        var made = new List<Fake>();
        var monitor = new LibraryFolderMonitor((folder, recursive, change, fail) =>
        {
            var f = new Fake { Folder = folder, Recursive = recursive, Change = change, Fail = fail };
            made.Add(f); return f;
        }, quiet: Ms(100), maxWait: Ms(1000));
        return (monitor, made);
    }

    [Fact]
    public async Task Duplicate_and_nested_folders_share_one_watcher()
    {
        string music = Dir("music"), albums = Dir("music", "albums");
        var (monitor, made) = FakeMonitor();
        using var _ = monitor;
        await monitor.ConfigureAsync(new[] { music, music + Path.DirectorySeparatorChar, albums }, new ScanOptions());
        Assert.Single(made);
        await monitor.ConfigureAsync(new[] { music, albums }, new ScanOptions(IncludeSubfolders: false));
        Assert.True(made[0].Disposed);
        Assert.Equal(2, made.Count(f => !f.Disposed));
    }

    [Fact]
    public async Task Removing_folders_or_disposing_stops_watching_and_callbacks()
    {
        var (monitor, made) = FakeMonitor();
        int changed = 0; monitor.Changed += () => Interlocked.Increment(ref changed);
        string a = Dir("a"), b = Dir("b");
        await monitor.ConfigureAsync(new[] { a, b }, new ScanOptions());
        await monitor.ConfigureAsync(new[] { a }, new ScanOptions());
        Assert.True(made.Single(f => f.Folder == LibraryRules.Key(b)).Disposed);
        await monitor.ConfigureAsync(Array.Empty<string>(), new ScanOptions());
        Assert.All(made, f => Assert.True(f.Disposed));
        await monitor.ConfigureAsync(new[] { a }, new ScanOptions());
        monitor.Dispose();
        made.Last().Change(new FolderChange(P("a", "late.mp4"), false));
        await Task.Delay(300);
        Assert.All(made, f => Assert.True(f.Disposed));
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task Only_media_files_and_folders_count()
    {
        var (monitor, made) = FakeMonitor();
        using var _ = monitor;
        int changed = 0; monitor.Changed += () => Interlocked.Increment(ref changed);
        await monitor.ConfigureAsync(new[] { _root }, new ScanOptions());
        made[0].Change(new FolderChange(P("notes.txt"), false));
        made[0].Change(new FolderChange(P("clip.ts"), false));              // extended formats are off
        await Task.Delay(300);
        Assert.Equal(0, changed);
        made[0].Change(new FolderChange(P("movie.part"), false, P("movie.mkv")));
        Assert.True(await Within(() => changed == 1));
        made[0].Change(new FolderChange(P("Season 1.5"), true));
        Assert.True(await Within(() => changed == 2));
    }

    [Fact]
    public async Task A_vanished_folder_is_reported_and_picked_up_when_it_returns()
    {
        var (monitor, made) = FakeMonitor();
        using var _ = monitor;
        int changed = 0; monitor.Changed += () => Interlocked.Increment(ref changed);
        string usb = Dir("usb"), other = Dir("other");
        await monitor.ConfigureAsync(new[] { usb, other }, new ScanOptions());
        Directory.Delete(usb);
        monitor.CheckNow();
        Assert.Equal(new[] { LibraryRules.Key(usb) }, monitor.Status.Unavailable);
        Assert.False(made.Single(f => f.Folder == LibraryRules.Key(other)).Disposed);
        Assert.True(await Within(() => changed == 1));
        Directory.CreateDirectory(usb);
        monitor.CheckNow();
        Assert.Empty(monitor.Status.Unavailable);
        Assert.True(await Within(() => changed == 2));
    }

    [Fact]
    public async Task A_failed_watcher_is_dropped_but_an_overflow_keeps_it()
    {
        var (monitor, made) = FakeMonitor();
        using var _ = monitor;
        await monitor.ConfigureAsync(new[] { _root }, new ScanOptions());
        made[0].Fail(new InternalBufferOverflowException());
        await Task.Delay(100);
        Assert.False(made[0].Disposed);
        made[0].Fail(new IOException("network name gone"));
        Assert.True(await Within(() => made[0].Disposed));
        Assert.True(await Within(() => monitor.Status.Unavailable.Count == 1));
    }

    // ------------------------------------------------------------------ the real FileSystemWatcher

    [Fact]
    public async Task Real_watcher_sees_create_modify_rename_delete_and_new_folders()
    {
        int changed = 0;
        using var monitor = new LibraryFolderMonitor(quiet: Ms(200), maxWait: Ms(2000));
        monitor.Changed += () => Interlocked.Increment(ref changed);
        await monitor.ConfigureAsync(new[] { _root }, new ScanOptions());

        async Task Expect(Action act)
        {
            await Task.Delay(400); int before = changed;
            act();
            Assert.True(await Within(() => changed > before));
        }
        await Expect(() => Put("a.mp4"));
        await Expect(() => File.AppendAllText(P("a.mp4"), "more"));
        await Expect(() => File.Move(P("a.mp4"), P("b.mkv")));
        await Expect(() => File.Delete(P("b.mkv")));
        await Expect(() => Dir("new"));
        await Expect(() => Put("new", "c.mp3"));
        await Expect(() => Directory.Move(P("new"), P("renamed")));
        await Expect(() => Directory.Delete(P("renamed"), true));
    }

    [Fact]
    public async Task Real_watcher_ignores_subfolders_when_they_are_excluded()
    {
        string deep = Dir("deep");
        int changed = 0;
        using var monitor = new LibraryFolderMonitor(quiet: Ms(150), maxWait: Ms(2000));
        monitor.Changed += () => Interlocked.Increment(ref changed);
        await monitor.ConfigureAsync(new[] { _root }, new ScanOptions(IncludeSubfolders: false));
        await Task.Delay(300);
        Put("deep", "hidden.mp4");
        await Task.Delay(700);
        Assert.Equal(0, changed);
    }

    // ------------------------------------------------------------------ catalog integrity and settings

    [Fact]
    public async Task Automatic_rescans_keep_user_data_and_respect_missing_and_unreachable_rules()
    {
        string lib = Dir("lib"), usb = Dir("usb");
        string keep = Put("lib", "keep.mp4"), gone = Put("lib", "gone.mp3"), away = Put("usb", "away.mp3");
        var store = new JsonLibraryItemStore(Dir("data"));
        var indexer = new LibraryIndexer(new MediaScanner(), store);
        var folders = new[] { lib, usb };
        Task<LibraryRescanResult> Scan() => indexer.RescanAsync(folders, new ScanOptions(), true, null, CancellationToken.None);

        await Scan();
        await store.UpdateAsync(c => { c.SetFavorite(new[] { keep }, true); c.SetTags(keep, new[] { "t" }); c.SetTitle(keep, "Mine"); return 0; });
        File.AppendAllText(keep, "changed");
        File.Delete(gone);
        Directory.Delete(usb, true);
        var result = await Scan();

        var k = result.Records.Single(r => r.Path == LibraryRules.Key(keep));
        Assert.True(k.Favorite);
        Assert.Equal("Mine", k.TitleOverride);
        Assert.Equal(new[] { "t" }, k.Tags);
        Assert.DoesNotContain(result.Records, r => r.Path == LibraryRules.Key(gone));
        Assert.Equal(LibraryItemState.Missing, result.Records.Single(r => r.Path == LibraryRules.Key(away)).State);
        Assert.Equal(2, result.Records.Count);
    }

    [Fact]
    public void Monitoring_is_on_by_default_for_old_settings_files()
    {
        Assert.True(new LibrarySettings().MonitorFolderChanges);
        Assert.True(JsonLibraryStore.ParseSettings("{\"Library\":{\"IncludeSubfolders\":false}}").Library.MonitorFolderChanges);
        Assert.False(JsonLibraryStore.ParseSettings("{\"Library\":{\"MonitorFolderChanges\":false}}").Library.MonitorFolderChanges);
    }
}
