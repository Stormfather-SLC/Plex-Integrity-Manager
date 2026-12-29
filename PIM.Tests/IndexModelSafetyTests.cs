using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PIM.Core.Interfaces;
using PIM.Core.Models;
using PIM.Infrastructure.Services;
using PIM.Web.Pages;
using PIM.Web.Services;
using Xunit;

namespace PIM.Tests;

public sealed partial class IndexModelSafetyTests
{
    [Fact]
    public async Task LiveCommitWithoutMatchingDryRun_IsRejectedBeforeRenameService()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var rename = new RecordingRenameService();
        var model = CreateModel(
            store,
            configuration,
            profile,
            rename: rename);
        model.DryRun = false;

        await model.OnPostCommitAsync();

        Assert.Equal(0, rename.ExecuteCount);
        Assert.Contains(
            "does not have a matching dry-run approval",
            model.TempData["Message"]?.ToString());
    }

    [Fact]
    public async Task ProfileChange_RebuildsTargetWithoutMetadataCall()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var oldProfile = CreateProfile(workspace);
        var currentProfile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, oldProfile, LibraryGoal.OrganizeNewMovies);
        var originalTarget = movie.TargetPath;
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var metadata = new CountingMetadataService();
        var plan = new RecordingPlanService();
        var model = CreateModel(
            store,
            configuration,
            currentProfile,
            metadata: metadata,
            plan: plan);

        await model.OnGetAsync();

        Assert.Equal(1, plan.CallCount);
        Assert.Equal(0, metadata.CallCount);
        Assert.NotEqual(originalTarget, movie.TargetPath);
        Assert.StartsWith(
            currentProfile.DestinationRoot,
            movie.TargetPath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkflowChange_RecalculatesPlanWithoutMetadataCall()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.ReorganizationMigration);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var metadata = new CountingMetadataService();
        var plan = new RecordingPlanService();
        var model = CreateModel(
            store,
            configuration,
            profile,
            metadata: metadata,
            plan: plan);

        await model.OnGetAsync();

        Assert.Equal(1, plan.CallCount);
        Assert.Equal(0, metadata.CallCount);
        Assert.Equal(
            LibraryGoal.ReorganizationMigration,
            movie.PlannedLibraryGoal);
    }

    [Fact]
    public void UserSettingsLocation_DefaultsToLocalAppDataAndHonorsOverride()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Equal(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Plex Integrity Manager"),
            UserSettingsLocation.GetDirectory(empty));

        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [UserSettingsLocation.ConfigurationKey] = workspace.Root + Path.DirectorySeparatorChar + "Settings"
            })
            .Build();
        Assert.Equal(
            Path.Combine(workspace.Root, "Settings"),
            UserSettingsLocation.GetDirectory(configured));
    }

    [Fact]
    public void SaveSettings_WritesOnlyToTheConfiguredFolder_AndDestinationChangeReusesMetadata()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var settingsDirectory = Path.Combine(workspace.Root, "Settings");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        configuration[UserSettingsLocation.ConfigurationKey] = settingsDirectory;
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var metadata = new CountingMetadataService();
        var plan = new RecordingPlanService();
        var model = CreateModel(store, configuration, profile, metadata: metadata, plan: plan);
        var newDestination = Path.Combine(workspace.Root, "New Destination");
        model.ScanPath = workspace.SourceRoot;
        model.OutputPath = newDestination;
        model.LibraryGoal = LibraryGoal.OrganizeNewMovies;

        model.OnPostSaveSettings();

        var settingsFile = Path.Combine(settingsDirectory, "library-settings.json");
        Assert.True(File.Exists(settingsFile));
        Assert.Contains("New Destination", File.ReadAllText(settingsFile));
        Assert.Equal(1, plan.CallCount);
        Assert.Equal(0, metadata.CallCount);
        Assert.True(store.TryGetMovies(out var movies));
        Assert.StartsWith(newDestination, Assert.Single(movies).TargetPath);
    }

    [Fact]
    public void SaveSettings_RefusesTheFutureWorkConsolidationWorkflow()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var settingsDirectory = Path.Combine(workspace.Root, "Settings");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        configuration[UserSettingsLocation.ConfigurationKey] = settingsDirectory;
        var profile = CreateProfile(workspace);
        var originalDestination = profile.DestinationRoot;
        var model = CreateModel(CreateStore(configuration), configuration, profile);
        model.ScanPath = workspace.SourceRoot;
        model.OutputPath = Path.Combine(workspace.Root, "New Destination");
        model.LibraryGoal = LibraryGoal.Consolidation;

        model.OnPostSaveSettings();

        Assert.False(Directory.Exists(settingsDirectory));
        Assert.Equal(originalDestination, profile.DestinationRoot);
        Assert.Equal(LibraryGoal.OrganizeNewMovies.ToString(), configuration["PIM:LibraryGoal"]);
    }

    [Fact]
    public async Task OlderConsolidationSetting_LoadsAsOrganizeNewMovies_AndDropsTheOldApproval()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.Consolidation);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.Consolidation);
        var movies = new List<Movie> { movie };
        store.SaveMovies(movies, workspace.SourceRoot);
        store.SaveDryRun(
            new DryRunPreviewResult { LibraryGoal = LibraryGoal.Consolidation },
            new DryRunApproval(
                profile.Id,
                profile.Revision,
                LibraryGoal.Consolidation,
                PlanFingerprintBuilder.Build(movies, profile, LibraryGoal.Consolidation),
                DateTime.UtcNow));
        Assert.NotNull(store.GetDryRunApproval());
        var plan = new RecordingPlanService();
        var model = CreateModel(store, configuration, profile, plan: plan);

        await model.OnGetAsync();

        Assert.Equal(LibraryGoal.OrganizeNewMovies, model.LibraryGoal);
        Assert.Equal(1, plan.CallCount);
        Assert.Null(store.GetDryRunApproval());
    }

    [Fact]
    public async Task MovieList_ShowsErrorsThenNeedsReviewBeforeReadyMovies()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var ready = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        ready.Title = "Aardvark";
        var review = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        review.Title = "Zebra";
        review.RequireReview("Low confidence metadata match");
        var error = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        error.Title = "Middle";
        error.ErrorMessage = "Source file could not be read.";
        store.SaveMovies(new List<Movie> { ready, review, error }, workspace.SourceRoot);
        var model = CreateModel(store, configuration, profile);

        await model.OnGetAsync();

        Assert.Equal(
            new[] { error.Id, review.Id, ready.Id },
            model.Movies.Select(movie => movie.Id));
    }

    [Fact]
    public async Task RecommendedOnlyFilter_NeverHidesNeedsReviewOrErrorDuplicates()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var skippedDuplicate = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        skippedDuplicate.IsDuplicate = true;
        var reviewDuplicate = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        reviewDuplicate.IsDuplicate = true;
        reviewDuplicate.RequireReview("Duplicate needs a human decision");
        var errorDuplicate = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        errorDuplicate.IsDuplicate = true;
        errorDuplicate.ErrorMessage = "Source file could not be read.";
        store.SaveMovies(
            new List<Movie> { skippedDuplicate, reviewDuplicate, errorDuplicate },
            workspace.SourceRoot);
        var model = CreateModel(store, configuration, profile);

        await model.OnGetAsync(showOnlyRecommended: true);

        Assert.DoesNotContain(model.Movies, movie => movie.Id == skippedDuplicate.Id);
        Assert.Contains(model.Movies, movie => movie.Id == reviewDuplicate.Id);
        Assert.Contains(model.Movies, movie => movie.Id == errorDuplicate.Id);
    }

    [Fact]
    public async Task PreviewTree_IsBuiltForReviewItemsEvenWithoutTargetPaths()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var review = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        review.TargetPath = null;
        review.RequireReview("IMDb ID could not be determined");
        store.SaveMovies(new List<Movie> { review }, workspace.SourceRoot);
        var model = CreateModel(store, configuration, profile);

        await model.OnGetAsync();

        Assert.NotNull(model.PreviewTree);
        Assert.Contains(model.PreviewTree!.Children, node => node.Name == "Needs Review");
    }

    [Fact]
    public async Task Restart_ScanAndDryRunPreviewAreShownWithoutRescanOrMetadataCalls()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        var firstStore = CreateStore(configuration);
        firstStore.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var beforeRestart = CreateModel(firstStore, configuration, profile);
        beforeRestart.DryRun = true;
        await beforeRestart.OnPostCommitAsync();

        var metadata = new CountingMetadataService();
        var afterRestart = CreateModel(
            CreateStore(configuration),
            configuration,
            profile,
            metadata: metadata);
        await afterRestart.OnGetAsync();

        var restored = Assert.Single(afterRestart.Movies);
        Assert.Equal(movie.Id, restored.Id);
        Assert.Equal(movie.TargetPath, restored.TargetPath);
        Assert.NotNull(afterRestart.DryRunPreview);
        Assert.Equal(0, metadata.CallCount);
    }

    [Fact]
    public async Task Restart_LiveCommitAcceptsDryRunApprovedBeforeRestart()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var profile = CreateProfile(workspace);
        var firstStore = CreateStore(configuration);
        firstStore.SaveMovies(
            new List<Movie>
            {
                CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies)
            },
            workspace.SourceRoot);
        var dryRunRename = new RecordingRenameService();
        var beforeRestart = CreateModel(
            firstStore,
            configuration,
            profile,
            rename: dryRunRename);
        beforeRestart.DryRun = true;
        await beforeRestart.OnPostCommitAsync();

        var liveRename = new RecordingRenameService();
        var afterRestart = CreateModel(
            CreateStore(configuration),
            configuration,
            profile,
            rename: liveRename);
        afterRestart.DryRun = false;
        await afterRestart.OnPostCommitAsync();

        Assert.Equal(new[] { true }, dryRunRename.DryRunFlags);
        Assert.Equal(new[] { false }, liveRename.DryRunFlags);
    }

    [Fact]
    public async Task Restart_LiveCommitRejectedWhenPlanChangedSinceDryRun()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var profile = CreateProfile(workspace);
        var firstStore = CreateStore(configuration);
        firstStore.SaveMovies(
            new List<Movie>
            {
                CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies)
            },
            workspace.SourceRoot);
        var beforeRestart = CreateModel(firstStore, configuration, profile);
        beforeRestart.DryRun = true;
        await beforeRestart.OnPostCommitAsync();

        // The plan rebuilt after restart now requires review (for example, a
        // Plex title that appeared while PIM was stopped).
        var liveRename = new RecordingRenameService();
        var afterRestart = CreateModel(
            CreateStore(configuration),
            configuration,
            profile,
            rename: liveRename,
            plan: new RecordingPlanService(
                movie => movie.RequireReview("Plex library already contains this movie")));
        afterRestart.DryRun = false;
        await afterRestart.OnPostCommitAsync();

        Assert.Equal(0, liveRename.ExecuteCount);
        Assert.Contains(
            "does not have a matching dry-run approval",
            afterRestart.TempData["Message"]?.ToString());
    }

    [Fact]
    public async Task Restart_LiveCommitRejectedWhenDryRunApprovalHasExpired()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var profile = CreateProfile(workspace);
        var firstStore = CreateStore(configuration, clock);
        firstStore.SaveMovies(
            new List<Movie>
            {
                CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies)
            },
            workspace.SourceRoot);
        var beforeRestart = CreateModel(firstStore, configuration, profile);
        beforeRestart.DryRun = true;
        await beforeRestart.OnPostCommitAsync();

        clock.Advance(DryRunApproval.MaxAge + TimeSpan.FromMinutes(1));
        var liveRename = new RecordingRenameService();
        var afterRestart = CreateModel(
            CreateStore(configuration, clock),
            configuration,
            profile,
            rename: liveRename);
        afterRestart.DryRun = false;
        await afterRestart.OnPostCommitAsync();

        Assert.Equal(0, liveRename.ExecuteCount);
    }

    [Fact]
    public async Task Restart_RealFiles_DryRunMovesNothingAndApprovedLiveCommitMovesAfterRestart()
    {
        using var workspace = new TempWorkspace("PIM-Index-Restart-Files");
        var sourceFile = Path.Combine(
            workspace.SourceRoot,
            "Restart Movie (2024)",
            "Restart.Movie.2024.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        Directory.CreateDirectory(workspace.DestinationRoot);
        File.WriteAllText(sourceFile, "movie");

        var configuration = CreateConfiguration(
            workspace,
            LibraryGoal.OrganizeNewMovies,
            removeEmptySourceFolders: false);
        var profile = new DestinationProfile
        {
            Name = "Restart Profile",
            DestinationRoot = workspace.DestinationRoot
        };
        var movie = new Movie
        {
            Title = "Restart Movie",
            Year = 2024,
            ImdbId = "tt7654321",
            OriginalFilePath = sourceFile,
            FileName = Path.GetFileName(sourceFile),
            DirectoryPath = Path.GetDirectoryName(sourceFile),
            FileSizeBytes = new FileInfo(sourceFile).Length,
            MetadataFetched = true,
            MatchConfidence = 100,
            Status = "IMDb ID Match"
        };

        var firstStore = CreateStore(configuration);
        firstStore.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var (firstRename, firstPlan) = CreateRealServices(configuration);
        var beforeRestart = CreateModel(
            firstStore,
            configuration,
            profile,
            rename: firstRename,
            plan: firstPlan);
        beforeRestart.DryRun = true;
        await beforeRestart.OnPostCommitAsync();

        var plannedTarget = Assert.Single(beforeRestart.DryRunPreview!.Items).TargetPath;
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(plannedTarget));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.DestinationRoot));

        var (secondRename, secondPlan) = CreateRealServices(configuration);
        var afterRestart = CreateModel(
            CreateStore(configuration),
            configuration,
            profile,
            rename: secondRename,
            plan: secondPlan);
        afterRestart.DryRun = false;
        await afterRestart.OnPostCommitAsync();

        Assert.StartsWith("Changes Applied", afterRestart.TempData["Message"]?.ToString());
        Assert.False(File.Exists(sourceFile));
        Assert.True(File.Exists(plannedTarget));
        Assert.StartsWith(
            workspace.DestinationRoot,
            plannedTarget,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RealFiles_LiveButton_TurnsOnOnlyAfterADryRun_AndOffAgainAfterTheLiveCommit()
    {
        using var workspace = new TempWorkspace("PIM-Index-LiveButton-Files");
        var sourceFile = Path.Combine(
            workspace.SourceRoot,
            "Button Movie (2024)",
            "Button.Movie.2024.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        Directory.CreateDirectory(workspace.DestinationRoot);
        File.WriteAllText(sourceFile, "movie");

        var configuration = CreateConfiguration(
            workspace,
            LibraryGoal.OrganizeNewMovies,
            removeEmptySourceFolders: false);
        var profile = new DestinationProfile
        {
            Name = "Button Profile",
            DestinationRoot = workspace.DestinationRoot
        };
        var store = CreateStore(configuration);
        store.SaveMovies(
            new List<Movie>
            {
                new()
                {
                    Title = "Button Movie",
                    Year = 2024,
                    ImdbId = "tt7654322",
                    OriginalFilePath = sourceFile,
                    FileName = Path.GetFileName(sourceFile),
                    DirectoryPath = Path.GetDirectoryName(sourceFile),
                    FileSizeBytes = new FileInfo(sourceFile).Length,
                    MetadataFetched = true,
                    MatchConfidence = 100,
                    Status = "IMDb ID Match"
                }
            },
            workspace.SourceRoot);
        IndexModel Page()
        {
            var (rename, plan) = CreateRealServices(configuration);
            return CreateModel(store, configuration, profile, rename: rename, plan: plan);
        }

        var beforeDryRun = Page();
        await beforeDryRun.OnGetAsync();
        Assert.False(beforeDryRun.LiveCommit.Enabled);
        Assert.Contains("Run a dry run first", beforeDryRun.LiveCommit.Message);

        var dryRun = Page();
        dryRun.DryRun = true;
        await dryRun.OnPostCommitAsync();
        Assert.True(File.Exists(sourceFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.DestinationRoot));

        // Showing the page after the dry run enables the live button and still
        // moves nothing.
        var afterDryRun = Page();
        await afterDryRun.OnGetAsync();
        Assert.True(afterDryRun.LiveCommit.Enabled, afterDryRun.LiveCommit.Message);
        Assert.Equal(1, afterDryRun.LiveCommit.FilesToMove);
        Assert.NotNull(afterDryRun.LiveCommit.ExpiresUtc);
        Assert.True(File.Exists(sourceFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.DestinationRoot));

        // The live commit that button posts is accepted by the server re-check.
        var live = Page();
        live.DryRun = false;
        await live.OnPostCommitAsync();
        Assert.StartsWith("Changes Applied", live.TempData["Message"]?.ToString());
        Assert.False(File.Exists(sourceFile));

        // The approval is used up, so the button is off until the next dry run.
        var afterLive = Page();
        await afterLive.OnGetAsync();
        Assert.False(afterLive.LiveCommit.Enabled);
    }

    [Fact]
    public async Task LiveButton_TurnsOffWhenTheDryRunExpires()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        // The dry run stamps its approval with the real clock; start the store's
        // clock just after it, or the store rejects the approval as future-dated.
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow.AddSeconds(5));
        var profile = CreateProfile(workspace);
        var store = CreateStore(configuration, clock);
        store.SaveMovies(
            new List<Movie>
            {
                CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies)
            },
            workspace.SourceRoot);
        var dryRun = CreateModel(store, configuration, profile);
        dryRun.DryRun = true;
        await dryRun.OnPostCommitAsync();

        var fresh = CreateModel(store, configuration, profile);
        await fresh.OnGetAsync();
        Assert.True(fresh.LiveCommit.Enabled, fresh.LiveCommit.Message);

        clock.Advance(DryRunApproval.MaxAge + TimeSpan.FromMinutes(1));
        var expired = CreateModel(CreateStore(configuration, clock), configuration, profile);
        await expired.OnGetAsync();

        Assert.False(expired.LiveCommit.Enabled);
        Assert.Contains("Run a dry run first", expired.LiveCommit.Message);
    }

    [Fact]
    public async Task LiveButton_TurnsOffAfterADecisionChangesThePlan()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var first = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        var second = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        second.FileName = "Handler.Movie.2024.Copy.mkv";
        foreach (var movie in new[] { first, second })
        {
            movie.ApprovedForCommit = false;
            movie.RequireReview("No clear best file for Standard Version");
        }
        var third = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        third.Title = "Another Movie";
        third.ImdbId = "tt7777777";
        third.FileName = "Another.Movie.2024.mkv";
        third.OriginalFilePath = Path.Combine(workspace.SourceRoot, third.FileName);
        store.SaveMovies(new List<Movie> { first, second, third }, workspace.SourceRoot);
        var dryRun = CreateModel(store, configuration, profile);
        dryRun.DryRun = true;
        await dryRun.OnPostCommitAsync();

        var beforeDecision = CreateModel(store, configuration, profile);
        await beforeDecision.OnGetAsync();
        Assert.True(beforeDecision.LiveCommit.Enabled, beforeDecision.LiveCommit.Message);

        CreateModel(store, configuration, profile).OnPostKeepDuplicateCopy(first.Id);

        var afterDecision = CreateModel(store, configuration, profile);
        await afterDecision.OnGetAsync();
        Assert.False(afterDecision.LiveCommit.Enabled);
    }

    [Fact]
    public async Task KeepDuplicateCopy_InvalidatesAnEarlierDryRunApproval()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var first = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        var second = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        second.FileName = "Handler.Movie.2024.Copy.mkv";
        foreach (var movie in new[] { first, second })
        {
            movie.ApprovedForCommit = false;
            movie.RequireReview("No clear best file for Standard Version");
        }
        store.SaveMovies(new List<Movie> { first, second }, workspace.SourceRoot);
        var dryRun = CreateModel(store, configuration, profile);
        dryRun.DryRun = true;
        await dryRun.OnPostCommitAsync();
        Assert.NotNull(store.GetDryRunApproval());

        var choose = CreateModel(store, configuration, profile);
        choose.OnPostKeepDuplicateCopy(first.Id);

        Assert.Null(store.GetDryRunApproval());
        Assert.True(first.IsManuallyKept);
        Assert.False(second.IsManuallyKept);
        var rename = new RecordingRenameService();
        var live = CreateModel(store, configuration, profile, rename: rename);
        live.DryRun = false;
        await live.OnPostCommitAsync();
        Assert.Equal(0, rename.ExecuteCount);
    }

    [Fact]
    public void KeepDuplicateCopy_ForAMovieWithoutATie_ChangesNothing()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var plan = new RecordingPlanService();
        var model = CreateModel(store, configuration, profile, plan: plan);

        model.OnPostKeepDuplicateCopy(movie.Id);

        Assert.False(movie.IsManuallyKept);
        Assert.Equal(0, plan.CallCount);
        Assert.Contains("Nothing was changed", model.TempData["Message"]?.ToString());
    }

    [Fact]
    public async Task RealFiles_TiedDuplicates_OnlyTheChosenCopyMovesAndTheOtherIsUntouched()
    {
        using var workspace = new TempWorkspace("PIM-Index-Duplicate-Files");
        Directory.CreateDirectory(workspace.DestinationRoot);
        var keepFile = Path.Combine(workspace.SourceRoot, "Copy A", "Tied.Movie.2020.mkv");
        var skipFile = Path.Combine(workspace.SourceRoot, "Copy B", "Tied.Movie.2020.mkv");
        foreach (var file in new[] { keepFile, skipFile })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "movie");
        }

        var configuration = CreateConfiguration(
            workspace,
            LibraryGoal.OrganizeNewMovies,
            removeEmptySourceFolders: false);
        var profile = new DestinationProfile
        {
            Name = "Duplicate Profile",
            DestinationRoot = workspace.DestinationRoot
        };
        var keep = CreateIdentifiedFileMovie(keepFile);
        var skip = CreateIdentifiedFileMovie(skipFile);
        var store = CreateStore(configuration);
        store.SaveMovies(new List<Movie> { keep, skip }, workspace.SourceRoot);

        async Task<IndexModel> CommitAsync(bool dryRun)
        {
            var (rename, plan) = CreateRealServices(configuration);
            var model = CreateModel(store, configuration, profile, rename: rename, plan: plan);
            model.DryRun = dryRun;
            await model.OnPostCommitAsync();
            return model;
        }

        await CommitAsync(dryRun: true);
        Assert.True(keep.HasDuplicateTieReview);
        Assert.True(skip.HasDuplicateTieReview);
        Assert.False(keep.ApprovedForCommit);
        Assert.False(skip.ApprovedForCommit);

        var (chooseRename, choosePlan) = CreateRealServices(configuration);
        CreateModel(store, configuration, profile, rename: chooseRename, plan: choosePlan)
            .OnPostKeepDuplicateCopy(keep.Id);

        var dryRunAfterChoice = await CommitAsync(dryRun: true);
        Assert.StartsWith("Dry Run Complete", dryRunAfterChoice.TempData["Message"]?.ToString());
        Assert.True(keep.ApprovedForCommit);
        Assert.False(keep.NeedsReview);
        Assert.False(skip.ApprovedForCommit);
        Assert.False(skip.NeedsReview);
        Assert.True(File.Exists(keepFile));
        Assert.True(File.Exists(skipFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.DestinationRoot));
        var target = keep.TargetPath!;

        var live = await CommitAsync(dryRun: false);

        Assert.StartsWith("Changes Applied", live.TempData["Message"]?.ToString());
        Assert.False(File.Exists(keepFile));
        Assert.True(File.Exists(target));
        Assert.True(File.Exists(skipFile));
        Assert.Single(Directory.EnumerateFiles(
            workspace.DestinationRoot,
            "*",
            SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SetImdbId_InvalidatesAnEarlierDryRunApprovalAndPassesTheNormalizedId()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        movie.ImdbId = null;
        movie.ApprovedForCommit = false;
        movie.SetMetadataReview(
            "IMDb ID could not be determined",
            MetadataLookupFailureType.MovieNotFound);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var dryRun = CreateModel(store, configuration, profile);
        dryRun.DryRun = true;
        await dryRun.OnPostCommitAsync();
        Assert.NotNull(store.GetDryRunApproval());

        var suggestion = new NoOpSuggestionService();
        await CreateModel(store, configuration, profile, suggestion: suggestion)
            .OnPostSetImdbIdAsync(movie.Id, "https://www.imdb.com/title/TT0088794/");

        Assert.Null(store.GetDryRunApproval());
        Assert.Equal(new[] { "tt0088794" }, suggestion.AppliedImdbIds);
        var rename = new RecordingRenameService();
        var live = CreateModel(store, configuration, profile, rename: rename);
        live.DryRun = false;
        await live.OnPostCommitAsync();
        Assert.Equal(0, rename.ExecuteCount);
    }

    [Theory]
    [InlineData("not an imdb id")]
    [InlineData("")]
    public async Task SetImdbId_InvalidInput_ChangesNothing(string input)
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        movie.ImdbId = null;
        movie.SetMetadataReview(
            "IMDb ID could not be determined",
            MetadataLookupFailureType.MovieNotFound);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var suggestion = new NoOpSuggestionService();
        var model = CreateModel(store, configuration, profile, suggestion: suggestion);

        await model.OnPostSetImdbIdAsync(movie.Id, input);

        Assert.Empty(suggestion.AppliedImdbIds);
        Assert.Null(movie.ImdbId);
        Assert.Contains("Nothing was changed", model.TempData["Message"]?.ToString());
    }

    [Fact]
    public async Task SetImdbId_ForAnAlreadyIdentifiedMovie_ChangesNothing()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var suggestion = new NoOpSuggestionService();
        var model = CreateModel(store, configuration, profile, suggestion: suggestion);

        await model.OnPostSetImdbIdAsync(movie.Id, "tt0088794");

        Assert.Empty(suggestion.AppliedImdbIds);
        Assert.Equal("tt1234567", movie.ImdbId);
    }

    [Fact]
    public async Task DryRun_PassesOnlyApprovedMoviesForAction_AndTheRestForTheJournal()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var approved = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        var review = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        review.ApprovedForCommit = false;
        review.RequireReview("Plex library conflict: already in Plex");
        store.SaveMovies(new List<Movie> { approved, review }, workspace.SourceRoot);
        var rename = new RecordingRenameService();
        var model = CreateModel(store, configuration, profile, rename: rename);
        model.DryRun = true;

        await model.OnPostCommitAsync();

        Assert.Equal(new[] { (1, 1) }, rename.Calls);
    }

    [Fact]
    public async Task ConfirmFileName_InvalidatesAnEarlierDryRunApproval()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        movie.ApprovedForCommit = false;
        movie.RequireReview("Suspicious file name");
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var dryRun = CreateModel(store, configuration, profile);
        dryRun.DryRun = true;
        await dryRun.OnPostCommitAsync();
        Assert.NotNull(store.GetDryRunApproval());

        CreateModel(store, configuration, profile).OnPostConfirmFileName(movie.Id);

        Assert.True(movie.FileNameConfirmed);
        Assert.Null(store.GetDryRunApproval());
        var rename = new RecordingRenameService();
        var live = CreateModel(store, configuration, profile, rename: rename);
        live.DryRun = false;
        await live.OnPostCommitAsync();
        Assert.Equal(0, rename.ExecuteCount);
    }

    [Fact]
    public void ConfirmFileName_ForAMovieWithoutThatReview_ChangesNothing()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var plan = new RecordingPlanService();
        var model = CreateModel(store, configuration, profile, plan: plan);

        model.OnPostConfirmFileName(movie.Id);

        Assert.False(movie.FileNameConfirmed);
        Assert.Equal(0, plan.CallCount);
        Assert.Contains("Nothing was changed", model.TempData["Message"]?.ToString());
    }

    [Fact]
    public async Task RealFiles_LongFileName_MovesOnlyAfterConfirmationAndANewDryRun()
    {
        using var workspace = new TempWorkspace("PIM-Index-LongName");
        Directory.CreateDirectory(workspace.DestinationRoot);
        var sourceFile = Path.Combine(
            workspace.SourceRoot,
            "Long.Movie.2020." + new string('x', 110) + ".mkv");
        Directory.CreateDirectory(workspace.SourceRoot);
        File.WriteAllText(sourceFile, "movie");
        var configuration = CreateConfiguration(
            workspace,
            LibraryGoal.OrganizeNewMovies,
            removeEmptySourceFolders: false);
        var profile = new DestinationProfile
        {
            Name = "Long Name Profile",
            DestinationRoot = workspace.DestinationRoot
        };
        var movie = CreateIdentifiedFileMovie(sourceFile);
        var store = CreateStore(configuration);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);

        async Task<IndexModel> CommitAsync(bool dryRun)
        {
            var (rename, plan) = CreateRealServices(configuration);
            var model = CreateModel(store, configuration, profile, rename: rename, plan: plan);
            model.DryRun = dryRun;
            await model.OnPostCommitAsync();
            return model;
        }

        await CommitAsync(dryRun: true);
        Assert.True(movie.HasSuspiciousFileNameReview);
        Assert.False(movie.ApprovedForCommit);

        var (confirmRename, confirmPlan) = CreateRealServices(configuration);
        CreateModel(store, configuration, profile, rename: confirmRename, plan: confirmPlan)
            .OnPostConfirmFileName(movie.Id);

        // Without a new dry run the live commit is still refused.
        var refused = await CommitAsync(dryRun: false);
        Assert.Contains("does not have a matching dry-run approval", refused.TempData["Message"]?.ToString());
        Assert.True(File.Exists(sourceFile));

        await CommitAsync(dryRun: true);
        Assert.True(movie.ApprovedForCommit);
        Assert.True(File.Exists(sourceFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.DestinationRoot));
        var target = movie.TargetPath!;

        var live = await CommitAsync(dryRun: false);

        Assert.StartsWith("Changes Applied", live.TempData["Message"]?.ToString());
        Assert.False(File.Exists(sourceFile));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task AddPlexDuplicate_InvalidatesAnEarlierDryRunApproval_AndUndoRestoresTheDecision()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        const string plexCopy = @"G:\Plex\Handler Movie (2024)\Handler Movie (2024).mkv";
        movie.ApprovedForCommit = false;
        movie.IsPossiblePlexDuplicate = true;
        movie.HasPlexLibraryConflict = true;
        movie.ExistingPlexLibraryPath = plexCopy;
        movie.RequireReview("Plex library conflict: Possible duplicate.");
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var dryRun = CreateModel(store, configuration, profile);
        dryRun.DryRun = true;
        await dryRun.OnPostCommitAsync();
        Assert.NotNull(store.GetDryRunApproval());

        CreateModel(store, configuration, profile).OnPostAddPlexDuplicate(movie.Id);

        Assert.Equal(plexCopy, movie.PlexDuplicateAcceptedPath);
        Assert.Null(store.GetDryRunApproval());
        var rename = new RecordingRenameService();
        var live = CreateModel(store, configuration, profile, rename: rename);
        live.DryRun = false;
        await live.OnPostCommitAsync();
        Assert.Equal(0, rename.ExecuteCount);

        CreateModel(store, configuration, profile).OnPostUndoPlexDuplicate(movie.Id);

        Assert.Null(movie.PlexDuplicateAcceptedPath);
    }

    [Fact]
    public void AddPlexDuplicate_RefusesAHardPlexConflict()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var movie = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        movie.ApprovedForCommit = false;
        movie.HasPlexLibraryConflict = true;
        movie.IsPossiblePlexDuplicate = false;
        movie.ExistingPlexLibraryPath = @"G:\Plex\Target.mkv";
        movie.RequireReview("Plex library conflict: Plex already contains this movie at the proposed target path.");
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);
        var plan = new RecordingPlanService();
        var model = CreateModel(store, configuration, profile, plan: plan);

        model.OnPostAddPlexDuplicate(movie.Id);

        Assert.Null(movie.PlexDuplicateAcceptedPath);
        Assert.Equal(0, plan.CallCount);
        Assert.Contains("Nothing was changed", model.TempData["Message"]?.ToString());
    }

    [Fact]
    public async Task RealFiles_PossiblePlexDuplicate_MovesOnlyAfterAddAnywayAndANewDryRun()
    {
        using var workspace = new TempWorkspace("PIM-Index-PlexDuplicate");
        Directory.CreateDirectory(workspace.DestinationRoot);
        Directory.CreateDirectory(workspace.SourceRoot);
        var sourceFile = Path.Combine(workspace.SourceRoot, "Restart.Movie.2024.2160p.mkv");
        File.WriteAllText(sourceFile, "new 4K copy");
        var configuration = CreateConfiguration(
            workspace,
            LibraryGoal.OrganizeNewMovies,
            removeEmptySourceFolders: false);
        var profile = new DestinationProfile
        {
            Name = "Duplicate Decision Profile",
            DestinationRoot = workspace.DestinationRoot
        };
        const string plexCopy = @"G:\Plex\Restart Movie (2024)\Restart Movie (2024).mkv";
        var plex = new FixedPlexConflictService(PlexLibraryConflictResult.Conflict(
            PlexLibraryConflictType.SameImdbIdDifferentPath,
            "Plex already contains IMDb tt7654321 with the same edition at a different path.",
            plexCopy,
            "1080p",
            8_000_000_000));
        var movie = CreateIdentifiedFileMovie(sourceFile);
        movie.Title = "Restart Movie";
        movie.Year = 2024;
        movie.ImdbId = "tt7654321";
        var store = CreateStore(configuration);
        store.SaveMovies(new List<Movie> { movie }, workspace.SourceRoot);

        async Task<IndexModel> CommitAsync(bool dryRun)
        {
            var (rename, plan) = CreateRealServices(configuration, plex);
            var model = CreateModel(store, configuration, profile, rename: rename, plan: plan);
            model.DryRun = dryRun;
            await model.OnPostCommitAsync();
            return model;
        }

        await CommitAsync(dryRun: true);
        Assert.True(movie.NeedsPlexDuplicateDecision);
        Assert.False(movie.ApprovedForCommit);

        // Skipping is the default: a live commit moves nothing.
        await CommitAsync(dryRun: false);
        Assert.True(File.Exists(sourceFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.DestinationRoot));

        var (addRename, addPlan) = CreateRealServices(configuration, plex);
        CreateModel(store, configuration, profile, rename: addRename, plan: addPlan)
            .OnPostAddPlexDuplicate(movie.Id);

        var refused = await CommitAsync(dryRun: false);
        Assert.Contains("does not have a matching dry-run approval", refused.TempData["Message"]?.ToString());
        Assert.True(File.Exists(sourceFile));

        await CommitAsync(dryRun: true);
        Assert.True(movie.IsPlexDuplicateAccepted);
        Assert.True(movie.ApprovedForCommit);
        Assert.True(File.Exists(sourceFile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.DestinationRoot));
        var target = movie.TargetPath!;

        var live = await CommitAsync(dryRun: false);

        Assert.StartsWith("Changes Applied", live.TempData["Message"]?.ToString());
        Assert.False(File.Exists(sourceFile));
        Assert.True(File.Exists(target));
        var journal = Directory.GetFiles(Path.Combine(workspace.Root, "Journal"), "*live-commit*.jsonl")
            .OrderBy(file => file)
            .Last();
        Assert.Contains(
            File.ReadAllLines(journal),
            line => line.Contains("\"Event\":\"Moved\"") &&
                    line.Contains("alongside the existing Plex copy"));
    }

    [Fact]
    public async Task Identify_StoppedPartWay_KeepsFinishedLookupsAndSavesThePlan()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var first = NotLookedUp(workspace, "First.Movie.2020.mkv");
        var second = NotLookedUp(workspace, "Second.Movie.2021.mkv");
        var third = NotLookedUp(workspace, "Third.Movie.2022.mkv");
        store.SaveMovies(new List<Movie> { first, second, third }, workspace.SourceRoot);
        var progress = new ScanProgress();
        var metadata = new CancelAfterFirstLookup(progress);
        var plan = new RecordingPlanService();
        var model = CreateModel(store, configuration, profile, metadata: metadata, plan: plan, progress: progress);

        await model.OnPostEnrichAsync();

        Assert.Equal(1, metadata.CallCount);
        Assert.True(first.MetadataFetched);
        Assert.False(second.MetadataFetched);
        Assert.False(third.MetadataFetched);
        Assert.True(MovieResultRow.IsNotLookedUp(second));
        Assert.Equal(1, plan.CallCount);
        Assert.Contains("stopped after 1 of 3", model.TempData["Message"]?.ToString());
        Assert.False(progress.CanCancel);
        Assert.False(progress.IsRunning);

        // The finished lookup was saved and survives a restart.
        Assert.True(CreateStore(configuration).TryGetMovies(out var saved));
        Assert.True(saved.Single(movie => movie.Id == first.Id).MetadataFetched);
    }

    [Fact]
    public async Task DryRun_StoppedDuringLookups_CreatesNoApprovalAndMovesNothing()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var store = CreateStore(configuration);
        var profile = CreateProfile(workspace);
        var approved = CreateMovie(workspace, profile, LibraryGoal.OrganizeNewMovies);
        var first = NotLookedUp(workspace, "First.Movie.2020.mkv");
        var second = NotLookedUp(workspace, "Second.Movie.2021.mkv");
        store.SaveMovies(new List<Movie> { approved, first, second }, workspace.SourceRoot);
        var progress = new ScanProgress();
        var rename = new RecordingRenameService();
        var model = CreateModel(
            store,
            configuration,
            profile,
            metadata: new CancelAfterFirstLookup(progress),
            rename: rename,
            progress: progress);
        model.DryRun = true;

        await model.OnPostCommitAsync();

        Assert.Equal(0, rename.ExecuteCount);
        Assert.Null(store.GetDryRunApproval());
        Assert.Null(store.GetDryRunPreview());
        Assert.Contains("no dry-run approval was created", model.TempData["Message"]?.ToString());
        Assert.True(first.MetadataFetched);
        Assert.False(second.MetadataFetched);
        Assert.False(progress.CanCancel);
    }

    [Fact]
    public void Cancel_WhenNothingIsRunning_ReportsNothingToStop()
    {
        using var workspace = new TempWorkspace("PIM-Index-Tests");
        var configuration = CreateConfiguration(workspace, LibraryGoal.OrganizeNewMovies);
        var model = CreateModel(CreateStore(configuration), configuration, CreateProfile(workspace));

        var result = model.OnPostCancel();

        Assert.Contains("requested = False", result.Value?.ToString());
    }

    private static Movie NotLookedUp(TempWorkspace workspace, string fileName)
    {
        return new Movie
        {
            FileName = fileName,
            OriginalFilePath = Path.Combine(workspace.SourceRoot, fileName),
            Title = Path.GetFileNameWithoutExtension(fileName).Replace('.', ' '),
            Status = "Discovered"
        };
    }

    /// <summary>
    /// Fake OMDb that completes one lookup, then behaves as if the user
    /// clicked Cancel while it was running.
    /// </summary>
    private sealed class CancelAfterFirstLookup : IMetadataService
    {
        private readonly ScanProgress _progress;

        public CancelAfterFirstLookup(ScanProgress progress)
        {
            _progress = progress;
        }

        public int CallCount { get; private set; }

        public Task EnrichAsync(Movie movie)
        {
            CallCount++;
            Assert.True(_progress.CanCancel);
            movie.MetadataFetched = true;
            movie.MetadataMatchOrigin = MetadataMatchOrigin.ExactTitleYear;
            movie.ImdbId = "tt" + CallCount.ToString("0000000");
            movie.Year ??= 2020;
            Assert.True(_progress.RequestCancel());
            return Task.CompletedTask;
        }
    }

    private sealed class FixedPlexConflictService : IPlexLibraryConflictService
    {
        private readonly PlexLibraryConflictResult _result;

        public FixedPlexConflictService(PlexLibraryConflictResult result)
        {
            _result = result;
        }

        public PlexLibraryConflictResult Check(Movie movie) => _result;
    }

    private static Movie CreateIdentifiedFileMovie(string file)
    {
        return new Movie
        {
            Title = "Tied Movie",
            Year = 2020,
            ImdbId = "tt2020202",
            OriginalFilePath = file,
            FileName = Path.GetFileName(file),
            DirectoryPath = Path.GetDirectoryName(file),
            FileSizeBytes = new FileInfo(file).Length,
            MetadataFetched = true,
            MetadataMatchedByImdbId = true,
            MatchConfidence = 100,
            Status = "IMDb ID Match"
        };
    }

    private static (IRenameService Rename, IMoviePlanService Plan) CreateRealServices(
        IConfiguration configuration,
        IPlexLibraryConflictService? plex = null,
        Func<IOperationJournal, IOperationJournal>? wrapJournal = null)
    {
        var progress = new ScanProgress();
        var destination = new DestinationConflictService(progress);
        IOperationJournal journal = new JsonLinesOperationJournal(configuration);
        var rename = new RenameService(
            destination,
            new DestinationPathBuilder(),
            configuration,
            progress,
            new SourceCleanupStatus(),
            wrapJournal?.Invoke(journal) ?? journal);
        var conflicts = new MovieConflictDetectionService(
            destination,
            plex ?? new NoPlexConflictService());
        var plan = new MoviePlanService(
            new DuplicateService(),
            rename,
            conflicts);

        return (rename, plan);
    }

    private static IConfiguration CreateConfiguration(
        TempWorkspace workspace,
        LibraryGoal workflow,
        bool removeEmptySourceFolders = true)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PIM:ScanPath"] = workspace.SourceRoot,
                ["PIM:LibraryGoal"] = workflow.ToString(),
                ["PIM:MetadataDelayMs"] = "0",
                ["PIM:RemoveEmptySourceFolders"] = removeEmptySourceFolders.ToString(),
                ["PIM:WorkflowStateDirectory"] = workspace.StateDirectory,
                ["PIM:JournalDirectory"] = Path.Combine(workspace.Root, "Journal")
            })
            .Build();
    }

    private static JsonWorkflowStateStore CreateStore(
        IConfiguration configuration,
        TimeProvider? clock = null)
    {
        return new JsonWorkflowStateStore(
            configuration,
            NullLogger<JsonWorkflowStateStore>.Instance,
            clock ?? TimeProvider.System);
    }

    private static IndexModel CreateModel(
        IWorkflowStateStore store,
        IConfiguration configuration,
        DestinationProfile profile,
        IMetadataService? metadata = null,
        IRenameService? rename = null,
        IMoviePlanService? plan = null,
        IMetadataSuggestionService? suggestion = null,
        ScanProgress? progress = null,
        IFileScanner? scanner = null)
    {
        metadata ??= new CountingMetadataService();
        rename ??= new RecordingRenameService();
        plan ??= new RecordingPlanService();
        var model = new IndexModel(
            scanner ?? new EmptyScanner(),
            new NoOpParser(),
            metadata,
            rename,
            configuration,
            store,
            progress ?? new ScanProgress(),
            new PreviewTreeService(),
            new DryRunPreviewService(),
            new FixedProfileStore(profile),
            plan,
            suggestion ?? new NoOpSuggestionService(),
            new DuplicateService(),
            NullLogger<IndexModel>.Instance);
        var httpContext = new DefaultHttpContext();
        model.PageContext = new PageContext
        {
            HttpContext = httpContext
        };
        model.TempData = new TempDataDictionary(
            httpContext,
            new InMemoryTempDataProvider());

        return model;
    }

    private static DestinationProfile CreateProfile(TempWorkspace workspace)
    {
        return new DestinationProfile
        {
            Name = "Test Profile",
            DestinationRoot = Path.Combine(
                workspace.Root,
                "Destination-" + Guid.NewGuid().ToString("N"))
        };
    }

    private static Movie CreateMovie(
        TempWorkspace workspace,
        DestinationProfile profile,
        LibraryGoal plannedWorkflow)
    {
        return new Movie
        {
            Title = "Handler Movie",
            Year = 2024,
            ImdbId = "tt1234567",
            OriginalFilePath = Path.Combine(
                workspace.SourceRoot,
                "Handler.Movie.2024.mkv"),
            FileName = "Handler.Movie.2024.mkv",
            MetadataFetched = true,
            MatchConfidence = 100,
            TargetPath = Path.Combine(
                profile.DestinationRoot,
                "old-target.mkv"),
            DestinationProfileId = profile.Id,
            DestinationProfileRevision = profile.Revision,
            PlannedLibraryGoal = plannedWorkflow,
            ApprovedForCommit = true
        };
    }

    private sealed class CountingMetadataService : IMetadataService
    {
        public int CallCount { get; private set; }

        public Task EnrichAsync(Movie movie)
        {
            CallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingPlanService : IMoviePlanService
    {
        private readonly Action<Movie>? _afterRebuild;

        public RecordingPlanService(Action<Movie>? afterRebuild = null)
        {
            _afterRebuild = afterRebuild;
        }

        public int CallCount { get; private set; }

        public void Rebuild(
            List<Movie> movies,
            DestinationProfile profile,
            string sourceRoot,
            LibraryGoal libraryGoal)
        {
            CallCount++;

            foreach (var movie in movies)
            {
                movie.TargetPath = Path.Combine(
                    profile.DestinationRoot,
                    movie.FileName ?? "movie.mkv");
                movie.DestinationProfileId = profile.Id;
                movie.DestinationProfileRevision = profile.Revision;
                movie.PlannedLibraryGoal = libraryGoal;
                _afterRebuild?.Invoke(movie);
            }
        }
    }

    private sealed class RecordingRenameService : IRenameService
    {
        public List<bool> DryRunFlags { get; } = new();

        public int ExecuteCount => DryRunFlags.Count;

        public string? LastJournalLocation => null;

        public void GeneratePreview(
            List<Movie> movies,
            DestinationProfile profile,
            string sourceRoot)
        {
        }

        public List<(int Approved, int NotApproved)> Calls { get; } = new();

        public Action? OnExecute { get; set; }

        /// <summary>The token each run was given, to check it can be stopped.</summary>
        public List<CancellationToken> Tokens { get; } = new();

        /// <summary>What the next run reports; a completed run by default.</summary>
        public Func<List<Movie>, CancellationToken, RenameRunOutcome>? Outcome { get; set; }

        public RenameRunOutcome ExecuteChanges(
            List<Movie> movies,
            bool dryRun,
            string destinationRoot,
            IReadOnlyCollection<Movie>? notApproved = null,
            CancellationToken cancellationToken = default,
            string? sourceRoot = null)
        {
            OnExecute?.Invoke();
            DryRunFlags.Add(dryRun);
            Calls.Add((movies.Count, notApproved?.Count ?? 0));
            Tokens.Add(cancellationToken);

            return Outcome?.Invoke(movies, cancellationToken) ??
                   new RenameRunOutcome(dryRun ? 0 : movies.Count, 0);
        }
    }

    private sealed class NoPlexConflictService : IPlexLibraryConflictService
    {
        public PlexLibraryConflictResult Check(Movie movie) =>
            PlexLibraryConflictResult.NoConflict();
    }

    private sealed class FixedProfileStore : IDestinationProfileStore
    {
        private readonly DestinationProfile _profile;

        public FixedProfileStore(DestinationProfile profile)
        {
            _profile = profile;
        }

        public IReadOnlyList<DestinationProfile> GetProfiles() => new[] { _profile };

        public DestinationProfile GetActiveProfile() => _profile;

        public DestinationProfile? GetProfile(Guid profileId) =>
            profileId == _profile.Id ? _profile : null;

        public DestinationProfile Save(DestinationProfile profile) => profile;

        public bool Delete(Guid profileId) => false;

        public bool SetActive(Guid profileId) => profileId == _profile.Id;
    }

    private sealed class EmptyScanner : IFileScanner
    {
        public List<Movie> Scan(string rootPath, string? excludedRootPath = null) => new();

        public List<string> GetFiles(string rootPath, string? excludedRootPath = null) => new();
    }

    private sealed class NoOpParser : IFileNameParser
    {
        public void Parse(Movie movie)
        {
        }
    }

    private sealed class NoOpSuggestionService : IMetadataSuggestionService
    {
        public List<string> AppliedImdbIds { get; } = new();

        public Task<bool> AcceptAsync(
            Movie movie,
            List<Movie> allMovies,
            DestinationProfile profile,
            string sourceRoot,
            LibraryGoal libraryGoal,
            bool rebuildPlan = true)
        {
            return Task.FromResult(false);
        }

        public Task<bool> ApplyImdbIdAsync(
            Movie movie,
            string imdbId,
            List<Movie> allMovies,
            DestinationProfile profile,
            string sourceRoot,
            LibraryGoal libraryGoal,
            bool rebuildPlan = true)
        {
            AppliedImdbIds.Add(imdbId);
            movie.ImdbId = imdbId;
            return Task.FromResult(true);
        }

        public List<Guid> KeptFileIdentities { get; } = new();

        public List<Guid> UndoneFileIdentities { get; } = new();

        public Task<bool> KeepFileIdentityAsync(
            Movie movie,
            List<Movie> allMovies,
            DestinationProfile profile,
            string sourceRoot,
            LibraryGoal libraryGoal,
            bool rebuildPlan = true)
        {
            KeptFileIdentities.Add(movie.Id);
            movie.FileIdentityKeptForImdbId = movie.ImdbId;
            return Task.FromResult(true);
        }

        public Task<bool> UndoKeepFileIdentityAsync(
            Movie movie,
            List<Movie> allMovies,
            DestinationProfile profile,
            string sourceRoot,
            LibraryGoal libraryGoal,
            bool rebuildPlan = true)
        {
            UndoneFileIdentities.Add(movie.Id);
            movie.FileIdentityKeptForImdbId = null;
            return Task.FromResult(true);
        }
    }

    private sealed class InMemoryTempDataProvider : ITempDataProvider
    {
        private Dictionary<string, object> _values = new();

        public IDictionary<string, object> LoadTempData(HttpContext context) =>
            new Dictionary<string, object>(_values);

        public void SaveTempData(
            HttpContext context,
            IDictionary<string, object> values)
        {
            _values = new Dictionary<string, object>(values);
        }
    }
}
