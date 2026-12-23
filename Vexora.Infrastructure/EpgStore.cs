using System.IO.Compression;
using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>The guide's own folder: sources.json, mappings.json and one compressed cache per source.</summary>
public sealed class EpgStore
{
    private sealed class State { public List<EpgSource> Sources { get; set; } = new(); public string TimeZoneId { get; set; } = ""; }

    private readonly string _dir;
    private readonly XmlTvImporter _importer;
    private readonly UrlVault _vault;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly Dictionary<string, EpgData> _data = new();
    private State _state = new();
    private List<EpgMapping> _mappings = new();
    private bool _loaded;

    public EpgStore(string dataDirectory, XmlTvImporter? importer = null, UrlVault? vault = null)
    {
        _vault = vault ?? UrlVault.Default;
        _dir = Path.Combine(dataDirectory, "epg");
        _importer = importer ?? new XmlTvImporter();
    }

    /// <summary>Raised (on any thread) after sources, mappings or guide data change.</summary>
    public event Action? Changed;

    public IReadOnlyList<EpgSource> Sources { get { lock (_data) return _state.Sources.ToList(); } }
    public IReadOnlyList<EpgMapping> Mappings { get { lock (_data) return _mappings.ToList(); } }
    public string TimeZoneId => _state.TimeZoneId;              // "" = local system zone
    public bool IsRefreshing(string id) { lock (_running) return _running.ContainsKey(id); }

    public List<(string SourceId, EpgData Data)> EnabledData()
    {
        lock (_data) return _state.Sources.Where(s => s.Enabled && _data.ContainsKey(s.Id)).Select(s => (s.Id, _data[s.Id])).ToList();
    }

    private string Cache(string id) => Path.Combine(_dir, "cache-" + new string(id.Where(char.IsLetterOrDigit).ToArray()) + ".json.gz");

    public async Task LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_loaded) return;
            await Task.Run(() =>
            {
                _vault.Migrate(Path.Combine(_dir, "sources.json"));
                var state = Read<State>("sources.json") ?? new State();
                foreach (var s in state.Sources.Where(s => ProtectedUrl.IsLocked(s.Location))) s.LastResult = ProtectedUrl.Help;
                var mappings = Read<List<EpgMapping>>("mappings.json") ?? new();
                var data = new Dictionary<string, EpgData>();
                foreach (var s in state.Sources)
                {
                    try
                    {
                        if (!File.Exists(Cache(s.Id))) continue;
                        EpgData saved;
                        using (var f = File.OpenRead(Cache(s.Id)))
                        using (var z = new GZipStream(f, CompressionMode.Decompress))
                            saved = JsonSerializer.Deserialize<EpgData>(z)!;
                        if (saved.Channels.Any(c => ProtectedUrl.IsSensitive(c.Icon) || ProtectedUrl.IsSensitive(c.Url)))
                        {
                            try { RewriteCache(s.Id, saved); }        // a cache from before addresses were protected
                            catch { /* kept as it was; the next start or refresh tries again */ }
                        }
                        data[s.Id] = Map(saved, _vault.Unprotect);
                    }
                    catch { s.LastResult = "The saved guide was damaged. Refresh this source."; s.Fingerprint = null; }
                }
                lock (_data) { _state = state; _mappings = mappings; foreach (var d in data) _data[d.Key] = d.Value; }
            }).ConfigureAwait(false);
            _loaded = true;
        }
        finally { _gate.Release(); }
    }

    private static EpgData Map(EpgData data, Func<string?, string?> change) =>
        data with { Channels = data.Channels.Select(c => c with { Icon = change(c.Icon), Url = change(c.Url) }).ToList() };

    private void RewriteCache(string id, EpgData data)
    {
        var temp = Cache(id) + ".tmp";
        using (var f = File.Create(temp))
        using (var z = new GZipStream(f, CompressionLevel.Fastest))
            JsonSerializer.Serialize(z, Map(data, _vault.Protect));
        File.Move(temp, Cache(id), true);
    }

    private T? Read<T>(string name) where T : class
    {
        try { using var d = SafeJsonFile.ReadFirstValid(Path.Combine(_dir, name), _vault); return d?.Deserialize<T>(); }
        catch (JsonException) { return null; }
    }

    private async Task SaveAsync(string name, Func<object> value)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            string json; lock (_data) json = JsonSerializer.Serialize(value());
            var path = Path.Combine(_dir, name);
            await SafeJsonFile.WriteAtomicAsync(path, _vault.Seal(json)).ConfigureAwait(false);
            _vault.Migrate(path);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private Task SaveSourcesAsync() => SaveAsync("sources.json", () => _state);

    /// <summary>Adds or edits a source. A new location drops the old cache. Nothing is downloaded here.</summary>
    public async Task PutSourceAsync(string? id, string name, string location, bool enabled, int refreshHours)
    {
        await LoadAsync().ConfigureAwait(false);
        lock (_data)
        {
            var s = _state.Sources.FirstOrDefault(x => x.Id == id);
            if (s == null) _state.Sources.Add(s = new EpgSource());
            else if (s.Location != location)
            {
                Cancel(s.Id); _data.Remove(s.Id); try { File.Delete(Cache(s.Id)); } catch (IOException) { }
                (s.Fingerprint, s.LastSuccessUtc, s.LastAttemptUtc, s.ChannelCount, s.ProgrammeCount, s.LastResult) = (null, null, null, 0, 0, "Not imported yet");
            }
            (s.Name, s.Location, s.Enabled, s.RefreshHours) = (name, location, enabled, Math.Clamp(refreshHours, 0, 168));
        }
        await SaveSourcesAsync().ConfigureAwait(false);
    }

    public async Task RemoveSourceAsync(string id)
    {
        await LoadAsync().ConfigureAwait(false);
        Cancel(id);
        lock (_data) { _state.Sources.RemoveAll(s => s.Id == id); _data.Remove(id); _mappings.RemoveAll(m => m.SourceId == id); }
        try { File.Delete(Cache(id)); } catch (IOException) { }
        await SaveAsync("mappings.json", () => _mappings).ConfigureAwait(false);
        await SaveSourcesAsync().ConfigureAwait(false);
    }

    public async Task SetMappingAsync(string iptvChannelId, EpgKey? key)
    {
        await LoadAsync().ConfigureAwait(false);
        lock (_data)
        {
            _mappings.RemoveAll(m => m.IptvChannelId == iptvChannelId);
            if (key is { } k) _mappings.Add(new(iptvChannelId, k.SourceId, k.XmlTvId, DateTime.UtcNow));
        }
        await SaveAsync("mappings.json", () => _mappings).ConfigureAwait(false);
    }

    public async Task SetTimeZoneAsync(string id) { await LoadAsync().ConfigureAwait(false); _state.TimeZoneId = id; await SaveSourcesAsync().ConfigureAwait(false); }

    public void Cancel(string id) { lock (_running) if (_running.TryGetValue(id, out var c)) c.Cancel(); }

    /// <summary>Imports one source. On any failure or cancel the last good guide stays.</summary>
    public async Task RefreshAsync(string id)
    {
        await LoadAsync().ConfigureAwait(false);
        var source = Sources.FirstOrDefault(s => s.Id == id);
        if (source == null) return;
        using var cancel = new CancellationTokenSource();
        lock (_running) { if (!_running.TryAdd(id, cancel)) return; }
        try
        {
            var location = source.Location;
            source.LastAttemptUtc = DateTime.UtcNow;
            try
            {
                var fingerprint = source.IsRemote ? null : XmlTvImporter.Fingerprint(location);
                var data = await _importer.ReadAsync(source, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(8), cancel.Token).ConfigureAwait(false);
                if (data.Channels.Count == 0 || data.Programmes.Count == 0) throw new InvalidOperationException("No current or upcoming programmes were found. The previous guide was kept.");
                Directory.CreateDirectory(_dir);
                var temp = Cache(id) + ".tmp";
                await using (var f = File.Create(temp))
                await using (var z = new GZipStream(f, CompressionLevel.Fastest))
                    await JsonSerializer.SerializeAsync(z, Map(data, _vault.Protect), cancellationToken: cancel.Token).ConfigureAwait(false);
                lock (_data)
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    if (source.Location != location || !_state.Sources.Contains(source)) return;
                    File.Move(temp, Cache(id), true);
                    _data[id] = data;
                }
                source.Fingerprint = fingerprint;
                source.LastSuccessUtc = DateTime.UtcNow;
                (source.ChannelCount, source.ProgrammeCount) = (data.Channels.Count, data.Programmes.Count);
                source.LastResult = data.Skipped == 0 && data.Warnings.Count == 0 ? "OK" : $"OK, {data.Skipped} record(s) skipped. {string.Join(" ", data.Warnings)}";
            }
            catch (OperationCanceledException) { source.LastResult = "Cancelled. The previous guide was kept."; }
            catch (InvalidOperationException ex) { source.LastResult = "Failed: " + ex.Message; }
            catch (Exception) { source.LastResult = "Failed: the guide could not be read."; }   // raw messages may contain the URL
            finally { try { File.Delete(Cache(id) + ".tmp"); } catch (IOException) { } }
            await SaveSourcesAsync().ConfigureAwait(false);
        }
        finally { lock (_running) _running.Remove(id); Changed?.Invoke(); }
    }

    /// <summary>Scheduled (opt-in) remote refreshes, plus local files that changed on disk.</summary>
    public async Task RefreshDueAsync(DateTime now)
    {
        await LoadAsync().ConfigureAwait(false);
        foreach (var s in Sources.Where(s => s.Enabled))
            if (s.NextRefreshUtc <= now || (!s.IsRemote && s.Fingerprint != null && File.Exists(s.Location) && XmlTvImporter.Fingerprint(s.Location) != s.Fingerprint))
                await RefreshAsync(s.Id).ConfigureAwait(false);
    }
}
