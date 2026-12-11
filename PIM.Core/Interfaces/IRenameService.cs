using PIM.Core.Models;

namespace PIM.Core.Interfaces
{
    public interface IRenameService
    {
        /// <summary>
        /// Operation journal file written by the most recent dry run or live
        /// commit, or null when none was written.
        /// </summary>
        string? LastJournalLocation { get; }

        /// <summary>
        /// Generates proposed target paths using the selected destination
        /// profile and its ordered organization levels.
        /// </summary>
        void GeneratePreview(
            List<Movie> movies,
            DestinationProfile profile,
            string sourceRoot);

        /// <summary>
        /// Executes approved file operations. The destination root is passed
        /// explicitly so the final conflict scan covers the entire library,
        /// even when the profile creates several nested organization folders.
        /// <paramref name="notApproved"/> lists the scanned movies that are not
        /// part of this run; they are only recorded in the operation journal as
        /// skipped, with the reason, and are never touched or modified.
        ///
        /// <paramref name="cancellationToken"/> lets the owner stop the run.
        /// It is honoured only between files, so a file is either moved
        /// completely or not started. Files not reached are recorded in the
        /// journal and left exactly where they are.
        ///
        /// <paramref name="sourceRoot"/> is the folder the movies were scanned
        /// from, used to tidy up emptied source folders after a live commit
        /// (with all of the usual cleanup protections). When null, the
        /// configured scan folder (PIM:ScanPath) is used.
        /// </summary>
        RenameRunOutcome ExecuteChanges(
            List<Movie> movies,
            bool dryRun,
            string destinationRoot,
            IReadOnlyCollection<Movie>? notApproved = null,
            CancellationToken cancellationToken = default,
            string? sourceRoot = null);
    }
}
