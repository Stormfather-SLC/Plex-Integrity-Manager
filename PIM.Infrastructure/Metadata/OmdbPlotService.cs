using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using PIM.Core.Interfaces;
using PIM.Core.Models;

namespace PIM.Infrastructure.Metadata;

/// <summary>
/// One OMDb lookup by IMDb ID that returns the movie's title, year, and short
/// plot. Used only to suggest holiday movies; it never changes a movie's
/// identity. The API key is never included in an error message.
/// </summary>
public sealed class OmdbPlotService : IMoviePlotService
{
    private static readonly Regex ImdbIdPattern = new(@"^tt\d{7,9}$", RegexOptions.IgnoreCase);
    private static readonly Regex YearPattern = new(@"(?:18|19|20)\d{2}");

    private readonly HttpClient _httpClient;
    private readonly string _apiKey;

    public OmdbPlotService(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _apiKey = configuration["Omdb:ApiKey"]?.Trim() ?? string.Empty;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey);

    public async Task<MoviePlotResult> GetPlotAsync(
        string imdbId,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
            return MoviePlotResult.Failed("The OMDb API key is not configured.");

        var id = imdbId?.Trim() ?? string.Empty;

        if (!ImdbIdPattern.IsMatch(id))
            return MoviePlotResult.Failed("Not a valid IMDb ID.");

        var url =
            $"https://www.omdbapi.com/?i={Uri.EscapeDataString(id.ToLowerInvariant())}" +
            $"&plot=short&apikey={Uri.EscapeDataString(_apiKey)}";

        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode)
                return MoviePlotResult.Failed($"OMDb returned HTTP {(int)response.StatusCode}.");

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var data = JsonSerializer.Deserialize<OmdbPlotResponse>(json);

            if (data == null ||
                !string.Equals(data.Response, "True", StringComparison.OrdinalIgnoreCase))
            {
                return MoviePlotResult.Failed(
                    string.IsNullOrWhiteSpace(data?.Error)
                        ? "OMDb did not return the movie."
                        : $"OMDb: {data.Error}");
            }

            var yearMatch = YearPattern.Match(data.Year ?? string.Empty);

            return new MoviePlotResult(
                true,
                Clean(data.Title),
                yearMatch.Success ? int.Parse(yearMatch.Value) : null,
                Clean(data.Plot),
                null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return MoviePlotResult.Failed(
                ex is TaskCanceledException
                    ? "OMDb did not answer in time."
                    : "OMDb could not be reached or returned an unreadable answer.");
        }
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        value.Trim().Equals("N/A", StringComparison.OrdinalIgnoreCase)
            ? null
            : value.Trim();

    private sealed class OmdbPlotResponse
    {
        public string? Title { get; set; }

        public string? Year { get; set; }

        public string? Plot { get; set; }

        public string? Response { get; set; }

        public string? Error { get; set; }
    }
}
