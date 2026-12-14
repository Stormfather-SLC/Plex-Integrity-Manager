using PIM.Core.Models;

namespace PIM.Core.Interfaces;

/// <summary>
/// The owner's holidays and the movies they confirmed (or turned down) for
/// each, saved in PIM's settings folder rather than in the repository.
/// </summary>
public interface IHolidayStore
{
    IReadOnlyList<HolidayDefinition> GetHolidays();

    HolidayDefinition? GetHoliday(string name);

    /// <summary>Adds the holiday, or replaces the one with the same name.</summary>
    void SaveHoliday(HolidayDefinition holiday);

    /// <summary>Removes the holiday. Its saved tags are kept.</summary>
    bool RemoveHoliday(string name);

    /// <summary>
    /// Renames a holiday and moves its saved answers to the new name, so
    /// confirmed and turned-down movies stay remembered. Its folder and
    /// words are unchanged. Returns how many answers moved.
    /// </summary>
    int RenameHoliday(string name, string newName);

    string? GetLastSearchFolder();

    void SetLastSearchFolder(string folder);

    HolidayTagState GetTagState(string holiday, string? imdbId);

    /// <summary>
    /// Records the owner's answer, or forgets it when
    /// <paramref name="state"/> is <see cref="HolidayTagState.Undecided"/>.
    /// </summary>
    void SetTag(string holiday, string imdbId, HolidayTagState state, string? title, int? year);
}
