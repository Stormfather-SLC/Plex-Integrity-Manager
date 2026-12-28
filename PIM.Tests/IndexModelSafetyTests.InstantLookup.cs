using System.Text.Json;
using PIM.Core.Models;
using PIM.Infrastructure.Services;
using PIM.Web.Pages;
using Xunit;

namespace PIM.Tests;

/// <summary>
/// Look Up says which movie an ID is without changing anything; choosing that
/// movie then settles it in one apply.
/// </summary>
public sealed partial class IndexModelSafetyTests
{
    private const string ArthurId = "tt0344854";
    private const string ArthurTitle = "Arthur and the Invisibles";

    [Fact]
    public async Task LookUpImdbId_ShowsTheMovie_AndChangesNothing()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var setup = await BulkSetup.CreateAsync(workspace);
        setup.Omdb.List(ArthurId, ArthurTitle, 2006);
        var rebuildsBefore = setup.Plan.CallCount;
        var before = JsonSerializer.Serialize(setup.TitleGuess);
        Assert.NotNull(setup.Store.GetDryRunApproval());

        var answer = await LookUpAsync(setup, setup.TitleGuess, $"https://www.imdb.com/title/{ArthurId}/");

        Assert.True(answer.GetProperty("found").GetBoolean());
        Assert.Equal(ArthurId, answer.GetProperty("imdbId").GetString());
        Assert.Equal(ArthurTitle, answer.GetProperty("title").GetString());
        Assert.Equal(2006, answer.GetProperty("year").GetInt32());
        Assert.Contains("Back to the Future (1986)", answer.GetProperty("message").GetString());

        Assert.Equal(before, JsonSerializer.Serialize(setup.TitleGuess));
        Assert.Equal(rebuildsBefore, setup.Plan.CallCount);
        Assert.NotNull(setup.Store.GetDryRunApproval());
    }

    [Fact]
    public async Task LookUpImdbId_SaysWhenThereIsNothingToChoose()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var setup = await BulkSetup.CreateAsync(workspace);
        var requestsBefore = setup.Omdb.RequestCount;

        var invalid = await LookUpAsync(setup, setup.TitleGuess, "not an id");
        var settled = await LookUpAsync(setup, setup.Identified, ArthurId);

        Assert.False(invalid.GetProperty("found").GetBoolean());
        Assert.False(settled.GetProperty("found").GetBoolean());
        Assert.Equal(requestsBefore, setup.Omdb.RequestCount);

        var unknown = await LookUpAsync(setup, setup.TitleGuess, "tt9999999");

        Assert.False(unknown.GetProperty("found").GetBoolean());
        Assert.Equal(
            "OMDb has no movie with IMDb ID tt9999999. Check the ID and try again.",
            unknown.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ApplyDecisions_MovieChosenAfterLookUp_NeedsNoSecondConfirmation()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var setup = await BulkSetup.CreateAsync(workspace);
        setup.Omdb.List(ArthurId, ArthurTitle, 2006);

        await setup.Page().OnPostApplyDecisionsAsync(new List<QueuedDecision> { ChooseArthur(setup) });

        var movie = setup.TitleGuess;
        Assert.False(movie.HasMetadataReviewReason);
        Assert.Equal(ArthurTitle, movie.Title);
        Assert.Equal(2006, movie.Year);
        Assert.Equal(ArthurId, movie.ImdbId);
        Assert.True(movie.IsImdbIdConfirmedByOwner);
        Assert.Null(setup.Store.GetDryRunApproval());
    }

    [Theory]
    [InlineData("A Different Movie", 2006)]
    [InlineData(ArthurTitle, 2007)]
    public async Task ApplyDecisions_WhenOmdbNoLongerSaysWhatWasShown_StaysInReview(string title, int year)
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var setup = await BulkSetup.CreateAsync(workspace);
        setup.Omdb.List(ArthurId, title, year);

        await setup.Page().OnPostApplyDecisionsAsync(new List<QueuedDecision> { ChooseArthur(setup) });

        Assert.True(setup.TitleGuess.HasMetadataReviewReason);
        Assert.False(setup.TitleGuess.ApprovedForCommit);
        Assert.False(setup.TitleGuess.IsImdbIdConfirmedByOwner);
        Assert.Equal("Back to the Future", setup.TitleGuess.Title);
    }

    [Fact]
    public async Task ApplyDecisions_IdThatWasNotLookedUp_StillAsksWhenOmdbDisagrees()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var setup = await BulkSetup.CreateAsync(workspace);
        setup.Omdb.List(ArthurId, ArthurTitle, 2006);

        await setup.Page().OnPostApplyDecisionsAsync(new List<QueuedDecision>
        {
            Change(setup.TitleGuess, QueuedDecision.ImdbId, ArthurId)
        });

        Assert.True(setup.TitleGuess.HasMetadataReviewReason);
        Assert.False(setup.TitleGuess.IsImdbIdConfirmedByOwner);
    }

    private static QueuedDecision ChooseArthur(BulkSetup setup) => new()
    {
        MovieId = setup.TitleGuess.Id,
        Kind = QueuedDecision.ImdbId,
        Value = ArthurId,
        ConfirmedTitle = ArthurTitle,
        ConfirmedYear = 2006
    };

    private static async Task<JsonElement> LookUpAsync(BulkSetup setup, Movie movie, string imdbId)
    {
        var page = CreateModel(
            setup.Store,
            setup.Configuration,
            setup.Profile,
            metadata: setup.Metadata,
            plan: setup.Plan,
            suggestion: new MetadataSuggestionService(setup.Metadata, setup.Plan),
            progress: setup.Progress);
        var result = await page.OnPostLookUpImdbIdAsync(movie.Id, imdbId);

        return JsonSerializer.SerializeToElement(result.Value);
    }
}
