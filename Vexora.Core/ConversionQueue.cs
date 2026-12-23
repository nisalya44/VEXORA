using System.Text.Json.Serialization;
namespace Vexora.Core;

public enum QueueStatus { Queued, Running, Completed, Failed, Cancelled, Interrupted }

/// <summary>One queued conversion. It holds a preset id and typed settings, never FFmpeg arguments.</summary>
public sealed record ConversionJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Source { get; init; } = "";
    public string Output { get; init; } = "";
    public string PresetId { get; init; } = "";
    /// <summary>Snapshot taken when queued; null for jobs saved before profiles.</summary>
    public EncodingSelection? Encoding { get; init; }
    /// <summary>Track and options of an audio extraction; null for other jobs and jobs saved before extraction existed.</summary>
    public AudioExportSettings? Audio { get; init; }
    /// <summary>Stream selection of a remux; null for other jobs.</summary>
    public RemuxSettings? Remux { get; init; }
    /// <summary>Subtitle source and options of a burn-in; null for other jobs.</summary>
    public BurnSettings? Burn { get; init; }
    public long SizeBytes { get; init; }
    public DateTime AddedUtc { get; init; }
    public DateTime? StartedUtc { get; init; }
    public DateTime? CompletedUtc { get; init; }
    public QueueStatus Status { get; init; }
    public string Message { get; init; } = "";
    /// <summary>Permission to replace a file lasts for this session only; it is never saved.</summary>
    [JsonIgnore] public bool Overwrite { get; init; }
}

public interface IConversionQueueStore
{
    List<ConversionJob> Load();
    void Save(IReadOnlyList<ConversionJob> jobs);
}

/// <summary>Remembers source probes, so a file reviewed in a dialog is not probed again unless it changed.</summary>
public sealed class ProbeCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, DateTime Written, SourceProbe Probe)> _items = new();

    public IConversionEngine Wrap(IConversionEngine inner) => new Cached(inner, this);

    private sealed class Cached(IConversionEngine inner, ProbeCache cache) : IConversionEngine
    {
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => inner.GetCapabilitiesAsync(ct);
        public Task<Keyframe?> KeyframeBeforeAsync(string path, SourceProbe source, int stream, double seconds, CancellationToken ct) =>
            inner.KeyframeBeforeAsync(path, source, stream, seconds, ct);
        public Task<IReadOnlyList<double>> FrameTimesAsync(string path, SourceProbe source, int stream, double from, double to, CancellationToken ct) =>
            inner.FrameTimesAsync(path, source, stream, from, to, ct);
        public Task<EngineResult> RunAsync(string s, string t, ConversionPreset p, Action<double, double?> progress, CancellationToken ct) =>
            inner.RunAsync(s, t, p, progress, ct);
        public Task<byte[]?> PictureAsync(string path, int stream, CancellationToken ct) => inner.PictureAsync(path, stream, ct);
        public Task<bool> DecodesAsync(string image, bool png, CancellationToken ct) => inner.DecodesAsync(image, png, ct);

        public async Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct)
        {
            var file = new FileInfo(path);
            if (path.EndsWith(".vxpart", StringComparison.OrdinalIgnoreCase) || !file.Exists)
                return await inner.ProbeAsync(path, ct).ConfigureAwait(false);
            long size = file.Length; var written = file.LastWriteTimeUtc;
            if (cache._items.TryGetValue(path, out var hit) && hit.Size == size && hit.Written == written) return hit.Probe;
            var probe = await inner.ProbeAsync(path, ct).ConfigureAwait(false);
            if (probe != null) cache._items[path] = (size, written, probe);
            return probe;
        }
    }
}

/// <summary>
/// The only thing in VEXORA that runs conversions: one at a time, each through <see cref="ConversionService"/>.
/// Events are raised on background threads; a UI must post (not send) them to its own thread.
/// </summary>
public sealed class ConversionQueueService
{
    private readonly IConversionQueueStore _store;
    private readonly Func<IConversionEngine?> _engine;
    private readonly Func<string, long?>? _freeBytes;
    private readonly int _historyLimit;
    private readonly object _gate = new();
    private readonly List<ConversionJob> _jobs = new();
    private readonly List<string> _requested = new();   // jobs to run even though the whole queue was not started
    private CancellationTokenSource? _activeCts;
    private string? _activeId;
    private Task? _runner;
    private bool _all, _closing;

    public event Action? Changed;
    public event Action<string, ConversionProgress>? Progressed;

    public ConversionQueueService(IConversionQueueStore store, Func<IConversionEngine?> engine,
        Func<string, long?>? freeBytes = null, int historyLimit = 200)
    {
        _store = store; _engine = engine; _freeBytes = freeBytes; _historyLimit = historyLimit;
        Restore();
    }

    public IReadOnlyList<ConversionJob> Jobs { get { lock (_gate) return _jobs.ToList(); } }
    public ConversionJob? Find(string id) { lock (_gate) return _jobs.FirstOrDefault(j => j.Id == id); }
    public bool IsBusy { get { lock (_gate) return _activeId != null; } }
    /// <summary>True while the queue will continue on to further pending jobs.</summary>
    public bool IsStarted { get { lock (_gate) return _all; } }
    /// <summary>A queue-wide problem such as a missing FFmpeg or a failed save; empty when all is well.</summary>
    public string Notice { get; private set; } = "";
    /// <summary>Completes when the queue next goes idle.</summary>
    public Task Idle { get { lock (_gate) return _runner ?? Task.CompletedTask; } }

    /// <summary>1-based place among pending jobs, or null.</summary>
    public static int? Position(IReadOnlyList<ConversionJob> jobs, string id)
    {
        int n = 0;
        foreach (var j in jobs)
        {
            if (j.Status != QueueStatus.Queued) continue;
            n++;
            if (j.Id == id) return n;
        }
        return null;
    }

    private void Restore()
    {
        var ids = new HashSet<string>();
        var outputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (var saved in _store.Load())
        {
            var j = saved;
            if (string.IsNullOrWhiteSpace(j.Id) || string.IsNullOrWhiteSpace(j.Source) || string.IsNullOrWhiteSpace(j.Output)
                || j.PresetId == null || !Enum.IsDefined(j.Status) || !ids.Add(j.Id)) { changed = true; continue; }
            if (j.Status == QueueStatus.Running)
            {
                j = j with { Status = QueueStatus.Interrupted, CompletedUtc = DateTime.UtcNow, Message = "VEXORA closed unexpectedly during this conversion." };
                changed = true;
            }
            if (j.Status == QueueStatus.Queued && !outputs.Add(j.Output))
            {
                j = j with { Status = QueueStatus.Failed, Message = "Another queued job writes to the same file." };
                changed = true;
            }
            _jobs.Add(j with { Message = j.Message ?? "" });
        }
        if (changed) lock (_gate) Save();
    }

    private static bool Active(ConversionJob j) => j.Status is QueueStatus.Queued or QueueStatus.Running;

    private bool Claimed(string output, string? except = null) =>
        _jobs.Any(j => j.Id != except && Active(j) && string.Equals(j.Output, output, StringComparison.OrdinalIgnoreCase));

    private string UniqueOutput(string folder, string stem, string extension, string? except = null)
    {
        for (int n = 1; ; n++)
        {
            var path = Path.Combine(folder, stem + (n == 1 ? "" : $" ({n})") + extension);
            if (!File.Exists(path) && !Directory.Exists(path) && !Claimed(path, except)) return path;
        }
    }

    private static long Size(string path) { try { return new FileInfo(path).Length; } catch (Exception) { return 0; } }

    /// <summary>Adds one job with a chosen output name. Returns the job, or the reason it was refused.</summary>
    public (ConversionJob? Job, string? Error) Add(ConversionRequest r)
    {
        if (ConversionRules.Validate(r) is { } problem) return (null, problem);
        ConversionJob job;
        lock (_gate)
        {
            if (Claimed(r.Output)) return (null, "A queued job already writes to that file.");
            job = new ConversionJob { Source = r.Source, Output = r.Output, PresetId = r.Preset.Id, Encoding = r.Encoding, Audio = r.Audio, Remux = r.Remux, Burn = r.Burn, Overwrite = r.Overwrite,
                SizeBytes = Size(r.Source), AddedUtc = DateTime.UtcNow };
            _jobs.Add(job);
            Save();
        }
        Changed?.Invoke();
        return (job, null);
    }

    /// <summary>Adds reviewed files. Each gets a unique output name; unsuitable and duplicate files are reported.</summary>
    public (int Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddBatch(
        IEnumerable<(string Source, SourceProbe? Probe)> files, ConversionPreset preset, string folder, EncodingSelection? encoding = null)
    {
        if (encoding != null && EncodingRules.Validate(encoding.Settings) is { } invalid)
            return (0, files.Select(f => (f.Source, invalid)).ToList());
        var rejected = new List<(string, string)>();
        int added = 0;
        bool folderOk = Path.IsPathFullyQualified(folder) && Directory.Exists(folder);
        lock (_gate)
        {
            foreach (var (source, probe) in files)
            {
                string? why = !folderOk ? "The output folder does not exist."
                    : !File.Exists(source) ? "The file was not found."
                    : probe == null ? "Could not be read as media."
                    : !ConversionPresets.Fits(preset, probe) ? ConversionPresets.WhyNot(preset, probe)
                    : _jobs.Any(j => Active(j) && j.PresetId == preset.Id && j.Audio == null
                        && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase))
                        ? "Already in the queue." : null;
                if (why != null) { rejected.Add((source, why)); continue; }
                var output = UniqueOutput(folder, Path.GetFileNameWithoutExtension(source) + "_converted", preset.Extension);
                _jobs.Add(new ConversionJob { Source = source, Output = output, PresetId = preset.Id, Encoding = encoding, SizeBytes = Size(source), AddedUtc = DateTime.UtcNow });
                added++;
            }
            if (added > 0) Save();
        }
        if (added > 0) Changed?.Invoke();
        return (added, rejected);
    }

    /// <summary>
    /// Adds one job per chosen track. <paramref name="options"/> applies to all of them; its Track is ignored.
    /// </summary>
    public (int Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddExtraction(
        IEnumerable<(string Source, AudioTrackInfo Track)> tracks, ConversionPreset preset, string folder,
        AudioExportSettings options, EncodingSelection? encoding = null)
    {
        var rejected = new List<(string, string)>();
        int added = 0;
        bool folderOk = Path.IsPathFullyQualified(folder) && Directory.Exists(folder);
        var invalid = encoding == null ? null : EncodingRules.Validate(encoding.Settings);
        lock (_gate)
        {
            foreach (var (source, track) in tracks)
            {
                var audio = options with { Track = AudioTrackPick.From(track) };
                string? why = invalid ?? AudioRules.Validate(audio, preset)
                    ?? (!folderOk ? "The output folder does not exist."
                    : !File.Exists(source) ? "The file was not found."
                    : _jobs.Any(j => Active(j) && j.PresetId == preset.Id && j.Audio?.Track?.Index == track.Index
                        && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase))
                        ? "Already in the queue." : null);
                if (why != null) { rejected.Add((source, $"Track {track.Track}: {why}")); continue; }
                var output = UniqueOutput(folder, AudioRules.OutputStem(source, track), preset.Extension);
                _jobs.Add(new ConversionJob { Source = source, Output = output, PresetId = preset.Id, Encoding = encoding, Audio = audio,
                    SizeBytes = Size(source), AddedUtc = DateTime.UtcNow });
                added++;
            }
            if (added > 0) Save();
        }
        if (added > 0) Changed?.Invoke();
        return (added, rejected);
    }

    /// <summary>The file name a remux job would get now. A subtitle file also names its stream.</summary>
    public string PreviewRemuxOutput(string source, MediaStreamInfo? subtitle, ConversionPreset container, string folder)
    {
        var language = new string((subtitle?.Language ?? "").Where(char.IsAsciiLetterOrDigit).Take(8).ToArray());
        var stem = Path.GetFileNameWithoutExtension(source)
            + (subtitle == null ? "_remux" : $"_sub{subtitle.Index}" + (language.Length > 0 ? "_" + language : ""));
        lock (_gate) return UniqueOutput(folder, stem, container.Extension);
    }

    /// <summary>Queues a remux. Subtitle files get one job per chosen subtitle stream.</summary>
    public (int Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddRemux(
        string source, SourceProbe probe, IReadOnlyList<MediaStreamInfo> streams, ConversionPreset container, string folder,
        bool keepMetadata = true, bool keepChapters = true)
    {
        var rejected = new List<(string, string)>();
        int added;
        lock (_gate)
        {
            added = QueueRemux(source, probe, streams, container, folder, keepMetadata, keepChapters, rejected);
            if (added > 0) Save();
        }
        if (added > 0) Changed?.Invoke();
        return (added, rejected);
    }

    /// <summary>
    /// Queues one independent job per source (per subtitle stream for subtitle files), saving once.
    /// A file that cannot be queued is reported and does not stop the others.
    /// </summary>
    public (int Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddRemuxBatch(
        IEnumerable<RemuxBatchItem> items, ConversionPreset container, string folder, bool keepMetadata = true, bool keepChapters = true)
    {
        var rejected = new List<(string, string)>();
        int added = 0;
        lock (_gate)
        {
            foreach (var item in items)
            {
                try
                {
                    if (item.Problem(container) is { } why) rejected.Add((item.Source, why));
                    else added += QueueRemux(item.Source, item.Probe!, item.Selection(container), container, folder, keepMetadata, keepChapters, rejected);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
                {
                    rejected.Add((item.Source, "The path is not valid: " + ex.Message));
                }
            }
            if (added > 0) Save();
        }
        if (added > 0) Changed?.Invoke();
        return (added, rejected);
    }

    // Caller holds _gate and saves.
    private int QueueRemux(string source, SourceProbe probe, IReadOnlyList<MediaStreamInfo> streams, ConversionPreset container,
        string folder, bool keepMetadata, bool keepChapters, List<(string, string)> rejected)
    {
        int added = 0;
        var groups = RemuxRules.IsSubtitleFile(container) ? streams.Select(s => new[] { s }).ToList()
            : new List<MediaStreamInfo[]> { streams.OrderBy(s => s.Index).ToArray() };
        foreach (var group in groups)
        {
            var settings = new RemuxSettings { Streams = group.Select(RemuxStreamPick.From).ToArray(), KeepMetadata = keepMetadata, KeepChapters = keepChapters };
            var (plan, why) = RemuxRules.Plan(container, settings, probe);
            if (plan != null && !(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) why = "The output folder does not exist.";
            else if (plan != null && !File.Exists(source)) why = "The file was not found.";
            if (why != null) { rejected.Add((source, why)); continue; }
            if (_jobs.Any(j => Active(j) && j.PresetId == container.Id && j.Remux is { } old
                    && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase)
                    && old.Streams.Select(x => x.Index).SequenceEqual(settings.Streams.Select(x => x.Index))
                    && old.Clip == null && old.KeepMetadata == keepMetadata && old.KeepChapters == keepChapters
                    && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase)))
            { rejected.Add((source, "Already in the queue.")); continue; }
            var output = PreviewRemuxOutput(source, RemuxRules.IsSubtitleFile(container) ? group[0] : null, container, folder);
            _jobs.Add(new ConversionJob { Source = source, Output = output, PresetId = container.Id, Remux = settings,
                SizeBytes = Size(source), AddedUtc = DateTime.UtcNow });
            added++;
        }
        return added;
    }

    /// <summary>Queues a metadata edit that writes a new "_tagged" copy. The source is never a possible output.</summary>
    public (ConversionJob? Job, string? Error) AddMetadata(string source, SourceProbe probe, IReadOnlyDictionary<string, string> edits, string folder)
    {
        (ConversionJob? Job, string? Error) result;
        lock (_gate)
        {
            result = QueueMetadata(source, probe, edits, folder);
            if (result.Job != null) Save();
        }
        if (result.Job != null) Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// Queues one independent metadata job per file, saving once.
    /// A file that cannot be queued is reported and does not stop the others.
    /// </summary>
    public (IReadOnlyList<ConversionJob> Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddMetadataBatch(
        IEnumerable<MetadataBatchItem> items, IReadOnlyDictionary<string, string> common, string folder)
    {
        var added = new List<ConversionJob>();
        var rejected = new List<(string, string)>();
        lock (_gate)
        {
            foreach (var item in items)
            {
                try
                {
                    var plan = item.Plan(common);
                    if (plan.Problem != null) { rejected.Add((item.Source, plan.Problem)); continue; }
                    var (job, error) = QueueMetadata(item.Source, item.Probe!, plan.Edits, folder);
                    if (job != null) added.Add(job);
                    else rejected.Add((item.Source, error!));
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
                {
                    rejected.Add((item.Source, "The path is not valid: " + ex.Message));
                }
            }
            if (added.Count > 0) Save();
        }
        if (added.Count > 0) Changed?.Invoke();
        return (added, rejected);
    }

    // Caller holds _gate and saves.
    private (ConversionJob? Job, string? Error) QueueMetadata(string source, SourceProbe probe, IReadOnlyDictionary<string, string> edits, string folder)
    {
        if (MetadataRules.FormatFor(source) is not { } format) return (null, "Metadata editing is not supported for this file type.");
        var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(),
            TagEdits = new Dictionary<string, string>(edits) };
        if (MetadataRules.Plan(format, settings, probe).Error is { } why) return (null, why);
        if (!File.Exists(source)) return (null, "The source file was not found.");
        if (!(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) return (null, "The output folder does not exist.");
        if (_jobs.Any(j => Active(j) && j.Remux?.TagEdits is { } old && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase)
                && old.Count == edits.Count && old.All(t => edits.TryGetValue(t.Key, out var v) && v == t.Value)
                && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase)))
            return (null, "That change is already in the queue.");
        var job = new ConversionJob { Source = source, Output = UniqueOutput(folder, Path.GetFileNameWithoutExtension(source) + "_tagged", format.Extension),
            PresetId = format.Id, Remux = settings, SizeBytes = Size(source), AddedUtc = DateTime.UtcNow };
        _jobs.Add(job);
        return (job, null);
    }

    /// <summary>Queues a chapter edit that writes a new "_chapters" copy.</summary>
    public (ConversionJob? Job, string? Error) AddChapters(string source, SourceProbe probe, IReadOnlyList<MediaChapter> wanted, string folder)
    {
        (ConversionJob? Job, string? Error) result;
        lock (_gate)
        {
            result = QueueChapters(source, probe, wanted, folder);
            if (result.Job != null) Save();
        }
        if (result.Job != null) Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// Queues one independent chapter job per changed file, saving once. Unchanged files are left out;
    /// a file that cannot be queued is reported and does not stop the others.
    /// </summary>
    public (IReadOnlyList<ConversionJob> Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddChapterBatch(
        IEnumerable<ChapterBatchItem> items, ChapterBatchOperation common, IReadOnlyList<MediaChapter>? shared, string folder)
    {
        var added = new List<ConversionJob>();
        var rejected = new List<(string, string)>();
        lock (_gate)
        {
            foreach (var item in items)
            {
                try
                {
                    var plan = item.Plan(common, shared);
                    if (plan.Problem != null) { rejected.Add((item.Source, plan.Problem)); continue; }
                    if (plan.Wanted == null) continue;
                    var (job, error) = QueueChapters(item.Source, item.Probe!, plan.Wanted, folder);
                    if (job != null) added.Add(job);
                    else rejected.Add((item.Source, error!));
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
                {
                    rejected.Add((item.Source, "The path is not valid: " + ex.Message));
                }
            }
            if (added.Count > 0) Save();
        }
        if (added.Count > 0) Changed?.Invoke();
        return (added, rejected);
    }

    // Caller holds _gate and saves.
    private (ConversionJob? Job, string? Error) QueueChapters(string source, SourceProbe probe, IReadOnlyList<MediaChapter> wanted, string folder)
    {
        if (ChapterEditRules.FormatFor(source) is not { } format) return (null, "Chapters cannot be edited in this file type.");
        var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(),
            Chapters = new(probe.Chapters.ToArray(), ChapterEditRules.Named(wanted)) };
        if (ChapterEditRules.Plan(format, settings, probe).Error is { } why) return (null, why);
        if (!File.Exists(source)) return (null, "The source file was not found.");
        if (!(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) return (null, "The output folder does not exist.");
        if (_jobs.Any(j => Active(j) && j.Remux?.Chapters is { } old && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase)
                && old.Wanted.SequenceEqual(settings.Chapters.Wanted)
                && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase)))
            return (null, "That change is already in the queue.");
        var job = new ConversionJob { Source = source, Output = UniqueOutput(folder, Path.GetFileNameWithoutExtension(source) + "_chapters", format.Extension),
            PresetId = format.Id, Remux = settings, SizeBytes = Size(source), AddedUtc = DateTime.UtcNow };
        _jobs.Add(job);
        return (job, null);
    }

    /// <summary>Queues a subtitle track edit that writes a new "_subtitles" copy.</summary>
    public (ConversionJob? Job, string? Error) AddSubtitles(string source, SourceProbe probe, SubtitleEdit edit, string folder)
    {
        (ConversionJob? Job, string? Error) result;
        lock (_gate)
        {
            result = QueueSubtitles(source, probe, edit, folder);
            if (result.Job != null) Save();
        }
        if (result.Job != null) Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// Queues one independent subtitle job per changed file, saving once. Unchanged files are left out;
    /// a file that cannot be queued is reported and does not stop the others.
    /// </summary>
    public (IReadOnlyList<ConversionJob> Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddSubtitleBatch(
        IEnumerable<SubtitleBatchItem> items, SubtitleBatchOperation common, ExternalSubtitle? shared, string folder)
    {
        var added = new List<ConversionJob>();
        var rejected = new List<(string, string)>();
        lock (_gate)
        {
            foreach (var item in items)
            {
                try
                {
                    var plan = item.Plan(common, shared);
                    if (plan.Problem != null) { rejected.Add((item.Source, plan.Problem)); continue; }
                    if (plan.Edit == null) continue;
                    var (job, error) = QueueSubtitles(item.Source, item.Probe!, plan.Edit, folder);
                    if (job != null) added.Add(job);
                    else rejected.Add((item.Source, error!));
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
                {
                    rejected.Add((item.Source, "The path is not valid: " + ex.Message));
                }
            }
            if (added.Count > 0) Save();
        }
        if (added.Count > 0) Changed?.Invoke();
        return (added, rejected);
    }

    // Caller holds _gate and saves.
    private (ConversionJob? Job, string? Error) QueueSubtitles(string source, SourceProbe probe, SubtitleEdit edit, string folder)
    {
        if (SubtitleRules.FormatFor(source) is not { } format) return (null, "Subtitle tracks cannot be edited in this file type.");
        var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(), Subtitles = edit };
        if (SubtitleRules.Plan(format, settings, probe).Error is { } why) return (null, why);
        if (!File.Exists(source)) return (null, "The source file was not found.");
        if (!(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) return (null, "The output folder does not exist.");
        if (edit.Add is { } extra && SubtitleRules.Changed(extra) is { } stale) return (null, stale);
        if (_jobs.Any(j => Active(j) && j.Remux?.Subtitles is { } old && SubtitleRules.Same(old, edit)
                && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase)))
            return (null, "That change is already in the queue.");
        var job = new ConversionJob { Source = source, Output = UniqueOutput(folder, Path.GetFileNameWithoutExtension(source) + "_subtitles", format.Extension),
            PresetId = format.Id, Remux = settings, SizeBytes = Size(source), AddedUtc = DateTime.UtcNow };
        _jobs.Add(job);
        return (job, null);
    }

    /// <summary>Queues a cover art change that writes a new "_cover" copy.</summary>
    public (ConversionJob? Job, string? Error) AddArtwork(string source, SourceProbe probe, ArtworkEdit edit, string folder)
    {
        (ConversionJob? Job, string? Error) result;
        lock (_gate)
        {
            result = QueueArtwork(source, probe, edit, folder);
            if (result.Job != null) Save();
        }
        if (result.Job != null) Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// Queues one independent artwork job per file that has a change, saving once. Files kept as they are
    /// are left out; a file that cannot be queued is reported and does not stop the others.
    /// </summary>
    public (IReadOnlyList<ConversionJob> Added, IReadOnlyList<(string Source, string Reason)> Rejected) AddArtworkBatch(
        IEnumerable<ArtworkBatchItem> items, ArtworkBatchOperation common, ArtworkChoice? shared, string folder)
    {
        var added = new List<ConversionJob>();
        var rejected = new List<(string, string)>();
        var images = new Dictionary<string, ArtworkImage?>(StringComparer.Ordinal);   // each image is read once
        lock (_gate)
        {
            foreach (var item in items)
            {
                try
                {
                    var plan = item.Plan(common, shared);
                    if (plan.Problem != null) { rejected.Add((item.Source, plan.Problem)); continue; }
                    if (plan.Edit is not { } edit) continue;
                    if (edit.Image is { } path)
                    {
                        if (!images.TryGetValue(path, out var now)) images[path] = now = ArtworkRules.ReadImage(path).Image;
                        if (now == null || now.Sha256 != edit.ImageSha256)
                        {
                            rejected.Add((item.Source, "The image changed or is no longer usable. Choose it again."));
                            continue;
                        }
                    }
                    var (job, error) = QueueArtwork(item.Source, item.Probe!, edit, folder);
                    if (job != null) added.Add(job);
                    else rejected.Add((item.Source, error!));
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
                {
                    rejected.Add((item.Source, "The path is not valid: " + ex.Message));
                }
            }
            if (added.Count > 0) Save();
        }
        if (added.Count > 0) Changed?.Invoke();
        return (added, rejected);
    }

    // Caller holds _gate and saves.
    private (ConversionJob? Job, string? Error) QueueArtwork(string source, SourceProbe probe, ArtworkEdit edit, string folder)
    {
        if (ArtworkRules.FormatFor(source) is not { } format) return (null, "Artwork cannot be changed in this file type.");
        var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(), Artwork = edit };
        if (ArtworkRules.Plan(format, settings, probe).Error is { } why) return (null, why);
        if (!File.Exists(source)) return (null, "The source file was not found.");
        if (!(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) return (null, "The output folder does not exist.");
        if (_jobs.Any(j => Active(j) && j.Remux?.Artwork == edit && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase)))
            return (null, "That change is already in the queue.");
        var job = new ConversionJob { Source = source, Output = UniqueOutput(folder, Path.GetFileNameWithoutExtension(source) + "_cover", format.Extension),
            PresetId = format.Id, Remux = settings, SizeBytes = Size(source), AddedUtc = DateTime.UtcNow };
        _jobs.Add(job);
        return (job, null);
    }

    /// <summary>Queues one clip. A taken file name gets a number; the source is never a possible output.</summary>
    public (ConversionJob? Job, string? Error) AddClip(string source, SourceProbe probe, IReadOnlyList<MediaStreamInfo> streams,
        ConversionPreset container, string folder, string fileName, ClipRange range, bool keepMetadata = true, bool keepChapters = true,
        EncodingSelection? exact = null, ClipAudioCodec audioCodec = ClipAudioCodec.Aac)
    {
        var settings = new RemuxSettings { Streams = streams.OrderBy(s => s.Index).Select(RemuxStreamPick.From).ToArray(),
            KeepMetadata = keepMetadata, KeepChapters = keepChapters, Clip = range,
            // Passing encoding settings is what asks for the frame-accurate mode.
            FrameAccurate = exact != null, AudioCodec = exact == null ? default : audioCodec };
        if (RemuxRules.Plan(container, settings, probe, exact).Error is { } why) return (null, why);
        if (ClipRules.Validate(range, probe.Seconds) is { } badRange) return (null, badRange);
        var stem = fileName.Trim();
        if (stem.EndsWith(container.Extension, StringComparison.OrdinalIgnoreCase)) stem = stem[..^container.Extension.Length];
        if (stem.Trim(' ', '.').Length == 0 || stem.IndexOfAny(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*', '\0' }) >= 0)
            return (null, "The output file name is not valid.");
        if (!File.Exists(source)) return (null, "The source file was not found.");
        if (!(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) return (null, "The output folder does not exist.");
        ConversionJob job;
        lock (_gate)
        {
            if (_jobs.Any(j => Active(j) && j.PresetId == container.Id && j.Remux is { } old && old.Clip == range
                    && string.Equals(j.Source, source, StringComparison.OrdinalIgnoreCase) && old.Streams.SequenceEqual(settings.Streams)
                    && old.KeepMetadata == keepMetadata && old.KeepChapters == keepChapters
                    && old.FrameAccurate == settings.FrameAccurate && old.AudioCodec == settings.AudioCodec && j.Encoding?.Settings == exact?.Settings
                    && string.Equals(Path.GetDirectoryName(j.Output), Path.GetDirectoryName(Path.Combine(folder, "x")), StringComparison.OrdinalIgnoreCase)))
                return (null, "That clip is already in the queue.");
            job = new ConversionJob { Source = source, Output = UniqueOutput(folder, stem, container.Extension), PresetId = container.Id,
                Remux = settings, Encoding = exact, SizeBytes = Size(source), AddedUtc = DateTime.UtcNow };
            _jobs.Add(job);
            Save();
        }
        Changed?.Invoke();
        return (job, null);
    }

    /// <summary>Runs every pending job, in order.</summary>
    public void Start() { lock (_gate) { if (_closing) return; _all = true; Notice = ""; Wake(); } Changed?.Invoke(); }

    /// <summary>Runs one job next without starting the rest of the queue.</summary>
    public void RunJob(string id)
    {
        lock (_gate) { if (_closing || _requested.Contains(id)) return; _requested.Add(id); Notice = ""; Wake(); }
        Changed?.Invoke();
    }

    /// <summary>Runs these jobs in order without starting the rest of the queue.</summary>
    public void RunJobs(IEnumerable<string> ids) { foreach (var id in ids) RunJob(id); }

    /// <summary>The active job finishes; nothing further starts.</summary>
    public void Pause() { lock (_gate) { _all = false; _requested.Clear(); } Changed?.Invoke(); }

    public void CancelActive() { lock (_gate) _activeCts?.Cancel(); }

    /// <summary>Cancels the given jobs that are still pending; the running one is left alone.</summary>
    public void CancelPending(IEnumerable<string> ids) => Edit(ids, j => j.Status != QueueStatus.Queued ? j
        : j with { Status = QueueStatus.Cancelled, CompletedUtc = DateTime.UtcNow, Message = "Cancelled before it started." });

    /// <summary>Cancels one job whether it is pending or running.</summary>
    public void Cancel(string id)
    {
        bool running;
        lock (_gate) { running = _activeId == id; if (running) _activeCts?.Cancel(); }
        if (!running) CancelPending(new[] { id });
    }

    public void Retry(IEnumerable<string> ids)
    {
        var set = ids.ToHashSet();
        lock (_gate)
        {
            foreach (var j in _jobs.Where(j => set.Contains(j.Id)
                && j.Status is QueueStatus.Failed or QueueStatus.Interrupted or QueueStatus.Cancelled).ToList())
            {
                var output = j.Output;
                if (File.Exists(output) || Claimed(output, j.Id))
                    output = UniqueOutput(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output), Path.GetExtension(output), j.Id);
                _jobs.Remove(j);      // goes to the back of the queue
                _jobs.Add(j with { Status = QueueStatus.Queued, Output = output, Overwrite = false, StartedUtc = null, CompletedUtc = null, Message = "" });
            }
            Save();
            if (_all) Wake();
        }
        Changed?.Invoke();
    }

    /// <summary>Swaps a pending job with its pending neighbour.</summary>
    public void Move(string id, int direction)
    {
        lock (_gate)
        {
            int from = _jobs.FindIndex(j => j.Id == id);
            if (from < 0 || _jobs[from].Status != QueueStatus.Queued) return;
            for (int to = from + Math.Sign(direction); to != from && to >= 0 && to < _jobs.Count; to += Math.Sign(direction))
            {
                if (_jobs[to].Status != QueueStatus.Queued) continue;
                (_jobs[from], _jobs[to]) = (_jobs[to], _jobs[from]);
                Save();
                break;
            }
        }
        Changed?.Invoke();
    }

    public void Remove(IEnumerable<string> ids)
    {
        var set = ids.ToHashSet();
        lock (_gate) { if (_jobs.RemoveAll(j => set.Contains(j.Id) && j.Status != QueueStatus.Running && j.Id != _activeId) > 0) Save(); }
        Changed?.Invoke();
    }

    public void ClearCompleted()
    {
        lock (_gate) { if (_jobs.RemoveAll(j => j.Status is QueueStatus.Completed or QueueStatus.Cancelled) > 0) Save(); }
        Changed?.Invoke();
    }

    /// <summary>For application exit: the active job becomes Interrupted, pending jobs stay queued.</summary>
    public void Shutdown(TimeSpan timeout)
    {
        Task? runner;
        lock (_gate) { _closing = true; _all = false; _requested.Clear(); _activeCts?.Cancel(); runner = _runner; }
        if (runner != null && !runner.Wait(timeout))
        {
            lock (_gate)
            {
                int i = _jobs.FindIndex(j => j.Id == _activeId);
                if (i >= 0) { _jobs[i] = Interrupted(_jobs[i]); Save(); }
            }
        }
    }

    private static ConversionJob Interrupted(ConversionJob j) =>
        j with { Status = QueueStatus.Interrupted, CompletedUtc = DateTime.UtcNow, Message = "VEXORA was closed during this conversion." };

    private void Edit(IEnumerable<string> ids, Func<ConversionJob, ConversionJob> change)
    {
        var set = ids.ToHashSet();
        lock (_gate)
        {
            for (int i = 0; i < _jobs.Count; i++) if (set.Contains(_jobs[i].Id)) _jobs[i] = change(_jobs[i]);
            Trim();
            Save();
        }
        Changed?.Invoke();
    }

    // Caller holds _gate.
    private void Wake() => _runner ??= Task.Run(RunLoopAsync);

    // Caller holds _gate.
    private ConversionJob? Next()
    {
        while (_requested.Count > 0)
        {
            var id = _requested[0];
            _requested.RemoveAt(0);
            if (_jobs.FirstOrDefault(j => j.Id == id && j.Status == QueueStatus.Queued) is { } wanted) return wanted;
        }
        return _all ? _jobs.FirstOrDefault(j => j.Status == QueueStatus.Queued) : null;
    }

    private async Task RunLoopAsync()
    {
        while (true)
        {
            ConversionJob? job;
            CancellationTokenSource cts;
            lock (_gate)
            {
                job = _closing ? null : Next();
                if (job == null) { _all = false; _runner = null; break; }
                cts = _activeCts = new CancellationTokenSource();
                _activeId = job.Id;
            }

            IConversionEngine? engine = null;
            EngineCapabilities? caps = null;
            string problem = "FFmpeg was not found.";
            try
            {
                engine = _engine();
                if (engine != null) caps = await engine.GetCapabilitiesAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { problem = "FFmpeg could not be used: " + ex.Message; }

            if (caps == null && !cts.IsCancellationRequested)
            {
                // Nothing can run, so keep the jobs queued instead of failing every one of them.
                lock (_gate) { Notice = problem; _all = false; _requested.Clear(); _activeId = null; _activeCts = null; _runner = null; }
                cts.Dispose();
                break;
            }

            lock (_gate)
            {
                int i = _jobs.FindIndex(j => j.Id == job.Id && j.Status == QueueStatus.Queued);
                if (i < 0) { _activeId = null; _activeCts = null; cts.Dispose(); continue; }   // removed or cancelled meanwhile
                job = _jobs[i] = _jobs[i] with { Status = QueueStatus.Running, StartedUtc = DateTime.UtcNow, Message = "" };
                Save();
            }
            Changed?.Invoke();

            var result = await ExecuteAsync(job, engine, caps, cts.Token).ConfigureAwait(false);

            lock (_gate)
            {
                int i = _jobs.FindIndex(j => j.Id == job.Id);
                if (i >= 0)
                    _jobs[i] = _closing && result.State == ConversionState.Cancelled ? Interrupted(_jobs[i]) : _jobs[i] with
                    {
                        Status = result.State switch { ConversionState.Completed => QueueStatus.Completed, ConversionState.Cancelled => QueueStatus.Cancelled, _ => QueueStatus.Failed },
                        CompletedUtc = DateTime.UtcNow, Message = result.Message, Overwrite = false,
                    };
                _activeId = null; _activeCts = null;
                Trim();
                Save();
            }
            cts.Dispose();
            Changed?.Invoke();
        }
        Changed?.Invoke();
    }

    private async Task<ConversionResult> ExecuteAsync(ConversionJob job, IConversionEngine? engine, EngineCapabilities? caps, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || engine == null || caps == null) return new(ConversionState.Cancelled, "Conversion cancelled.");
        try
        {
            var preset = ConversionPresets.All.Concat(RemuxRules.Containers).Concat(MetadataRules.Formats).Concat(ArtworkRules.Formats).Concat(ChapterEditRules.Formats).Concat(SubtitleRules.Formats).Concat(BurnRules.Formats).FirstOrDefault(p => p.Id == job.PresetId);
            if (preset == null) return new(ConversionState.Failed, "This format is no longer available in VEXORA.");
            bool custom = job.Encoding != null && EncodingRules.Applies(preset);   // the service checks these
            bool available = MetadataRules.IsTagPreset(preset) || ArtworkRules.IsArtPreset(preset) || ChapterEditRules.IsChapterPreset(preset) || SubtitleRules.IsSubtitlePreset(preset) ? caps.Muxers.Contains(preset.Muxer)
                : ConversionPresets.Available(caps).Concat(RemuxRules.Available(caps)).Contains(preset);
            if (!custom && !available)
                return new(ConversionState.Failed, $"The installed FFmpeg does not support {preset.Name}.");
            var service = new ConversionService(engine, _freeBytes);
            return await service.ConvertAsync(new(job.Source, job.Output, preset, job.Overwrite) { Encoding = job.Encoding, Audio = job.Audio, Remux = job.Remux, Burn = job.Burn },
                new Forward(p => Progressed?.Invoke(job.Id, p)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) { return new(ConversionState.Failed, "Conversion failed. " + ex.Message); }
    }

    private sealed class Forward(Action<ConversionProgress> report) : IProgress<ConversionProgress>
    {
        public void Report(ConversionProgress value) => report(value);
    }

    // Caller holds _gate. Interrupted and pending jobs are never dropped; finished ones go before failures.
    private void Trim()
    {
        var finished = _jobs.Where(j => j.Status is QueueStatus.Completed or QueueStatus.Cancelled or QueueStatus.Failed).ToList();
        if (finished.Count <= _historyLimit) return;
        foreach (var old in finished.OrderBy(j => j.Status == QueueStatus.Failed).ThenBy(j => j.CompletedUtc).Take(finished.Count - _historyLimit))
            _jobs.Remove(old);
    }

    // Caller holds _gate, so an older list can never overwrite a newer one.
    private void Save()
    {
        try { _store.Save(_jobs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notice = "The queue could not be saved: " + ex.Message; }
    }
}
