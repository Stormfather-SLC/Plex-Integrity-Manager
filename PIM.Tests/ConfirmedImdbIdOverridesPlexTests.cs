using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PIM.Core.Models;
using PIM.Infrastructure.Metadata;
using PIM.Infrastructure.Services;
using PIM.Web.Pages;
using Xunit;

namespace PIM.Tests;

/// <summary>
/// Plex has a file matched to the wrong movie. An IMDb ID the owner entered
/// and OMDb resolved outranks that match; nothing weaker does.
/// </summary>
public sealed class ConfirmedImdbIdOverridesPlexTests : IDisposable
{
    private const string WrongId = "tt1203519";
    private const string RightId = "tt0443649";

    private readonly TempWorkspace _workspace = new("PIM-Confirmed-Id-Tests");
    private readonly string _sourceFile;

    public ConfirmedImdbIdOverridesPlexTests()
    {
        var name = $"10 000 BC (2008) {{imdb-{WrongId}}}";
        var folder = Path.Combine(_workspace.SourceRoot, "TV-14", name);
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(_workspace.DestinationRoot);
        _sourceFile = Path.Combine(folder, name + ".mp4");
        File.WriteAllText(_sourceFile, "movie");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task EnteredId_IsUsed_AndOnlyTheLiveCommitRenamesTheFileAndFolder()
    {
        var pipeline = CreatePipeline(WronglyMatchedEntry());
        var movie = await IdentifyAndEnterRightIdAsync(pipeline, LibraryGoal.ReorganizationMigration);

        Assert.True(movie.IsImdbIdConfirmedByOwner);
        Assert.False(movie.NeedsReview, movie.ReviewReason);
        Assert.True(movie.ApprovedForCommit);
        Assert.True(movie.IsPlexTrackedMigration);
        Assert.Contains("Journey to 10,000 BC (2008)", movie.PlexTrackedMigrationReason);
        Assert.Contains(RightId, movie.PlexTrackedMigrationReason);
        Assert.Contains("Journey to 10,000 BC", CreateRow(movie).Summary);
        Assert.EndsWith(
            Path.Combine(
                $"10,000 BC (2008) {{imdb-{RightId}}}",
                $"10,000 BC (2008) {{imdb-{RightId}}}.mp4"),
            movie.TargetPath);

        pipeline.Rename.ExecuteChanges(new List<Movie> { movie }, dryRun: true, _workspace.DestinationRoot);

        Assert.True(File.Exists(_sourceFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_workspace.DestinationRoot));

        pipeline.Plan.Rebuild(
            new List<Movie> { movie }, pipeline.Profile, _workspace.SourceRoot, LibraryGoal.ReorganizationMigration);
        pipeline.Rename.ExecuteChanges(new List<Movie> { movie }, dryRun: false, _workspace.DestinationRoot);

        Assert.True(File.Exists(movie.TargetPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_sourceFile)));

        var journal = string.Concat(
            Directory.GetFiles(JournalDirectory, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Contains($"User entered IMDb ID {RightId}", journal);
    }

    [Theory]
    [InlineData(LibraryGoal.OrganizeNewMovies)]
    [InlineData(LibraryGoal.Consolidation)]
    public async Task OtherWorkflows_StillDoNotMoveAFilePlexTracks(LibraryGoal goal)
    {
        var movie = await IdentifyAndEnterRightIdAsync(CreatePipeline(WronglyMatchedEntry()), goal);

        Assert.True(movie.HasPlexLibraryConflict);
        Assert.False(movie.ApprovedForCommit);
        Assert.Contains(
            "Plex has matched this file to a different movie: Journey to 10,000 BC (2008), tt1203519.",
            movie.PlexLibraryConflictReason);
        Assert.Contains("Reorganize / Migrate", movie.PlexLibraryConflictReason);
    }

    [Fact]
    public void IdFromTheFileName_StaysBlocked_ButTheIdCanBeEnteredInPim()
    {
        var pipeline = CreatePipeline(WronglyMatchedEntry());
        var movie = CreateIdentifiedMovie();

        Rebuild(pipeline, movie);

        Assert.True(movie.HasPlexLibraryConflict);
        Assert.False(movie.ApprovedForCommit);
        Assert.False(movie.IsPlexTrackedMigration);
        var row = CreateRow(movie);
        Assert.True(row.CanEnterImdbId);
        Assert.Equal(MovieResultState.Decide, row.State);
    }

    [Fact]
    public async Task EnteringTheSameId_ConfirmsAMovieAlreadyBlockedByPlex()
    {
        var pipeline = CreatePipeline(WronglyMatchedEntry());
        var movie = CreateIdentifiedMovie();
        Rebuild(pipeline, movie);

        Assert.True(await EnterAsync(pipeline, movie, LibraryGoal.ReorganizationMigration));

        Assert.True(movie.ApprovedForCommit, movie.ReviewReason);
        Assert.True(movie.IsPlexTrackedMigration);
    }

    [Fact]
    public async Task EnteredIdOmdbNamesDifferently_WaitsForTheOwner_ThenCounts()
    {
        var pipeline = CreatePipeline(WronglyMatchedEntry());
        var movie = CreateIdentifiedMovie();
        movie.Title = "Ten Thousand";
        movie.ImdbId = WrongId;
        movie.SetMetadataReview("mismatch", MetadataLookupFailureType.ImdbIdentityConflict);
        var movies = new List<Movie> { movie };

        await EnterAsync(pipeline, movie, LibraryGoal.ReorganizationMigration);

        Assert.False(movie.IsImdbIdConfirmedByOwner);
        Assert.True(movie.HasPlexLibraryConflict);
        Assert.False(movie.ApprovedForCommit);

        Assert.True(await pipeline.Suggestions.AcceptAsync(
            movie, movies, pipeline.Profile, _workspace.SourceRoot, LibraryGoal.ReorganizationMigration));

        Assert.True(movie.IsImdbIdConfirmedByOwner);
        Assert.True(movie.ApprovedForCommit, movie.ReviewReason);
    }

    [Fact]
    public void Confirmation_LapsesWhenTheIdChangesOrIsNotResolved()
    {
        var movie = CreateIdentifiedMovie();
        movie.OwnerEnteredImdbId = RightId;
        Assert.True(movie.IsImdbIdConfirmedByOwner);

        movie.MetadataFetched = false;
        Assert.False(movie.IsImdbIdConfirmedByOwner);

        movie.MetadataFetched = true;
        movie.ImdbId = WrongId;
        Assert.False(movie.IsImdbIdConfirmedByOwner);
    }

    [Fact]
    public async Task RightMovieAlreadyInPlexAsAnotherFile_IsStillThePossibleDuplicateDecision()
    {
        var pipeline = CreatePipeline(
            WronglyMatchedEntry(),
            PlexEntry("10,000 BC", RightId, @"G:\Plex\10,000 BC.mkv"));
        var movie = await IdentifyAndEnterRightIdAsync(pipeline, LibraryGoal.ReorganizationMigration);

        Assert.True(movie.NeedsPlexDuplicateDecision);
        Assert.False(movie.ApprovedForCommit);
        Assert.Equal("G:/Plex/10,000 BC.mkv", movie.ExistingPlexLibraryPath);

        // Never a way around the workflow rule for files Plex tracks.
        pipeline.Plan.Rebuild(
            new List<Movie> { movie }, pipeline.Profile, _workspace.SourceRoot, LibraryGoal.OrganizeNewMovies);
        Assert.False(movie.IsPossiblePlexDuplicate);
        Assert.True(movie.HasPlexLibraryConflict);
        Assert.False(movie.ApprovedForCommit);
    }

    [Fact]
    public async Task ExistingTarget_IsStillNeverOverwritten()
    {
        var name = $"10,000 BC (2008) {{imdb-{RightId}}}";
        var folder = Path.Combine(_workspace.DestinationRoot, name);
        Directory.CreateDirectory(folder);
        var existing = Path.Combine(folder, name + ".mp4");
        File.WriteAllText(existing, "existing");

        var pipeline = CreatePipeline(WronglyMatchedEntry());
        var movie = await IdentifyAndEnterRightIdAsync(pipeline, LibraryGoal.ReorganizationMigration);

        Assert.True(movie.HasDestinationConflict);
        Assert.False(movie.ApprovedForCommit);

        pipeline.Rename.ExecuteChanges(new List<Movie> { movie }, dryRun: false, _workspace.DestinationRoot);

        Assert.True(File.Exists(_sourceFile));
        Assert.Equal("existing", File.ReadAllText(existing));
    }

    [Fact]
    public void PlexThatCannotBeChecked_StillBlocksAConfirmedId()
    {
        var pipeline = CreatePipeline();
        var movie = CreateIdentifiedMovie();
        movie.OwnerEnteredImdbId = RightId;

        Rebuild(pipeline, movie);

        Assert.True(movie.HasPlexLibraryConflict);
        Assert.False(movie.ApprovedForCommit);
    }

    [Fact]
    public void TheConfirmation_ChangesThePlanFingerprint()
    {
        var movie = CreateIdentifiedMovie();
        var profile = new DestinationProfile { DestinationRoot = _workspace.DestinationRoot };
        string Fingerprint() => PlanFingerprintBuilder.Build(
            new[] { movie }, profile, LibraryGoal.ReorganizationMigration);

        var before = Fingerprint();
        movie.OwnerEnteredImdbId = RightId;
        var entered = Fingerprint();
        movie.PlexTrackedAs = "Journey to 10,000 BC (2008)";

        Assert.NotEqual(before, entered);
        Assert.NotEqual(entered, Fingerprint());
    }

    private string JournalDirectory => Path.Combine(_workspace.Root, "Journal");

    private async Task<Movie> IdentifyAndEnterRightIdAsync(Pipeline pipeline, LibraryGoal goal)
    {
        var movie = CreateIdentifiedMovie();
        movie.Title = "10 000 BC";
        movie.ImdbId = WrongId;
        movie.MetadataFetched = false;
        await pipeline.Metadata.EnrichAsync(movie);
        pipeline.Plan.Rebuild(new List<Movie> { movie }, pipeline.Profile, _workspace.SourceRoot, goal);

        Assert.Equal("Journey to 10,000 BC", movie.SuggestedTitle);
        Assert.False(movie.ApprovedForCommit);
        Assert.True(await EnterAsync(pipeline, movie, goal));
        return movie;
    }

    private Task<bool> EnterAsync(Pipeline pipeline, Movie movie, LibraryGoal goal) =>
        pipeline.Suggestions.ApplyImdbIdAsync(
            movie, RightId, new List<Movie> { movie }, pipeline.Profile, _workspace.SourceRoot, goal);

    private void Rebuild(Pipeline pipeline, Movie movie) =>
        pipeline.Plan.Rebuild(
            new List<Movie> { movie },
            pipeline.Profile,
            _workspace.SourceRoot,
            LibraryGoal.ReorganizationMigration);

    private MovieResultRow CreateRow(Movie movie) =>
        MovieResultRow.Create(movie, _workspace.SourceRoot, _workspace.DestinationRoot);

    private Movie CreateIdentifiedMovie() => new()
    {
        Title = "10,000 BC",
        Year = 2008,
        ImdbId = RightId,
        OriginalFilePath = _sourceFile,
        FileName = Path.GetFileName(_sourceFile),
        FileSizeBytes = new FileInfo(_sourceFile).Length,
        MetadataFetched = true
    };

    private object WronglyMatchedEntry() =>
        PlexEntry("Journey to 10,000 BC", WrongId, _sourceFile);

    private static object PlexEntry(string title, string imdbId, string file) => new
    {
        title,
        year = 2008,
        Guid = new[] { new { id = $"imdb://{imdbId}" } },
        Media = new[] { new { videoResolution = "1080", Part = new[] { new { file, size = 5 } } } }
    };

    private Pipeline CreatePipeline(params object[] plexEntries)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Omdb:ApiKey"] = "test-key",
                ["Plex:Enabled"] = "true",
                ["Plex:Token"] = "stub-token",
                ["Plex:BaseUrl"] = "http://localhost:32400",
                ["PIM:ScanPath"] = _workspace.SourceRoot,
                ["PIM:RemoveEmptySourceFolders"] = "true",
                ["PIM:JournalDirectory"] = JournalDirectory
            })
            .Build();
        var omdb = new HttpClient(new StubHandler(request =>
        {
            var right = request.RequestUri!.Query.Contains(RightId, StringComparison.Ordinal);
            return JsonSerializer.Serialize(new
            {
                Title = right ? "10,000 BC" : "Journey to 10,000 BC",
                Year = "2008",
                Rated = "PG-13",
                Genre = "Action",
                imdbID = right ? RightId : WrongId,
                Response = "True"
            });
        }));
        var plex = new HttpClient(new StubHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/all", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new
                {
                    MediaContainer = new { totalSize = plexEntries.Length, Metadata = plexEntries }
                })
                : """{ "MediaContainer": { "Directory": [ { "key": "1", "type": "movie", "title": "Movies" } ] } }"""));

        var destination = new DestinationConflictService(new ScanProgress());
        var rename = new RenameService(
            destination,
            new DestinationPathBuilder(),
            configuration,
            new ScanProgress(),
            new SourceCleanupStatus(),
            new JsonLinesOperationJournal(configuration));
        var plan = new MoviePlanService(
            new DuplicateService(),
            rename,
            new MovieConflictDetectionService(
                destination,
                new PlexLibraryConflictService(
                    plex, configuration, NullLogger<PlexLibraryConflictService>.Instance)));
        var metadata = new OmdbMetadataService(omdb, configuration);

        return new Pipeline(
            metadata,
            plan,
            rename,
            new MetadataSuggestionService(metadata, plan),
            new DestinationProfile { DestinationRoot = _workspace.DestinationRoot });
    }

    private sealed record Pipeline(
        OmdbMetadataService Metadata,
        MoviePlanService Plan,
        RenameService Rename,
        MetadataSuggestionService Suggestions,
        DestinationProfile Profile);

    private sealed class StubHandler(Func<HttpRequestMessage, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            // Plex and OMDb are only ever read.
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body(request), Encoding.UTF8, "application/json")
            });
        }
    }
}
