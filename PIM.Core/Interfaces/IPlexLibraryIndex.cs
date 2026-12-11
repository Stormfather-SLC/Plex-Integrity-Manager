using PIM.Core.Models;

namespace PIM.Core.Interfaces;

/// <summary>
/// Read-only questions about the movies in the Plex library, answered from
/// the same library listing PIM reads for conflict checks. Nothing here
/// changes Plex.
/// </summary>
public interface IPlexLibraryIndex
{
    /// <summary>
    /// Null when the Plex index loaded and can be used; otherwise why it
    /// cannot (Plex check turned off, Plex unreachable, empty library).
    /// </summary>
    string? GetUnavailableReason();

    /// <summary>The Plex movie that tracks this exact file, or null.</summary>
    PlexTrackedMovie? FindTrackedFile(string filePath);
}
