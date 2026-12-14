using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using PIM.Core.Interfaces;
using PIM.Core.Models;
using PIM.Infrastructure.Services;

namespace PIM.Web.Pages;

/// <summary>
/// Edit groups: each movie group's name, folder and words, kept together in
/// one place. The Movie Groups page only picks a group to search for. Saving
/// a group changes settings only; it never moves, renames or deletes a file.
/// </summary>
public class MovieGroupSettingsModel : PageModel
{
    public const string SettingsAction = HolidaysModel.SettingsAction;
    public const string MessageKey = "GroupSettingsMessage";
    public const string MessageIsErrorKey = "GroupSettingsMessageIsError";
    public const string DraftForKey = "GroupDraftFor";
    public const string DraftNameKey = "GroupDraftName";
    public const string DraftFolderKey = "GroupDraftFolder";
    public const string DraftKeywordsKey = "GroupDraftKeywords";
    public const string DraftIsRenameKey = "GroupDraftIsRename";

    /// <summary>Names the group card a message belongs to; empty for the top of the page.</summary>
    public const string MessageForKey = "GroupSettingsMessageFor";

    /// <summary>Draft and message key for the Add a group form.</summary>
    public const string NewGroupDraft = "+new";

    public const string AddAnchor = "add-group";

    private readonly IHolidayStore _store;
    private readonly ScanProgress _progress;
    private readonly HolidayWorkflowState _workflow;
    private readonly ILogger<MovieGroupSettingsModel> _logger;

    public MovieGroupSettingsModel(
        IHolidayStore store,
        ScanProgress progress,
        HolidayWorkflowState workflow,
        ILogger<MovieGroupSettingsModel> logger)
    {
        _store = store;
        _progress = progress;
        _workflow = workflow;
        _logger = logger;
    }

    public IReadOnlyList<HolidayDefinition> Groups { get; private set; } = Array.Empty<HolidayDefinition>();

    public string? LoadError { get; private set; }

    public void OnGet()
    {
        try
        {
            Groups = _store.GetHolidays();
        }
        catch (InvalidDataException ex)
        {
            LoadError = ex.Message;
        }
    }

    /// <summary>Saves a group's folder and words together.</summary>
    public IActionResult OnPostSave(string name, string? folder, string? keywords) =>
        Exclusive(name, new GroupDraft(name, name, folder, keywords), () =>
        {
            var group = _store.GetHoliday(name)
                        ?? throw new InvalidOperationException($"There is no group named '{name}'.");

            group.DestinationFolder = folder?.Trim() ?? string.Empty;
            group.Keywords = SplitKeywords(keywords);
            _store.SaveHoliday(group);

            return $"Saved {group.Name}. Nothing was moved.";
        });

    public IActionResult OnPostAdd(string? newName, string? newFolder, string? newKeywords) =>
        Exclusive(newName, new GroupDraft(NewGroupDraft, newName, newFolder, newKeywords), () =>
        {
            var name = newName?.Trim() ?? string.Empty;

            if (name.Length > 0 && _store.GetHoliday(name) != null)
                throw new InvalidOperationException($"{name} is already in the list.");

            _store.SaveHoliday(new HolidayDefinition
            {
                Name = name,
                DestinationFolder = newFolder?.Trim() ?? string.Empty,
                Keywords = SplitKeywords(newKeywords)
            });

            return $"Added {name}.";
        });

    public IActionResult OnPostRemove(string name) =>
        Exclusive(null, null, () =>
        {
            if (!_store.RemoveHoliday(name))
                throw new InvalidOperationException($"There is no group named '{name}'.");

            return $"Removed {name}. Its folder and files were not touched, and movies you confirmed for it are still remembered if you add it again.";
        });

    /// <summary>
    /// Renames a group and moves its saved answers with it. The folder on
    /// disk keeps its name. A Movie Groups search for the old name is
    /// cleared, so the next dry run starts from a new search.
    /// </summary>
    public IActionResult OnPostRename(string name, string? newName) =>
        Exclusive(newName, new GroupDraft(name, newName, null, null, IsRename: true), () =>
        {
            var target = newName?.Trim() ?? string.Empty;
            var moved = _store.RenameHoliday(name, target);
            var searchCleared = ForgetSearchFor(name);

            return $"Renamed {name} to {target}. {moved:N0} saved answer(s) moved with it. " +
                   "Its folder and words are unchanged, and no folder or file was renamed." +
                   (searchCleared ? $" The Movie Groups search for {name} was cleared; search again for {target}." : string.Empty);
        });

    /// <summary>
    /// The page anchor for a group's card, such as "group-spider-man".
    /// </summary>
    public static string GroupAnchor(string name) =>
        "group-" + Regex.Replace(name.Trim().ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-');

    public static List<string> SplitKeywords(string? keywords) =>
        (keywords ?? string.Empty)
        .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    /// <summary>
    /// Settings changes take PIM's one-at-a-time gate like every other
    /// action, so a group's folder cannot change under a running search,
    /// dry run or move.
    /// </summary>
    private IActionResult Exclusive(string? groupName, GroupDraft? draft, Func<string> work)
    {
        if (!_progress.TryBeginAction(SettingsAction))
        {
            TempData[MessageKey] =
                $"PIM is busy with {_progress.BusyWith ?? "another action"}. Nothing was changed; try again when it finishes.";
            TempData[MessageIsErrorKey] = true;
            return RedirectToPage();
        }

        var messageFor = string.IsNullOrWhiteSpace(groupName) ? null : groupName.Trim();

        try
        {
            TempData[MessageKey] = work();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("{Action} was refused: {Reason}", SettingsAction, ex.Message);
            TempData[MessageKey] = ex.Message;
            TempData[MessageIsErrorKey] = true;
            messageFor = draft?.For ?? messageFor;

            // Nothing was saved; keep what was typed so the owner can fix it.
            if (draft != null)
            {
                TempData[DraftForKey] = draft.For;
                TempData[DraftNameKey] = draft.Name;
                TempData[DraftFolderKey] = draft.Folder;
                TempData[DraftKeywordsKey] = draft.Keywords;
                TempData[DraftIsRenameKey] = draft.IsRename;
            }
        }
        finally
        {
            _progress.EndAction();
        }

        // The message shows in the card it is about, and the page opens there.
        TempData[MessageForKey] = messageFor;

        return messageFor == null
            ? RedirectToPage()
            : RedirectToPage(null, null, null, messageFor == NewGroupDraft ? AddAnchor : GroupAnchor(messageFor));
    }

    /// <summary>
    /// Clears the Movie Groups search, its dry-run approval and its last run
    /// when they belong to <paramref name="name"/>. Runs under the
    /// one-at-a-time gate, so no search, dry run or move is in progress.
    /// </summary>
    private bool ForgetSearchFor(string name)
    {
        if (!string.Equals(_workflow.Search?.HolidayName, name?.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        _workflow.Search = null;
        _workflow.Approval = null;
        _workflow.LastRun = null;
        return true;
    }

    private sealed record GroupDraft(string For, string? Name, string? Folder, string? Keywords, bool IsRename = false);
}
