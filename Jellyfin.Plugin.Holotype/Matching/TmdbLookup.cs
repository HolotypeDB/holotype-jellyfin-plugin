using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>A TMDb entry as the plugin keeps it, or the note that TMDb has none.</summary>
public sealed class TmdbEntry
{
    /// <summary>Gets or sets the TMDb id; null when TMDb has no entry.</summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    /// <summary>Gets or sets when TMDb was asked.</summary>
    [JsonPropertyName("asked")]
    public DateTime Asked { get; set; }
}

/// <summary>
/// Asks TMDb, through Jellyfin's own TMDb provider, which entry has an IMDb id
/// (what Identify does when searching by IMDb id), and what an entry is called.
/// Answers are kept in a file next to the lookup log, those of an entry for a
/// month and that TMDb has none for a day, so that a library is not asked
/// about again every day.
/// </summary>
public class TmdbLookup
{
    internal static readonly TimeSpan KeepFound = TimeSpan.FromDays(30);

    // Jellyfin's provider answers "none" when TMDb could not be reached too.
    internal static readonly TimeSpan KeepNone = TimeSpan.FromDays(1);

    private static readonly JsonSerializerOptions _json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Func<string, ItemLookupInfo, CancellationToken, Task<IEnumerable<RemoteSearchResult>>> _search;
    private readonly Func<DateTime> _now;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Dictionary<string, TmdbEntry>? _answers;

    public TmdbLookup(IProviderManager providerManager, LookupLog lookupLog, ILogger<TmdbLookup> logger)
        : this(Path.Combine(lookupLog.Directory, "tmdb.json"), (kind, info, ct) => Search(providerManager, kind, info, ct), () => DateTime.UtcNow, logger)
    {
    }

    internal TmdbLookup(string filePath, Func<string, ItemLookupInfo, CancellationToken, Task<IEnumerable<RemoteSearchResult>>> search, Func<DateTime> now, ILogger logger)
    {
        FilePath = filePath;
        _search = search;
        _now = now;
        _logger = logger;
    }

    /// <summary>Gets the file the answers are kept in.</summary>
    public string FilePath { get; }

    /// <summary>
    /// Returns TMDb's entry for an IMDb id: its id, name and year. The id is null
    /// when TMDb has no entry for it or could not be asked.
    /// </summary>
    /// <param name="kind">The kind of item, <see cref="ItemKind.Movie"/> or <see cref="ItemKind.Series"/>.</param>
    /// <param name="imdbId">The IMDb id.</param>
    /// <param name="language">The language for the name, if any.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<TmdbEntry> ForImdbAsync(string kind, string imdbId, string? language, CancellationToken cancellationToken)
        => AskAsync(kind, MetadataProvider.Imdb, imdbId, language, cancellationToken);

    /// <summary>Returns what TMDb calls one of its entries; the id is null when TMDb has no such entry or could not be asked.</summary>
    /// <param name="kind">The kind of item, <see cref="ItemKind.Movie"/> or <see cref="ItemKind.Series"/>.</param>
    /// <param name="tmdbId">The TMDb id.</param>
    /// <param name="language">The language for the name, if any.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task<TmdbEntry> ForTmdbAsync(string kind, string tmdbId, string? language, CancellationToken cancellationToken)
        => AskAsync(kind, MetadataProvider.Tmdb, tmdbId, language, cancellationToken);

    private async Task<TmdbEntry> AskAsync(string kind, MetadataProvider by, string id, string? language, CancellationToken cancellationToken)
    {
        var key = kind + ":" + by.ToString().ToLowerInvariant() + ":" + id.Trim().ToLowerInvariant();
        lock (_gate)
        {
            if (Answers().TryGetValue(key, out var kept) && _now() - kept.Asked < (kept.Id is null ? KeepNone : KeepFound))
            {
                return kept;
            }
        }

        // The name is what the provider searches by when the id finds nothing:
        // the id itself, so that a title search cannot come up with another entry.
        ItemLookupInfo info = kind == ItemKind.Movie ? new MovieInfo() : new SeriesInfo();
        info.Name = id;
        info.MetadataLanguage = language;
        info.SetProviderId(by, id);

        IEnumerable<RemoteSearchResult> results;
        try
        {
            results = await _search(kind, info, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not kept: TMDb may answer next time.
            _logger.LogWarning("Could not ask TMDb for the {Kind} with {Provider} id {Id}: {Message}", kind, by, id, ex.Message);
            return new TmdbEntry { Asked = _now() };
        }

        var found = Pick(results, by, id);
        var answer = new TmdbEntry { Id = found?.GetProviderId(MetadataProvider.Tmdb), Name = found?.Name, Year = found?.ProductionYear, Asked = _now() };
        lock (_gate)
        {
            Answers()[key] = answer;
            Save();
        }

        return answer;
    }

    // TMDb's entry for an IMDb id is the first it finds, as Jellyfin's TMDb provider takes it; an entry asked for by id must be that one.
    private static RemoteSearchResult? Pick(IEnumerable<RemoteSearchResult>? results, MetadataProvider by, string id)
    {
        var withTmdbId = (results ?? []).Where(r => !string.IsNullOrWhiteSpace(r.GetProviderId(MetadataProvider.Tmdb))).ToList();
        return by == MetadataProvider.Tmdb
            ? withTmdbId.FirstOrDefault(r => string.Equals(r.GetProviderId(MetadataProvider.Tmdb), id.Trim(), StringComparison.OrdinalIgnoreCase))
            : withTmdbId.FirstOrDefault(r => string.Equals(r.GetProviderId(MetadataProvider.Imdb), id.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? withTmdbId.FirstOrDefault();
    }

    private static Task<IEnumerable<RemoteSearchResult>> Search(IProviderManager providerManager, string kind, ItemLookupInfo info, CancellationToken cancellationToken)
        => kind == ItemKind.Movie
            ? providerManager.GetRemoteSearchResults<Movie, MovieInfo>(
                new RemoteSearchQuery<MovieInfo> { SearchInfo = (MovieInfo)info, SearchProviderName = Identity.TmdbProviderName, IncludeDisabledProviders = true },
                cancellationToken)
            : providerManager.GetRemoteSearchResults<Series, SeriesInfo>(
                new RemoteSearchQuery<SeriesInfo> { SearchInfo = (SeriesInfo)info, SearchProviderName = Identity.TmdbProviderName, IncludeDisabledProviders = true },
                cancellationToken);

    private Dictionary<string, TmdbEntry> Answers()
    {
        if (_answers is not null)
        {
            return _answers;
        }

        _answers = new Dictionary<string, TmdbEntry>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(FilePath))
            {
                using var stream = File.OpenRead(FilePath);
                var kept = JsonSerializer.Deserialize<Dictionary<string, TmdbEntry>>(stream, _json);
                if (kept is not null)
                {
                    _answers = new Dictionary<string, TmdbEntry>(kept, StringComparer.Ordinal);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Could not read the TMDb answers kept in {Path}; asking again: {Message}", FilePath, ex.Message);
        }

        return _answers;
    }

    private void Save()
    {
        try
        {
            var now = _now();
            var answers = Answers();
            foreach (var stale in answers.Where(a => now - a.Value.Asked >= (a.Value.Id is null ? KeepNone : KeepFound)).Select(a => a.Key).ToList())
            {
                answers.Remove(stale);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(answers, _json));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not keep the TMDb answers in {Path}: {Message}", FilePath, ex.Message);
        }
    }
}
