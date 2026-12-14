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

    /// <summary>TempData key naming the step whose panel shows the message.</summary>
    public const string MessageStepKey = "HolidayMessageStep";

    public const string FindStep = "find";
    public const string ReviewStep = "review";
    public const string DryRunStep = "dryrun";
    public const string MoveStep = "move";
    public const string GroupsStep = "groups";

    public string SearchFolder { get; private set; } = string.Empty;

    /// <summary>The holiday picked in the Find form.</summary>
    public HolidayDefinition? SelectedHoliday { get; private set; }

    public HolidaySearch? Search { get; private set; }

    public List<HolidayRow> Rows { get; private set; } = new();

    public HolidayRunReport? LastRun { get; private set; }

    public bool CanMove { get; private set; }

    public string? LoadError { get; private set; }

    /// <summary>Confirmed movies the next dry run would plan.</summary>
    public int ConfirmedCount { get; private set; }

    /// <summary>Suggested movies not answered yet.</summary>
    public int SuggestedCount { get; private set; }

    /// <summary>
    /// The last dry run approved a plan, but an answer changed since, so it
    /// no longer describes what Move would do.
    /// </summary>
    public bool DryRunOutdated { get; private set; }

    /// <summary>The last dry run's approval is more than 30 minutes old.</summary>
    public bool DryRunExpired { get; private set; }

    /// <summary>Find, review, dry run and move, each done, current or waiting.</summary>
    public IReadOnlyList<WorkflowStep> Steps { get; private set; } = Array.Empty<WorkflowStep>();

    public WorkflowStep StepFor(string key) => Steps.First(step => step.Key == key);

    public int CountOf(string category) => Rows.Count(row => row.Category == category);

    public void OnGet()
    {
        Load();
    }

    /// <summary>
    /// How far a running search has got, polled by the page while Find
    /// movies runs. Reads only; changes nothing.
    /// </summary>
    public JsonResult OnGetProgress()
    {
        var find = _holidays.State.FindProgress;

        return new JsonResult(new
        {
            busyWith = _progress.BusyWith,
            finding = find != null,
            group = find?.GroupName,
            @checked = find?.Checked ?? 0,
            total = find?.Total ?? 0,
            suggested = find?.Suggested ?? 0,
            plotLookups = find?.PlotLookups ?? 0
        });
    }

    /// <summary>
    /// Saves a holiday's words. Its folder is set only in the Find form, so
    /// it is never changed here.
    /// </summary>
    public IActionResult OnPostSaveHoliday(string name, string? keywords) =>
        Exclusive(SettingsAction, GroupsStep, GroupsStep, () =>
        {
            var existing = _store.GetHoliday(name)
                           ?? throw new InvalidOperationException($"There is no group named '{name}'.");

            existing.Keywords = SplitKeywords(keywords);
            _store.SaveHoliday(existing);
            return $"Saved the words for {existing.Name}.";
        });

    public IActionResult OnPostAddHoliday(string? newName) =>
        Exclusive(SettingsAction, GroupsStep, GroupsStep, () =>
        {
            var name = newName?.Trim() ?? string.Empty;

            if (_store.GetHoliday(name) != null)
                throw new InvalidOperationException($"{name} is already in the list.");

            _store.SaveHoliday(new HolidayDefinition { Name = name });
            return $"Added {name}. Pick it in Find a group's movies to set its folder; its words are below.";
        });

    public IActionResult OnPostRemoveHoliday(string name) =>
        Exclusive(SettingsAction, GroupsStep, GroupsStep, () =>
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
        ExclusiveAsync(FindAction, ReviewStep, FindStep, async () =>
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
        Exclusive(DecideAction, null, ReviewStep, () =>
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
        Exclusive(DryRunAction, DryRunStep, DryRunStep, () => _holidays.Run(dryRun: true).Message);

    public IActionResult OnPostMove() =>
        Exclusive(MoveAction, MoveStep, MoveStep, () =>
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
        DryRunExpired = state.Approval != null && state.Approval.IsExpired(DateTime.UtcNow);
        CanMove = state.Approval != null &&
                  !DryRunExpired &&
                  Search is { IsSpent: false };

        // A dry run that approved a plan leaves an approval behind. Only an
        // answer (Decide) clears it while that dry run is still the last run;
        // a new search clears the run too, and a move replaces it.
        DryRunOutdated = LastRun is { DryRun: true, Refused: false, ApprovedCount: > 0 } &&
                         state.Approval == null;

        if (Search == null || LoadError != null)
        {
            BuildSteps();
            return;
        }

        foreach (var candidate in Search.Candidates)
        {
            var tag = _holidays.GetTagState(Search, candidate);
            var category = Categorize(candidate, tag);

            if (category == "confirmed")
                ConfirmedCount++;
            else if (category == "suggested")
                SuggestedCount++;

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

        BuildSteps();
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
    /// <param name="doneStep">
    /// The step whose panel shows the result and is scrolled to; null keeps
    /// the owner's place on the page (answers in the review list).
    /// </param>
    /// <param name="refusedStep">The step whose panel shows a refusal.</param>
    private IActionResult Exclusive(string action, string? doneStep, string refusedStep, Func<string?> work)
    {
        if (!_progress.TryBeginAction(action))
            return RefuseBecauseBusy();

        var step = doneStep;

        try
        {
            ShowMessage(work(), doneStep);
        }
        catch (Exception ex) when (IsExpectedRefusal(ex))
        {
            ShowRefusal(action, ex, refusedStep);
            step = refusedStep;
        }
        finally
        {
            _progress.EndAction();
        }

        return RedirectToStep(step);
    }

    private async Task<IActionResult> ExclusiveAsync(
        string action,
        string? doneStep,
        string refusedStep,
        Func<Task<string?>> work)
    {
        if (!_progress.TryBeginAction(action))
            return RefuseBecauseBusy();

        var step = doneStep;

        try
        {
            ShowMessage(await work(), doneStep);
        }
        catch (Exception ex) when (IsExpectedRefusal(ex))
        {
            ShowRefusal(action, ex, refusedStep);
            step = refusedStep;
        }
        finally
        {
            _progress.EndAction();
        }

        return RedirectToStep(step);
    }

    private IActionResult RedirectToStep(string? step) =>
        RedirectToPage(null, null, new { showAll = ShowAll }, step == null ? null : StepAnchor(step));

    public static string StepAnchor(string step) => "step-" + step;

    private IActionResult RefuseBecauseBusy()
    {
        TempData["HolidayMessage"] =
            $"PIM is busy with {_progress.BusyWith ?? "another action"}. Nothing was changed; try again when it finishes.";
        TempData["HolidayMessageIsError"] = true;
        return RedirectToPage(new { showAll = ShowAll });
    }

    private void ShowMessage(string? message, string? step)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        TempData["HolidayMessage"] = message;
        TempData[MessageStepKey] = step;
    }

    private void ShowRefusal(string action, Exception ex, string step)
    {
        _logger.LogWarning("{Action} was refused: {Reason}", action, ex.Message);
        TempData["HolidayMessage"] = ex.Message;
        TempData["HolidayMessageIsError"] = true;
        TempData[MessageStepKey] = step;
    }

    private void BuildSteps()
    {
        var run = LastRun;
        WorkflowStep find, review, dryRun, move;

        if (Search == null)
        {
            find = new(FindStep, 1, "Find", StepState.Current, "Pick a group and the folder to search.");
            review = new(ReviewStep, 2, "Review", StepState.Waiting, "Find the group's movies first.");
            dryRun = new(DryRunStep, 3, "Dry run", StepState.Waiting, "Confirm some movies first.");
            move = new(MoveStep, 4, "Move", StepState.Waiting, "Run a dry run first.");
        }
        else if (Search.IsSpent)
        {
            find = new(FindStep, 1, "Find", StepState.Current, "Files have moved. Search again to sort more movies.");
            review = new(ReviewStep, 2, "Review", StepState.Done, $"{ConfirmedCount:N0} confirmed");
            dryRun = new(DryRunStep, 3, "Dry run", StepState.Done, "Checked before moving");
            move = new(MoveStep, 4, "Move", StepState.Done,
                run is { DryRun: false }
                    ? $"Moved {run.MovedCount:N0} of {run.ApprovedCount:N0}"
                    : "Moved");
        }
        else
        {
            find = new(FindStep, 1, "Find", StepState.Done,
                $"{Search.Candidates.Count:N0} file(s) searched, {Search.Candidates.Count(candidate => candidate.Match != null):N0} suggested");

            if (ConfirmedCount == 0)
            {
                review = new(ReviewStep, 2, "Review", StepState.Current,
                    SuggestedCount > 0
                        ? $"{SuggestedCount:N0} suggestion(s) to answer"
                        : "Nothing left to answer. Use Show every movie to confirm one by hand.");
                dryRun = new(DryRunStep, 3, "Dry run", StepState.Waiting, "Confirm at least one movie first.");
                move = new(MoveStep, 4, "Move", StepState.Waiting, "Run a dry run first.");
            }
            else
            {
                review = new(ReviewStep, 2, "Review", StepState.Done,
                    $"{ConfirmedCount:N0} confirmed" +
                    (SuggestedCount > 0 ? $", {SuggestedCount:N0} suggestion(s) still to answer" : string.Empty));

                if (CanMove && run is { DryRun: true })
                {
                    dryRun = new(DryRunStep, 3, "Dry run", StepState.Done, $"{run.ApprovedCount:N0} file(s) would move");
                    move = new(MoveStep, 4, "Move", StepState.Current, "Check the dry run, then move.");
                }
                else
                {
                    var nothingCanMove = run is { DryRun: true, Refused: false, ApprovedCount: 0 } && !DryRunOutdated;
                    var detail =
                        DryRunOutdated ? "Your answers changed since the last dry run. Run it again." :
                        DryRunExpired ? "The last dry run is more than 30 minutes old. Run it again." :
                        nothingCanMove ? "No confirmed movie can move. See why below." :
                        run is { DryRun: false, Refused: true } ? "Run a new dry run, then move." :
                        "See what would move. Nothing is changed.";

                    dryRun = new(DryRunStep, 3, "Dry run", StepState.Current, detail);
                    move = new(MoveStep, 4, "Move", StepState.Waiting,
                        nothingCanMove ? "Nothing can move yet." : "Run a dry run first.");
                }
            }
        }

        Steps = new[] { find, review, dryRun, move };
    }

    private static bool IsExpectedRefusal(Exception ex) =>
        ex is InvalidOperationException or ArgumentException or InvalidDataException or
            DirectoryNotFoundException or IOException or UnauthorizedAccessException;
}

public sealed record HolidayRow(HolidayCandidate Candidate, HolidayTagState Tag, string Category);

public enum StepState
{
    Waiting,
    Current,
    Done
}

/// <summary>One step of the Movie Groups flow, with a short line on where it stands.</summary>
public sealed record WorkflowStep(string Key, int Number, string Title, StepState State, string Detail);
