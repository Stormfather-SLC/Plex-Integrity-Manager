using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PIM.Core.Interfaces;
using PIM.Core.Models;
using PIM.Infrastructure.FileSystem;
using PIM.Infrastructure.Parsing;
using PIM.Infrastructure.Services;
using PIM.Web.Pages;
using Xunit;

namespace PIM.Tests;

/// <summary>
/// The Find form carries the holiday's folder. Regression: the folder used
/// to live only in a separate Save form further down the page, so a folder
/// typed and followed by Find movies was silently dropped.
/// </summary>
public sealed class HolidaysPageTests : IDisposable
{
    private readonly TempWorkspace _workspace = new("PIM-HolidaysPage");
    private readonly JsonHolidayStore _store;
    private readonly HolidayWorkflowState _state = new();
    private readonly SharedTempDataProvider _tempData = new();

    public HolidaysPageTests()
    {
        _store = new JsonHolidayStore(Path.Combine(_workspace.Root, "Settings"));
        Library = Path.Combine(_workspace.Root, "Movies");
        ChristmasFolder = Path.Combine(_workspace.Root, "Movies - Holiday", "Christmas");

        var movie = Path.Combine(Library, "PG", "Elf (2003) {imdb-tt0319343}", "Elf (2003) {imdb-tt0319343}.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(movie)!);
        File.WriteAllBytes(movie, new byte[] { 1, 2, 3 });
    }

    private string Library { get; }

    private string ChristmasFolder { get; }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task Find_WithAHolidayFolder_SavesTheFolderAndSearches()
    {
        var model = CreateModel();

        await model.OnPostFindAsync("Christmas", Library, ChristmasFolder);

        Assert.Equal(ChristmasFolder, _store.GetHoliday("Christmas")!.DestinationFolder);
        Assert.NotNull(_state.Search);
        Assert.Equal(ChristmasFolder, _state.Search!.DestinationFolder);
        Assert.Null(model.TempData["HolidayMessageIsError"]);

        // The folder shows in the Find form next time the page opens.
        var reopened = CreateModel();
        reopened.OnGet();
        Assert.Equal(ChristmasFolder, reopened.SelectedHoliday!.DestinationFolder);
        Assert.Equal(Library, reopened.SearchFolder);
    }

    [Fact]
    public async Task Find_WithoutAHolidayFolder_IsRefused_ButKeepsWhatWasTyped()
    {
        var model = CreateModel();

        await model.OnPostFindAsync("Halloween", Library, "  ");

        Assert.Null(_state.Search);
        Assert.Equal(true, model.TempData["HolidayMessageIsError"]);
        Assert.Contains("Enter the folder to put Halloween movies in", model.TempData["HolidayMessage"]?.ToString());
        model.TempData.Save();

        var reopened = CreateModel();
        reopened.OnGet();
        Assert.Equal("Halloween", reopened.SelectedHoliday!.Name);
        Assert.Equal(Library, reopened.SearchFolder);
    }

    [Fact]
    public async Task Find_WithAFolderThatIsNotAFullPath_SavesNothing()
    {
        var model = CreateModel();

        await model.OnPostFindAsync("Christmas", Library, @"Movies - Holiday\Christmas");

        Assert.Equal(string.Empty, _store.GetHoliday("Christmas")!.DestinationFolder);
        Assert.Null(_state.Search);
        Assert.Equal(true, model.TempData["HolidayMessageIsError"]);
    }

    [Fact]
    public async Task Find_WithTheSavedFolder_LeavesSettingsAlone()
    {
        _store.SaveHoliday(new HolidayDefinition { Name = "Christmas", DestinationFolder = ChristmasFolder, Keywords = { "Christmas" } });
        var model = CreateModel();

        await model.OnPostFindAsync("Christmas", Library, ChristmasFolder);

        var christmas = _store.GetHoliday("Christmas")!;
        Assert.Equal(ChristmasFolder, christmas.DestinationFolder);
        Assert.Equal(new[] { "Christmas" }, christmas.Keywords);
        Assert.NotNull(_state.Search);
    }

    [Fact]
    public void SaveWords_KeepsTheFolderSetInTheFindForm()
    {
        _store.SaveHoliday(new HolidayDefinition { Name = "Christmas", DestinationFolder = ChristmasFolder, Keywords = { "Christmas" } });
        var model = CreateModel();

        model.OnPostSaveHoliday("Christmas", "Christmas, Santa, Grinch");

        var christmas = _store.GetHoliday("Christmas")!;
        Assert.Equal(ChristmasFolder, christmas.DestinationFolder);
        Assert.Equal(new[] { "Christmas", "Santa", "Grinch" }, christmas.Keywords);
    }

    [Fact]
    public void Steps_BeforeAnySearch_FindIsCurrent_AndTheRestWait()
    {
        var model = CreateModel();
        model.OnGet();

        Assert.Equal(
            new[] { StepState.Current, StepState.Waiting, StepState.Waiting, StepState.Waiting },
            model.Steps.Select(step => step.State));
    }

    [Fact]
    public async Task Steps_FollowTheFlow_FindReviewDryRunMove()
    {
        await CreateModel().OnPostFindAsync("Christmas", Library, ChristmasFolder);

        var found = Reopen();
        Assert.Equal(StepState.Done, found.StepFor(HolidaysModel.FindStep).State);
        Assert.Equal(StepState.Current, found.StepFor(HolidaysModel.ReviewStep).State);
        Assert.Equal(StepState.Waiting, found.StepFor(HolidaysModel.DryRunStep).State);

        CreateModel().OnPostDecide(MovieId("Elf"), "confirm");

        var confirmed = Reopen();
        Assert.Equal(1, confirmed.ConfirmedCount);
        Assert.Equal(StepState.Done, confirmed.StepFor(HolidaysModel.ReviewStep).State);
        Assert.Equal(StepState.Current, confirmed.StepFor(HolidaysModel.DryRunStep).State);
        Assert.Equal(StepState.Waiting, confirmed.StepFor(HolidaysModel.MoveStep).State);

        CreateModel().OnPostDryRun();

        var dryRun = Reopen();
        Assert.True(dryRun.CanMove);
        Assert.Equal(StepState.Done, dryRun.StepFor(HolidaysModel.DryRunStep).State);
        Assert.Equal(StepState.Current, dryRun.StepFor(HolidaysModel.MoveStep).State);
        Assert.False(dryRun.DryRunOutdated);
    }

    [Fact]
    public async Task AnAnswerAfterTheDryRun_MarksTheDryRunOutOfDate_AndMoveWaits()
    {
        var other = Path.Combine(Library, "PG", "Home Alone (1990) {imdb-tt0099785}", "Home Alone (1990) {imdb-tt0099785}.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllBytes(other, new byte[] { 1, 2, 3 });

        await CreateModel().OnPostFindAsync("Christmas", Library, ChristmasFolder);
        CreateModel().OnPostDecide(MovieId("Elf"), "confirm");
        CreateModel().OnPostDryRun();

        CreateModel().OnPostDecide(MovieId("Home Alone"), "confirm");

        var model = Reopen();
        Assert.True(model.DryRunOutdated);
        Assert.False(model.CanMove);
        Assert.Equal(StepState.Current, model.StepFor(HolidaysModel.DryRunStep).State);
        Assert.Contains("answers changed", model.StepFor(HolidaysModel.DryRunStep).Detail);
        Assert.Equal(StepState.Waiting, model.StepFor(HolidaysModel.MoveStep).State);
    }

    [Fact]
    public async Task Find_ShowsItsResultInTheReviewStep_AndARefusalInTheFindStep()
    {
        var model = CreateModel();
        var found = Assert.IsType<RedirectToPageResult>(await model.OnPostFindAsync("Christmas", Library, ChristmasFolder));

        Assert.Equal("step-review", found.Fragment);
        Assert.Equal(HolidaysModel.ReviewStep, model.TempData[HolidaysModel.MessageStepKey]);

        var refusedModel = CreateModel();
        var refused = Assert.IsType<RedirectToPageResult>(await refusedModel.OnPostFindAsync("Halloween", Library, "  "));

        Assert.Equal("step-find", refused.Fragment);
        Assert.Equal(HolidaysModel.FindStep, refusedModel.TempData[HolidaysModel.MessageStepKey]);
    }

    [Fact]
    public async Task AnAnswer_KeepsThePlaceOnThePage()
    {
        await CreateModel().OnPostFindAsync("Christmas", Library, ChristmasFolder);

        var result = Assert.IsType<RedirectToPageResult>(CreateModel().OnPostDecide(MovieId("Elf"), "confirm"));

        Assert.Null(result.Fragment);
    }

    [Fact]
    public void Progress_WhenNoSearchIsRunning_ReportsNothing()
    {
        var result = CreateModel().OnGetProgress();

        var finding = result.Value!.GetType().GetProperty("finding")!.GetValue(result.Value);
        Assert.Equal(false, finding);
    }

    private HolidaysModel Reopen()
    {
        var model = CreateModel();
        model.OnGet();
        return model;
    }

    private Guid MovieId(string title) =>
        _state.Search!.Candidates.Single(candidate => candidate.Movie.Title == title).Movie.Id;

    private HolidaysModel CreateModel()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PIM:JournalDirectory"] = Path.Combine(_workspace.Root, "Journal")
            })
            .Build();
        var progress = new ScanProgress();
        var destinationConflicts = new DestinationConflictService(progress);
        var service = new HolidayMoviesService(
            _store,
            new FileScanner(new FileNameParser()),
            new NoPlex(),
            new NoPlots(),
            new RenameService(
                destinationConflicts,
                new DestinationPathBuilder(),
                configuration,
                progress,
                new SourceCleanupStatus(),
                new JsonLinesOperationJournal(configuration)),
            new MovieConflictDetectionService(destinationConflicts, new NoPlexConflicts()),
            _state);

        var model = new HolidaysModel(_store, service, progress, NullLogger<HolidaysModel>.Instance);
        var httpContext = new DefaultHttpContext();
        model.PageContext = new PageContext { HttpContext = httpContext };
        model.TempData = new TempDataDictionary(httpContext, _tempData);
        return model;
    }

    private sealed class SharedTempDataProvider : ITempDataProvider
    {
        private Dictionary<string, object> _values = new();

        public IDictionary<string, object> LoadTempData(HttpContext context) =>
            new Dictionary<string, object>(_values);

        public void SaveTempData(HttpContext context, IDictionary<string, object> values) =>
            _values = new Dictionary<string, object>(values);
    }

    private sealed class NoPlex : IPlexLibraryIndex
    {
        public string? GetUnavailableReason() => "The Plex library check is turned off.";

        public PlexTrackedMovie? FindTrackedFile(string filePath) => null;
    }

    private sealed class NoPlots : IMoviePlotService
    {
        public bool IsConfigured => false;

        public Task<MoviePlotResult> GetPlotAsync(string imdbId, CancellationToken cancellationToken = default) =>
            Task.FromResult(MoviePlotResult.Failed("Not configured."));
    }

    private sealed class NoPlexConflicts : IPlexLibraryConflictService
    {
        public PlexLibraryConflictResult Check(Movie movie) => PlexLibraryConflictResult.NoConflict();
    }
}
