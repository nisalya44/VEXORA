using System.Buffers.Binary;
using System.Security.Cryptography;
namespace Vexora.Core;

public enum ArtworkAction { Add, Replace, Remove }

/// <summary>A JPEG or PNG read from disk, identified by its content rather than its file name.</summary>
public sealed record ArtworkImage(bool Png, int Width, int Height, long Bytes, string Sha256)
{
    public string Describe() => $"{(Png ? "PNG" : "JPEG")}  •  {Width} × {Height}  •  {Bytes / 1024.0:N1} KB";
}

/// <summary>One requested change. <see cref="Target"/> is the stream index of the picture to replace or remove.</summary>
public sealed record ArtworkEdit(ArtworkAction Action, int? Target = null, string? Image = null, string? ImageSha256 = null, bool Png = false);

/// <summary>A validated artwork change for one container.</summary>
public sealed record ArtworkPlan(string Extension, ArtworkEdit Edit);

/// <summary>
/// Rules of the artwork manager. A change is a stream copy into the same container, so it runs through the
/// remux pipeline and queue, and everything that is not a picture is checked by <see cref="MetadataRules"/>.
/// </summary>
public static class ArtworkRules
{
    public const string IdPrefix = "remux-art-";
    public const long MaxImageBytes = 20L * 1024 * 1024;

    // The same containers the metadata editor knows, minus those that cannot hold a picture:
    // MOV and WAV refuse it, and the WebM writer drops it without saying so.
    public static readonly IReadOnlyList<ConversionPreset> Formats = MetadataRules.Formats
        .Where(p => p.Extension is not (".mov" or ".wav" or ".webm"))
        .Select(p => p with { Id = IdPrefix + p.Extension.TrimStart('.'), Name = $"Artwork ({p.Extension.TrimStart('.').ToUpperInvariant()})" })
        .ToList();

    public static bool IsArtPreset(ConversionPreset p) => p.Id.StartsWith(IdPrefix, StringComparison.Ordinal);

    public static ConversionPreset? FormatFor(string path) =>
        Formats.FirstOrDefault(p => p.Extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<MediaStreamInfo> Pictures(SourceProbe source) =>
        source.Streams.Where(s => s.IsAttachedPicture).OrderBy(s => s.Index).ToList();

    public static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>Recognises a JPEG or PNG and reads its size. Null when the data is neither.</summary>
    public static ArtworkImage? Inspect(byte[] d)
    {
        if (d.Length > 24 && d.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 }))
        {
            int w = BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(16)), h = BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(20));
            return w > 0 && h > 0 ? new(true, w, h, d.Length, Hash(d)) : null;
        }
        if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8) return null;
        // Walk the JPEG segments up to the frame header, which holds the size.
        for (int i = 2; i + 8 < d.Length && d[i] == 0xFF;)
        {
            int marker = d[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                int h = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i + 5)), w = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i + 7));
                return w > 0 && h > 0 ? new(false, w, h, d.Length, Hash(d)) : null;
            }
            i += 2 + BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(i + 2));
        }
        return null;
    }

    /// <summary>Reads a replacement image, or says why it cannot be used.</summary>
    public static (ArtworkImage? Image, string? Error) ReadImage(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return (null, "The image file was not found.");
            if (file.Length > MaxImageBytes) return (null, "The image is larger than 20 MB.");
            return Inspect(File.ReadAllBytes(path)) is { } image ? (image, null) : (null, "The image is not a valid JPEG or PNG.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, "The image could not be read: " + ex.Message);
        }
    }

    /// <summary>Why this change would fail or lose something, or null when it is safe.</summary>
    public static string? WhyNot(ConversionPreset p, SourceProbe source, ArtworkAction action, int? target)
    {
        var streams = MetadataRules.Streams(p, source);
        if (streams.FirstOrDefault(s => s.Type == MediaStreamType.Data) is { } data)
            return $"Stream {data.Index} is a data track ({data.Codec}) that cannot be preserved, so this file is not edited.";
        var pictures = Pictures(source);
        if (action == ArtworkAction.Add && pictures.Count > 0) return "The file already has artwork. Replace it instead.";
        if (action != ArtworkAction.Add && pictures.All(s => s.Index != target)) return "The chosen artwork is not in this file.";
        if (MetadataRules.TagsOnStream(p.Extension))
        {
            if (action != ArtworkAction.Remove) return "FFmpeg cannot write artwork into Ogg/Opus. It can only be extracted or removed.";
            if (pictures.Count > 1) return "Removing one of several pictures from Ogg/Opus would lose the others.";
        }
        if (p.Muxer == "matroska" && pictures.Any(s => s.Index != target && s.Codec is not ("mjpeg" or "png")))
            return "Another picture in this file is not JPEG or PNG and cannot be preserved.";
        return null;
    }

    public static string? Validate(ArtworkEdit e, ConversionPreset p)
    {
        if (!IsArtPreset(p)) return "That format cannot hold artwork.";
        if (!Enum.IsDefined(e.Action) || (e.Action == ArtworkAction.Add) != (e.Target == null)) return "The artwork change is not valid.";
        if (e.Action != ArtworkAction.Remove && (string.IsNullOrWhiteSpace(e.Image) || !Path.IsPathFullyQualified(e.Image) || e.ImageSha256 == null))
            return "Choose an image.";
        return null;
    }

    public static (RemuxPlan? Plan, string? Error) Plan(ConversionPreset p, RemuxSettings s, SourceProbe source)
    {
        if (s.Artwork is not { } edit) return (null, "There is no artwork change.");
        if (Validate(edit, p) is { } bad) return (null, bad);
        if (WhyNot(p, source, edit.Action, edit.Target) is { } why) return (null, why);
        var streams = MetadataRules.Streams(p, source);
        if (!s.Streams.SequenceEqual(streams.Select(RemuxStreamPick.From))) return (null, "The file changed since it was opened. Load it again.");
        return (new RemuxPlan(streams, true, true) { Art = new ArtworkPlan(p.Extension, edit) }, null);
    }

    /// <summary>Checks everything except picture bytes, which the conversion service compares.</summary>
    public static (string? Error, IReadOnlyList<string> Notes) Verify(ConversionPreset p, ArtworkPlan art, SourceProbe source, SourceProbe output)
    {
        static SourceProbe Without(SourceProbe s) => s with { Streams = s.Streams.Where(x => !x.IsAttachedPicture).ToList() };
        int want = Pictures(source).Count + art.Edit.Action switch { ArtworkAction.Add => 1, ArtworkAction.Remove => -1, _ => 0 };
        if (Pictures(output).Count != want) return ($"The output has {Pictures(output).Count} picture(s) instead of {want}.", Array.Empty<string>());
        // No tag edits: every stream, chapter and tag must survive.
        return MetadataRules.Verify(p, new TagPlan(art.Extension, new Dictionary<string, string>()), Without(source), Without(output));
    }
}
