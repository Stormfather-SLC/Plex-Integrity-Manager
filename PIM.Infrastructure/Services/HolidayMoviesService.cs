using System.Security.Cryptography;
using System.Text;
using PIM.Core.Interfaces;
using PIM.Core.Models;

namespace PIM.Infrastructure.Services;

/// <summary>One movie file found by a holiday search.</summary>
public sealed class HolidayCandidate
{
    public HolidayCandidate(Movie movie)
    {
        Movie = movie;
    }

    public Movie Movie { get; }

    /// <summary>Where the title, year and IMDb ID came from, in words.</summary>
    public string IdentitySource { get; set; } = "Not identified";

    /// <summary>The holiday keyword found in the title or plot, if any.</summary>
    public HolidayKeywordMatch? Match { get; set; }

    /// <summary>The holiday whose folder already holds this file, if any.</summary>
    public string? AlreadyInHolidayFolder { get; set; }

    /// <summary>Why the plot could not be checked, if it could not.</summary>
    public string? PlotProblem { get; set; }

    public bool IsIdentified =>
        !Movie.HasError &&
        !string.IsNullOrWhiteSpace(Movie.ImdbId) &&
        !string.IsNullOrWhiteSpace(Movie.Title) &&
        Movie.Year.HasValue;
}

/// <summary>The result of one "Find holiday movies" search.</summary>
public sealed class HolidaySearch
{
    public string HolidayName { get; init; } = string.Empty;

    public string SearchFolder { get; init; } = string.Empty;

    public string DestinationFolder { get; init; } = string.Empty;

    public DateTime FoundUtc { get; init; }

    public List<HolidayCandidate> Candidates { get; init; } = new();

    /// <summary>Things the owner should know about how the search went.</summary>
    public List<string> Notes { get; init; } = new();

    /// <summary>
    /// Set after a live move. The files have moved, so this search no longer
    /// describes the disk and a new search is needed before another run.
    /// </summary>
    public bool IsSpent { get; set; }
}

public sealed record HolidayDryRunApproval(
    string HolidayName,
    string SearchFolder,
    string DestinationFolder,
    string PlanFingerprint,
    DateTime CreatedUtc)
{
    public bool IsExpired(DateTime utcNow) =>
        CreatedUtc > utcNow || utcNow - CreatedUtc >= DryRunApproval.MaxAge;
}

/// <summary>What the last dry run or move did.</summary>
public sealed class HolidayRunReport
{
    public bool DryRun { get; init; }

    /// <summary>True when the run was refused and nothing was simulated or moved.</summary>
    public bool Refused { get; init; }

    public string Message { get; init; } = string.Empty;

    /// <summary>Every confirmed movie the run considered, with its result.</summary>
    public List<Movie> Planned { get; init; } = new();

    public int ApprovedCount { get; init; }

    public int MovedCount { get; init; }

    public string? JournalLocation { get; init; }
}

/// <summary>
/// The holiday page's current search, dry-run approval and last report. One
/// shared copy for the app; kept in memory only, so a restart means searching
/// again (and a new dry run before any move).
/// </summary>
public sealed class HolidayWorkflowState
{
    private HolidayFindProgress? _findProgress;

    public HolidaySearch? Search { get; set; }

    public HolidayDryRunApproval? Approval { get; set; }

    public HolidayRunReport? LastRun { get; set; }

    /// <summary>
    /// How far a running search has got, for the page to show while it
    /// waits; null when no search is running. Written by the search and read
    /// by the page's progress requests, so it is replaced whole, never edited.
    /// </summary>
    public HolidayFindProgress? FindProgress
    {
        get => Volatile.Read(ref _findProgress);
        set => Volatile.Write(ref _findProgress, value);
    }
}

/// <summary>
/// A running search's progress. <see cref="Total"/> is zero while file names
/// are still being read.
/// </summary>
public sealed record HolidayFindProgress(
    string GroupName,
    int Checked,
    int Total,
    int Suggested,
    int PlotLookups);

/// <summary>
/// Finds movies for one holiday in a folder, records the owner's answers, and
/// moves only the movies the owner confirmed into the holiday's folder. Moves
/// go through the same path builder, conflict checks, dry-run approval and
/// RenameService as the main workflow; nothing else in the searched folder is
/// ever planned or touched.
/// </summary>
public sealed class HolidayMoviesService
{
    /// <summary>
    /// Most OMDb plot lookups one search makes. Movies Plex tracks need none;
    /// this guards the daily OMDb limit when Plex cannot be read.
    /// </summary>
    public const int MaximumPlotLookups = 300;

    private readonly IHolidayStore _store;
    private readonly IFileScanner _scanner;
    private readonly IPlexLibraryIndex _plex;
    private readonly IMoviePlotService _plots;
    private readonly IRenameService _rename;
    private readonly IMovieConflictDetectionService _conflicts;
    private readonly HolidayWorkflowState _state;
    private readonly TimeProvider _time;

    public HolidayMoviesService(
        IHolidayStore store,
        IFileScanner scanner,
        IPlexLibraryIndex plex,
        IMoviePlotService plots,
        IRenameService rename,
        IMovieConflictDetectionService conflicts,
        HolidayWorkflowState state,
        TimeProvider? time = null)
    {
        _store = store;
        _scanner = scanner;
        _plex = plex;
        _plots = plots;
        _rename = rename;
        _conflicts = conflicts;
        _state = state;
        _time = time ?? TimeProvider.System;
    }

    public HolidayWorkflowState State => _state;

    /// <summary>
    /// Scans <paramref name="searchFolder"/> (reading file names only; no
    /// file is opened or changed) and works out which movies may be for the
    /// holiday. Replaces any earlier search and clears its dry-run approval.
    /// </summary>
    public async Task<HolidaySearch> FindAsync(
        string holidayName,
        string searchFolder,
        CancellationToken cancellationToken = default)
    {
        var holiday = _store.GetHoliday(holidayName)
                      ?? throw new InvalidOperationException($"There is no group named '{holidayName}'.");

        if (string.IsNullOrWhiteSpace(holiday.DestinationFolder))
        {
            throw new InvalidOperationException(
                $"Enter the folder to put {holiday.Name} movies in (for example G:\\[PLEX]\\Movies - {holiday.Name}), then click Find movies.");
        }

        var folder = NormalizeFolder(searchFolder)
                     ?? throw new InvalidOperationException(
                         "Enter the full path of the folder to search, such as G:\\Movies.");
        var destination = NormalizeFolder(holiday.DestinationFolder)!;

        if (IsSameOrInside(folder, destination))
        {
            throw new InvalidOperationException(
                $"The folder to search is the {holiday.Name} folder itself (or inside it). Search the folder your other movies are in.");
        }

        _state.FindProgress = new HolidayFindProgress(holiday.Name, 0, 0, 0, 0);

        try
        {
            return await SearchAsync(holiday, folder, destination, cancellationToken);
        }
        finally
        {
            _state.FindProgress = null;
        }
    }

    private async Task<HolidaySearch> SearchAsync(
        HolidayDefinition holiday,
        string folder,
        string destination,
        CancellationToken cancellationToken)
    {
        // The holiday's own folder is skipped if it sits inside the search
        // folder: those movies are already where they belong.
        var movies = _scanner.Scan(folder, destination);

        _state.Search = null;
        _state.Approval = null;
        _state.LastRun = null;

        var otherHolidays = _store.GetHolidays()
            .Where(other =>
                !string.Equals(other.Name, holiday.Name, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(other.DestinationFolder))
            .ToList();

        var plexProblem = _plex.GetUnavailableReason();
        var search = new HolidaySearch
        {
            HolidayName = holiday.Name,
            SearchFolder = folder,
            DestinationFolder = destination,
            FoundUtc = _time.GetUtcNow().UtcDateTime
        };

        if (plexProblem != null)
        {
            search.Notes.Add(
                $"{plexProblem} Movies were identified from their file names only, and Plex plots were not used.");
        }

        var lookups = 0;
        var suggested = 0;
        var lookupsSkipped = 0;
        var titleOnlyWithoutKey = 0;

        foreach (var movie in movies)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var candidate = new HolidayCandidate(movie);
            search.Candidates.Add(candidate);

            candidate.AlreadyInHolidayFolder = otherHolidays
                .FirstOrDefault(other => IsSameOrInside(
                    Path.GetDirectoryName(movie.OriginalFilePath) ?? string.Empty,
                    NormalizeFolder(other.DestinationFolder) ?? string.Empty))?
                .Name;

            var tracked = plexProblem == null
                ? _plex.FindTrackedFile(movie.OriginalFilePath)
                : null;

            ApplyIdentity(candidate, tracked);

            var plot = tracked?.Summary;
            var needsPlot =
                plot == null &&
                candidate.AlreadyInHolidayFolder == null &&
                !string.IsNullOrWhiteSpace(movie.ImdbId) &&
                !movie.HasError &&
                (_store.GetTagState(holiday.Name, movie.ImdbId) == HolidayTagState.Undecided ||
                 !candidate.IsIdentified);

            if (needsPlot)
            {
                if (!_plots.IsConfigured)
                {
                    titleOnlyWithoutKey++;
                }
                else if (lookups >= MaximumPlotLookups)
                {
                    lookupsSkipped++;
                    candidate.PlotProblem = "Not looked up: this search reached its OMDb lookup limit.";
                }
                else
                {
                    lookups++;
                    var result = await _plots.GetPlotAsync(movie.ImdbId!, cancellationToken);

                    if (result.Succeeded)
                    {
                        plot = result.Plot;
                        movie.Title ??= result.Title;
                        movie.Year ??= result.Year;

                        if (candidate.IdentitySource == "File name" && candidate.IsIdentified)
                            candidate.IdentitySource = "File name and OMDb";
                    }
                    else
                    {
                        candidate.PlotProblem = result.Error;
                    }
                }
            }

            candidate.Match = HolidayKeywordMatcher.Match(holiday.Keywords, movie.Title, plot);

            if (candidate.Match != null)
                suggested++;

            _state.FindProgress = new HolidayFindProgress(
                holiday.Name,
                search.Candidates.Count,
                movies.Count,
                suggested,
                lookups);
        }

        if (titleOnlyWithoutKey > 0)
        {
            search.Notes.Add(
                $"{titleOnlyWithoutKey:N0} movie(s) Plex doesn't know were checked by title only: the OMDb API key is not set.");
        }

        if (lookupsSkipped > 0)
        {
            search.Notes.Add(
                $"{lookupsSkipped:N0} movie(s) were checked by title only: one search makes at most {MaximumPlotLookups:N0} OMDb lookups.");
        }

        _store.SetLastSearchFolder(folder);
        _state.Search = search;
        return search;
    }

    public HolidayTagState GetTagState(HolidaySearch search, HolidayCandidate candidate) =>
        _store.GetTagState(search.HolidayName, candidate.Movie.ImdbId);

    /// <summary>
    /// Records the owner's answer for a movie in the current search. Any
    /// dry-run approval is cleared because the plan has changed.
    /// </summary>
    public void Decide(Guid movieId, HolidayTagState state)
    {
        var search = _state.Search
                     ?? throw new InvalidOperationException("Find a group's movies first.");
        var candidate = search.Candidates.FirstOrDefault(item => item.Movie.Id == movieId)
                        ?? throw new InvalidOperationException("That movie is not in the current search.");

        if (!candidate.IsIdentified)
        {
            throw new InvalidOperationException(
                "This movie is not identified yet. Identify it in the main workflow first.");
        }

        _store.SetTag(
            search.HolidayName,
            candidate.Movie.ImdbId!,
            state,
            candidate.Movie.Title,
            candidate.Movie.Year);
        _state.Approval = null;
    }

    /// <summary>
    /// Plans every confirmed movie into the holiday folder and either
    /// simulates the moves (dry run, nothing on disk changes) or performs
    /// them. A move runs only when the plan is exactly the one an unexpired
    /// dry run approved.
    /// </summary>
    public HolidayRunReport Run(bool dryRun, CancellationToken cancellationToken = default)
    {
        var search = _state.Search
                     ?? throw new InvalidOperationException("Find a group's movies first.");

        if (search.IsSpent)
        {
            throw new InvalidOperationException(
                "Files have moved since this search. Search again before another run.");
        }

        var holiday = _store.GetHoliday(search.HolidayName)
                      ?? throw new InvalidOperationException(
                          $"The group '{search.HolidayName}' no longer exists. Search again.");

        if (!string.Equals(
                NormalizeFolder(holiday.DestinationFolder),
                search.DestinationFolder,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The {holiday.Name} folder changed since the search. Search again.");
        }

        var profile = CreateProfile(holiday.Name, search.DestinationFolder);
        var planned = search.Candidates
            .Where(candidate =>
                candidate.IsIdentified &&
                candidate.AlreadyInHolidayFolder == null &&
                GetTagState(search, candidate) == HolidayTagState.Confirmed)
            .Select(candidate => candidate.Movie)
            .ToList();
        var notPlanned = search.Candidates
            .Select(candidate => candidate.Movie)
            .Except(planned)
            .ToList();

        // Same steps as the main workflow's plan rebuild, without duplicate
        // analysis: only movies the owner confirmed are in this plan.
        _conflicts.ClearConflictState(planned);
        _rename.GeneratePreview(planned, profile, search.SearchFolder);
        _conflicts.ApplyConflictDetection(
            planned,
            profile.DestinationRoot,
            search.SearchFolder,
            LibraryGoal.ReorganizationMigration);

        var approved = planned
            .Where(movie => movie.ApprovedForCommit && !movie.NeedsReview && !movie.HasError)
            .ToList();
        var fingerprint = PlanFingerprintBuilder.Build(
            planned,
            profile,
            LibraryGoal.ReorganizationMigration);
        var now = _time.GetUtcNow().UtcDateTime;

        if (!dryRun)
        {
            var approval = _state.Approval;

            if (approval == null ||
                approval.IsExpired(now) ||
                !string.Equals(approval.HolidayName, search.HolidayName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(approval.SearchFolder, search.SearchFolder, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(approval.DestinationFolder, search.DestinationFolder, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(approval.PlanFingerprint, fingerprint, StringComparison.Ordinal))
            {
                _state.Approval = null;
                var refused = new HolidayRunReport
                {
                    DryRun = false,
                    Refused = true,
                    Planned = planned,
                    ApprovedCount = approved.Count,
                    Message =
                        "No files were moved. The plan does not match a dry run from the last 30 minutes. " +
                        "Run a dry run, check it, then move."
                };
                _state.LastRun = refused;
                return refused;
            }

            if (approved.Count == 0)
            {
                var nothing = new HolidayRunReport
                {
                    DryRun = false,
                    Refused = true,
                    Planned = planned,
                    Message = "No files were moved: no confirmed movie can be moved."
                };
                _state.LastRun = nothing;
                return nothing;
            }
        }

        var outcome = _rename.ExecuteChanges(
            approved,
            dryRun,
            profile.DestinationRoot,
            planned.Except(approved).Concat(notPlanned).ToList(),
            cancellationToken,
            search.SearchFolder);

        HolidayRunReport report;

        if (dryRun)
        {
            _state.Approval = approved.Count == 0
                ? null
                : new HolidayDryRunApproval(
                    search.HolidayName,
                    search.SearchFolder,
                    search.DestinationFolder,
                    fingerprint,
                    now);

            report = new HolidayRunReport
            {
                DryRun = true,
                Planned = planned,
                ApprovedCount = approved.Count,
                JournalLocation = _rename.LastJournalLocation,
                Message = approved.Count == 0
                    ? $"Dry run complete. No confirmed {holiday.Name} movie can be moved{(planned.Count == 0 ? ": confirm some movies first" : "; see why below")}."
                    : $"Dry run complete. {approved.Count:N0} file(s) would move into {search.DestinationFolder}" +
                      (planned.Count > approved.Count
                          ? $"; {planned.Count - approved.Count:N0} can't move (see why below)."
                          : ".") +
                      " Nothing was changed."
            };
        }
        else
        {
            _state.Approval = null;
            search.IsSpent = true;

            report = new HolidayRunReport
            {
                DryRun = false,
                Planned = planned,
                ApprovedCount = approved.Count,
                MovedCount = outcome.MovedCount,
                JournalLocation = _rename.LastJournalLocation,
                Message =
                    $"Moved {outcome.MovedCount:N0} of {approved.Count:N0} file(s) into {search.DestinationFolder}." +
                    (outcome.MovedCount < approved.Count ? " See below for the ones that did not move." : string.Empty) +
                    " Search again before another run."
            };
        }

        _state.LastRun = report;
        return report;
    }

    /// <summary>
    /// A destination profile with no organization levels: the holiday folder
    /// holds normal Plex movie folders. Its ID is fixed per holiday so the
    /// dry-run fingerprint is stable.
    /// </summary>
    public static DestinationProfile CreateProfile(string holidayName, string destinationFolder)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("pim-holiday:" + holidayName.Trim().ToUpperInvariant()))[..16];

        return new DestinationProfile
        {
            Id = new Guid(hash),
            Name = $"{holidayName.Trim()} movies",
            DestinationRoot = destinationFolder,
            Revision = 1,
            OrganizationLevels = new List<DestinationOrganizationLevel>()
        };
    }

    /// <summary>
    /// Fills in the movie's identity. The file name wins when it carries an
    /// IMDb ID (it is how the owner named the file); otherwise Plex's identity
    /// for this exact file is used. If the file name and Plex name different
    /// movies, the file is marked as an error and is never moved from here.
    /// </summary>
    private static void ApplyIdentity(HolidayCandidate candidate, PlexTrackedMovie? tracked)
    {
        var movie = candidate.Movie;

        if (!string.IsNullOrWhiteSpace(movie.ImdbId))
        {
            candidate.IdentitySource = "File name";

            if (tracked != null && !string.IsNullOrWhiteSpace(tracked.ImdbId))
            {
                if (!string.Equals(tracked.ImdbId, movie.ImdbId, StringComparison.OrdinalIgnoreCase))
                {
                    movie.ErrorMessage =
                        $"The file name says {movie.ImdbId} but Plex has this file as {tracked.ImdbId} ({tracked.Title}). Fix it in the main workflow first.";
                    candidate.IdentitySource = "File name and Plex disagree";
                    return;
                }

                candidate.IdentitySource = "File name, matches Plex";
            }

            if (tracked != null)
            {
                movie.Title ??= tracked.Title;
                movie.Year ??= tracked.Year;
            }

            return;
        }

        if (tracked != null && !string.IsNullOrWhiteSpace(tracked.ImdbId))
        {
            movie.ImdbId = tracked.ImdbId;
            movie.Title = tracked.Title;
            movie.Year = tracked.Year;
            candidate.IdentitySource = "Plex";
        }
    }

    private static string? NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return null;

        var trimmed = folder.Trim();

        if (!Path.IsPathFullyQualified(trimmed))
            return null;

        var full = Path.GetFullPath(trimmed);

        // Keep a drive root as "G:\"; "G:" alone means the current folder on G.
        return string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        var normalizedPath = NormalizeFolder(path);
        var normalizedFolder = NormalizeFolder(folder);

        if (normalizedPath == null || normalizedFolder == null)
            return false;

        var prefix = Path.EndsInDirectorySeparator(normalizedFolder)
            ? normalizedFolder
            : normalizedFolder + Path.DirectorySeparatorChar;

        return string.Equals(normalizedPath, normalizedFolder, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
