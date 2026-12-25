namespace Vexora.Core;

/// <summary>Subtitle websites opened in the browser with the video's title. Sites without a known search address are searched through Google.</summary>
public static class SubtitleSites
{
    public static readonly IReadOnlyList<(string Name, string Url)> All = new (string, string)[]
    {
        ("SubWave.lk", "https://www.google.com/search?q=site%3Asubwave.lk+{0}"),
        ("OpenSubtitles.org", "https://www.opensubtitles.org/en/search2?MovieName={0}&action=search&SubLanguageID=all"),
        ("Addic7ed", "https://www.google.com/search?q=site%3Aaddic7ed.com+{0}"),
        ("SubDL", "https://subdl.com/search/{0}"),
        ("SubtitleCat", "https://www.subtitlecat.com/index.php?search={0}"),
        ("YIFY Subtitles", "https://www.google.com/search?q=site%3Ayifysubtitles.ch+{0}"),
        ("SubSource", "https://www.google.com/search?q=site%3Asubsource.net+{0}"),
        ("Baiscope (Sinhala)", "https://www.google.com/search?q=site%3Abaiscope.lk+{0}"),
        ("Cineru (Sinhala)", "https://www.google.com/search?q=site%3Acineru.lk+{0}"),
        ("PirateLK (Sinhala)", "https://www.google.com/search?q=site%3Apiratelk.com+{0}"),
        ("Zoom.lk (Sinhala)", "https://www.google.com/search?q=site%3Azoom.lk+{0}"),
        ("SubsLK (Sinhala)", "https://www.google.com/search?q=site%3Asubslk.com+{0}"),
        ("TVsubtitles", "https://www.google.com/search?q=site%3Atvsubtitles.net+{0}"),
        ("MovieSubtitles", "https://www.google.com/search?q=site%3Amoviesubtitles.org+{0}"),
        ("Podnapisi", "https://www.google.com/search?q=site%3Apodnapisi.net+{0}"),
        ("English Subtitles", "https://www.google.com/search?q=site%3Aenglish-subtitles.org+{0}"),
        ("iSubtitles", "https://www.google.com/search?q=site%3Aisubtitles.org+{0}"),
        ("Subdivx (Spanish)", "https://www.google.com/search?q=site%3Asubdivx.com+{0}")
    };

    public static string SearchUrl(string template, string title) => string.Format(template, Uri.EscapeDataString(title.Trim()));
}
