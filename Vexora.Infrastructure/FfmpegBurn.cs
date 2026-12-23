using System.Globalization;
using System.Text;
using Vexora.Core;
namespace Vexora.Infrastructure;

public sealed partial class FfmpegEngine
{
    /// <summary>Prepares the subtitle in a private temporary folder, then encodes. The originals are only read.</summary>
    private async Task<EngineResult> BurnAsync(string source, string tempOutput, ConversionPreset preset, Action<double, double?> progress, CancellationToken ct)
    {
        var plan = preset.Burn!;
        var b = plan.Settings;
        var work = Directory.CreateTempSubdirectory("vexora-burn-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(work, "fonts"));
            string? local = null;
            if (b.External is { } external)
            {
                local = "in" + Path.GetExtension(external.Path).ToLowerInvariant();
                File.Copy(external.Path, Path.Combine(work, local));
                if (b.Companion is { } companion) File.Copy(companion.Path, Path.Combine(work, "in.sub"));
                // Check our copies, not the originals, against what the user picked.
                if (BurnRules.Identify(Path.Combine(work, local)).Sha256 != external.Sha256
                    || b.Companion != null && BurnRules.Identify(Path.Combine(work, "in.sub")).Sha256 != b.Companion.Sha256)
                    return new(false, "The subtitle file changed since it was chosen.");
            }

            var stream = b.Stream.ToString(CultureInfo.InvariantCulture);
            var input = local ?? "file:" + source;
            string? bitmap = null;
            if (BurnRules.IsBitmap(b.Codec))
            {
                bitmap = input;
                var packets = await RunAsync(_ffprobe, new[] { "-v", "error", "-protocol_whitelist", "file", "-select_streams", stream,
                    "-show_entries", "packet=pts_time", "-of", "csv=p=0", input }, null, ct, work).ConfigureAwait(false);
                if (packets.Code != 0 || packets.Out.Trim().Length == 0) return new(false, "The subtitle track has no readable pictures.");
            }
            else
            {
                var sub = Path.Combine(work, "sub.ass");
                if (local != null && b.Codec is "ass" or "ssa") File.Copy(Path.Combine(work, local), sub);
                else
                {
                    var args = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-protocol_whitelist", "file" };
                    // Frame-numbered MicroDVD files need the video's frame rate.
                    if (b.Codec == "microdvd" && BurnRules.Picture(plan.Source)?.FrameRate is { } fps)
                        args.AddRange(new[] { "-subfps", fps.ToString("0.###", CultureInfo.InvariantCulture) });
                    args.AddRange(new[] { "-i", input, "-map", "0:" + stream, "-c:s", b.Codec is "ass" or "ssa" ? "copy" : "ass", "-f", "ass", "sub.ass" });
                    var got = await RunAsync(_ffmpeg, args, null, ct, work).ConfigureAwait(false);
                    if (got.Code != 0) return new(false, "The subtitle track could not be decoded. " + LastLines(got.Code, got.Err));
                }
                var text = await File.ReadAllTextAsync(sub, ct).ConfigureAwait(false);    // a byte order mark selects UTF-16
                if (!BurnRules.AnyVisible(text, b.DelaySeconds, BurnRules.Length(plan.Source)))
                    return new(false, "No subtitle line would be visible during this video. Check the file and the delay.");
                if (b.Style is { } style) await File.WriteAllTextAsync(sub, BurnRules.ApplyStyle(text, style), new UTF8Encoding(false), ct).ConfigureAwait(false);

                // Fonts attached to the video. Our own file names: attachment names are untrusted.
                if (local == null)
                    foreach (var font in plan.Source.Streams.Where(s => s.Type == MediaStreamType.Attachment && s.Codec is "ttf" or "otf"))
                    {
                        var i = font.Index.ToString(CultureInfo.InvariantCulture);
                        // FFmpeg reports an error for having no output, after writing the attachment.
                        await RunAsync(_ffmpeg, new[] { "-hide_banner", "-nostdin", "-v", "error", "-y", "-dump_attachment:" + i, $"fonts/{i}.{font.Codec}",
                            "-protocol_whitelist", "file", "-i", input }, null, ct, work).ConfigureAwait(false);
                    }
            }

            double done = 0; double? speed = null;
            var r = await RunAsync(_ffmpeg, BurnRules.Arguments(source, tempOutput, preset, plan, bitmap), line =>
            {
                ConversionRules.ReadProgressLine(line, ref done, ref speed, out bool end);
                if (end) progress(done, speed);
            }, ct, work).ConfigureAwait(false);
            return r.Code == 0 ? new(true, "") : new(false, LastLines(r.Code, r.Err));
        }
        finally
        {
            try { Directory.Delete(work, true); }     // only our own temporary folder
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
