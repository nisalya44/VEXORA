using System.Collections;
using System.Reflection;
using LibVLCSharp.Shared;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// Chapter list of the media that is playing, read from LibVLC (libvlc_media_player_get_full_chapter_descriptions).
/// LibVLCSharp exposes this as MediaPlayer.FullChapterDescriptions(titleIndex). It is looked up by reflection once, so an engine or
/// package version without it degrades to "no chapters" instead of failing to compile or crashing. Chapters are only reported when the
/// file really contains them; nothing is invented.
/// </summary>
public sealed class VlcChapters : IChapterSource
{
    private static readonly MethodInfo? Describe = FindDescribe();
    private readonly MediaPlayer _mp;

    public VlcChapters(MediaPlayer mediaPlayer) => _mp = mediaPlayer;

    public bool IsSupported => Describe != null;

    public IReadOnlyList<ChapterInfo> GetChapters()
    {
        if (Describe == null) return Array.Empty<ChapterInfo>();
        try
        {
            var ps = Describe.GetParameters();
            object?[] args = ps.Length == 0 ? Array.Empty<object?>() : new object?[] { ps[0].ParameterType == typeof(int) ? -1 : Type.Missing };   // -1 = the current title
            if (Describe.Invoke(_mp, args) is not IEnumerable result) return Array.Empty<ChapterInfo>();
            var raw = new List<ChapterInfo>();
            foreach (var item in result)
            {
                if (item == null) continue;
                long start = ReadLong(item, "TimeOffset"), len = ReadLong(item, "Duration");
                raw.Add(new ChapterInfo(start, len, ReadString(item, "Name")));
            }
            long length = 0;
            try { length = _mp.Length; } catch { }
            return ChapterRules.Clean(raw, length);
        }
        catch { return Array.Empty<ChapterInfo>(); }
    }

    private static MethodInfo? FindDescribe()
    {
        try
        {
            return typeof(MediaPlayer).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "FullChapterDescriptions" && typeof(IEnumerable).IsAssignableFrom(m.ReturnType))
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault(m => m.GetParameters().Length == 0 || (m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(int)));
        }
        catch { return null; }
    }

    private static object? Read(object o, string name)
    {
        var t = o.GetType();
        return t.GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o) ?? t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o);
    }
    private static long ReadLong(object o, string name) { try { return Convert.ToInt64(Read(o, name) ?? 0L); } catch { return 0; } }
    private static string ReadString(object o, string name) { try { return Read(o, name)?.ToString() ?? ""; } catch { return ""; } }
}
