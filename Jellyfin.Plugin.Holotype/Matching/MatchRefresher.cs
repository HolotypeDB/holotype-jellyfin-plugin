using System;
using System.Collections.Concurrent;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// Re-runs the metadata providers for an item once a hash match has told us
/// what it really is.
/// <para>
/// Jellyfin builds the query for its internet providers before local providers
/// such as ours run. Provider ids we return still reach that query, but season
/// and episode numbers do not, so an episode whose file name carries no usable
/// numbers finds nothing on its first refresh. A second refresh, started after
/// the numbers have been stored on the item, completes the match.
/// </para>
/// </summary>
public sealed class MatchRefresher : IDisposable
{
    private static readonly TimeSpan _cooldown = TimeSpan.FromHours(1);
    private const int MaxTracked = 10000;

    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<MatchRefresher> _logger;
    private readonly ConcurrentDictionary<Guid, HashMatch> _pending = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _refreshed = new();

    public MatchRefresher(ILibraryManager libraryManager, IProviderManager providerManager, IFileSystem fileSystem, ILogger<MatchRefresher> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _logger = logger;
        _libraryManager.ItemUpdated += OnItemUpdated;
    }

    public void Dispose()
    {
        _libraryManager.ItemUpdated -= OnItemUpdated;
    }

    /// <summary>
    /// Called while an episode is being refreshed: if the library item does not
    /// yet carry the matched numbers, schedules a follow-up refresh for when the
    /// current one has been saved.
    /// </summary>
    public void FollowUpIfNumbersDiffer(string path, HashMatch match)
    {
        if (_libraryManager.FindByPath(path, false) is not Episode episode
            || (episode.ParentIndexNumber == match.Season && episode.IndexNumber == match.Episode)
            || RecentlyRefreshed(episode.Id))
        {
            return;
        }

        if (_pending.Count >= MaxTracked)
        {
            _pending.Clear();
        }

        _pending[episode.Id] = match;
    }

    /// <summary>Stores the match on the item and queues a full refresh of it.</summary>
    /// <returns>False when the item was already refreshed for a match recently.</returns>
    public bool ApplyAndRefresh(BaseItem item, HashMatch match)
    {
        if (RecentlyRefreshed(item.Id))
        {
            return false;
        }

        if (_refreshed.Count >= MaxTracked)
        {
            _refreshed.Clear();
        }

        _refreshed[item.Id] = DateTime.UtcNow;

        // Set on the item itself so the values are part of the provider query
        // even in setups where local providers are skipped on a replace-all refresh.
        if (item is Episode episode)
        {
            episode.ParentIndexNumber = match.Season;
            episode.IndexNumber = match.Episode;
            episode.IndexNumberEnd = match.EpisodeEnd;
        }
        else
        {
            item.SetProviderId(MetadataProvider.Imdb, match.ImdbId);
        }

        _logger.LogInformation("Refreshing {Path} after hash match ({ImdbId})", item.Path, match.ImdbId);
        var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
            ReplaceAllMetadata = true,
        };
        _providerManager.QueueRefresh(item.Id, options, RefreshPriority.Normal);
        return true;
    }

    // Guards against refresh loops should the numbers not stick for any reason.
    private bool RecentlyRefreshed(Guid itemId)
        => _refreshed.TryGetValue(itemId, out var at) && DateTime.UtcNow - at < _cooldown;

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        // MetadataImport marks the save that ends a refresh in which a local
        // provider (ours) contributed; earlier saves of the same refresh are ignored.
        if (e.Item is Episode episode
            && e.UpdateReason.HasFlag(ItemUpdateType.MetadataImport)
            && _pending.TryRemove(episode.Id, out var match))
        {
            ApplyAndRefresh(episode, match);
        }
    }
}
