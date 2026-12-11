using Microsoft.AspNetCore.Http;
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
