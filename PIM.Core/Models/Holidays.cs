using System.Text.RegularExpressions;

namespace PIM.Core.Models;

/// <summary>
/// One holiday the owner sorts movies for, such as Christmas or Halloween.
/// A movie the owner confirms for the holiday is moved into
/// <see cref="DestinationFolder"/> as a normal Plex movie folder. The keywords
/// only suggest movies; they never tag one by themselves.
/// </summary>
public sealed class HolidayDefinition
{
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Folder that holds this holiday's movies, for example
    /// G:\[PLEX]\Movies - Holiday\Christmas. Empty until the owner sets it.
    /// </summary>
    public string DestinationFolder { get; set; } = string.Empty;

    /// <summary>
    /// Words or phrases that make PIM suggest a movie when its title or plot
    /// contains one as a whole word.
    /// </summary>
    public List<string> Keywords { get; set; } = new();

    public HolidayDefinition Clone() => new()
    {
        Name = Name,
        DestinationFolder = DestinationFolder,
        Keywords = Keywords.ToList()
    };

    public static List<HolidayDefinition> CreateDefaults() =>
    [
        new()
        {
            Name = "Christmas",
            Keywords =
            [
                "Christmas", "Xmas", "X-mas", "Santa", "Saint Nick", "St. Nick",
                "Kris Kringle", "Noel", "Yule", "Yuletide", "Grinch", "Scrooge",
                "Nutcracker", "reindeer", "North Pole", "mistletoe", "sleigh",
                "elves"
            ]
        },
        new()
        {
            Name = "Halloween",
            Keywords =
            [
                "Halloween", "Hallowe'en", "All Hallows", "trick-or-treat",
                "trick-or-treating", "trick-or-treaters", "jack-o'-lantern",
                "Samhain", "pumpkin patch", "haunted house"
            ]
        }
    ];
}

/// <summary>
/// The owner's answer for one movie and one holiday, kept by IMDb ID so a
/// later search (or next year's) remembers it. A "no" is kept too, so the
/// movie is not suggested again.
/// </summary>
public sealed class HolidayTag
{
    public string ImdbId { get; set; } = string.Empty;

    public string Holiday { get; set; } = string.Empty;

    /// <summary>True: it is a movie for this holiday. False: the owner said it is not.</summary>
    public bool IsHolidayMovie { get; set; }

    /// <summary>For reading the saved file by hand only.</summary>
    public string? Title { get; set; }

    public int? Year { get; set; }

    public DateTime DecidedUtc { get; set; }
}

public enum HolidayTagState
{
    Undecided,
    Confirmed,
    Rejected
}

public sealed record HolidayKeywordMatch(string Keyword, string Field);

/// <summary>
/// Finds a holiday keyword in a movie's title or plot. A keyword matches only
/// as a whole word or phrase ("elves" does not match "themselves"), without
/// regard to case. A match is a suggestion for the owner to confirm, never a
/// decision.
/// </summary>
public static class HolidayKeywordMatcher
{
    public static HolidayKeywordMatch? Match(
        IEnumerable<string>? keywords,
        string? title,
        string? plot)
    {
        var usable = (keywords ?? Enumerable.Empty<string>())
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Select(keyword => keyword.Trim())
            .ToList();

        foreach (var (field, text) in new[] { ("title", title), ("plot", plot) })
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;

            foreach (var keyword in usable)
            {
                if (BuildPattern(keyword).IsMatch(text))
                    return new HolidayKeywordMatch(keyword, field);
            }
        }

        return null;
    }

    private static Regex BuildPattern(string keyword)
    {
        // Spaces and hyphens inside a phrase match either one, so
        // "trick-or-treat" also finds "trick or treat".
        var parts = Regex.Split(keyword, @"[\s\-]+")
            .Where(part => part.Length > 0)
            .Select(part => Regex.Escape(part).Replace("'", "['’]"));

        return new Regex(
            @"(?<![\p{L}\p{N}])" + string.Join(@"[\s\-]+", parts) + @"(?![\p{L}\p{N}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>A movie as Plex knows it, read from the library index (read-only).</summary>
public sealed record PlexTrackedMovie(
    string? Title,
    int? Year,
    string? ImdbId,
    string? Summary,
    string? LibraryTitle);

/// <summary>Result of looking up a movie's plot by IMDb ID.</summary>
public sealed record MoviePlotResult(
    bool Succeeded,
    string? Title,
    int? Year,
    string? Plot,
    string? Error)
{
    public static MoviePlotResult Failed(string error) =>
        new(false, null, null, null, error);
}
