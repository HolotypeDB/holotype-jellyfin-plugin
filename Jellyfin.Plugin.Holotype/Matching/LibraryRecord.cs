using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using EpisodeItem = MediaBrowser.Controller.Entities.TV.Episode;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// What Jellyfin's library says of a file at the time it is looked up: the
/// identity it was given before (by its name, an NFO file, an earlier match),
/// against which a hash match can be judged.
/// </summary>
public sealed class LibraryRecord
{
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; init; }

    /// <summary>Gets "movie", "episode", or the kind of any other item in lower case.</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("year")]
    public int? Year { get; init; }

    /// <summary>Gets the item's own IMDb id: a movie's, or an episode's (rarely set).</summary>
    [JsonPropertyName("imdbId")]
    public string? ImdbId { get; init; }

    /// <summary>Gets every id the item has in a metadata database, IMDb's among them.</summary>
    [JsonPropertyName("providerIds")]
    public Dictionary<string, string>? ProviderIds { get; init; }

    [JsonPropertyName("seriesName")]
    public string? SeriesName { get; init; }

    /// <summary>Gets the IMDb id of an episode's series, which is what a match of an episode names.</summary>
    [JsonPropertyName("seriesImdbId")]
    public string? SeriesImdbId { get; init; }

    [JsonPropertyName("season")]
    public int? Season { get; init; }

    [JsonPropertyName("episode")]
    public int? Episode { get; init; }

    [JsonPropertyName("episodeEnd")]
    public int? EpisodeEnd { get; init; }

    /// <summary>Describes a library item; null for none.</summary>
    /// <param name="item">The item of the file, if the library has one.</param>
    /// <param name="getItem">Finds an item by id, for an episode's series.</param>
    internal static LibraryRecord? Of(BaseItem? item, Func<Guid, BaseItem?> getItem)
    {
        if (item is null)
        {
            return null;
        }

        var ids = item.ProviderIds?.Where(p => !string.IsNullOrEmpty(p.Value)).ToDictionary(p => p.Key, p => p.Value);
        var record = new LibraryRecord
        {
            ItemId = item.Id,
            Type = item switch
            {
                Movie => "movie",
                EpisodeItem => "episode",
                _ => item.GetType().Name.ToLowerInvariant(),
            },
            Name = item.Name,
            Year = item.ProductionYear,
            ImdbId = Blank(item.GetProviderId(MetadataProvider.Imdb)),
            ProviderIds = ids is { Count: > 0 } ? ids : null,
        };
        if (item is not EpisodeItem episode)
        {
            return record;
        }

        var series = episode.SeriesId == Guid.Empty ? null : getItem(episode.SeriesId) as Series;
        return new LibraryRecord
        {
            ItemId = record.ItemId,
            Type = record.Type,
            Name = record.Name,
            Year = record.Year,
            ImdbId = record.ImdbId,
            ProviderIds = record.ProviderIds,
            SeriesName = Blank(episode.SeriesName) ?? Blank(series?.Name),
            SeriesImdbId = Blank(series?.GetProviderId(MetadataProvider.Imdb)),
            Season = episode.ParentIndexNumber,
            Episode = episode.IndexNumber,
            EpisodeEnd = episode.IndexNumberEnd,
        };
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
