using PIM.Core.Models;
using PIM.Infrastructure.Services;
using Xunit;

namespace PIM.Tests;

/// <summary>
/// Renaming a group moves its saved answers to the new name, so movies the
/// owner confirmed or turned down stay remembered.
/// </summary>
public sealed class HolidayRenameTests : IDisposable
{
    private const string ElfId = "tt0319343";
    private const string HeatId = "tt0113277";
    private const string JingleId = "tt0116705";

    private readonly TempWorkspace _workspace = new("PIM-HolidayRename");
    private readonly string _settings;
    private readonly JsonHolidayStore _store;

    public HolidayRenameTests()
    {
        _settings = Path.Combine(_workspace.Root, "Settings");
        _store = new JsonHolidayStore(_settings);
        Folder = Path.Combine(_workspace.Root, "Movies - Holiday", "Christmas");

        var christmas = _store.GetHoliday("Christmas")!;
        christmas.DestinationFolder = Folder;
        christmas.Keywords = new List<string> { "Christmas", "Santa" };
        _store.SaveHoliday(christmas);

        _store.SetTag("Christmas", ElfId, HolidayTagState.Confirmed, "Elf", 2003);
        _store.SetTag("Christmas", HeatId, HolidayTagState.Rejected, "Heat", 1995);
        _store.SetTag("Halloween", JingleId, HolidayTagState.Rejected, "Jingle All the Way", 1996);
    }

    private string Folder { get; }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void Rename_MovesTheAnswers_AndKeepsTheFolderAndWords()
    {
        var moved = _store.RenameHoliday("Christmas", " Christmas Movies ");

        Assert.Equal(2, moved);
        Assert.Null(_store.GetHoliday("Christmas"));

        var renamed = _store.GetHoliday("Christmas Movies")!;
        Assert.Equal("Christmas Movies", renamed.Name);
        Assert.Equal(Folder, renamed.DestinationFolder);
        Assert.Equal(new[] { "Christmas", "Santa" }, renamed.Keywords);

        Assert.Equal(HolidayTagState.Confirmed, _store.GetTagState("Christmas Movies", ElfId));
        Assert.Equal(HolidayTagState.Rejected, _store.GetTagState("Christmas Movies", HeatId));

        // Nothing is left behind under the old name, and other groups are untouched.
        Assert.Equal(HolidayTagState.Undecided, _store.GetTagState("Christmas", ElfId));
        Assert.Equal(HolidayTagState.Undecided, _store.GetTagState("Christmas", HeatId));
        Assert.Equal(HolidayTagState.Rejected, _store.GetTagState("Halloween", JingleId));
    }

    [Fact]
    public void Rename_KeepsTheGroupsPlaceInTheList()
    {
        _store.RenameHoliday("Christmas", "Xmas");

        Assert.Equal(new[] { "Xmas", "Halloween" }, _store.GetHolidays().Select(holiday => holiday.Name));
    }

    [Fact]
    public void Rename_OnlyChangingCapitals_KeepsTheAnswers()
    {
        _store.RenameHoliday("Christmas", "CHRISTMAS");

        Assert.Equal("CHRISTMAS", _store.GetHoliday("christmas")!.Name);
        Assert.Equal(HolidayTagState.Confirmed, _store.GetTagState("CHRISTMAS", ElfId));
        Assert.Equal(HolidayTagState.Rejected, _store.GetTagState("CHRISTMAS", HeatId));
    }

    [Theory]
    [InlineData("Halloween")]
    [InlineData(" halloween ")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rename_ToANameInUseOrBlank_IsRefused_AndChangesNothing(string newName)
    {
        var before = Snapshot();

        Assert.ThrowsAny<Exception>(() => _store.RenameHoliday("Christmas", newName));

        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void Rename_ToANameThatIsTooLong_IsRefused_AndChangesNothing()
    {
        var before = Snapshot();

        Assert.Throws<ArgumentException>(() => _store.RenameHoliday("Christmas", new string('x', 61)));

        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void Rename_OfAGroupThatIsNotInTheList_IsRefused()
    {
        Assert.Throws<InvalidOperationException>(() => _store.RenameHoliday("Easter", "Spring"));
    }

    [Fact]
    public void Rename_OntoAnswersLeftByARemovedGroup_TheRenamedGroupsAnswersWin_AndTheRestStay()
    {
        // A removed "Holiday" group left answers behind under its name.
        _store.SetTag("Holiday", ElfId, HolidayTagState.Rejected, "Elf", 2003);
        _store.SetTag("Holiday", JingleId, HolidayTagState.Confirmed, "Jingle All the Way", 1996);

        _store.RenameHoliday("Christmas", "Holiday");

        Assert.Equal(HolidayTagState.Confirmed, _store.GetTagState("Holiday", ElfId));
        Assert.Equal(HolidayTagState.Rejected, _store.GetTagState("Holiday", HeatId));
        Assert.Equal(HolidayTagState.Confirmed, _store.GetTagState("Holiday", JingleId));
    }

    [Fact]
    public void Rename_IsRememberedAfterARestart()
    {
        _store.RenameHoliday("Christmas", "Christmas Movies");

        var reopened = new JsonHolidayStore(_settings);

        Assert.NotNull(reopened.GetHoliday("Christmas Movies"));
        Assert.Equal(HolidayTagState.Confirmed, reopened.GetTagState("Christmas Movies", ElfId));
    }

    private string Snapshot() =>
        string.Join("\n", Directory.GetFiles(_settings).OrderBy(path => path)
            .Select(path => Path.GetFileName(path) + ":" + File.ReadAllText(path)));
}
