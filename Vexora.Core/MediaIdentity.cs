namespace Vexora.Core;

/// <summary>A movie identity that survives a rename: normalised title and year. Never hashes the file.</summary>
public static class MediaIdentity
{
    /// <summary>Null when there is not enough to be confident (no year, or no title).</summary>
    public static string? Movie(string title, int? year)
    {
        if (year is null) return null;
        var spaced = new string(title.Replace("&", " and ").Select(c =>
            char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark ? char.ToLowerInvariant(c) : c == '\'' || c == '’' ? '\0' : ' ').ToArray());
        var words = string.Join(' ', spaced.Replace("\0", "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return words.Length == 0 ? null : $"movie:{words}|{year}";
    }
}
