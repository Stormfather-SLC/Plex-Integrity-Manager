using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using PIM.Core.Interfaces;
using PIM.Core.Models;
using PIM.Infrastructure.Services;

namespace PIM.Web.Pages;

/// <summary>
/// Holiday Movies: finds movies for one holiday in a folder, lets the owner
/// confirm them, and moves only confirmed movies into that holiday's folder
/// after a matching dry run. Separate from the main scan workflow: it never
/// reads or changes the main workflow's saved scan or approval.
/// </summary>
public class HolidaysModel : PageModel
{
    public const string FindAction = "a movie group search";
    public const string DecideAction = "a movie group answer";
    public const string DryRunAction = "a movie group dry run";
    public const string MoveAction = "a movie group move";
    public const string SettingsAction = "a movie group settings change";

    private readonly IHolidayStore _store;
    private readonly HolidayMoviesService _holidays;
    private readonly ScanProgress _progress;
    private readonly ILogger<HolidaysModel> _logger;

    public HolidaysModel(
        IHolidayStore store,
        HolidayMoviesService holidays,
        ScanProgress progress,
        ILogger<HolidaysModel> logger)
    {
        _store = store;
        _holidays = holidays;
        _progress = progress;
        _logger = logger;
    }

    [BindProperty(SupportsGet = true)]
    public bool ShowAll { get; set; }

    public IReadOnlyList<HolidayDefinition> Holidays { get; private set; } = Array.Empty<HolidayDefinition>();

    public const string SelectedHolidayKey = "HolidaySelected";

    public string SearchFolder { get; private set; } = string.Empty;

    /// <summary>The holiday picked in the Find form.</summary>
    public HolidayDefinition? SelectedHoliday { get; private set; }

    public HolidaySearch? Search { get; private set; }

    public List<HolidayRow> Rows { get; private set; } = new();

    public HolidayRunReport? LastRun { get; private set; }

    public bool CanMove { get; private set; }

    public string? LoadError { get; private set; }

    public int CountOf(string category) => Rows.Count(row => row.Category == category);

    public void OnGet()
    {
        Load();
    }

    /// <summary>
    /// Saves a holiday's words. Its folder is set only in the Find form, so
    /// it is never changed here.
    /// </summary>
    public IActionResult OnPostSaveHoliday(string name, string? keywords) =>
        Exclusive(SettingsAction, () =>
        {
            var existing = _store.GetHoliday(name)
                           ?? throw new InvalidOperationException($"There is no group named '{name}'.");

            existing.Keywords = SplitKeywords(keywords);
            _store.SaveHoliday(existing);
            return $"Saved the words for {existing.Name}.";
        });

    public IActionResult OnPostAddHoliday(string? newName) =>
        Exclusive(SettingsAction, () =>
        {
            var name = newName?.Trim() ?? string.Empty;

            if (_store.GetHoliday(name) != null)
                throw new InvalidOperationException($"{name} is already in the list.");

            _store.SaveHoliday(new HolidayDefinition { Name = name });
            return $"Added {name}. Pick it in Find a group's movies to set its folder; its words are below.";
        });

    public IActionResult OnPostRemoveHoliday(string name) =>
        Exclusive(SettingsAction, () =>
        {
            if (!_store.RemoveHoliday(name))
                throw new InvalidOperationException($"There is no group named '{name}'.");

            return $"Removed {name}. Movies you confirmed for it are still remembered if you add it again.";
        });

    /// <summary>
    /// Searches for the holiday's movies. The holiday's folder is entered in
    /// the same form, so a new or changed folder is saved first; what the
    /// owner typed is kept for the page even when the search is refused.
    /// </summary>
    public Task<IActionResult> OnPostFindAsync(string holiday, string? searchFolder, string? destinationFolder) =>
        ExclusiveAsync(FindAction, async () =>
        {
            TempData[SelectedHolidayKey] = holiday;

            if (!string.IsNullOrWhiteSpace(searchFolder))
                _store.SetLastSearchFolder(searchFolder.Trim());

            var definition = _store.GetHoliday(holiday)
                             ?? throw new InvalidOperationException($"There is no group named '{holiday}'.");
            var folder = destinationFolder?.Trim() ?? string.Empty;

            if (destinationFolder != null &&
                !string.Equals(folder, definition.DestinationFolder, StringComparison.OrdinalIgnoreCase))
            {
                definition.DestinationFolder = folder;
                _store.SaveHoliday(definition);
            }

            var search = await _holidays.FindAsync(
                holiday,
                searchFolder ?? string.Empty,
                HttpContext.RequestAborted);

            var suggested = search.Candidates.Count(candidate => candidate.Match != null);
            return $"Searched {search.Candidates.Count:N0} movie file(s) in {search.SearchFolder}. " +
                   $"{suggested:N0} mention {search.HolidayName} words. Nothing was changed.";
        });

    public IActionResult OnPostDecide(Guid movieId, string decision) =>
        Exclusive(DecideAction, () =>
        {
            var state = decision switch
            {
                "confirm" => HolidayTagState.Confirmed,
                "reject" => HolidayTagState.Rejected,
                "clear" => HolidayTagState.Undecided,
                _ => throw new InvalidOperationException("Unknown choice.")
            };

            _holidays.Decide(movieId, state);
            return null;
        });

    public IActionResult OnPostDryRun() =>
        Exclusive(DryRunAction, () => _holidays.Run(dryRun: true).Message);

    public IActionResult OnPostMove() =>
        Exclusive(MoveAction, () =>
        {
            var report = _holidays.Run(dryRun: false);

            _logger.LogInformation(
                "Movie group move for {Group}: refused={Refused}, moved {Moved} of {Approved}.",
                _holidays.State.Search?.HolidayName,
                report.Refused,
                report.MovedCount,
                report.ApprovedCount);

            return report.Message;
        });

    public static string DescribeResult(Movie movie)
    {
        if (movie.HasError)
            return movie.ErrorMessage!;

        if (movie.HasDestinationConflict && !string.IsNullOrWhiteSpace(movie.DestinationConflictReason))
            return movie.DestinationConflictReason!;

        if (movie.HasPlexLibraryConflict && !string.IsNullOrWhiteSpace(movie.PlexLibraryConflictReason))
            return movie.PlexLibraryConflictReason!;

        if (movie.NeedsReview)
            return movie.ReviewReason ?? "Needs review in the main workflow.";

        return movie.Status;
    }

    public static bool WillMove(Movie movie) =>
        movie.ApprovedForCommit && !movie.NeedsReview && !movie.HasError;

    private void Load()
    {
        try
        {
            Holidays = _store.GetHolidays();
            SearchFolder = _store.GetLastSearchFolder() ?? string.Empty;
        }
        catch (InvalidDataException ex)
        {
            LoadError = ex.Message;
        }

        var state = _holidays.State;
        Search = state.Search;

        var selectedName = TempData[SelectedHolidayKey] as string ?? Search?.HolidayName;
        SelectedHoliday = Holidays.FirstOrDefault(holiday =>
                              string.Equals(holiday.Name, selectedName, StringComparison.OrdinalIgnoreCase))
                          ?? Holidays.FirstOrDefault();
        LastRun = state.LastRun;
        CanMove = state.Approval != null &&
                  !state.Approval.IsExpired(DateTime.UtcNow) &&
                  Search is { IsSpent: false };

        if (Search == null || LoadError != null)
            return;

        foreach (var candidate in Search.Candidates)
        {
            var tag = _holidays.GetTagState(Search, candidate);
            var category = Categorize(candidate, tag);

            if (category == "other" && !ShowAll)
                continue;

            if (category == "rejected" && !ShowAll)
                continue;

            Rows.Add(new HolidayRow(candidate, tag, category));
        }

        Rows = Rows
            .OrderBy(row => CategoryOrder(row.Category))
            .ThenBy(row => row.Candidate.Movie.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Categorize(HolidayCandidate candidate, HolidayTagState tag)
    {
        if (candidate.AlreadyInHolidayFolder != null)
            return tag == HolidayTagState.Confirmed ? "elsewhere" : "other";

        if (!candidate.IsIdentified)
            return candidate.Match != null ? "unidentified" : "other";

        return tag switch
        {
            HolidayTagState.Confirmed => "confirmed",
            HolidayTagState.Rejected => "rejected",
            _ => candidate.Match != null ? "suggested" : "other"
        };
    }

    private static int CategoryOrder(string category) => category switch
    {
        "suggested" => 0,
        "confirmed" => 1,
        "unidentified" => 2,
        "elsewhere" => 3,
        "rejected" => 5,
        _ => 4
    };

    private static List<string> SplitKeywords(string? keywords) =>
        (keywords ?? string.Empty)
        .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    /// <summary>
    /// PIM runs one action at a time, here and on the main page, because a
    /// dry run or move here uses the same move code and progress display.
    /// </summary>
    private IActionResult Exclusive(string action, Func<string?> work)
    {
        if (!_progress.TryBeginAction(action))
            return RefuseBecauseBusy();

        try
        {
            ShowMessage(work());
        }
        catch (Exception ex) when (IsExpectedRefusal(ex))
        {
            ShowRefusal(action, ex);
        }
        finally
        {
            _progress.EndAction();
        }

        return RedirectToPage(new { showAll = ShowAll });
    }

    private async Task<IActionResult> ExclusiveAsync(string action, Func<Task<string?>> work)
    {
        if (!_progress.TryBeginAction(action))
            return RefuseBecauseBusy();

        try
        {
            ShowMessage(await work());
        }
        catch (Exception ex) when (IsExpectedRefusal(ex))
        {
            ShowRefusal(action, ex);
        }
        finally
        {
            _progress.EndAction();
        }

        return RedirectToPage(new { showAll = ShowAll });
    }

    private IActionResult RefuseBecauseBusy()
    {
        TempData["HolidayMessage"] =
            $"PIM is busy with {_progress.BusyWith ?? "another action"}. Nothing was changed; try again when it finishes.";
        TempData["HolidayMessageIsError"] = true;
        return RedirectToPage(new { showAll = ShowAll });
    }

    private void ShowMessage(string? message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            TempData["HolidayMessage"] = message;
    }

    private void ShowRefusal(string action, Exception ex)
    {
        _logger.LogWarning("{Action} was refused: {Reason}", action, ex.Message);
        TempData["HolidayMessage"] = ex.Message;
        TempData["HolidayMessageIsError"] = true;
    }

    private static bool IsExpectedRefusal(Exception ex) =>
        ex is InvalidOperationException or ArgumentException or InvalidDataException or
            DirectoryNotFoundException or IOException or UnauthorizedAccessException;
}

public sealed record HolidayRow(HolidayCandidate Candidate, HolidayTagState Tag, string Category);
