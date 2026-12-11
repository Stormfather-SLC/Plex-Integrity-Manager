using PIM.Core.Models;

namespace PIM.Core.Interfaces;

/// <summary>Looks up a movie's title, year, and short plot by IMDb ID.</summary>
public interface IMoviePlotService
{
    bool IsConfigured { get; }

    Task<MoviePlotResult> GetPlotAsync(string imdbId, CancellationToken cancellationToken = default);
}
