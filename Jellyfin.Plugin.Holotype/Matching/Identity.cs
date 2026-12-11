using System;
using System.Collections.Generic;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>The kinds of item the plugin identifies as a whole: a movie, or a series by its episode files.</summary>
public static class ItemKind
{
    public const string Movie = "movie";

    public const string Series = "series";

    /// <summary>Returns the kind of a movie or series item; null for any other.</summary>
    public static string? Of(BaseItem item) => item switch
    {
        MediaBrowser.Controller.Entities.Movies.Movie => Movie,
        MediaBrowser.Controller.Entities.TV.Series => Series,
        _ => null,
    };
}

/// <summary>
/// The ids that say which movie or series an item is, and how the plugin
/// compares them with a match and puts a match on an item.
/// </summary>
internal static class Identity
{
    /// <summary>The name of Jellyfin's TMDb provider, which the plugin asks and identifies with.</summary>
    internal const string TmdbProviderName = "TheMovieDb";

    /// <summary>Returns an item's id in a database, or null when it has none.</summary>
    internal static string? Id(IHasProviderIds item, MetadataProvider provider)
    {
        var id = item.GetProviderId(provider);
        return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
    }

    /// <summary>
    /// Gets a value indicating whether Jellyfin has identified the item: it has an
    /// IMDb, TMDb or TVDB id. The plugin changes such an item only when asked to.
    /// </summary>
    internal static bool IsIdentified(IHasProviderIds item)
        => Id(item, MetadataProvider.Imdb) is not null || Id(item, MetadataProvider.Tmdb) is not null || Id(item, MetadataProvider.Tvdb) is not null;

    /// <summary>
    /// Gets a value indicating whether the plugin leaves the item alone: it is
    /// locked in Jellyfin (the metadata editor's "Lock this item to prevent
    /// future changes"), or it is an episode of a locked season or series. Such
    /// an item is not looked up, compared, listed or changed.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="findById">Finds an item of the library by its id, for an episode's season and series.</param>
    internal static bool IsLocked(BaseItem item, Func<Guid, BaseItem?> findById)
    {
        if (item.IsLocked)
        {
            return true;
        }

        return item is MediaBrowser.Controller.Entities.TV.Episode episode
            && (IsLockedItem(episode.SeasonId, findById) || IsLockedItem(episode.SeriesId, findById));
    }

    private static bool IsLockedItem(Guid id, Func<Guid, BaseItem?> findById)
        => !id.Equals(Guid.Empty) && findById(id)?.IsLocked == true;

    /// <summary>
    /// Gets a value indicating whether an item is identified differently from a
    /// match: its IMDb id is another, or its TMDb id is not the one TMDb has for
    /// the match's IMDb id. An id missing on either side is no difference.
    /// </summary>
    /// <param name="itemImdbId">The item's IMDb id, if any.</param>
    /// <param name="itemTmdbId">The item's TMDb id, if any.</param>
    /// <param name="matchImdbId">The IMDb id Holotype has for the files.</param>
    /// <param name="matchTmdbId">The TMDb id TMDb has for that IMDb id, if known.</param>
    internal static bool Differs(string? itemImdbId, string? itemTmdbId, string matchImdbId, string? matchTmdbId)
        => (itemImdbId is not null && !Same(itemImdbId, matchImdbId))
           || (itemTmdbId is not null && matchTmdbId is not null && !Same(itemTmdbId, matchTmdbId));

    /// <summary>
    /// Describes an item's ids in a line, to tell whether they changed since it
    /// was last compared with Holotype.
    /// </summary>
    internal static string Signature(IHasProviderIds item)
        => string.Join('|', Id(item, MetadataProvider.Imdb), Id(item, MetadataProvider.Tmdb), Id(item, MetadataProvider.Tvdb));

    /// <summary>
    /// Makes the choice Jellyfin's Identify would be given for a match: TMDb's
    /// entry for the IMDb id when it has one; otherwise the IMDb id alone, with
    /// Holotype's title and year for the providers to search by.
    /// </summary>
    internal static RemoteSearchResult Choice(string imdbId, TmdbEntry? tmdb, string? title, int? year)
    {
        var choice = new RemoteSearchResult { Name = title, ProductionYear = year };
        choice.SetProviderId(MetadataProvider.Imdb, imdbId);
        if (tmdb?.Id is not null)
        {
            choice.Name = tmdb.Name ?? title;
            choice.ProductionYear = tmdb.Year ?? year;
            choice.SetProviderId(MetadataProvider.Tmdb, tmdb.Id);
            choice.SearchProviderName = TmdbProviderName;
        }

        return choice;
    }

    /// <summary>
    /// Returns the refresh Jellyfin's Identify runs for a choice: every value is
    /// replaced, images included, and nothing of the old identity is kept. For a
    /// series it carries on to every season and episode.
    /// </summary>
    internal static MetadataRefreshOptions IdentifyOptions(IDirectoryService directoryService, RemoteSearchResult choice) => new(directoryService)
    {
        MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
        ImageRefreshMode = MetadataRefreshMode.FullRefresh,
        ReplaceAllMetadata = true,
        ReplaceAllImages = true,
        RemoveOldMetadata = true,
        SearchResult = choice,
    };

    /// <summary>The ids an item is given for a choice, in place of all it had: as Identify does, since a refresh never removes one.</summary>
    internal static Dictionary<string, string> IdsOf(RemoteSearchResult choice)
        => new(choice.ProviderIds, StringComparer.OrdinalIgnoreCase);

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
