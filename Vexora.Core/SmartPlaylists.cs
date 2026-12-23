using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vexora.Core;

// Phase 7K: rule-based playlists. A definition stores rules only; its members are worked out from the library rows. No disk, no WPF.

public enum SmartField { Unknown = 0, MediaType, Format, Favorite, Tag, Title, Path, DateAdded, LastPlayed, Duration, Artist, Album, FileState, VideoType, Watched, Series }

public enum SmartOperator { Unknown = 0, Is, IsNot, Contains, NotContains, GreaterThan, LessThan, InLastDays, NotInLastDays, Never, IsUnknown }

/// <summary>Writes enum names; a name this version does not know reads as Unknown, so one odd rule never costs the whole definition.</summary>
public sealed class SmartEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) { reader.Skip(); return default; }
        return Enum.TryParse<T>(reader.GetString(), true, out var v) && Enum.IsDefined(v) ? v : default;
    }
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

public sealed class SmartCondition
{
    [JsonConverter(typeof(SmartEnumConverter<SmartField>))] public SmartField Field { get; set; }
    [JsonConverter(typeof(SmartEnumConverter<SmartOperator>))] public SmartOperator Operator { get; set; }
    public string Value { get; set; } = "";
    public SmartCondition() { }
    public SmartCondition(SmartField field, SmartOperator op, string value = "") { Field = field; Operator = op; Value = value; }
}

public sealed class SmartPlaylist
{
    public const string DefaultName = "Smart playlist";
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = DefaultName;
    /// <summary>True: every rule must match. False: any one is enough.</summary>
    public bool MatchAll { get; set; } = true;
    public List<SmartCondition> Conditions { get; set; } = new();
    [JsonConverter(typeof(SmartEnumConverter<LibrarySort>))] public LibrarySort Sort { get; set; } = LibrarySort.NameAsc;

    public SmartPlaylist Copy() => new()
    {
        Id = Id, Name = Name, MatchAll = MatchAll, Sort = Sort,
        Conditions = Conditions.Select(c => new SmartCondition(c.Field, c.Operator, c.Value)).ToList(),
    };

    public SmartPlaylist Duplicate(string name) { var c = Copy(); c.Id = Guid.NewGuid().ToString("N"); c.Name = SmartRules.CleanName(name); return c; }

    public SmartPlaylist Sanitize()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = Guid.NewGuid().ToString("N");
        Name = SmartRules.CleanName(Name);
        Conditions = (Conditions ?? new()).Where(c => c != null).Take(SmartRules.MaxConditions).ToList();
        foreach (var c in Conditions) { c.Value ??= ""; if (c.Value.Length > SmartRules.MaxValueLength) c.Value = c.Value[..SmartRules.MaxValueLength]; }
        if (!Enum.IsDefined(Sort)) Sort = LibrarySort.NameAsc;
        return this;
    }
}

public static class SmartRules
{
    public const int MaxPlaylists = 100, MaxConditions = 20, MaxValueLength = 200, MaxNameLength = 80, MaxDays = 36_500, MaxMinutes = 100_000;

    public static string CleanName(string? name)
    {
        var t = BookmarkRules.CleanText(name, MaxNameLength, false);
        return t.Length == 0 ? SmartPlaylist.DefaultName : t;
    }

    private static readonly SmartOperator[] Choice = { SmartOperator.Is, SmartOperator.IsNot };
    private static readonly SmartOperator[] Text = { SmartOperator.Contains, SmartOperator.NotContains, SmartOperator.Is, SmartOperator.IsNot };
    private static readonly SmartOperator[] MediaText = { SmartOperator.Contains, SmartOperator.NotContains, SmartOperator.Is, SmartOperator.IsNot, SmartOperator.IsUnknown };
    private static readonly SmartOperator[] Added = { SmartOperator.InLastDays, SmartOperator.NotInLastDays };
    private static readonly SmartOperator[] Played = { SmartOperator.InLastDays, SmartOperator.NotInLastDays, SmartOperator.Never };
    private static readonly SmartOperator[] Length = { SmartOperator.GreaterThan, SmartOperator.LessThan, SmartOperator.IsUnknown };

    public static IReadOnlyList<SmartOperator> OperatorsFor(SmartField field) => field switch
    {
        SmartField.MediaType or SmartField.Format or SmartField.Favorite or SmartField.FileState or SmartField.VideoType or SmartField.Watched => Choice,
        SmartField.Tag or SmartField.Title or SmartField.Path or SmartField.Series => Text,
        SmartField.Artist or SmartField.Album => MediaText,
        SmartField.DateAdded => Added,
        SmartField.LastPlayed => Played,
        SmartField.Duration => Length,
        _ => Array.Empty<SmartOperator>(),
    };

    public static bool NeedsValue(SmartOperator op) => op is not (SmartOperator.Never or SmartOperator.IsUnknown);

    private static bool Number(string s, out double n) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n);

    /// <summary>Null when the condition is usable, otherwise what is wrong with it.</summary>
    public static string? Problem(SmartCondition c)
    {
        if (!OperatorsFor(c.Field).Contains(c.Operator)) return "Choose a field and a comparison.";
        if (!NeedsValue(c.Operator)) return null;
        string v = c.Value.Trim();
        if (v.Length == 0) return "Enter a value.";
        if (v.Length > MaxValueLength) return "The value is too long.";
        return c.Field switch
        {
            SmartField.MediaType => Is(v, "Video") || Is(v, "Audio") ? null : "Choose Video or Audio.",
            SmartField.Favorite => Is(v, "Yes") || Is(v, "No") ? null : "Choose Yes or No.",
            SmartField.VideoType => Is(v, "Movie") || Is(v, "TV episode") || Is(v, "Unmatched") ? null : "Choose a video type.",
            SmartField.Watched => Is(v, "Yes") || Is(v, "No") ? null : "Choose Yes or No.",
            SmartField.FileState => Is(v, "Present") || Is(v, "Missing") ? null : "Choose Present or Missing.",
            SmartField.DateAdded or SmartField.LastPlayed => int.TryParse(v, out int d) && d >= 1 && d <= MaxDays ? null : $"Enter a number of days from 1 to {MaxDays}.",
            SmartField.Duration => Number(v, out double m) && m >= 0 && m <= MaxMinutes ? null : "Enter a length in minutes, such as 90.",
            _ => null,
        };
    }

    /// <summary>Why the definition cannot be saved, or null.</summary>
    public static string? Validate(SmartPlaylist p)
    {
        if (string.IsNullOrWhiteSpace(p.Name)) return "Give the playlist a name.";
        if (p.Conditions.Count == 0) return "Add at least one rule.";
        if (p.Conditions.Count > MaxConditions) return $"Use at most {MaxConditions} rules.";
        for (int i = 0; i < p.Conditions.Count; i++)
            if (Problem(p.Conditions[i]) is { } why) return $"Rule {i + 1}: {why}";
        return null;
    }

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Has(string a, string b) => a.Contains(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>An unusable rule never matches, and neither does a comparison against a fact that is not known. Nothing is guessed.</summary>
    public static bool Matches(LibraryRow r, SmartCondition c, DateTime nowUtc)
    {
        if (Problem(c) != null) return false;
        string v = c.Value.Trim();
        bool not = c.Operator is SmartOperator.IsNot or SmartOperator.NotContains;

        bool Texts(params string?[] candidates)
        {
            var known = candidates.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();
            bool hit = c.Operator is SmartOperator.Contains or SmartOperator.NotContains ? known.Any(s => Has(s, v)) : known.Any(s => Is(s, v));
            return hit != not;
        }

        ParsedTitle Parsed() => r.Titles?.Correction ?? MediaTitleParser.Parse(r.Path);

        bool Known(string? s) => c.Operator == SmartOperator.IsUnknown ? string.IsNullOrEmpty(s) : !string.IsNullOrEmpty(s) && Texts(s);

        bool Dated(DateTime? when)
        {
            if (c.Operator == SmartOperator.Never) return when == null;
            bool recent = when != null && when.Value >= nowUtc.AddDays(-int.Parse(v));
            return c.Operator == SmartOperator.InLastDays ? recent : !recent;
        }

        switch (c.Field)
        {
            case SmartField.MediaType: return Is(r.Kind, v) != not;
            case SmartField.VideoType:
                var kind = Parsed().Kind;
                return r.IsVideo && Is(kind == TitleKind.Episode ? "TV episode" : kind.ToString(), v) != not;
            case SmartField.Watched: return r.IsVideo && ((r.Titles?.Watched == true) == Is(v, "Yes")) != not;
            case SmartField.Series: return r.IsVideo && Texts(Parsed() is { Kind: TitleKind.Episode } t ? t.Title : null);
            case SmartField.Format: return Is(r.Extension, v.TrimStart('.')) != not;
            case SmartField.Favorite: return (r.Favorite == Is(v, "Yes")) != not;
            case SmartField.FileState: return (r.IsMissing == Is(v, "Missing")) != not;
            case SmartField.Tag: return Texts(r.Tags.ToArray());
            case SmartField.Title: return Texts(r.DisplayTitle, r.FileName);
            case SmartField.Path: return Texts(r.Path, r.Folder);
            case SmartField.Artist: return Known(r.Summary?.Artist);
            case SmartField.Album: return Known(r.Summary?.Album);
            case SmartField.DateAdded: return r.AddedUtc != null && Dated(r.AddedUtc);
            case SmartField.LastPlayed: return Dated(r.LastPlayedUtc);
            case SmartField.Duration:
                if (c.Operator == SmartOperator.IsUnknown) return r.DurationMs == null;
                if (r.DurationMs is not { } ms) return false;
                Number(v, out double minutes);
                return c.Operator == SmartOperator.GreaterThan ? ms > minutes * 60_000 : ms < minutes * 60_000;
            default: return false;
        }
    }

    public static bool Matches(LibraryRow r, SmartPlaylist p, DateTime nowUtc) =>
        p.Conditions.Count > 0 && (p.MatchAll ? p.Conditions.All(c => Matches(r, c, nowUtc)) : p.Conditions.Any(c => Matches(r, c, nowUtc)));

    /// <summary>The members, in the playlist's sort order (ties are broken by path, so the order is stable).</summary>
    public static List<LibraryRow> Evaluate(SmartPlaylist p, IEnumerable<LibraryRow> rows, DateTime nowUtc) =>
        LibraryQueryEngine.Sort(rows.Where(r => Matches(r, p, nowUtc)), p.Sort);

    /// <summary>
    /// The new order of the list being played after the library changed. Entries already there keep their relative order, so playing a file
    /// can never reshuffle what comes next; new matches go to the end; the file that is playing stays even if it no longer matches.
    /// </summary>
    public static List<string> Refresh(IReadOnlyList<string> current, IReadOnlyList<string> matches, string? playing)
    {
        var want = matches.ToHashSet(LibraryRules.PathComparer);
        var result = current.Where(p => want.Contains(p) || playing != null && LibraryRules.PathComparer.Equals(p, playing)).ToList();
        var have = result.ToHashSet(LibraryRules.PathComparer);
        result.AddRange(matches.Where(have.Add));
        return result;
    }
}
