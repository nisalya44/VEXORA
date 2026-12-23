namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 4B: telling local files and network streams apart. A source stays a plain string (a full path or an absolute URL),
// so playlists.json keeps its old shape. Everything that needs to know which kind it is asks here.
// ---------------------------------------------------------------------------------------------

public static class MediaSource
{
    /// <summary>
    /// Protocols accepted for streams. VLC 3.0.24 has no RTSPS access module (its live555 module only registers "rtsp"),
    /// and UDP / RTP have not been verified with the Windows build, so neither is offered. HLS and DASH arrive over http(s).
    /// </summary>
    public static readonly IReadOnlyList<string> Schemes = new[] { "http", "https", "rtsp" };
    public const int MaxUrlLength = 4096;

    /// <summary>Accepts only absolute URLs with a supported scheme. The address is returned exactly as typed (only outer spaces removed).</summary>
    public static bool TryParse(string? input, out string url, out string error)
    {
        url = ""; error = "";
        var s = (input ?? "").Trim();
        if (s.Length == 0) { error = "Enter a stream address."; return false; }
        if (s.Length > MaxUrlLength) { error = "That address is too long."; return false; }
        if (s.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) { error = "The address contains spaces or line breaks. Write a space as %20."; return false; }
        int sep = s.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0 || !IsSchemeName(s[..sep])) { error = "Enter a full address such as https://example.com/live.m3u8"; return false; }
        string scheme = s[..sep].ToLowerInvariant();
        if (scheme == "rtsps") { error = "RTSPS is not supported by the bundled video engine (LibVLC 3.0.24)."; return false; }
        if (!Schemes.Contains(scheme)) { error = $"\"{scheme}\" addresses are not supported. Use http, https or rtsp."; return false; }
        if (s.Contains('\\') || !Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Host.Length == 0) { error = "That address is not a valid URL."; return false; }
        url = s;
        return true;
    }

    private static bool IsSchemeName(string s) => char.IsAsciiLetter(s[0]) && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.');

    public static bool IsNetwork(string? source) => TryParse(source, out _, out _);

    /// <summary>What LibVLC is given. ASCII addresses go through untouched so signed query strings are not rewritten.</summary>
    public static string EngineLocation(string url) => url.All(char.IsAscii) ? url : new Uri(url).AbsoluteUri;

    /// <summary>
    /// Identity of a stream: scheme and host ignore case and a default port is dropped. Path, query and sign-in are compared
    /// exactly, because they can select a different stream.
    /// </summary>
    private static string Key(string url)
    {
        var u = new Uri(url.Trim());
        int start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        int end = url.IndexOfAny(new[] { '/', '?', '#' }, start);
        string rest = end < 0 ? "" : url[end..].Trim();
        int hash = rest.IndexOf('#');
        if (hash >= 0) rest = rest[..hash];
        if (rest.Length == 0 || rest[0] == '?') rest = "/" + rest;
        string port = u.IsDefaultPort || u.Port < 0 ? "" : ":" + u.Port;
        return $"{u.Scheme.ToLowerInvariant()}://{u.UserInfo}@{u.Host.ToLowerInvariant()}{port}{rest}";
    }

    /// <summary>Duplicate detection: local paths ignore case (Windows), streams use <see cref="Key"/>.</summary>
    public static IEqualityComparer<string> Comparer { get; } = new SourceComparer();
    public static bool Same(string? a, string? b) => a != null && b != null && Comparer.Equals(a, b);

    private sealed class SourceComparer : IEqualityComparer<string>
    {
        public bool Equals(string? a, string? b)
        {
            if (a == null || b == null) return a == b;
            bool na = IsNetwork(a), nb = IsNetwork(b);
            if (na != nb) return false;
            return na ? string.Equals(Key(a), Key(b), StringComparison.Ordinal) : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        public int GetHashCode(string s) => IsNetwork(s) ? StringComparer.Ordinal.GetHashCode(Key(s)) : StringComparer.OrdinalIgnoreCase.GetHashCode(s);
    }

    /// <summary>Server only, safe for tooltips and messages. Many providers put the user name, password or token in the path.</summary>
    public static string SafeLocation(string source)
    {
        if (ProtectedUrl.IsLocked(source)) return ProtectedUrl.LockedName;
        if (!IsNetwork(source)) return source;
        var u = new Uri(source.Trim());
        string port = u.IsDefaultPort || u.Port < 0 ? "" : ":" + u.Port;
        return $"{u.Scheme}://{u.Host}{port}/…";
    }

    private static readonly string[] MediaExtensions = { ".m3u8", ".m3u", ".mpd", ".ts", ".mp4", ".mkv", ".mp3", ".aac", ".flv", ".webm" };

    /// <summary>A short readable name: a media file name and the host. A last path part that could be a token is left out.</summary>
    public static string DisplayName(string source)
    {
        if (ProtectedUrl.IsLocked(source)) return ProtectedUrl.LockedName;
        if (!IsNetwork(source)) return Path.GetFileName(source);
        var u = new Uri(source.Trim());
        var last = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (last == null) return u.Host;
        last = Uri.UnescapeDataString(last);
        var stem = Path.GetFileNameWithoutExtension(last);
        bool tokenLike = stem.Length >= 16 && stem.Any(char.IsDigit) && stem.Any(char.IsLetter) && !stem.Contains(' ');
        if (tokenLike || !MediaExtensions.Contains(Path.GetExtension(last), StringComparer.OrdinalIgnoreCase)) return u.Host;
        if (last.Length > 60) last = last[..57] + "...";
        return Clean(last) + " (" + u.Host + ")";
    }

    /// <summary>A title as stored and shown: one line, limited length; null when there is nothing left.</summary>
    public static string? CleanTitle(string? title)
    {
        var t = Clean(title ?? "").Trim();
        if (t.Length > 200) t = t[..200];
        return t.Length == 0 ? null : t;
    }

    private static string Clean(string s) => new(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
}
