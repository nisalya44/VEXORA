using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

public class RecordingLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vx-" + Guid.NewGuid().ToString("N"));
    private readonly string _folder;
    private readonly DateTime _t = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    public RecordingLibraryTests() { _folder = Path.Combine(_root, "Recordings"); Directory.CreateDirectory(_folder); }
    public void Dispose() => Directory.Delete(_root, true);

    private string Make(string name, int bytes = 10) { var p = Path.Combine(_folder, name); File.WriteAllBytes(p, new byte[bytes]); return p; }
    private RecordingLibrary Open() { var s = new RecordingLibraryStore(_root); return new(_folder, s.Load(), s.Save); }
    private RecorderSnapshot Snap(RecordingState state, string path) => new(state, path, "News", _t, RecordingSource.Manual);

    [Fact]
    public void Discovers_once_and_persists()
    {
        Make("News_20260101_120000.ts"); Make("empty.ts", 0); Make("note.txt");
        var lib = Open(); lib.Scan(); lib.Scan();
        Assert.Equal(2, lib.Items.Count);
        var again = Open(); again.Scan();
        Assert.Equal(2, again.Items.Count);
        Assert.Equal("News", again.Items.Single(i => i.Bytes > 0).Title);
        Assert.True(again.Items.All(i => i.Inferred));
        Assert.Equal(RecordingStatus.Failed, again.Items.Single(i => i.Bytes == 0).Status);
    }

    [Theory]
    [InlineData(RecordingState.Completed, RecordingStatus.Completed)]
    [InlineData(RecordingState.Interrupted, RecordingStatus.Interrupted)]
    [InlineData(RecordingState.Failed, RecordingStatus.Failed)]
    public void Registers_a_recording_and_its_end(RecordingState end, RecordingStatus expected)
    {
        var path = Path.Combine(_folder, "a.ts");
        var lib = Open();
        lib.Observe(Snap(RecordingState.Recording, path), _t);
        lib.Scan();
        Assert.False(lib.Items[0].Missing);
        Make("a.ts", 50);
        lib.Observe(Snap(end, path), _t.AddSeconds(90));
        var e = Open().Items.Single();
        Assert.Equal(expected, e.Status);
        Assert.Equal(50L, e.Bytes);
        Assert.Equal(90d, e.DurationSeconds!.Value);
    }

    [Fact]
    public void Unfinished_entry_loads_as_interrupted_and_missing_is_flagged()
    {
        var path = Make("a.ts");
        Open().Observe(Snap(RecordingState.Recording, path), _t);
        File.Delete(path);
        var lib = Open(); lib.Scan();
        Assert.Equal(RecordingStatus.Interrupted, lib.Items[0].Status);
        Assert.True(lib.Items[0].Missing);
    }

    [Fact]
    public void Damaged_metadata_recovers()
    {
        Make("a.ts");
        File.WriteAllText(Path.Combine(_root, RecordingLibraryStore.FileName), "{ broken");
        var lib = Open(); lib.Scan();
        Assert.Equal(1, lib.Items.Count);
    }

    [Fact]
    public void Delete_is_limited_to_the_folder_and_handles_partial_failure()
    {
        Make("a.ts"); Make("b.ts");
        var lib = Open(); lib.Scan();
        Assert.False(lib.Owns(Path.Combine(_root, "x.ts")));
        Assert.False(lib.Owns(Path.Combine(_folder, "..", "x.ts")));
        var errors = lib.Delete(lib.Items.Select(i => i.Id), p => { if (p.EndsWith("b.ts")) return false; File.Delete(p); return true; });
        Assert.Equal(1, errors.Count);
        Assert.Equal(1, Open().Items.Count);
    }

    [Fact]
    public void Active_recording_cannot_be_deleted()
    {
        var path = Make("a.ts");
        var lib = Open();
        lib.Observe(Snap(RecordingState.Recording, path), _t);
        Assert.Equal(1, lib.Delete(new[] { lib.Items[0].Id }, _ => true).Count);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Searches_filters_and_sorts()
    {
        Make("Beta_20260102_000000.ts", 5); Make("Alpha_20260101_000000.ts", 9); Make("Gone.ts", 0);
        var lib = Open(); lib.Scan();
        Assert.Equal("Alpha", RecordingLibrary.Query(lib.Items, "alp", null, RecordingSort.Newest).Single().Title);
        Assert.Equal("Gone", RecordingLibrary.Query(lib.Items, "", "Failed", RecordingSort.Newest).Single().Title);
        Assert.Equal("Alpha", RecordingLibrary.Query(lib.Items, "", "Completed", RecordingSort.Largest).First().Title);
        Assert.Equal("Alpha", RecordingLibrary.Query(lib.Items, "", null, RecordingSort.Title).First().Title);
    }
}
