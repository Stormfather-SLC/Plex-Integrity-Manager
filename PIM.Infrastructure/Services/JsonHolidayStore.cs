using System.Text.Json;
using PIM.Core.Interfaces;
using PIM.Core.Models;

namespace PIM.Infrastructure.Services;

/// <summary>
/// Saves holidays in holiday-settings.json and the owner's per-movie answers
/// in holiday-tags.json, both in PIM's settings folder. Each file is written
/// to a temporary file first and then swapped in, so a failed write never
/// leaves a half-written file behind.
/// </summary>
public sealed class JsonHolidayStore : IHolidayStore
{
    public const string SettingsFileName = "holiday-settings.json";
    public const string TagsFileName = "holiday-tags.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly string _settingsPath;
    private readonly string _tagsPath;
    private readonly TimeProvider _timeProvider;

    public JsonHolidayStore(string directory, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("A settings folder is required.", nameof(directory));

        Directory.CreateDirectory(directory);
        _settingsPath = Path.Combine(directory, SettingsFileName);
        _tagsPath = Path.Combine(directory, TagsFileName);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IReadOnlyList<HolidayDefinition> GetHolidays()
    {
        lock (_sync)
        {
            return LoadSettings().Holidays.Select(holiday => holiday.Clone()).ToList();
        }
    }

    public HolidayDefinition? GetHoliday(string name)
    {
        lock (_sync)
        {
            return FindHoliday(LoadSettings(), name)?.Clone();
        }
    }

    public void SaveHoliday(HolidayDefinition holiday)
    {
        ArgumentNullException.ThrowIfNull(holiday);

        var normalized = Normalize(holiday);

        lock (_sync)
        {
            var settings = LoadSettings();
            var existing = FindHoliday(settings, normalized.Name);

            if (existing == null)
                settings.Holidays.Add(normalized);
            else
                settings.Holidays[settings.Holidays.IndexOf(existing)] = normalized;

            Write(_settingsPath, settings);
        }
    }

    public bool RemoveHoliday(string name)
    {
        lock (_sync)
        {
            var settings = LoadSettings();
            var existing = FindHoliday(settings, name);

            if (existing == null)
                return false;

            settings.Holidays.Remove(existing);
            Write(_settingsPath, settings);
            return true;
        }
    }

    public string? GetLastSearchFolder()
    {
        lock (_sync)
        {
            return LoadSettings().LastSearchFolder;
        }
    }

    public void SetLastSearchFolder(string folder)
    {
        lock (_sync)
        {
            var settings = LoadSettings();
            settings.LastSearchFolder = folder?.Trim();
            Write(_settingsPath, settings);
        }
    }

    public HolidayTagState GetTagState(string holiday, string? imdbId)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
            return HolidayTagState.Undecided;

        lock (_sync)
        {
            var tag = FindTag(LoadTags(), holiday, imdbId);

            return tag == null
                ? HolidayTagState.Undecided
                : tag.IsHolidayMovie
                    ? HolidayTagState.Confirmed
                    : HolidayTagState.Rejected;
        }
    }

    public void SetTag(
        string holiday,
        string imdbId,
        HolidayTagState state,
        string? title,
        int? year)
    {
        if (string.IsNullOrWhiteSpace(holiday))
            throw new ArgumentException("A holiday is required.", nameof(holiday));

        var normalizedId = NormalizeImdbId(imdbId)
                           ?? throw new ArgumentException("A valid IMDb ID is required.", nameof(imdbId));

        lock (_sync)
        {
            var document = LoadTags();
            var existing = FindTag(document, holiday, normalizedId);

            if (existing != null)
                document.Tags.Remove(existing);

            if (state != HolidayTagState.Undecided)
            {
                document.Tags.Add(new HolidayTag
                {
                    ImdbId = normalizedId,
                    Holiday = holiday.Trim(),
                    IsHolidayMovie = state == HolidayTagState.Confirmed,
                    Title = title,
                    Year = year,
                    DecidedUtc = _timeProvider.GetUtcNow().UtcDateTime
                });
            }

            Write(_tagsPath, document);
        }
    }

    public static string? NormalizeImdbId(string? imdbId)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
            return null;

        var trimmed = imdbId.Trim().ToLowerInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^tt\d{7,9}$")
            ? trimmed
            : null;
    }

    private static HolidayDefinition Normalize(HolidayDefinition holiday)
    {
        var name = holiday.Name?.Trim() ?? string.Empty;

        if (name.Length == 0)
            throw new ArgumentException("A holiday needs a name.");

        if (name.Length > 60)
            throw new ArgumentException("A holiday name can be at most 60 characters.");

        var folder = holiday.DestinationFolder?.Trim() ?? string.Empty;

        if (folder.Length > 0)
        {
            if (!Path.IsPathFullyQualified(folder))
            {
                throw new ArgumentException(
                    $"The folder for {name} must be a full path, such as G:\\Movies - Holiday\\{name}.");
            }

            folder = Path.GetFullPath(folder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(folder, Path.GetPathRoot(folder)?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"The folder for {name} cannot be the top of a drive.");
            }
        }

        var keywords = (holiday.Keywords ?? new List<string>())
            .Select(keyword => keyword?.Trim() ?? string.Empty)
            .Where(keyword => keyword.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new HolidayDefinition
        {
            Name = name,
            DestinationFolder = folder,
            Keywords = keywords
        };
    }

    private static HolidayDefinition? FindHoliday(SettingsDocument settings, string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : settings.Holidays.FirstOrDefault(holiday =>
                string.Equals(holiday.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static HolidayTag? FindTag(TagsDocument document, string holiday, string imdbId)
    {
        var normalizedId = NormalizeImdbId(imdbId);

        return normalizedId == null
            ? null
            : document.Tags.FirstOrDefault(tag =>
                string.Equals(tag.ImdbId, normalizedId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(tag.Holiday, holiday?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private SettingsDocument LoadSettings()
    {
        // First use: start with Christmas and Halloween so the owner only has
        // to fill in the folders.
        var settings = Read<SettingsDocument>(_settingsPath)
                       ?? new SettingsDocument { Holidays = HolidayDefinition.CreateDefaults() };

        settings.Holidays ??= new List<HolidayDefinition>();
        return settings;
    }

    private TagsDocument LoadTags()
    {
        var document = Read<TagsDocument>(_tagsPath) ?? new TagsDocument();
        document.Tags ??= new List<HolidayTag>();
        return document;
    }

    private static T? Read<T>(string path)
        where T : class
    {
        if (!File.Exists(path))
            return null;

        // A file that cannot be read is an error, not an empty list: treating
        // it as empty would silently forget the owner's confirmed movies.
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions)
                   ?? throw new InvalidDataException($"{Path.GetFileName(path)} is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"{Path.GetFileName(path)} in PIM's settings folder could not be read: {ex.Message}",
                ex);
        }
    }

    private static void Write<T>(string path, T document)
    {
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(document, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }

    private sealed class SettingsDocument
    {
        public List<HolidayDefinition> Holidays { get; set; } = new();

        public string? LastSearchFolder { get; set; }
    }

    private sealed class TagsDocument
    {
        public List<HolidayTag> Tags { get; set; } = new();
    }
}
