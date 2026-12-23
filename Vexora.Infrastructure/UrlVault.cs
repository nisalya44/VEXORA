using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Encrypts network addresses for the current Windows user (DPAPI) before they are written to disk.
/// This protects stored data only: it does nothing for the connection to an HTTP or RTSP server.</summary>
public sealed class UrlVault(Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
{
    /// <summary>The application's vault.</summary>
    public static UrlVault Default { get; } = new();

    private const string Sealed = ".dpapi";
    private readonly Func<byte[], byte[]> _protect = protect ?? (b => Dpapi.Run(b, true));
    private readonly Func<byte[], byte[]> _unprotect = unprotect ?? (b => Dpapi.Run(b, false));
    // Large IPTV lists are saved often: each address is encrypted once per run.
    private readonly ConcurrentDictionary<string, string> _known = new(StringComparer.Ordinal);

    /// <summary>The stored form. Local paths and already protected values are returned as they are. Throws rather than return plain text.</summary>
    public string? Protect(string? value) => !ProtectedUrl.IsSensitive(value) ? value
        : _known.GetOrAdd(value!, v => ProtectedUrl.Prefix + Convert.ToBase64String(_protect(Encoding.UTF8.GetBytes(v))));

    /// <summary>The usable address, or the stored value unchanged when it cannot be decrypted here.</summary>
    public string? Unprotect(string? value)
    {
        if (!ProtectedUrl.IsLocked(value)) return value;
        try
        {
            var plain = Encoding.UTF8.GetString(_unprotect(Convert.FromBase64String(value![ProtectedUrl.Prefix.Length..])));
            _known.TryAdd(plain, value);
            return plain;
        }
        catch { return value; }
    }

    /// <summary>Protects every address in a JSON document, including property names (playlist titles are keyed by address).
    /// Everything else, including fields this version does not know, is kept.</summary>
    public string Seal(string json) => Transform(json, Protect);
    public string Open(string json) => Transform(json, Unprotect);

    private static string Transform(string json, Func<string?, string?> change)
    {
        var root = JsonNode.Parse(json);
        bool changed = false;
        JsonNode? Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    var copy = new JsonObject();
                    foreach (var (name, child) in o.ToList())
                    {
                        var key = change(name)!;
                        changed |= key != name;
                        o.Remove(name);
                        copy[key] = Walk(child);
                    }
                    return copy;
                case JsonArray a:
                    var items = a.ToList();
                    a.Clear();
                    foreach (var item in items) a.Add(Walk(item));
                    return a;
                case JsonValue v when v.TryGetValue<string>(out var s):
                    var next = change(s);
                    changed |= next != s;
                    return JsonValue.Create(next);
                default:
                    return node;
            }
        }
        var result = Walk(root);
        return changed ? result!.ToJsonString(new JsonSerializerOptions { WriteIndented = json.Contains('\n') }) : json;
    }

    /// <summary>
    /// Removes plain addresses from a store file and the copies beside it. Safe to run every time: protected files are not rewritten.
    /// A damaged or leftover copy is not thrown away: it is encrypted whole into "name.dpapi". A failure leaves the file as it was.
    /// </summary>
    public void Migrate(string path)
    {
        foreach (var file in new[] { path, path + ".bak", path + ".corrupt", path + ".tmp" })
        {
            try
            {
                if (!File.Exists(file)) continue;
                var text = File.ReadAllText(file);
                if (!text.Contains("://") && !text.Contains(":\\/\\/")) continue;
                string next;
                try
                {
                    if (file.EndsWith(".corrupt") || file.EndsWith(".tmp")) throw new JsonException();
                    if (FromNewerVersion(text)) continue;          // never rewrite what a newer VEXORA saved
                    next = Seal(text);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException) { SealWhole(file); continue; }
                if (next != text) Replace(file, Encoding.UTF8.GetBytes(next));
            }
            catch { /* locked file, full disk or DPAPI unavailable: nothing is lost, the next start tries again */ }
        }
    }

    private static bool FromNewerVersion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Version", out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > IptvStore.FormatVersion;
    }

    private void SealWhole(string file)
    {
        var plain = File.ReadAllBytes(file);
        var blob = _protect(plain);
        if (!_unprotect(blob).AsSpan().SequenceEqual(plain)) return;
        var target = file + Sealed;
        for (int n = 2; File.Exists(target); n++) target = file + "." + n + Sealed;
        Replace(target, blob);
        File.Delete(file);
    }

    private static void Replace(string path, byte[] data)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew)) { f.Write(data); f.Flush(true); }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
