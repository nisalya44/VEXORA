using LibVLCSharp.Shared;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// Reads a file's media information with LibVLC without playing it.
///
/// It uses the application's one existing LibVLC instance (passed in; no second instance, no second MediaPlayer) and creates a separate,
/// short-lived <see cref="Media"/> descriptor for the file. The descriptor is parsed asynchronously (Media.Parse), everything it knows is copied
/// into plain immutable records, and the descriptor is disposed before the method returns, so no native object ever reaches the UI.
/// The media that is playing is never touched: nothing here seeks, pauses, selects a track or changes an effect.
///
/// APIs used (all checked against LibVLCSharp 3.10.2): new Media(LibVLC, string, FromType), Media.Parse(MediaParseOptions, int, CancellationToken),
/// Media.IsParsed, Media.Duration, Media.Type, Media.Mrl, Media.Tracks (MediaTrack / VideoTrack / AudioTrack / SubtitleTrack),
/// Media.Meta(MetadataType), Media.CodecDescription(TrackType, uint).
/// </summary>
public sealed class VlcMediaInspector : IMediaInspector
{
    private readonly LibVLC _vlc;

    public VlcMediaInspector(LibVLC vlc) => _vlc = vlc;

    // Only tags that describe the media. Setting, URL and NowPlaying are internal or live-stream fields, TrackID is the stream index.
    private static readonly (MetadataType Type, string Key, string Label)[] Tags =
    {
        (MetadataType.Title, "Title", "Title"),
        (MetadataType.Artist, "Artist", "Artist"),
        (MetadataType.Album, "Album", "Album"),
        (MetadataType.AlbumArtist, "AlbumArtist", "Album artist"),
        (MetadataType.Genre, "Genre", "Genre"),
        (MetadataType.Date, "Date", "Date"),
        (MetadataType.TrackNumber, "TrackNumber", "Track number"),
        (MetadataType.TrackTotal, "TrackTotal", "Total tracks"),
        (MetadataType.DiscNumber, "DiscNumber", "Disc number"),
        (MetadataType.DiscTotal, "DiscTotal", "Total discs"),
        (MetadataType.Copyright, "Copyright", "Copyright"),
        (MetadataType.Description, "Description", "Description"),
        (MetadataType.Publisher, "Publisher", "Publisher"),
        (MetadataType.EncodedBy, "EncodedBy", "Encoded by"),
        (MetadataType.Director, "Director", "Director"),
        (MetadataType.Actors, "Actors", "Actors"),
        (MetadataType.ShowName, "ShowName", "Show name"),
        (MetadataType.Season, "Season", "Season"),
        (MetadataType.Episode, "Episode", "Episode"),
        (MetadataType.Language, "Language", "Language"),
        (MetadataType.Rating, "Rating", "Rating"),
        (MetadataType.ArtworkURL, "ArtworkUrl", "Artwork URL"),     // shown as text only; it is never fetched
    };

    public async Task<RawMediaScan> ScanAsync(string path, int timeoutMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Media? media = null;
        try
        {
            media = new Media(_vlc, path, FromType.FromPath);

            // ParseLocal never fetches artwork and never touches the network (those are the Fetch* / Parse*Network flags).
            // A finite timeout is always passed: 0 would wait forever and -1 would use LibVLC's own default.
            MediaParsedStatus status = await media.Parse(MediaParseOptions.ParseLocal, timeoutMs, ct).ConfigureAwait(false);

            // LibVLCSharp completes Parse from LibVLC's own event thread, and without this the code below could run on it. Reading
            // tracks and releasing the media from inside a LibVLC callback is exactly what can stall playback, so move to the thread pool first.
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return Capture(media, status);
        }
        finally
        {
            media?.Dispose();          // always: success, failure, timeout and cancellation
        }
    }

    private static RawMediaScan Capture(Media media, MediaParsedStatus status)
    {
        var outcome = status switch
        {
            MediaParsedStatus.Done => ParseOutcome.Done,
            MediaParsedStatus.Skipped => ParseOutcome.Skipped,
            MediaParsedStatus.Timeout => ParseOutcome.Timeout,
            _ => ParseOutcome.Failed,
        };

        bool parsed = Safe(() => media.IsParsed, false);
        long duration = Safe(() => media.Duration, -1L);
        string? type = Safe<string?>(() => media.Type.ToString(), null);
        string? mrl = Safe<string?>(() => media.Mrl, null);

        var video = new List<VideoStreamInfo>();
        var audio = new List<AudioStreamInfo>();
        var subs = new List<SubtitleStreamInfo>();
        int other = 0;

        MediaTrack[] tracks = Safe(() => media.Tracks, Array.Empty<MediaTrack>());
        foreach (var t in tracks)
        {
            string? name = CodecName(media, t);
            string? fourcc = MediaInfoFormat.Fourcc(t.Codec);
            string? original = MediaInfoFormat.Fourcc(t.OriginalFourcc);
            switch (t.TrackType)
            {
                case TrackType.Video:
                {
                    var v = t.Data.Video;
                    var pose = v.Pose;
                    video.Add(new VideoStreamInfo(
                        t.Id, t.Description, t.Language, name, fourcc, original, t.Bitrate, t.Profile, t.Level,
                        v.Width, v.Height, v.SarNum, v.SarDen, v.FrameRateNum, v.FrameRateDen,
                        v.Orientation.ToString(), v.Projection.ToString(), new ViewpointInfo(pose.Yaw, pose.Pitch, pose.Roll, pose.Fov)));
                    break;
                }
                case TrackType.Audio:
                {
                    var a = t.Data.Audio;
                    audio.Add(new AudioStreamInfo(t.Id, t.Description, t.Language, name, fourcc, original, t.Bitrate, t.Profile, t.Level, a.Channels, a.Rate));
                    break;
                }
                case TrackType.Text:
                    subs.Add(new SubtitleStreamInfo(t.Id, t.Description, t.Language, name, fourcc, original, t.Bitrate, t.Data.Subtitle.Encoding));
                    break;
                default:
                    other++;
                    break;
            }
        }

        var meta = new List<MetadataEntry>();
        foreach (var (tagType, key, label) in Tags)
        {
            string? raw = Safe<string?>(() => media.Meta(tagType), null);
            string value = MediaInfoFormat.CleanText(raw);
            if (value.Length > 0) meta.Add(new MetadataEntry(key, label, value));
        }

        return new RawMediaScan(outcome, null, parsed, duration, type, mrl, video, audio, subs, other, meta);
    }

    /// <summary>LibVLC's own description of a codec ("H264 - MPEG-4 AVC (part 10)"). Null when it has none.</summary>
    private static string? CodecName(Media media, MediaTrack t)
    {
        if (t.Codec == 0) return null;
        try
        {
            var text = MediaInfoFormat.CleanText(media.CodecDescription(t.TrackType, t.Codec), 200, false);
            return text.Length > 0 ? text : null;
        }
        catch { return null; }
    }

    /// <summary>One unreadable property must never hide the rest of the report.</summary>
    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return fallback; }
    }
}
