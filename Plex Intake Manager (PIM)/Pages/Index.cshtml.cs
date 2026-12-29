using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using PIM.Core.Interfaces;
using PIM.Core.Models;
using PIM.Web.Models;
using PIM.Web.Services;

namespace PIM.Web.Pages
{
    /// <summary>
    /// Main PIM workflow: scan, identify, preview, dry run, and commit.
    /// </summary>
    public class IndexModel : PageModel
    {
        private const int DefaultMetadataDelayMs = 250;

        private readonly IFileScanner _scanner;
        private readonly IFileNameParser _parser;
        private readonly IMetadataService _metadata;
        private readonly IRenameService _rename;
        private readonly IConfiguration _config;
        private readonly IWorkflowStateStore _workflowState;
        private readonly ScanProgress _progress;
        private readonly PreviewTreeService _treeService;
        private readonly IDryRunPreviewService _dryRunPreviewService;
        private readonly IDestinationProfileStore _profileStore;
        private readonly IMoviePlanService _moviePlan;
        private readonly ILogger<IndexModel> _logger;
        private readonly IMetadataSuggestionService _metadataSuggestion;
        private readonly IDuplicateService _duplicates;

        [BindProperty(SupportsGet = true)]
        public bool ShowOnlyRecommended { get; set; }

        [BindProperty]
        public string ScanPath { get; set; } = string.Empty;

        [BindProperty]
        public string OutputPath { get; set; } = string.Empty;

        [BindProperty]
        public bool DryRun { get; set; } = true;

        [BindProperty]
        public LibraryGoal LibraryGoal { get; set; } =
            LibraryGoal.OrganizeNewMovies;

        public List<Movie> Movies { get; set; } = new();

        /// <summary>
        /// Dry Run Preview lines: moves first, then reviews, errors, and skips.
        /// Display only.
        /// </summary>
        public IReadOnlyList<DryRunPreviewRow> PreviewRows =>
            (DryRunPreview?.Items ?? new List<DryRunPreviewItem>())
                .Select(item => DryRunPreviewRow.Create(
                    item,
                    ScanPath,
                    ActiveDestinationProfile.DestinationRoot))
                .OrderBy(row => row.Category switch
                {
                    "move" => 0,
                    "review" => 1,
                    "error" => 2,
                    _ => 3
                })
                .ToList();

        /// <summary>
        /// Identify Again is offered only when a movie has a lookup to retry:
        /// it was never looked up (for example after Cancel) or its lookup got
        /// no answer from OMDb. Otherwise Scan &amp; Identify is the one action.
        /// A movie waiting on the owner's choice is decided in its row.
        /// </summary>
        public bool CanIdentifyAgain =>
            Movies.Any(movie =>
                MovieResultRow.IsNotLookedUp(movie) ||
                MovieResultRow.IsRetryableLookupFailure(movie));

        /// <summary>
        /// Movie Results rows, things needing the owner first. Display only.
        /// </summary>
        public IReadOnlyList<MovieResultRow> ResultRows =>
            Movies
                .Select(movie => MovieResultRow.Create(
                    movie,
                    ScanPath,
                    ActiveDestinationProfile.DestinationRoot))
                .OrderBy(row => row.SortOrder)
                .ToList();

        /// <summary>
        /// Says that the results come from a saved scan, and when it was made.
        /// Null when there is no scan.
        /// </summary>
        public string? SavedScanText { get; private set; }

        public static string DescribeSavedScan(DateTime? scannedUtc) =>
            scannedUtc.HasValue
                ? $"Showing your saved scan from {DateTime.SpecifyKind(scannedUtc.Value, DateTimeKind.Utc).ToLocalTime():MMM d, yyyy, h:mm tt}."
                : "Showing your saved scan.";

        public FileNode? PreviewTree { get; set; }

        public DryRunPreviewResult? DryRunPreview { get; set; }

        public DestinationProfile ActiveDestinationProfile { get; set; } = new();

        /// <summary>
        /// Required integrations that are not configured. Items that depend on
        /// them fail closed, so the page explains why nothing is approved.
        /// </summary>
        public IReadOnlyList<string> MissingSetupItems => GetMissingSetupItems(_config);

        public static IReadOnlyList<string> GetMissingSetupItems(IConfiguration config)
        {
            var missing = new List<string>();

            if (string.IsNullOrWhiteSpace(config["Omdb:ApiKey"]))
                missing.Add("OMDb API key (Omdb:ApiKey) — needed to identify movies.");

            // Plex:BaseUrl is optional (defaults to http://localhost:32400).
            // The token is only required while the Plex check is on; when the
            // owner explicitly turns it off, PlexCheckDisabled warns instead.
            if (PlexSettings.IsLibraryCheckEnabled(config[PlexSettings.EnabledKey]) &&
                string.IsNullOrWhiteSpace(config["Plex:Token"]))
            {
                missing.Add("Plex token (Plex:Token) — needed to check your existing library.");
            }

            return missing;
        }

        /// <summary>
        /// True only when Plex:Enabled is explicitly false. Moves are then
        /// approved without checking whether the movie is already in Plex, so
        /// the page must say so.
        /// </summary>
        public bool PlexCheckDisabled =>
            !PlexSettings.IsLibraryCheckEnabled(_config[PlexSettings.EnabledKey]);

        public IndexModel(
            IFileScanner scanner,
            IFileNameParser parser,
            IMetadataService metadata,
            IRenameService rename,
            IConfiguration config,
            IWorkflowStateStore workflowState,
            ScanProgress progress,
            PreviewTreeService treeService,
            IDryRunPreviewService dryRunPreviewService,
            IDestinationProfileStore profileStore,
            IMoviePlanService moviePlan,
            IMetadataSuggestionService metadataSuggestion,
            IDuplicateService duplicates,
            ILogger<IndexModel> logger)
        {
            _scanner = scanner;
            _parser = parser;
            _metadata = metadata;
            _rename = rename;
            _config = config;
            _workflowState = workflowState;
            _progress = progress;
            _treeService = treeService;
            _dryRunPreviewService = dryRunPreviewService;
            _profileStore = profileStore;
            _moviePlan = moviePlan;
            _metadataSuggestion = metadataSuggestion;
            _duplicates = duplicates;
            _logger = logger;
        }

        public Task OnGetAsync(bool showOnlyRecommended = false)
        {
            ShowOnlyRecommended = showOnlyRecommended;

            LoadConfiguredPaths();
            LoadCachedMovies(showOnlyRecommended);
            LoadCachedDryRunPreview();

            TryGetCachedMovies(out var allMovies);
            LiveCommit = LiveCommitState.Evaluate(
                allMovies,
                _workflowState.GetDryRunApproval(),
                ActiveDestinationProfile,
                LibraryGoal,
                DateTime.UtcNow);

            return Task.CompletedTask;
        }

        /// <summary>
        /// Whether the live-commit button is enabled, with the reason shown
        /// beneath the buttons.
        /// </summary>
        public LiveCommitState LiveCommit { get; private set; } =
            new(false, "Run a dry run first.", 0, null, null);

        public JsonResult OnGetProgress()
        {
            return new JsonResult(new
            {
                total = _progress.Total,
                processed = _progress.Processed,
                currentFile = _progress.CurrentFile,
                isRunning = _progress.IsRunning,
                scanSucceeded = _progress.LastScanSucceeded,
                scanMessage = _progress.Message,
                canCancel = _progress.CanCancel,
                cancelRequested = _progress.CancelRequested,
                step = _progress.Step,
                busy = _progress.IsBusy,
                busyWith = _progress.BusyWith
            });
        }

        // PIM does one thing at a time. Every handler that reads and rewrites
        // the scanned movie list, the plan, or the settings claims this gate
        // first; a second action is refused, changing nothing, until the first
        // ends. The page also disables its controls, but that alone cannot
        // stop a second browser tab or a page reloaded part-way through.
        private const string ScanAction = "Scan Movies";
        private const string IdentifyAction = "Identify Movies";
        private const string DryRunAction = "a dry run";
        private const string LiveCommitAction = "a live commit";
        private const string DecisionAction = "a review decision";
        private const string SettingsAction = "a settings change";
        private const string PlanRefreshAction = "a plan update";

        /// <summary>
        /// The action in progress when this page was requested, or null. The
        /// page uses it to start out locked when it is opened mid-action.
        /// </summary>
        public string? BusyWith => _progress.BusyWith;

        private string BusyMessage() =>
            $"PIM is busy with {_progress.BusyWith ?? "another action"}. " +
            "Nothing was changed. Wait for it to finish, then try again.";

        private IActionResult RefuseBecauseBusy(string refusedAction)
        {
            _logger.LogWarning(
                "Refused {RefusedAction} because PIM is busy with {BusyWith}.",
                refusedAction,
                _progress.BusyWith ?? "another action");

            TempData["Message"] = BusyMessage();

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        private IActionResult RunExclusive(
            string action,
            Func<IActionResult> work)
        {
            if (!_progress.TryBeginAction(action))
                return RefuseBecauseBusy(action);

            try
            {
                return work();
            }
            finally
            {
                _progress.EndAction();
            }
        }

        private async Task<IActionResult> RunExclusiveAsync(
            string action,
            Func<Task<IActionResult>> work)
        {
            if (!_progress.TryBeginAction(action))
                return RefuseBecauseBusy(action);

            try
            {
                return await work();
            }
            finally
            {
                _progress.EndAction();
            }
        }

        public IActionResult OnPostRescan()
        {
            if (!_progress.TryBeginAction(ScanAction))
            {
                _logger.LogWarning(
                    "Refused {RefusedAction} because PIM is busy with {BusyWith}.",
                    ScanAction,
                    _progress.BusyWith ?? "another action");

                return new JsonResult(new
                {
                    started = false,
                    message = BusyMessage()
                });
            }

            // The scan runs in the background and releases the gate itself.
            var handedToBackgroundScan = false;

            try
            {
                var result = StartScan();
                handedToBackgroundScan = result.Started;

                return new JsonResult(new
                {
                    started = result.Started,
                    message = result.Message
                });
            }
            finally
            {
                if (!handedToBackgroundScan)
                    _progress.EndAction();
            }
        }

        private static string SourceFolderMissingMessage(string rootPath) =>
            $"The source folder \"{rootPath}\" can't be found or reached. " +
            "Check that its drive or network share is connected. " +
            "Nothing was changed; the previous scan is kept.";

        private static string SourceFolderUnreadableMessage(string rootPath) =>
            $"The source folder \"{rootPath}\" couldn't be read completely. " +
            "Nothing was changed; the previous scan is kept.";

        private (bool Started, string? Message) StartScan()
        {
            var rootPath = _config["PIM:ScanPath"] ?? string.Empty;

            if (string.IsNullOrWhiteSpace(rootPath))
                return (false, "A source folder must be configured before scanning.");

            // Fail closed: a missing folder (renamed, or a disconnected drive or
            // network share) would otherwise scan as 0 movies and replace the
            // saved scan, throwing away every identification and review choice.
            if (!Directory.Exists(rootPath))
            {
                _progress.LastScanSucceeded = false;
                _logger.LogWarning(
                    "Refused the movie scan because the configured source folder can't be found or reached.");

                return (false, SourceFolderMissingMessage(rootPath));
            }

            InvalidateDryRunApproval();

            var destinationRoot = _profileStore
                .GetActiveProfile()
                .DestinationRoot;

            ResetProgress();
            _progress.IsRunning = true;
            _progress.LastScanSucceeded = false;
            _progress.Message = string.Empty;

            _logger.LogInformation(
                "Movie scan started for the configured source with destination exclusion enabled.");

            _ = Task.Run(() =>
            {
                try
                {
                    var files = _scanner.GetFiles(
                        rootPath,
                        destinationRoot);
                    _progress.Total = files.Count;

                    var movies = new List<Movie>();

                    foreach (var file in files)
                    {
                        var fileInfo = new FileInfo(file);

                        var movie = new Movie
                        {
                            OriginalFilePath = file,
                            FileName = fileInfo.Name,
                            DirectoryPath = fileInfo.DirectoryName,
                            FileSizeBytes = fileInfo.Length,
                            Status = "Discovered"
                        };

                        _parser.Parse(movie);
                        movies.Add(movie);

                        _progress.CurrentFile = fileInfo.Name;
                        _progress.Processed++;
                    }

                    _workflowState.SaveMovies(movies, rootPath, isNewScan: true);
                    _progress.LastScanSucceeded = true;
                    _logger.LogInformation(
                        "Movie scan completed with {MovieCount} discovered movie file(s).",
                        movies.Count);
                }
                catch (DirectoryNotFoundException ex)
                {
                    _progress.Message = SourceFolderMissingMessage(rootPath);
                    _logger.LogError(
                        ex,
                        "Movie scan failed because the configured source folder can't be found or reached.");
                }
                catch (Exception ex) when (
                    ex is IOException or UnauthorizedAccessException)
                {
                    _progress.Message = SourceFolderUnreadableMessage(rootPath);
                    _logger.LogError(
                        ex,
                        "Movie scan failed because the configured source folder couldn't be read.");
                }
                catch (Exception ex)
                {
                    _progress.Message =
                        "Movie scan failed. Review the application log for details.";
                    _logger.LogError(ex, "Movie scan failed.");
                }
                finally
                {
                    ResetProgress(isRunning: false);
                    _progress.EndAction();
                }
            });

            return (true, null);
        }

        public Task<IActionResult> OnPostEnrichAsync() =>
            RunExclusiveAsync(IdentifyAction, IdentifyMoviesAsync);

        private async Task<IActionResult> IdentifyMoviesAsync()
        {
            if (!TryGetCachedMovies(out var movies))
                return RedirectToPage();

            var profile = _profileStore.GetActiveProfile();
            var sourceRoot = _config["PIM:ScanPath"] ?? string.Empty;
            var libraryGoal = GetConfiguredLibraryGoal();

            _logger.LogInformation(
                "Movie identification started for {MovieCount} movie(s) using workflow {Workflow}.",
                movies.Count,
                LibraryGoalSettings.GetDisplayName(libraryGoal));

            if (string.IsNullOrWhiteSpace(profile.DestinationRoot))
            {
                TempData["Message"] =
                    $"Destination profile '{profile.Name}' needs a destination root folder.";
                return RedirectToPage();
            }

            ResetProgress();
            _progress.IsRunning = true;
            var cancellation = _progress.BeginCancellableOperation();
            var lookup = new LookupOutcome(0, 0, false);

            try
            {
                // Reuse completed metadata: only movies that are not settled yet
                // are looked up.
                var moviesToEnrich = GetMoviesToIdentify(movies);
                var stepCount = moviesToEnrich.Count > 0 ? 2 : 1;

                if (moviesToEnrich.Count > 0)
                {
                    BeginStep(1, stepCount, $"Looking up {CountOf(moviesToEnrich.Count, "movie")}");
                    lookup = await EnrichMoviesAsync(moviesToEnrich, cancellation);
                }

                // Cancel applies to the lookups only. Completed lookups are always
                // planned and saved below so stopping never loses finished work.
                _progress.EndCancellableOperation();

                if (lookup.Cancelled)
                {
                    _logger.LogInformation(
                        "Movie identification stopped by the user after {Completed} of {Total} lookup(s).",
                        lookup.Completed,
                        lookup.Total);
                }

                BeginStep(
                    stepCount,
                    stepCount,
                    "Checking duplicates, the destination folder and Plex");
                _progress.CurrentFile = "Checking Plex library conflicts...";
                _moviePlan.Rebuild(
                    movies,
                    profile,
                    sourceRoot,
                    libraryGoal);

                _progress.CurrentFile = "Saving identification results...";
                SetCachedMovies(movies);
                InvalidateDryRunApproval();
                _logger.LogInformation(
                    "Movie identification and planning completed with {ReviewCount} review item(s) and {ErrorCount} error(s).",
                    movies.Count(movie => movie.NeedsReview),
                    movies.Count(movie => movie.HasError));
            }
            finally
            {
                // Keep the Identify operation marked running until metadata, duplicate
                // analysis, path generation, Plex validation, and the final cache write
                // have all completed. Otherwise the browser can reload stale scan state
                // while conflict detection is still running.
                _progress.EndCancellableOperation();
                ResetProgress(isRunning: false);
            }

            if (lookup.Cancelled)
            {
                TempData["Message"] =
                    $"Identifying was stopped after {lookup.Completed} of {lookup.Total} lookup(s). " +
                    "Finished lookups were saved; movies not looked up yet show as Not identified. " +
                    "Use Identify Again to continue.";
            }

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        /// <summary>
        /// Asks a running Identify (or the lookup step of a dry run) to stop
        /// after the movie currently being looked up.
        /// </summary>
        public JsonResult OnPostCancel()
        {
            var requested = _progress.RequestCancel();

            if (requested)
                _logger.LogInformation("User asked to stop the running movie lookups.");

            return new JsonResult(new { requested });
        }

        public Task<IActionResult> OnPostAcceptSuggestedMatchAsync(Guid movieId) =>
            RunExclusiveAsync(DecisionAction, () => AcceptSuggestedMatchAsync(movieId));

        private async Task<IActionResult> AcceptSuggestedMatchAsync(Guid movieId)
        {
            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (movie == null || !movie.CanAcceptMetadataSuggestion)
            {
                TempData["Message"] =
                    "No concrete metadata suggestion is available for that movie.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            var selectedTitle = movie.SuggestedTitle!;
            var selectedYear = movie.SuggestedYear!.Value;
            var selectedImdbId = movie.SuggestedImdbId!;

            _logger.LogInformation(
                "User accepted suggested metadata identity {Title} ({Year}), IMDb {ImdbId}, for {FileName}; invalidating prior dry-run approval and rebuilding the plan.",
                selectedTitle,
                selectedYear,
                selectedImdbId,
                movie.FileName ?? "<unknown>");

            var profile = _profileStore.GetActiveProfile();
            var sourceRoot = _config["PIM:ScanPath"] ?? string.Empty;
            var libraryGoal = GetConfiguredLibraryGoal();

            var accepted = await _metadataSuggestion.AcceptAsync(
                movie,
                movies,
                profile,
                sourceRoot,
                libraryGoal);

            if (!accepted)
            {
                TempData["Message"] =
                    "The metadata suggestion was no longer available. No identity was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            SetCachedMovies(movies);

            TempData["Message"] = movie.NeedsReview || movie.HasError
                ? $"Suggested match applied for '{movie.FileName}', but the item remains blocked: {AttentionReason(movie)}."
                : $"Suggested match applied for '{movie.FileName}'. The downstream plan was rebuilt; run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        /// <summary>
        /// Says which movie an IMDb ID belongs to, so the owner can check it
        /// before choosing it. Reads only: the movie, the plan and any dry-run
        /// approval are left alone, so it does not need the one-action gate.
        /// </summary>
        public async Task<JsonResult> OnPostLookUpImdbIdAsync(Guid movieId, string? imdbId)
        {
            static JsonResult NotFound(string message) => new(new { found = false, message });

            if (!ImdbIdInput.TryNormalize(imdbId, out var normalizedImdbId))
                return NotFound("Enter one IMDb ID such as tt0088794, or paste the movie's IMDb page address.");

            if (!TryGetCachedMovies(out var movies))
                return NotFound("The scan is no longer available. Scan the source folder again.");

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (movie == null || !movie.CanEnterImdbId)
                return NotFound("That movie no longer needs an IMDb ID.");

            // A separate movie with only the ID: nothing to compare it with,
            // so OMDb's answer comes back as it is.
            var lookup = new Movie { ImdbId = normalizedImdbId };
            await _metadata.EnrichAsync(lookup);

            if (!lookup.MetadataFetched || string.IsNullOrWhiteSpace(lookup.Title))
            {
                return NotFound(
                    lookup.MetadataLookupFailureType is
                        MetadataLookupFailureType.MovieNotFound or
                        MetadataLookupFailureType.None
                        ? $"OMDb has no movie with IMDb ID {normalizedImdbId}. Check the ID and try again."
                        : $"{AttentionReason(lookup)}.");
            }

            var differs =
                !string.Equals(lookup.Title, movie.Title, StringComparison.OrdinalIgnoreCase) ||
                lookup.Year != movie.Year;

            return new JsonResult(new
            {
                found = true,
                imdbId = normalizedImdbId,
                title = lookup.Title,
                year = lookup.Year,
                message = differs
                    ? $"This file is currently read as {movie.Title ?? "title unknown"} ({movie.Year?.ToString() ?? "year unknown"})."
                    : string.Empty
            });
        }

        public Task<IActionResult> OnPostSetImdbIdAsync(Guid movieId, string? imdbId) =>
            RunExclusiveAsync(DecisionAction, () => SetImdbIdAsync(movieId, imdbId));

        private async Task<IActionResult> SetImdbIdAsync(Guid movieId, string? imdbId)
        {
            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (!ImdbIdInput.TryNormalize(imdbId, out var normalizedImdbId))
            {
                TempData["Message"] =
                    "Enter one IMDb ID such as tt0088794, or paste the movie's IMDb page address. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            if (movie == null || !movie.CanEnterImdbId)
            {
                TempData["Message"] =
                    "That movie no longer needs an IMDb ID. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            _logger.LogInformation(
                "User supplied IMDb ID {ImdbId} for {FileName}; invalidating prior dry-run approval, validating the ID with OMDb, and rebuilding the plan.",
                normalizedImdbId,
                movie.FileName ?? "<unknown>");

            var applied = await _metadataSuggestion.ApplyImdbIdAsync(
                movie,
                normalizedImdbId,
                movies,
                _profileStore.GetActiveProfile(),
                _config["PIM:ScanPath"] ?? string.Empty,
                GetConfiguredLibraryGoal());

            if (!applied)
            {
                TempData["Message"] = "The IMDb ID could not be applied. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            SetCachedMovies(movies);

            TempData["Message"] = movie.NeedsReview || movie.HasError
                ? DescribeUnresolvedImdbId(movie, normalizedImdbId)
                : $"{normalizedImdbId} identified '{movie.FileName}' as {movie.Title} ({movie.Year}). Run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        public Task<IActionResult> OnPostKeepFileIdentityAsync(Guid movieId) =>
            RunExclusiveAsync(DecisionAction, () => KeepFileIdentityAsync(movieId));

        /// <summary>
        /// The owner keeps the title and year from the file name for a movie
        /// whose IMDb ID OMDb lists under different wording. The IMDb ID is
        /// unchanged.
        /// </summary>
        private async Task<IActionResult> KeepFileIdentityAsync(Guid movieId)
        {
            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (movie == null || !movie.CanKeepFileIdentity)
            {
                TempData["Message"] =
                    "That movie is no longer waiting for a choice between its file's name and OMDb's. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            var keptName = $"{movie.FileIdentityTitle} ({movie.FileIdentityYear})";

            _logger.LogInformation(
                "User kept the file's own identity {KeptName} for {FileName}, IMDb {ImdbId}, instead of OMDb's {OmdbTitle} ({OmdbYear}); invalidating prior dry-run approval and rebuilding the plan.",
                keptName,
                movie.FileName ?? "<unknown>",
                movie.ImdbId,
                movie.SuggestedTitle,
                movie.SuggestedYear);

            var kept = await _metadataSuggestion.KeepFileIdentityAsync(
                movie,
                movies,
                _profileStore.GetActiveProfile(),
                _config["PIM:ScanPath"] ?? string.Empty,
                GetConfiguredLibraryGoal());

            if (!kept)
            {
                TempData["Message"] = "The file's name could not be kept. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            SetCachedMovies(movies);

            TempData["Message"] = movie.NeedsReview || movie.HasError
                ? $"'{movie.FileName}' keeps the name from its file, {keptName}, but it still needs attention: {AttentionReason(movie)}."
                : $"'{movie.FileName}' keeps the name from its file, {keptName}, with IMDb ID {movie.ImdbId}. Run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        public Task<IActionResult> OnPostAcceptSelectedMatchesAsync(List<Guid>? movieIds) =>
            RunExclusiveAsync(
                DecisionAction,
                () => ApplyChoiceToSelectedAsync(movieIds, keepFileName: false));

        public Task<IActionResult> OnPostKeepSelectedFileNamesAsync(List<Guid>? movieIds) =>
            RunExclusiveAsync(
                DecisionAction,
                () => ApplyChoiceToSelectedAsync(movieIds, keepFileName: true));

        /// <summary>
        /// Applies Accept match or Keep file's name to every ticked movie that
        /// qualifies. Only close matches that keep the same IMDb ID can be
        /// decided together; anything else that was ticked is left unchanged
        /// for the owner to decide on its own. The plan is rebuilt once.
        /// </summary>
        private async Task<IActionResult> ApplyChoiceToSelectedAsync(
            List<Guid>? movieIds,
            bool keepFileName)
        {
            var choice = keepFileName ? "Keep file's name" : "Accept match";
            var selectedIds = (movieIds ?? new List<Guid>()).ToHashSet();

            if (selectedIds.Count == 0)
            {
                TempData["Message"] = "No movies were ticked. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var eligible = movies
                .Where(movie =>
                    selectedIds.Contains(movie.Id) &&
                    MovieResultRow.IsCloseMatchNameChoice(movie) &&
                    (keepFileName || movie.CanAcceptMetadataSuggestion))
                .ToList();
            var leftUnchanged = selectedIds.Count - eligible.Count;

            if (eligible.Count == 0)
            {
                TempData["Message"] =
                    $"None of the ticked movies can use {choice} together with others. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            InvalidateDryRunApproval();

            _logger.LogInformation(
                "User applied {Choice} to {Count} ticked movie(s) at once ({LeftUnchanged} ticked movie(s) did not qualify); invalidating prior dry-run approval and rebuilding the plan.",
                choice,
                eligible.Count,
                leftUnchanged);

            var profile = _profileStore.GetActiveProfile();
            var sourceRoot = _config["PIM:ScanPath"] ?? string.Empty;
            var libraryGoal = GetConfiguredLibraryGoal();
            var applied = new List<Movie>();

            try
            {
                BeginStep(1, 2, $"Applying {choice} to {CountOf(eligible.Count, "movie")}");
                _progress.Total = eligible.Count;
                _progress.IsRunning = true;

                foreach (var movie in eligible)
                {
                    _progress.CurrentFile = movie.FileName ?? string.Empty;

                    var changed = keepFileName
                        ? await _metadataSuggestion.KeepFileIdentityAsync(
                            movie,
                            movies,
                            profile,
                            sourceRoot,
                            libraryGoal,
                            rebuildPlan: false)
                        : await _metadataSuggestion.AcceptAsync(
                            movie,
                            movies,
                            profile,
                            sourceRoot,
                            libraryGoal,
                            rebuildPlan: false);

                    if (changed)
                        applied.Add(movie);

                    _progress.Processed++;
                }

                BeginStep(2, 2, "Checking duplicates, the destination folder and Plex");
                _moviePlan.Rebuild(
                    movies,
                    profile,
                    sourceRoot,
                    libraryGoal);
                SetCachedMovies(movies);
            }
            finally
            {
                ResetProgress(isRunning: false);
            }

            var needAttention = applied.Count(movie => movie.NeedsReview || movie.HasError);

            TempData["Message"] =
                $"{choice} was applied to {CountOf(applied.Count, "movie")}." +
                (needAttention == 0
                    ? string.Empty
                    : applied.Count == 1
                        ? " It still needs attention; see Movie Results."
                        : $" {needAttention:N0} of them still {(needAttention == 1 ? "needs" : "need")} attention; see Movie Results.") +
                (leftUnchanged > 0
                    ? $" {CountOf(leftUnchanged, "ticked movie")} {(leftUnchanged == 1 ? "was" : "were")} left unchanged, to be decided one at a time."
                    : string.Empty) +
                " Run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        public Task<IActionResult> OnPostApplyDecisionsAsync(List<QueuedDecision>? decisions) =>
            RunExclusiveAsync(DecisionAction, () => ApplyDecisionsAsync(decisions));

        /// <summary>
        /// Applies the changes the owner lined up in Movie Results, in the
        /// order they were made, then rebuilds the plan once. Each is checked
        /// as if it had been made on its own; one that no longer applies is
        /// left out and reported. A movie with more than one waiting change
        /// is left unchanged, since the page should never send that.
        /// </summary>
        private async Task<IActionResult> ApplyDecisionsAsync(List<QueuedDecision>? decisions)
        {
            var queued = (decisions ?? new List<QueuedDecision>())
                .Where(decision => decision != null)
                .ToList();

            if (queued.Count == 0)
            {
                TempData["Message"] = "No changes were waiting. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var moviesWithSeveral = queued
                .GroupBy(decision => decision.MovieId)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet();
            var profile = _profileStore.GetActiveProfile();
            var sourceRoot = _config["PIM:ScanPath"] ?? string.Empty;
            var libraryGoal = GetConfiguredLibraryGoal();
            var applied = new List<(QueuedDecision Decision, Movie Movie)>();
            var leftOut = new List<string>();

            _logger.LogInformation(
                "User applied {Count} waiting change(s); invalidating prior dry-run approval and rebuilding the plan once.",
                queued.Count);

            try
            {
                BeginStep(1, 2, $"Applying {CountOf(queued.Count, "change")}");
                _progress.Total = queued.Count;
                _progress.IsRunning = true;

                foreach (var decision in queued)
                {
                    var movie = movies.SingleOrDefault(candidate => candidate.Id == decision.MovieId);
                    _progress.CurrentFile = movie?.FileName ?? string.Empty;

                    if (movie == null)
                    {
                        leftOut.Add($"{decision.Label} for a movie no longer in the scan");
                    }
                    else if (moviesWithSeveral.Contains(movie.Id))
                    {
                        leftOut.Add($"{decision.Label} for '{movie.FileName}', which had more than one change waiting");
                    }
                    else if (await ApplyQueuedDecisionAsync(decision, movie, movies, profile, sourceRoot, libraryGoal))
                    {
                        _logger.LogInformation(
                            "Applied waiting change {Change} to {FileName}{Value}.",
                            decision.Label,
                            movie.FileName ?? "<unknown>",
                            decision.Kind == QueuedDecision.ImdbId ? $" ({movie.ImdbId})" : string.Empty);
                        applied.Add((decision, movie));
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Left out waiting change {Change} for {FileName}: it no longer applies.",
                            decision.Label,
                            movie.FileName ?? "<unknown>");
                        leftOut.Add($"{decision.Label} for '{movie.FileName}', which no longer applies");
                    }

                    _progress.Processed++;
                }

                if (applied.Count > 0)
                {
                    BeginStep(2, 2, "Checking duplicates, the destination folder and Plex");
                    _moviePlan.Rebuild(
                        movies,
                        profile,
                        sourceRoot,
                        libraryGoal);
                    SetCachedMovies(movies);
                }
            }
            finally
            {
                ResetProgress(isRunning: false);
            }

            TempData["Message"] = DescribeAppliedDecisions(queued.Count, applied, leftOut);

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        /// <summary>
        /// Makes one waiting change without rebuilding the plan. Returns
        /// false, changing nothing, when the change no longer applies.
        /// </summary>
        private async Task<bool> ApplyQueuedDecisionAsync(
            QueuedDecision decision,
            Movie movie,
            List<Movie> movies,
            DestinationProfile profile,
            string sourceRoot,
            LibraryGoal libraryGoal)
        {
            switch (decision.Kind)
            {
                case QueuedDecision.AcceptMatch:
                    return await _metadataSuggestion.AcceptAsync(
                        movie, movies, profile, sourceRoot, libraryGoal, rebuildPlan: false);

                case QueuedDecision.KeepFileName:
                    return await _metadataSuggestion.KeepFileIdentityAsync(
                        movie, movies, profile, sourceRoot, libraryGoal, rebuildPlan: false);

                case QueuedDecision.UndoKeepFileName:
                    return await _metadataSuggestion.UndoKeepFileIdentityAsync(
                        movie, movies, profile, sourceRoot, libraryGoal, rebuildPlan: false);

                case QueuedDecision.ImdbId:
                    if (!ImdbIdInput.TryNormalize(decision.Value, out var imdbId) ||
                        !await _metadataSuggestion.ApplyImdbIdAsync(
                            movie, imdbId, movies, profile, sourceRoot, libraryGoal, rebuildPlan: false))
                    {
                        return false;
                    }

                    // The owner already saw this movie and chose it. If OMDb
                    // now answers differently, it stays in review instead.
                    if (decision.Confirms(movie, imdbId))
                    {
                        await _metadataSuggestion.AcceptAsync(
                            movie, movies, profile, sourceRoot, libraryGoal, rebuildPlan: false);
                    }

                    return true;

                case QueuedDecision.AddPlexDuplicate:
                    return TryApplyPlexDuplicateDecision(movie, addAnyway: true);

                case QueuedDecision.UndoPlexDuplicate:
                    return TryApplyPlexDuplicateDecision(movie, addAnyway: false);

                case QueuedDecision.ConfirmFileName:
                    return TryConfirmFileName(movie);

                case QueuedDecision.KeepDuplicateCopy:
                    return _duplicates.ChoosePreferredCopy(movie, movies);

                default:
                    return false;
            }
        }

        /// <summary>
        /// Why a movie still needs attention, without its final period so it
        /// can end a sentence.
        /// </summary>
        private static string AttentionReason(Movie movie) =>
            (movie.ReviewReason ?? movie.ErrorMessage ?? movie.Status).TrimEnd('.', ' ');

        /// <summary>
        /// Says whether an entered IMDb ID settled which movie this is, so a
        /// remaining block is not mistaken for a problem with the ID.
        /// </summary>
        private static string DescribeUnresolvedImdbId(Movie movie, string? imdbId) =>
            movie.IsImdbIdConfirmedByOwner
                ? $"{imdbId} identified '{movie.FileName}' as {movie.Title} ({movie.Year}), but it can't be moved yet. {AttentionReason(movie)}."
                : $"{imdbId} was looked up for '{movie.FileName}', but it still needs review: {AttentionReason(movie)}.";

        private static string DescribeAppliedDecisions(
            int queuedCount,
            List<(QueuedDecision Decision, Movie Movie)> applied,
            List<string> leftOut)
        {
            if (applied.Count == 0)
            {
                return $"None of the {CountOf(queuedCount, "waiting change")} could be applied, so no movie was changed: " +
                       string.Join("; ", leftOut) + ".";
            }

            var parts = new List<string>
            {
                $"Applied {CountOf(applied.Count, "change")}."
            };

            // A typed IMDb ID is a question as much as a decision: say what it found.
            foreach (var (_, movie) in applied.Where(item => item.Decision.Kind == QueuedDecision.ImdbId))
            {
                parts.Add(movie.NeedsReview || movie.HasError
                    ? DescribeUnresolvedImdbId(movie, movie.ImdbId)
                    : $"{movie.ImdbId} identified '{movie.FileName}' as {movie.Title} ({movie.Year}).");
            }

            var stillBlocked = applied
                .Where(item => item.Decision.Kind != QueuedDecision.ImdbId &&
                               (item.Movie.NeedsReview || item.Movie.HasError))
                .Select(item => $"'{item.Movie.FileName}'")
                .Distinct()
                .ToList();

            if (stillBlocked.Count > 0)
            {
                parts.Add(
                    $"{CountOf(stillBlocked.Count, "movie")} still {(stillBlocked.Count == 1 ? "needs" : "need")} attention: " +
                    string.Join(", ", stillBlocked.Take(5)) +
                    (stillBlocked.Count > 5 ? $" and {stillBlocked.Count - 5:N0} more" : string.Empty) + ".");
            }

            if (leftOut.Count > 0)
            {
                parts.Add($"Left out: {string.Join("; ", leftOut)}.");
            }

            parts.Add("Run a new dry run before live commit.");

            return string.Join(" ", parts);
        }

        public Task<IActionResult> OnPostUndoKeepFileIdentityAsync(Guid movieId) =>
            RunExclusiveAsync(DecisionAction, () => UndoKeepFileIdentityAsync(movieId));

        private async Task<IActionResult> UndoKeepFileIdentityAsync(Guid movieId)
        {
            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (movie == null || !movie.IsFileIdentityKept)
            {
                TempData["Message"] =
                    "That movie has no kept file name to undo. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            _logger.LogInformation(
                "User undid the decision to keep the file's own identity for {FileName}, IMDb {ImdbId}; invalidating prior dry-run approval and rebuilding the plan.",
                movie.FileName ?? "<unknown>",
                movie.ImdbId);

            var undone = await _metadataSuggestion.UndoKeepFileIdentityAsync(
                movie,
                movies,
                _profileStore.GetActiveProfile(),
                _config["PIM:ScanPath"] ?? string.Empty,
                GetConfiguredLibraryGoal());

            if (!undone)
            {
                TempData["Message"] = "The decision could not be undone. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            SetCachedMovies(movies);

            TempData["Message"] = movie.NeedsReview || movie.HasError
                ? $"'{movie.FileName}' no longer keeps the name from its file and needs your decision again: {AttentionReason(movie)}."
                : $"'{movie.FileName}' no longer keeps the name from its file. Run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        public IActionResult OnPostAddPlexDuplicate(Guid movieId)
        {
            return RunExclusive(
                DecisionAction,
                () => ApplyPlexDuplicateDecision(movieId, addAnyway: true));
        }

        public IActionResult OnPostUndoPlexDuplicate(Guid movieId)
        {
            return RunExclusive(
                DecisionAction,
                () => ApplyPlexDuplicateDecision(movieId, addAnyway: false));
        }

        private IActionResult ApplyPlexDuplicateDecision(Guid movieId, bool addAnyway)
        {
            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (movie == null || !CanApplyPlexDuplicateDecision(movie, addAnyway))
            {
                TempData["Message"] = addAnyway
                    ? "That file is no longer waiting for a possible-duplicate decision. Nothing was changed."
                    : "That file has no possible-duplicate decision to undo. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            _logger.LogInformation(
                addAnyway
                    ? "User chose to add {FileName} alongside the existing Plex copy at {PlexPath}; invalidating prior dry-run approval and rebuilding the plan."
                    : "User undid the decision to add {FileName} alongside the existing Plex copy at {PlexPath}; invalidating prior dry-run approval and rebuilding the plan.",
                movie.FileName ?? "<unknown>",
                addAnyway ? movie.ExistingPlexLibraryPath : movie.PlexDuplicateAcceptedPath);

            TryApplyPlexDuplicateDecision(movie, addAnyway);

            _moviePlan.Rebuild(
                movies,
                _profileStore.GetActiveProfile(),
                _config["PIM:ScanPath"] ?? string.Empty,
                GetConfiguredLibraryGoal());
            SetCachedMovies(movies);

            TempData["Message"] = !addAnyway
                ? $"'{movie.FileName}' will be skipped again because Plex already has this movie. Run a new dry run before live commit."
                : movie.NeedsReview || movie.HasError
                    ? $"'{movie.FileName}' will be added alongside the Plex copy, but it remains blocked: {AttentionReason(movie)}."
                    : $"'{movie.FileName}' will be added alongside the existing Plex copy; Plex will then have both. Nothing is deleted. Run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        private static bool CanApplyPlexDuplicateDecision(Movie movie, bool addAnyway) =>
            addAnyway
                ? movie.NeedsPlexDuplicateDecision &&
                  !string.IsNullOrWhiteSpace(movie.ExistingPlexLibraryPath)
                : !string.IsNullOrWhiteSpace(movie.PlexDuplicateAcceptedPath);

        /// <summary>
        /// Adds the file alongside the Plex copy (or undoes that) without
        /// rebuilding the plan. Returns false, changing nothing, when the
        /// movie is not waiting for that decision.
        /// </summary>
        private static bool TryApplyPlexDuplicateDecision(Movie movie, bool addAnyway)
        {
            if (!CanApplyPlexDuplicateDecision(movie, addAnyway))
                return false;

            movie.PlexDuplicateAcceptedPath = addAnyway
                ? movie.ExistingPlexLibraryPath
                : null;
            movie.ApprovedForCommit = false;

            return true;
        }

        /// <summary>
        /// Confirms an unusually long file name without rebuilding the plan.
        /// Returns false, changing nothing, when it needs no confirmation.
        /// </summary>
        private static bool TryConfirmFileName(Movie movie)
        {
            if (!movie.HasSuspiciousFileNameReview)
                return false;

            movie.FileNameConfirmed = true;
            movie.ApprovedForCommit = false;

            return true;
        }

        public IActionResult OnPostConfirmFileName(Guid movieId) =>
            RunExclusive(DecisionAction, () => ConfirmFileName(movieId));

        private IActionResult ConfirmFileName(Guid movieId)
        {
            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (movie == null || !movie.HasSuspiciousFileNameReview)
            {
                TempData["Message"] =
                    "That file no longer needs its name confirmed. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            _logger.LogInformation(
                "User confirmed the unusually long file name of {FileName}; invalidating prior dry-run approval and rebuilding the plan.",
                movie.FileName ?? "<unknown>");

            TryConfirmFileName(movie);

            _moviePlan.Rebuild(
                movies,
                _profileStore.GetActiveProfile(),
                _config["PIM:ScanPath"] ?? string.Empty,
                GetConfiguredLibraryGoal());
            SetCachedMovies(movies);

            TempData["Message"] = movie.NeedsReview || movie.HasError
                ? $"The file name of '{movie.FileName}' was confirmed, but it remains blocked: {AttentionReason(movie)}."
                : $"The file name of '{movie.FileName}' was confirmed. Run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        public IActionResult OnPostKeepDuplicateCopy(Guid movieId) =>
            RunExclusive(DecisionAction, () => KeepDuplicateCopy(movieId));

        private IActionResult KeepDuplicateCopy(Guid movieId)
        {
            InvalidateDryRunApproval();

            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "The scan is no longer available. Scan the source folder again.";
                return RedirectToPage();
            }

            var movie = movies.SingleOrDefault(candidate => candidate.Id == movieId);

            if (movie == null || !_duplicates.ChoosePreferredCopy(movie, movies))
            {
                TempData["Message"] =
                    "That file is no longer part of an unresolved duplicate choice. Nothing was changed.";
                return RedirectToPage(new
                {
                    showOnlyRecommended = ShowOnlyRecommended
                });
            }

            _logger.LogInformation(
                "User chose {FileName} as the preferred copy of {Title} ({Year}), IMDb {ImdbId}; invalidating prior dry-run approval and rebuilding the plan.",
                movie.FileName ?? "<unknown>",
                movie.Title,
                movie.Year,
                movie.ImdbId);

            _moviePlan.Rebuild(
                movies,
                _profileStore.GetActiveProfile(),
                _config["PIM:ScanPath"] ?? string.Empty,
                GetConfiguredLibraryGoal());
            SetCachedMovies(movies);

            TempData["Message"] = movie.NeedsReview || movie.HasError
                ? $"'{movie.FileName}' was chosen as the copy to keep, but it remains blocked: {AttentionReason(movie)}."
                : $"'{movie.FileName}' was chosen as the copy to keep. The other copies will be skipped, not deleted. Run a new dry run before live commit.";

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        public Task<IActionResult> OnPostCommitAsync() =>
            RunExclusiveAsync(
                DryRun ? DryRunAction : LiveCommitAction,
                CommitAsync);

        private async Task<IActionResult> CommitAsync()
        {
            if (!TryGetCachedMovies(out var movies))
            {
                TempData["Message"] = "No movies are available to process.";
                return RedirectToPage();
            }

            var profile = _profileStore.GetActiveProfile();
            var sourceRoot = _config["PIM:ScanPath"] ?? string.Empty;
            var libraryGoal = GetConfiguredLibraryGoal();

            _logger.LogInformation(
                "{Operation} started for workflow {Workflow} and profile {ProfileName} revision {ProfileRevision}.",
                DryRun ? "Dry run" : "Live commit",
                LibraryGoalSettings.GetDisplayName(libraryGoal),
                profile.Name,
                profile.Revision);

            if (string.IsNullOrWhiteSpace(profile.DestinationRoot))
            {
                TempData["Message"] =
                    $"Destination profile '{profile.Name}' needs a destination root folder.";
                return RedirectToPage();
            }

            // A dry run looks up only movies no lookup has been attempted for. If
            // Identify Movies has run, this list is empty and no OMDb calls are
            // made: a lookup that failed or is waiting on the owner is not
            // repeated here, because a dry run reports the plan as it stands.
            // Live commit never refreshes metadata because it must use the exact plan
            // approved by the preceding dry run.
            var moviesToEnrich = DryRun
                ? GetMoviesNeverLookedUp(movies)
                : new List<Movie>();
            var stepCount = moviesToEnrich.Count > 0 ? 3 : 2;
            var step = 0;

            if (DryRun)
            {
                if (moviesToEnrich.Count > 0)
                {
                    LookupOutcome lookup;
                    BeginStep(
                        ++step,
                        stepCount,
                        $"Looking up {CountOf(moviesToEnrich.Count, "movie")} not looked up yet");
                    _progress.IsRunning = true;
                    var lookupCancellation = _progress.BeginCancellableOperation();

                    try
                    {
                        lookup = await EnrichMoviesAsync(moviesToEnrich, lookupCancellation);
                    }
                    finally
                    {
                        _progress.EndCancellableOperation();
                        ResetProgress(isRunning: false);
                    }

                    // A dry run stopped part-way must never authorise a live
                    // commit. Keep the finished lookups, but create no approval.
                    if (lookup.Cancelled)
                    {
                        _moviePlan.Rebuild(movies, profile, sourceRoot, libraryGoal);
                        SetCachedMovies(movies);
                        InvalidateDryRunApproval();

                        _logger.LogInformation(
                            "Dry run stopped by the user during movie lookups after {Completed} of {Total}; no dry-run approval was created.",
                            lookup.Completed,
                            lookup.Total);

                        TempData["Message"] =
                            $"The dry run was stopped after {lookup.Completed} of {lookup.Total} movie lookup(s). " +
                            "No files were changed and no dry-run approval was created. Finished lookups were saved; " +
                            "run the dry run again when you're ready.";

                        return RedirectToPage(new
                        {
                            showOnlyRecommended = ShowOnlyRecommended
                        });
                    }
                }
            }

            // The owner can stop a live commit. Cancel is available from the
            // re-check onward and is honoured only at safe points: before the
            // first move, and between files, never during one. A dry run's
            // simulation moves nothing and is brief, so it has no stop here.
            var cancellation = DryRun
                ? CancellationToken.None
                : _progress.BeginCancellableOperation();
            List<Movie> approvedMovies;
            string currentPlanFingerprint;
            RenameRunOutcome outcome;

            try
            {
                // Rebuild the exact current plan immediately before either a dry run
                // or a live commit. This catches profile edits and destination changes.
                BeginStep(
                    ++step,
                    stepCount,
                    DryRun
                        ? "Checking duplicates, the destination folder and Plex"
                        : "Re-checking duplicates, the destination folder and Plex");
                _moviePlan.Rebuild(
                    movies,
                    profile,
                    sourceRoot,
                    libraryGoal);
                SetCachedMovies(movies);

                approvedMovies = movies
                    .Where(movie =>
                        movie.ApprovedForCommit &&
                        !movie.NeedsReview &&
                        !movie.HasError)
                    .ToList();

                currentPlanFingerprint = PlanFingerprintBuilder.Build(
                    movies,
                    profile,
                    libraryGoal);

                if (!DryRun && !HasMatchingDryRunApproval(
                        profile,
                        currentPlanFingerprint,
                        libraryGoal))
                {
                    TempData["Message"] =
                        "No files were moved. The current destination plan does not have a matching dry-run approval. " +
                        "Run a new dry run, review the results, and then return to live commit.";

                    _logger.LogWarning(
                        "Live commit rejected because the current plan did not match the approved dry run.");

                    return RedirectToPage(new
                    {
                        showOnlyRecommended = ShowOnlyRecommended
                    });
                }

                // Stopped during the re-check: nothing has been moved, and the
                // plan is unchanged, so the dry-run approval stays as it is.
                if (cancellation.IsCancellationRequested)
                {
                    _logger.LogInformation(
                        "Live commit stopped by the user before any file was moved.");

                    TempData["Message"] =
                        "The live commit was stopped before any file was moved. Nothing was changed. " +
                        "The dry-run approval is still valid until it expires.";

                    return RedirectToPage(new
                    {
                        showOnlyRecommended = ShowOnlyRecommended
                    });
                }

                BeginStep(
                    ++step,
                    stepCount,
                    DryRun
                        ? $"Simulating {CountOf(approvedMovies.Count, "approved move")}"
                        : $"Moving {CountOf(approvedMovies.Count, "approved file")}");

                // Only approved movies can be acted on; the rest are passed purely
                // so the operation journal records what was not done and why.
                outcome = _rename.ExecuteChanges(
                    approvedMovies,
                    DryRun,
                    profile.DestinationRoot,
                    movies.Except(approvedMovies).ToList(),
                    cancellation);
            }
            finally
            {
                if (!DryRun)
                    _progress.EndCancellableOperation();
            }

            SetCachedMovies(movies);
            var summary = BuildCommitSummary(movies, approvedMovies);

            if (DryRun)
            {
                DryRunPreview = _dryRunPreviewService.BuildPreview(
                    movies,
                    libraryGoal);
                _workflowState.SaveDryRun(
                    DryRunPreview,
                    new DryRunApproval(
                        profile.Id,
                        profile.Revision,
                        libraryGoal,
                        currentPlanFingerprint,
                        DateTime.UtcNow));

                TempData["Message"] =
                    $"Dry Run Complete using '{profile.Name}': " +
                    $"Workflow: {LibraryGoalSettings.GetDisplayName(libraryGoal)}. " +
                    $"{summary.MoveCount} files would be moved, " +
                    $"{summary.DuplicateSkipCount} duplicates would be skipped, " +
                    $"{summary.ReviewCount} need review, " +
                    $"{summary.ErrorCount} errors found.";
            }
            else if (outcome.StoppedByUser)
            {
                // Some files moved and some did not, so the approved plan no
                // longer describes what is on disk.
                InvalidateDryRunApproval();

                var notMoved = approvedMovies.Count - outcome.MovedCount - outcome.NotReachedCount;

                _logger.LogInformation(
                    "Live commit stopped by the user: {Moved} of {Approved} approved file(s) moved, {NotReached} not reached.",
                    outcome.MovedCount,
                    approvedMovies.Count,
                    outcome.NotReachedCount);

                TempData["Message"] =
                    $"Live commit stopped. {outcome.MovedCount:N0} of {CountOf(approvedMovies.Count, "approved file")} " +
                    $"{(outcome.MovedCount == 1 ? "was" : "were")} moved and " +
                    $"{(outcome.MovedCount == 1 ? "stays" : "stay")} moved. " +
                    $"{outcome.NotReachedCount:N0} {(outcome.NotReachedCount == 1 ? "was" : "were")} not reached and " +
                    $"{(outcome.NotReachedCount == 1 ? "is" : "are")} still where " +
                    $"{(outcome.NotReachedCount == 1 ? "it was" : "they were")}." +
                    (notMoved > 0
                        ? $" {notMoved:N0} could not be moved; see Movie Results."
                        : string.Empty) +
                    " Run Scan & Identify to refresh the list before you continue." +
                    (string.IsNullOrWhiteSpace(_rename.LastJournalLocation)
                        ? string.Empty
                        : $" A record of every file operation was saved to {_rename.LastJournalLocation}.");
            }
            else
            {
                InvalidateDryRunApproval();

                TempData["Message"] =
                    $"Changes Applied using '{profile.Name}': " +
                    $"Workflow: {LibraryGoalSettings.GetDisplayName(libraryGoal)}. " +
                    $"{summary.MoveCount} files processed, " +
                    $"{summary.DuplicateSkipCount} duplicates skipped, " +
                    $"{summary.ReviewCount} need review, " +
                    $"{summary.ErrorCount} errors found." +
                    (string.IsNullOrWhiteSpace(_rename.LastJournalLocation)
                        ? string.Empty
                        : $" A record of every file operation was saved to {_rename.LastJournalLocation}.");
            }

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        public IActionResult OnPostSaveSettings() =>
            RunExclusive(SettingsAction, SaveSettings);

        private IActionResult SaveSettings()
        {
            string? temporaryPath = null;

            try
            {
                var previousScanPath = _config["PIM:ScanPath"] ?? string.Empty;
                var previousLibraryGoal = GetConfiguredLibraryGoal();
                var profile = _profileStore.GetActiveProfile();
                var previousOutputPath = profile.DestinationRoot;
                ScanPath = ScanPath.Trim();
                OutputPath = OutputPath.Trim();

                if (string.IsNullOrWhiteSpace(ScanPath))
                    throw new InvalidOperationException("A source folder is required.");

                if (string.IsNullOrWhiteSpace(OutputPath))
                    throw new InvalidOperationException("A destination folder is required.");

                if (!Enum.IsDefined(LibraryGoal))
                    throw new InvalidOperationException("A valid workflow is required.");

                if (!LibraryGoalSettings.IsAvailable(LibraryGoal))
                {
                    throw new InvalidOperationException(
                        $"{LibraryGoalSettings.GetDisplayName(LibraryGoal)} is future work and is not available yet. Choose another workflow.");
                }

                var delayMs = _config.GetValue<int>(
                    "PIM:MetadataDelayMs",
                    DefaultMetadataDelayMs);

                var updatedSettings = new Dictionary<string, object?>
                {
                    ["PIM"] = new Dictionary<string, object?>
                    {
                        ["ScanPath"] = ScanPath,
                        ["OutputPath"] = OutputPath,
                        ["LibraryGoal"] = LibraryGoal.ToString(),
                        ["MetadataDelayMs"] = delayMs
                    }
                };

                var json = JsonSerializer.Serialize(
                    updatedSettings,
                    new JsonSerializerOptions { WriteIndented = true });

                var settingsDirectory = UserSettingsLocation.GetDirectory(_config);
                Directory.CreateDirectory(settingsDirectory);

                var settingsPath = Path.Combine(
                    settingsDirectory,
                    "library-settings.json");
                temporaryPath = settingsPath + ".tmp";

                System.IO.File.WriteAllText(temporaryPath, json);
                System.IO.File.Move(
                    temporaryPath,
                    settingsPath,
                    overwrite: true);
                temporaryPath = null;

                // Make the new values available immediately. The JSON provider also
                // reloads them for future requests and future application launches.
                _config["PIM:ScanPath"] = ScanPath;
                _config["PIM:OutputPath"] = OutputPath;
                _config["PIM:LibraryGoal"] = LibraryGoal.ToString();

                profile.DestinationRoot = OutputPath;
                _profileStore.Save(profile);

                var settingsChange = WorkflowSettingsChange.Evaluate(
                    previousScanPath,
                    ScanPath,
                    previousOutputPath,
                    OutputPath,
                    previousLibraryGoal,
                    LibraryGoal);

                if (settingsChange.ClearScan)
                {
                    _workflowState.ClearMovies();
                    ResetProgress();
                }
                else if (settingsChange.RebuildExistingPlan &&
                         TryGetCachedMovies(out var cachedMovies))
                {
                    // Keep the scan and completed metadata. Rebuild only the
                    // duplicate/path/conflict policy affected by these settings.
                    _moviePlan.Rebuild(
                        cachedMovies,
                        profile,
                        ScanPath,
                        LibraryGoal);
                    SetCachedMovies(cachedMovies);
                }

                InvalidateDryRunApproval();
                TempData["Message"] = settingsChange.SourceChanged
                    ? "Library settings were saved. The previous scan was cleared because the source folder changed."
                    : "Library settings and the active destination profile were saved.";
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(temporaryPath) &&
                    System.IO.File.Exists(temporaryPath))
                {
                    try
                    {
                        System.IO.File.Delete(temporaryPath);
                    }
                    catch
                    {
                        // Preserve the original settings error.
                    }
                }

                TempData["Message"] = $"Error saving settings: {ex.Message}";
            }

            return RedirectToPage(new
            {
                showOnlyRecommended = ShowOnlyRecommended
            });
        }

        private void LoadConfiguredPaths()
        {
            ActiveDestinationProfile = _profileStore.GetActiveProfile();
            ScanPath = _config["PIM:ScanPath"] ?? string.Empty;
            OutputPath = ActiveDestinationProfile.DestinationRoot;
            LibraryGoal = GetConfiguredLibraryGoal();
        }

        private void LoadCachedMovies(bool showOnlyRecommended)
        {
            if (!TryGetCachedMovies(out var cachedMovies))
            {
                Movies = new List<Movie>();
                PreviewTree = null;
                SavedScanText = null;
                return;
            }

            SavedScanText = DescribeSavedScan(_workflowState.GetScannedUtc());

            var planInputsChanged = cachedMovies.Any(movie =>
                !string.IsNullOrWhiteSpace(movie.TargetPath) &&
                (movie.DestinationProfileId != ActiveDestinationProfile.Id ||
                 movie.DestinationProfileRevision != ActiveDestinationProfile.Revision ||
                 movie.PlannedLibraryGoal != LibraryGoal));

            // Showing the page must not re-plan the list while another action
            // is working on it. That action's own result is shown when it ends;
            // until then a stale plan cannot match a dry-run approval.
            if (planInputsChanged &&
                !string.IsNullOrWhiteSpace(ActiveDestinationProfile.DestinationRoot) &&
                _progress.TryBeginAction(PlanRefreshAction))
            {
                try
                {
                    _moviePlan.Rebuild(
                        cachedMovies,
                        ActiveDestinationProfile,
                        ScanPath,
                        LibraryGoal);

                    SetCachedMovies(cachedMovies);
                    InvalidateDryRunApproval();
                }
                finally
                {
                    _progress.EndAction();
                }
            }

            var sortedMovies = cachedMovies
                .OrderByDescending(movie => movie.HasError)
                .ThenByDescending(movie => movie.NeedsReview)
                .ThenBy(movie => movie.Title)
                .ThenByDescending(movie => movie.KeepRecommended)
                .ThenByDescending(movie => movie.FileSizeBytes)
                .ToList();

            Movies = showOnlyRecommended
                ? sortedMovies
                    .Where(movie =>
                        movie.NeedsReview ||
                        movie.HasError ||
                        !movie.IsDuplicate ||
                        movie.KeepRecommended ||
                        movie.IsAlternateVersion)
                    .ToList()
                : sortedMovies;

            BuildPreviewTree();
        }

        private void LoadCachedDryRunPreview()
        {
            DryRunPreview = _workflowState.GetDryRunPreview();
        }

        private bool TryGetCachedMovies(out List<Movie> movies)
        {
            return _workflowState.TryGetMovies(out movies);
        }

        private void SetCachedMovies(List<Movie> movies)
        {
            _workflowState.SaveMovies(
                movies,
                _config["PIM:ScanPath"] ?? string.Empty);
        }

        /// <summary>
        /// Movies that Identify Movies asks OMDb about: those never looked up,
        /// and those whose earlier lookup failed or is still waiting on the
        /// owner. Pressing the button is the explicit request to try again.
        ///
        /// An identified movie is not asked about again because its MPA rating
        /// or genre is blank, even when the destination profile sorts by one.
        /// OMDb's full record, rating and genre included, is captured whenever
        /// a movie is identified, so a blank value means OMDb has none and
        /// asking again cannot fill it in.
        /// </summary>
        private static List<Movie> GetMoviesToIdentify(IEnumerable<Movie> movies)
        {
            return movies
                .Where(movie =>
                    !movie.MetadataFetched ||
                    movie.HasMetadataReviewReason ||
                    string.IsNullOrWhiteSpace(movie.Title) ||
                    !movie.Year.HasValue ||
                    string.IsNullOrWhiteSpace(movie.ImdbId))
                .ToList();
        }

        /// <summary>
        /// Movies a dry run looks up itself: only those no lookup has been
        /// attempted for (the page's "Not identified" movies). Repeating a
        /// lookup that already failed or produced a suggestion would return
        /// the same result, and a temporary OMDb problem during the repeat
        /// could push a settled movie back into review.
        /// </summary>
        private static List<Movie> GetMoviesNeverLookedUp(IEnumerable<Movie> movies)
        {
            return movies
                .Where(MovieResultRow.IsNotLookedUp)
                .ToList();
        }

        /// <summary>
        /// Names the part of the running action that the progress numbers
        /// belong to. A single-part action shows the description alone.
        /// </summary>
        private void BeginStep(int number, int count, string description)
        {
            _progress.Total = 0;
            _progress.Processed = 0;
            _progress.CurrentFile = string.Empty;
            _progress.Step = count > 1
                ? $"Step {number} of {count}: {description}"
                : description;
        }

        private static string CountOf(int count, string noun) =>
            $"{count:N0} {noun}{(count == 1 ? string.Empty : "s")}";

        /// <summary>Result of a metadata lookup pass.</summary>
        private readonly record struct LookupOutcome(int Completed, int Total, bool Cancelled);

        /// <summary>
        /// Looks up each movie in turn. Cancellation is honoured only between
        /// movies, so a movie is never left half-identified: it was either
        /// looked up completely or not at all.
        /// </summary>
        private async Task<LookupOutcome> EnrichMoviesAsync(
            List<Movie> moviesToEnrich,
            CancellationToken cancellationToken)
        {
            _progress.Total = moviesToEnrich.Count;
            _progress.Processed = 0;
            _progress.CurrentFile = string.Empty;

            var delayMs = _config.GetValue<int>(
                "PIM:MetadataDelayMs",
                DefaultMetadataDelayMs);
            var completed = 0;

            foreach (var movie in moviesToEnrich)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new LookupOutcome(completed, moviesToEnrich.Count, true);

                _progress.CurrentFile = movie.FileName ?? string.Empty;
                await _metadata.EnrichAsync(movie);
                completed++;

                if (delayMs > 0)
                {
                    try
                    {
                        await Task.Delay(delayMs, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // Finish recording this movie's result below, then stop.
                    }
                }

                if (string.IsNullOrWhiteSpace(movie.ImdbId) &&
                    !movie.HasMetadataReviewReason)
                {
                    movie.SetMetadataReview(
                        "IMDb ID could not be determined",
                        MetadataLookupFailureType.MissingRequiredFields,
                        "OMDb did not provide an IMDb ID.");
                    movie.Status = "Metadata Not Found";
                }
                else if (!movie.NeedsReview &&
                         !string.Equals(
                             movie.Status,
                             "IMDb ID Match",
                             StringComparison.Ordinal))
                {
                    movie.Status = "Metadata Enriched";
                }

                _progress.Processed++;
            }

            return new LookupOutcome(
                completed,
                moviesToEnrich.Count,
                cancellationToken.IsCancellationRequested && completed < moviesToEnrich.Count);
        }

        private void ResetProgress(bool isRunning = false)
        {
            _progress.Total = 0;
            _progress.Processed = 0;
            _progress.CurrentFile = string.Empty;
            _progress.IsRunning = isRunning;
        }

        private void BuildPreviewTree()
        {
            PreviewTree = Movies.Any()
                ? _treeService.BuildTree(
                    Movies,
                    ActiveDestinationProfile.DestinationRoot)
                : null;
        }

        private bool HasMatchingDryRunApproval(
            DestinationProfile profile,
            string currentPlanFingerprint,
            LibraryGoal libraryGoal)
        {
            var approval = _workflowState.GetDryRunApproval();

            return approval != null &&
                   approval.Matches(
                       profile,
                       libraryGoal,
                       currentPlanFingerprint);
        }

        private void InvalidateDryRunApproval()
        {
            _workflowState.InvalidateDryRunApproval();
        }

        private LibraryGoal GetConfiguredLibraryGoal()
        {
            return LibraryGoalSettings.Parse(_config["PIM:LibraryGoal"]);
        }

        private static CommitSummary BuildCommitSummary(
            List<Movie> allMovies,
            List<Movie> approvedMovies)
        {
            var moveCount = approvedMovies.Count;

            var duplicateSkipCount = allMovies.Count(movie =>
                !movie.NeedsReview &&
                !movie.HasError &&
                movie.IsDuplicate &&
                !movie.KeepRecommended &&
                !movie.IsAlternateVersion);

            var reviewCount = allMovies.Count(movie => movie.NeedsReview);
            var errorCount = allMovies.Count(movie => movie.HasError);

            return new CommitSummary(
                moveCount,
                duplicateSkipCount,
                reviewCount,
                errorCount);
        }

        private sealed record CommitSummary(
            int MoveCount,
            int DuplicateSkipCount,
            int ReviewCount,
            int ErrorCount);
    }
}
