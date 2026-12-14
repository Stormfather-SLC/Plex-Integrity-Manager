using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PIM.Core.Interfaces;
using PIM.Core.Models;
using PIM.Infrastructure.FileSystem;
using PIM.Infrastructure.Metadata;
using PIM.Infrastructure.Parsing;
using PIM.Infrastructure.Services;
using Xunit;

namespace PIM.Tests;

public sealed class HolidayKeywordMatcherTests
{
    private static readonly List<string> Christmas = HolidayDefinition.CreateDefaults()[0].Keywords;

    [Theory]
    [InlineData("A Christmas Story", null, "Christmas", "title")]
    [InlineData("Elf", "Raised by elves at the North Pole, Buddy travels to New York.", "North Pole", "plot")]
    [InlineData("Jingle All the Way", "A father races to buy a toy on christmas eve.", "Christmas", "plot")]
    [InlineData("The Holiday", "Two women swap homes over the xmas break.", "Xmas", "plot")]
    public void Match_FindsWholeWordsInTitleOrPlot(string title, string? plot, string keyword, string field)
    {
        var match = HolidayKeywordMatcher.Match(Christmas, title, plot);

        Assert.NotNull(match);
        Assert.Equal(keyword, match!.Keyword);
        Assert.Equal(field, match.Field);
    }

    [Theory]
    [InlineData("Heat", "A group of professional bank robbers start to feel the heat.")]
    [InlineData("Selfless", "They keep to themselves.")]
    [InlineData("Santana", "A documentary about the guitarist.")]
    public void Match_IgnoresPartialWordsAndUnrelatedMovies(string title, string plot)
    {
        Assert.Null(HolidayKeywordMatcher.Match(Christmas, title, plot));
    }

    [Fact]
    public void Match_PhraseMatchesWithSpacesOrHyphens()
    {
        var halloween = HolidayDefinition.CreateDefaults()[1].Keywords;

        var match = HolidayKeywordMatcher.Match(halloween, "Hocus Pocus", "Kids go trick or treating in Salem.");

        Assert.NotNull(match);
        Assert.Equal("trick-or-treating", match!.Keyword);
    }
}

public sealed class JsonHolidayStoreTests : IDisposable
{
    private readonly TempWorkspace _workspace = new("PIM-HolidayStore");

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void FirstUse_StartsWithChristmasAndHalloweenWithoutFolders()
    {
        var store = new JsonHolidayStore(_workspace.StateDirectory);

        var holidays = store.GetHolidays();

        Assert.Equal(new[] { "Christmas", "Halloween" }, holidays.Select(holiday => holiday.Name));
        Assert.All(holidays, holiday => Assert.Equal(string.Empty, holiday.DestinationFolder));
    }

    [Fact]
    public void SaveHoliday_RefusesAFolderThatIsNotAFullPath()
    {
        var store = new JsonHolidayStore(_workspace.StateDirectory);

        Assert.Throws<ArgumentException>(() => store.SaveHoliday(new HolidayDefinition
        {
            Name = "Christmas",
            DestinationFolder = @"Movies - Holiday\Christmas"
        }));
    }

    [Fact]
    public void Tags_AreRememberedByImdbIdAcrossRestarts_AndCanBeUndone()
    {
        var store = new JsonHolidayStore(_workspace.StateDirectory);
        store.SetTag("Christmas", "TT0319343", HolidayTagState.Confirmed, "Elf", 2003);
        store.SetTag("Christmas", "tt0113277", HolidayTagState.Rejected, "Heat", 1995);

        var reopened = new JsonHolidayStore(_workspace.StateDirectory);

        Assert.Equal(HolidayTagState.Confirmed, reopened.GetTagState("christmas", "tt0319343"));
        Assert.Equal(HolidayTagState.Rejected, reopened.GetTagState("Christmas", "tt0113277"));
        Assert.Equal(HolidayTagState.Undecided, reopened.GetTagState("Halloween", "tt0319343"));

        reopened.SetTag("Christmas", "tt0319343", HolidayTagState.Undecided, null, null);

        Assert.Equal(
            HolidayTagState.Undecided,
            new JsonHolidayStore(_workspace.StateDirectory).GetTagState("Christmas", "tt0319343"));
    }

    [Fact]
    public void UnreadableTagsFile_IsAnError_NotAnEmptyList()
    {
        Directory.CreateDirectory(_workspace.StateDirectory);
        File.WriteAllText(
            Path.Combine(_workspace.StateDirectory, JsonHolidayStore.TagsFileName),
            "{ not json");
        var store = new JsonHolidayStore(_workspace.StateDirectory);

        Assert.Throws<InvalidDataException>(() => store.GetTagState("Christmas", "tt0319343"));
    }
}

public sealed class HolidayPlotSourceTests
{
    [Fact]
    public void PlexIndex_FindTrackedFile_ReturnsPlexIdentityAndSummary()
    {
        const string path = @"G:\[PLEX]\Movies\PG\Elf (2003)\Elf (2003).mkv";
        var service = CreatePlexService(request =>
            request.RequestUri!.AbsolutePath.Equals("/library/sections", StringComparison.OrdinalIgnoreCase)
                ? Json("""{"MediaContainer":{"Directory":[{"key":"1","type":"movie","title":"Movies"}]}}""")
                : Json("""
                       {"MediaContainer":{"totalSize":1,"Metadata":[{
                         "title":"Elf","year":2003,"summary":"Raised by elves at the North Pole.",
                         "Guid":[{"id":"imdb://tt0319343"}],
                         "Media":[{"Part":[{"file":"G:\\[PLEX]\\Movies\\PG\\Elf (2003)\\Elf (2003).mkv"}]}]}]}}
                       """));

        var tracked = service.FindTrackedFile(path);

        Assert.Null(service.GetUnavailableReason());
        Assert.NotNull(tracked);
        Assert.Equal("tt0319343", tracked!.ImdbId);
        Assert.Equal("Raised by elves at the North Pole.", tracked.Summary);
        Assert.Null(service.FindTrackedFile(@"G:\[PLEX]\Movies\PG\Other.mkv"));
    }

    [Fact]
    public void PlexIndex_WhenPlexCannotBeRead_ReportsWhyAndFindsNothing()
    {
        var service = CreatePlexService(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Assert.NotNull(service.GetUnavailableReason());
        Assert.Null(service.FindTrackedFile(@"G:\Movies\Elf.mkv"));
    }

    [Fact]
    public async Task OmdbPlot_ReturnsTitleYearAndPlot()
    {
        string? requested = null;
        var service = CreatePlotService(request =>
        {
            requested = request.RequestUri!.ToString();
            return Json("""{"Title":"Elf","Year":"2003","Plot":"Buddy travels from the North Pole.","Response":"True"}""");
        });

        var result = await service.GetPlotAsync("tt0319343");

        Assert.True(result.Succeeded);
        Assert.Equal("Elf", result.Title);
        Assert.Equal(2003, result.Year);
        Assert.Equal("Buddy travels from the North Pole.", result.Plot);
        Assert.Contains("i=tt0319343", requested);
    }

    [Fact]
    public async Task OmdbPlot_Failure_NeverIncludesTheApiKey()
    {
        var service = CreatePlotService(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await service.GetPlotAsync("tt0319343");

        Assert.False(result.Succeeded);
        Assert.DoesNotContain("stub-key", result.Error);
    }

    [Fact]
    public async Task OmdbPlot_WithoutKey_DoesNotCallOmdb()
    {
        var called = false;
        var service = new OmdbPlotService(
            new HttpClient(new StubHandler(_ =>
            {
                called = true;
                return Json("{}");
            })),
            new ConfigurationBuilder().Build());

        var result = await service.GetPlotAsync("tt0319343");

        Assert.False(result.Succeeded);
        Assert.False(called);
    }

    private static PlexLibraryConflictService CreatePlexService(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new(
            new HttpClient(new StubHandler(handler)),
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Plex:Enabled"] = "true",
                    ["Plex:Token"] = "stub-token",
                    ["Plex:BaseUrl"] = "http://localhost:32400"
                })
                .Build(),
            NullLogger<PlexLibraryConflictService>.Instance);

    private static OmdbPlotService CreatePlotService(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new(
            new HttpClient(new StubHandler(handler)),
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Omdb:ApiKey"] = "stub-key" })
                .Build());

    internal static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    internal sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}

/// <summary>
/// Holiday runs against isolated temporary folders, with Plex and OMDb
/// stubbed. Safety-critical: a dry run changes nothing on disk, and a move
/// needs a matching dry run and moves only movies the owner confirmed.
/// </summary>
public sealed class HolidayMoviesServiceTests : IDisposable
{
    private const string ElfId = "tt0319343";
    private const string HeatId = "tt0113277";
    private const string JingleId = "tt0116705";

    private readonly TempWorkspace _workspace = new("PIM-HolidayMovies");
    private readonly JsonHolidayStore _store;
    private readonly StubPlexIndex _plexIndex = new();
    private readonly StubPlots _plots = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly HolidayWorkflowState _state = new();
    private readonly HolidayMoviesService _service;

    public HolidayMoviesServiceTests()
    {
        Library = Path.Combine(_workspace.Root, "Movies");
        ChristmasFolder = Path.Combine(_workspace.Root, "Movies - Holiday", "Christmas");
        HalloweenFolder = Path.Combine(_workspace.Root, "Movies - Holiday", "Halloween");

        ElfPath = CreateMovieFile(@"PG\Elf (2003) {imdb-tt0319343}\Elf (2003) {imdb-tt0319343}.mkv");
        HeatPath = CreateMovieFile(@"R\Heat (1995) {imdb-tt0113277}\Heat (1995) {imdb-tt0113277}.mkv");
        JinglePath = CreateMovieFile(@"PG\Jingle All the Way (1996) {imdb-tt0116705}\Jingle All the Way (1996) {imdb-tt0116705}.mkv");
        UnknownPath = CreateMovieFile(@"Unsorted\christmas home video.mkv");

        // Elf and Heat are tracked by Plex (plot from Plex); Jingle is not,
        // so its plot comes from the OMDb stub.
        _plexIndex.Tracked[ElfPath] = new PlexTrackedMovie("Elf", 2003, ElfId, "Buddy, raised by elves at the North Pole, heads to New York.", "Movies");
        _plexIndex.Tracked[HeatPath] = new PlexTrackedMovie("Heat", 1995, HeatId, "A group of professional bank robbers.", "Movies");
        _plots.Plots[JingleId] = "A father races to find a toy on Christmas Eve.";

        _store = new JsonHolidayStore(Path.Combine(_workspace.Root, "Settings"), _time);
        _store.SaveHoliday(new HolidayDefinition
        {
            Name = "Christmas",
            DestinationFolder = ChristmasFolder,
            Keywords = HolidayDefinition.CreateDefaults()[0].Keywords
        });
        _store.SaveHoliday(new HolidayDefinition
        {
            Name = "Halloween",
            DestinationFolder = HalloweenFolder,
            Keywords = HolidayDefinition.CreateDefaults()[1].Keywords
        });

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PIM:JournalDirectory"] = Path.Combine(_workspace.Root, "Journal")
            })
            .Build();
        var progress = new ScanProgress();
        var destinationConflicts = new DestinationConflictService(progress);
        var plexConflicts = new TracksFilePlexConflicts(_plexIndex);

        _service = new HolidayMoviesService(
            _store,
            new FileScanner(new FileNameParser()),
            _plexIndex,
            _plots,
            new RenameService(
                destinationConflicts,
                new DestinationPathBuilder(),
                configuration,
                progress,
                new SourceCleanupStatus(),
                new JsonLinesOperationJournal(configuration)),
            new MovieConflictDetectionService(destinationConflicts, plexConflicts),
            _state,
            _time);
    }

    private string Library { get; }

    private string ChristmasFolder { get; }

    private string HalloweenFolder { get; }

    private string ElfPath { get; }

    private string HeatPath { get; }

    private string JinglePath { get; }

    private string UnknownPath { get; }

    private string ElfTarget => Path.Combine(
        ChristmasFolder,
        "Elf (2003) {imdb-tt0319343}",
        "Elf (2003) {imdb-tt0319343}.mkv");

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task Find_SuggestsMoviesWhoseTitleOrPlotMentionsTheHoliday_AndChangesNothing()
    {
        var before = SnapshotDisk();

        var search = await _service.FindAsync("Christmas", Library);

        Assert.Equal(before, SnapshotDisk());
        Assert.Equal(4, search.Candidates.Count);
        Assert.Equal("North Pole", Candidate(search, ElfPath).Match?.Keyword);
        Assert.Equal("Christmas", Candidate(search, JinglePath).Match?.Keyword);
        Assert.Null(Candidate(search, HeatPath).Match);

        var unknown = Candidate(search, UnknownPath);
        Assert.False(unknown.IsIdentified);
        Assert.NotNull(unknown.Match);

        // Only Jingle needed OMDb: Plex already had Elf's and Heat's plots.
        Assert.Equal(new[] { JingleId }, _plots.Requested);
    }

    [Fact]
    public async Task Find_ReportsProgressWhileRunning_AndClearsItWhenDone()
    {
        HolidayFindProgress? during = null;
        _plots.OnLookup = () => during = _state.FindProgress;

        await _service.FindAsync("Christmas", Library);

        Assert.NotNull(during);
        Assert.Equal("Christmas", during!.GroupName);
        Assert.Equal(4, during.Total);
        Assert.InRange(during.Checked, 0, 3);
        Assert.Null(_state.FindProgress);
    }

    [Fact]
    public async Task Find_ThatStopsPartWay_ClearsItsProgress()
    {
        using var cancellation = new CancellationTokenSource();
        _plots.OnLookup = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _service.FindAsync("Christmas", Library, cancellation.Token));

        Assert.Null(_state.FindProgress);
    }

    [Fact]
    public async Task Find_DoesNotLookUpPlotsForMoviesAlreadyAnswered()
    {
        _store.SetTag("Christmas", JingleId, HolidayTagState.Rejected, "Jingle All the Way", 1996);

        await _service.FindAsync("Christmas", Library);

        Assert.Empty(_plots.Requested);
    }

    [Fact]
    public async Task Find_SearchFolderInsideTheHolidayFolder_IsRefused()
    {
        Directory.CreateDirectory(ChristmasFolder);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.FindAsync("Christmas", ChristmasFolder));
    }

    [Fact]
    public async Task DryRun_PerformsNoFileOperation()
    {
        await _service.FindAsync("Christmas", Library);
        Confirm(ElfPath);
        var before = SnapshotDisk();

        var report = _service.Run(dryRun: true);

        Assert.False(report.Refused);
        Assert.Equal(1, report.ApprovedCount);
        Assert.Equal(ElfTarget, Assert.Single(report.Planned).TargetPath);
        Assert.True(File.Exists(ElfPath));
        Assert.False(Directory.Exists(ChristmasFolder));
        Assert.Equal(before, SnapshotDisk());
        Assert.NotNull(_state.Approval);
    }

    [Fact]
    public async Task RenamedGroup_KeepsItsConfirmedMovies_ForTheNextSearchAndDryRun()
    {
        await _service.FindAsync("Christmas", Library);
        Confirm(ElfPath);

        _store.RenameHoliday("Christmas", "Christmas Movies");
        await _service.FindAsync("Christmas Movies", Library);
        var before = SnapshotDisk();

        var report = _service.Run(dryRun: true);

        Assert.Equal(ElfTarget, Assert.Single(report.Planned).TargetPath);
        Assert.Equal(before, SnapshotDisk());
    }

    [Fact]
    public async Task Move_WithoutADryRun_IsRefusedAndMovesNothing()
    {
        await _service.FindAsync("Christmas", Library);
        Confirm(ElfPath);
        var before = SnapshotDisk();

        var report = _service.Run(dryRun: false);

        Assert.True(report.Refused);
        Assert.Equal(before, SnapshotDisk());
    }

    [Fact]
    public async Task Move_AfterDryRun_MovesOnlyConfirmedMovies_AndTidiesTheEmptiedFolder()
    {
        await _service.FindAsync("Christmas", Library);
        Confirm(ElfPath);
        _service.Run(dryRun: true);

        var report = _service.Run(dryRun: false);

        Assert.False(report.Refused);
        Assert.Equal(1, report.MovedCount);
        Assert.True(File.Exists(ElfTarget));
        Assert.False(File.Exists(ElfPath));

        // Suggested but not confirmed, and unrelated movies, stay put.
        Assert.True(File.Exists(JinglePath));
        Assert.True(File.Exists(HeatPath));
        Assert.True(File.Exists(UnknownPath));

        // Elf's own emptied folder is removed; the PG organizing folder stays.
        Assert.False(Directory.Exists(Path.GetDirectoryName(ElfPath)));
        Assert.True(Directory.Exists(Path.Combine(Library, "PG")));

        // The search is used up: another run needs a new search.
        Assert.Throws<InvalidOperationException>(() => _service.Run(dryRun: true));
    }

    [Fact]
    public async Task Move_AfterAnAnswerChangedSinceTheDryRun_IsRefused()
    {
        var search = await _service.FindAsync("Christmas", Library);
        Confirm(ElfPath);
        _service.Run(dryRun: true);

        _service.Decide(Candidate(search, JinglePath).Movie.Id, HolidayTagState.Confirmed);
        var before = SnapshotDisk();

        Assert.True(_service.Run(dryRun: false).Refused);
        Assert.Equal(before, SnapshotDisk());
    }

    [Fact]
    public async Task Move_WhenTheConfirmedListChangedOutsideThePage_FingerprintMismatchIsRefused()
    {
        await _service.FindAsync("Christmas", Library);
        Confirm(ElfPath);
        _service.Run(dryRun: true);

        // Changed straight in the store, so the approval was not cleared.
        _store.SetTag("Christmas", JingleId, HolidayTagState.Confirmed, null, null);
        var before = SnapshotDisk();

        Assert.True(_service.Run(dryRun: false).Refused);
        Assert.Equal(before, SnapshotDisk());
    }

    [Fact]
    public async Task Move_AfterTheDryRunExpired_IsRefused()
    {
        await _service.FindAsync("Christmas", Library);
        Confirm(ElfPath);
        _service.Run(dryRun: true);

        _time.Advance(DryRunApproval.MaxAge);

        Assert.True(_service.Run(dryRun: false).Refused);
        Assert.True(File.Exists(ElfPath));
    }

    [Fact]
    public async Task MovieInAnotherHolidaysFolder_IsNeverPlanned()
    {
        var nightmare = Path.Combine(
            ChristmasFolder,
            "The Nightmare Before Christmas (1993) {imdb-tt0107688}",
            "The Nightmare Before Christmas (1993) {imdb-tt0107688}.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(nightmare)!);
        File.WriteAllBytes(nightmare, new byte[] { 1, 2, 3 });
        _store.SetTag("Halloween", "tt0107688", HolidayTagState.Confirmed, null, null);

        var search = await _service.FindAsync("Halloween", _workspace.Root);
        var report = _service.Run(dryRun: true);

        Assert.Equal("Christmas", Candidate(search, nightmare).AlreadyInHolidayFolder);
        Assert.Empty(report.Planned);
        Assert.Null(_state.Approval);
    }

    [Fact]
    public async Task FileNameAndPlexDisagree_TheMovieIsAnErrorAndCannotBeConfirmedOrMoved()
    {
        _plexIndex.Tracked[ElfPath] = new PlexTrackedMovie("Something Else", 2003, "tt9999999", "Christmas", "Movies");
        _store.SetTag("Christmas", ElfId, HolidayTagState.Confirmed, null, null);

        var search = await _service.FindAsync("Christmas", Library);
        var elf = Candidate(search, ElfPath);

        Assert.True(elf.Movie.HasError);
        Assert.Throws<InvalidOperationException>(() => _service.Decide(elf.Movie.Id, HolidayTagState.Confirmed));
        Assert.Empty(_service.Run(dryRun: true).Planned);
    }

    [Fact]
    public async Task IdentityFromPlex_IsUsedWhenTheFileNameHasNoImdbId()
    {
        var plain = CreateMovieFile(@"PG\Home Alone.mkv");
        _plexIndex.Tracked[plain] = new PlexTrackedMovie("Home Alone", 1990, "tt0099785", "A boy defends his home at Christmas.", "Movies");

        var search = await _service.FindAsync("Christmas", Library);
        var homeAlone = Candidate(search, plain);
        Confirm(plain);
        var report = _service.Run(dryRun: true);

        Assert.Equal("Plex", homeAlone.IdentitySource);
        Assert.Equal(
            Path.Combine(ChristmasFolder, "Home Alone (1990) {imdb-tt0099785}", "Home Alone (1990) {imdb-tt0099785}.mkv"),
            Assert.Single(report.Planned).TargetPath);
    }

    private void Confirm(string path)
    {
        var candidate = Candidate(_state.Search!, path);
        _service.Decide(candidate.Movie.Id, HolidayTagState.Confirmed);
    }

    private static HolidayCandidate Candidate(HolidaySearch search, string path) =>
        search.Candidates.Single(candidate =>
            string.Equals(candidate.Movie.OriginalFilePath, path, StringComparison.OrdinalIgnoreCase));

    private string CreateMovieFile(string relativePath)
    {
        var path = Path.Combine(Library, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(relativePath));
        return path;
    }

    /// <summary>Every folder and file under the movie folders, with sizes.</summary>
    private string SnapshotDisk()
    {
        var roots = new[] { Library, Path.Combine(_workspace.Root, "Movies - Holiday") }
            .Where(Directory.Exists);

        return string.Join(
            "\n",
            roots
                .SelectMany(root => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
                .Select(entry => File.Exists(entry) ? $"{entry}|{new FileInfo(entry).Length}" : entry)
                .OrderBy(entry => entry, StringComparer.OrdinalIgnoreCase));
    }

    private sealed class StubPlexIndex : IPlexLibraryIndex
    {
        public Dictionary<string, PlexTrackedMovie> Tracked { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? GetUnavailableReason() => null;

        public PlexTrackedMovie? FindTrackedFile(string filePath) =>
            Tracked.TryGetValue(filePath, out var movie) ? movie : null;
    }

    /// <summary>Reports "Plex tracks this exact file" for tracked files, as the real check does.</summary>
    private sealed class TracksFilePlexConflicts : IPlexLibraryConflictService
    {
        private readonly StubPlexIndex _index;

        public TracksFilePlexConflicts(StubPlexIndex index) => _index = index;

        public PlexLibraryConflictResult Check(Movie movie) =>
            _index.Tracked.ContainsKey(movie.OriginalFilePath)
                ? PlexLibraryConflictResult.Conflict(
                    PlexLibraryConflictType.TracksThisFile,
                    "Plex already tracks this exact file.",
                    movie.OriginalFilePath)
                : PlexLibraryConflictResult.NoConflict();
    }

    private sealed class StubPlots : IMoviePlotService
    {
        public Dictionary<string, string> Plots { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Requested { get; } = new();

        /// <summary>Runs during each lookup, while the search is still going.</summary>
        public Action? OnLookup { get; set; }

        public bool IsConfigured => true;

        public Task<MoviePlotResult> GetPlotAsync(string imdbId, CancellationToken cancellationToken = default)
        {
            Requested.Add(imdbId);
            OnLookup?.Invoke();
            return Task.FromResult(Plots.TryGetValue(imdbId, out var plot)
                ? new MoviePlotResult(true, null, null, plot, null)
                : MoviePlotResult.Failed("Not found."));
        }
    }
}
