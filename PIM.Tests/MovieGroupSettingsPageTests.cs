using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;
using PIM.Core.Models;
using PIM.Infrastructure.Services;
using PIM.Web.Pages;
using Xunit;

namespace PIM.Tests;

/// <summary>
/// Edit groups keeps each group's name, folder and words together. Saving
/// changes settings only.
/// </summary>
public sealed class MovieGroupSettingsPageTests : IDisposable
{
    private readonly TempWorkspace _workspace = new("PIM-GroupSettings");
    private readonly JsonHolidayStore _store;
    private readonly ScanProgress _progress = new();
    private readonly HolidayWorkflowState _workflow = new();

    public MovieGroupSettingsPageTests()
    {
        _store = new JsonHolidayStore(Path.Combine(_workspace.Root, "Settings"));
        BatmanFolder = Path.Combine(_workspace.Root, "Movies - Batman");
    }

    private string BatmanFolder { get; }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void Add_CreatesAGroupWithItsFolderAndWords_AndOpensItsCard()
    {
        var model = CreateModel();

        var result = Assert.IsType<RedirectToPageResult>(
            model.OnPostAdd(" Batman ", BatmanFolder, "Batman, Bruce Wayne; Gotham"));

        var batman = _store.GetHoliday("Batman")!;
        Assert.Equal(BatmanFolder, batman.DestinationFolder);
        Assert.Equal(new[] { "Batman", "Bruce Wayne", "Gotham" }, batman.Keywords);
        Assert.Equal("group-batman", result.Fragment);
        Assert.Null(model.TempData[MovieGroupSettingsModel.MessageIsErrorKey]);
        Assert.False(Directory.Exists(BatmanFolder));
    }

    [Fact]
    public void Save_ChangesTheFolderAndWordsTogether()
    {
        var model = CreateModel();

        model.OnPostSave("Christmas", BatmanFolder, "Christmas, Santa");

        var christmas = _store.GetHoliday("Christmas")!;
        Assert.Equal(BatmanFolder, christmas.DestinationFolder);
        Assert.Equal(new[] { "Christmas", "Santa" }, christmas.Keywords);
        Assert.Equal("Christmas", model.TempData[MovieGroupSettingsModel.MessageForKey]);
    }

    [Fact]
    public void Save_WithAFolderThatIsNotAFullPath_SavesNothing_AndKeepsWhatWasTyped()
    {
        var before = _store.GetHoliday("Christmas")!;
        var model = CreateModel();

        model.OnPostSave("Christmas", @"Movies - Holiday\Christmas", "Christmas, Elf");

        var after = _store.GetHoliday("Christmas")!;
        Assert.Equal(before.DestinationFolder, after.DestinationFolder);
        Assert.Equal(before.Keywords, after.Keywords);
        Assert.Equal(true, model.TempData[MovieGroupSettingsModel.MessageIsErrorKey]);
        Assert.Equal("Christmas", model.TempData[MovieGroupSettingsModel.DraftForKey]);
        Assert.Equal(@"Movies - Holiday\Christmas", model.TempData[MovieGroupSettingsModel.DraftFolderKey]);
        Assert.Equal("Christmas, Elf", model.TempData[MovieGroupSettingsModel.DraftKeywordsKey]);
    }

    [Fact]
    public void Add_WithANameAlreadyInTheList_IsRefused_AndOpensTheAddForm()
    {
        var model = CreateModel();

        var result = Assert.IsType<RedirectToPageResult>(model.OnPostAdd("christmas", BatmanFolder, "Batman"));

        Assert.Equal(true, model.TempData[MovieGroupSettingsModel.MessageIsErrorKey]);
        Assert.Equal(MovieGroupSettingsModel.AddAnchor, result.Fragment);
        Assert.Equal(string.Empty, _store.GetHoliday("Christmas")!.DestinationFolder);
    }

    [Fact]
    public void Remove_TakesTheGroupOffTheList_AndKeepsItsAnswers()
    {
        _store.SetTag("Halloween", "tt0077651", HolidayTagState.Confirmed, "Halloween", 1978);

        CreateModel().OnPostRemove("Halloween");

        Assert.Null(_store.GetHoliday("Halloween"));
        Assert.Equal(HolidayTagState.Confirmed, _store.GetTagState("Halloween", "tt0077651"));
    }

    [Fact]
    public void Save_WhilePimIsBusy_ChangesNothing()
    {
        Assert.True(_progress.TryBeginAction(HolidaysModel.DryRunAction));
        var model = CreateModel();

        model.OnPostSave("Christmas", BatmanFolder, "Batman");

        Assert.Equal(string.Empty, _store.GetHoliday("Christmas")!.DestinationFolder);
        Assert.Equal(true, model.TempData[MovieGroupSettingsModel.MessageIsErrorKey]);
        _progress.EndAction();
    }

    [Fact]
    public void Rename_SaysHowManyAnswersMoved_AndOpensTheRenamedCard()
    {
        _store.SetTag("Halloween", "tt0077651", HolidayTagState.Confirmed, "Halloween", 1978);
        var model = CreateModel();

        var result = Assert.IsType<RedirectToPageResult>(model.OnPostRename("Halloween", "Scary Movies"));

        Assert.Equal("group-scary-movies", result.Fragment);
        Assert.Equal("Scary Movies", model.TempData[MovieGroupSettingsModel.MessageForKey]);
        Assert.Contains("1 saved answer(s) moved", model.TempData[MovieGroupSettingsModel.MessageKey]?.ToString());
        Assert.Equal(HolidayTagState.Confirmed, _store.GetTagState("Scary Movies", "tt0077651"));
    }

    [Fact]
    public void Rename_ThatIsRefused_KeepsTheTypedName_AndOpensTheOldCard()
    {
        var model = CreateModel();

        var result = Assert.IsType<RedirectToPageResult>(model.OnPostRename("Halloween", "christmas"));

        Assert.Equal("group-halloween", result.Fragment);
        Assert.NotNull(_store.GetHoliday("Halloween"));
        Assert.Equal(true, model.TempData[MovieGroupSettingsModel.MessageIsErrorKey]);
        Assert.Equal(true, model.TempData[MovieGroupSettingsModel.DraftIsRenameKey]);
        Assert.Equal("Halloween", model.TempData[MovieGroupSettingsModel.DraftForKey]);
        Assert.Equal("christmas", model.TempData[MovieGroupSettingsModel.DraftNameKey]);
    }

    [Fact]
    public void Rename_ClearsTheMovieGroupsSearchForThatGroup()
    {
        _workflow.Search = new HolidaySearch { HolidayName = "Halloween" };
        _workflow.Approval = new HolidayDryRunApproval("Halloween", "C:\\Movies", "C:\\Halloween", "plan", DateTime.UtcNow);
        _workflow.LastRun = new HolidayRunReport { DryRun = true };
        var model = CreateModel();

        model.OnPostRename("Halloween", "Scary Movies");

        Assert.Null(_workflow.Search);
        Assert.Null(_workflow.Approval);
        Assert.Null(_workflow.LastRun);
        Assert.Contains("search again", model.TempData[MovieGroupSettingsModel.MessageKey]?.ToString());
    }

    [Fact]
    public void Rename_LeavesAnotherGroupsSearchAlone()
    {
        var search = new HolidaySearch { HolidayName = "Christmas" };
        _workflow.Search = search;

        CreateModel().OnPostRename("Halloween", "Scary Movies");

        Assert.Same(search, _workflow.Search);
    }

    [Theory]
    [InlineData("Spider-Man", "group-spider-man")]
    [InlineData("  St. Patrick's Day ", "group-st-patrick-s-day")]
    public void GroupAnchor_IsAPlainPageAnchor(string name, string anchor) =>
        Assert.Equal(anchor, MovieGroupSettingsModel.GroupAnchor(name));

    private MovieGroupSettingsModel CreateModel()
    {
        var model = new MovieGroupSettingsModel(_store, _progress, _workflow, NullLogger<MovieGroupSettingsModel>.Instance);
        var httpContext = new DefaultHttpContext();
        model.PageContext = new PageContext { HttpContext = httpContext };
        model.TempData = new TempDataDictionary(httpContext, new NoTempDataStore());
        return model;
    }

    private sealed class NoTempDataStore : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }
}
