using System.IO.Compression;
using System.Net;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Reads a local or remote XMLTV source (.xml or .xml.gz) within size limits.</summary>
public sealed class XmlTvImporter
{
    private readonly HttpClient _http;
    private readonly EpgLimits _limits;

    public XmlTvImporter(EpgLimits? limits = null, HttpMessageHandler? handler = null)
    {
        _limits = limits ?? new EpgLimits();
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(20),
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static string Fingerprint(string file) { var i = new FileInfo(file); return i.Exists ? $"{i.Length}:{i.LastWriteTimeUtc.Ticks}" : ""; }

    public async Task<EpgData> ReadAsync(EpgSource source, DateTime keepFrom, DateTime keepTo, CancellationToken cancel)
    {
        if (!source.IsRemote)
        {
            if (!File.Exists(source.Location)) throw new InvalidOperationException("The guide file was not found.");
            if (new FileInfo(source.Location).Length > _limits.MaxXmlBytes) throw new InvalidOperationException("The guide file is too large.");
            return await Task.Run(() => { using var f = File.OpenRead(source.Location); return Parse(f, keepFrom, keepTo, cancel); }, cancel);
        }

        var temp = Path.Combine(Path.GetTempPath(), "vexora-epg-" + Guid.NewGuid().ToString("N"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await DownloadAsync(source.Location, temp, timeout.Token);
            return await Task.Run(() => { using var f = File.OpenRead(temp); return Parse(f, keepFrom, keepTo, timeout.Token); }, timeout.Token);
        }
        catch (HttpRequestException) { throw new InvalidOperationException("The guide server could not be reached."); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new InvalidOperationException("The download took too long."); }
        finally { try { File.Delete(temp); } catch { } }
    }

    private async Task DownloadAsync(string url, string file, CancellationToken cancel)
    {
        var uri = Validate(url);
        for (int hop = 0; hop <= 5; hop++)
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } to)
            {
                var next = Validate(new Uri(uri, to).AbsoluteUri);
                if (uri.Scheme == "https" && next.Scheme != "https") throw new InvalidOperationException("The server redirected to an insecure address.");
                uri = next; continue;
            }
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"The guide server answered {(int)response.StatusCode}.");
            await using var input = await response.Content.ReadAsStreamAsync(cancel);
            await using var output = File.Create(file);
            await new LimitedStream(input, _limits.MaxDownloadBytes).CopyToAsync(output, cancel);
            return;
        }
        throw new InvalidOperationException("Too many redirects.");
    }

    public static Uri Validate(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Enter an http or https address.");
        if (u.UserInfo.Length > 0) throw new InvalidOperationException("Addresses containing a user name or password are not supported.");
        return u;
    }

    /// <summary>Detects gzip by content; the limit applies to the decompressed bytes.</summary>
    private EpgData Parse(Stream file, DateTime keepFrom, DateTime keepTo, CancellationToken cancel)
    {
        bool gzip = file.ReadByte() == 0x1f && file.ReadByte() == 0x8b;
        file.Position = 0;
        using var plain = gzip ? new GZipStream(file, CompressionMode.Decompress) : file;
        try { return EpgParser.Parse(new LimitedStream(plain, _limits.MaxXmlBytes), _limits, keepFrom, keepTo, cancel); }
        catch (InvalidDataException) { throw new InvalidOperationException("The compressed guide is damaged."); }
    }

    private sealed class LimitedStream(Stream inner, long max) : Stream
    {
        private long _read;
        private int Count(int n) => (_read += n) > max ? throw new InvalidOperationException("The guide is larger than the size limit.") : n;
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default) => Count(await inner.ReadAsync(buffer, cancel));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
