using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// Re-runs the metadata providers for an item once a hash match has told us
/// what it really is: an episode with its matched numbers, or a movie or series
/// identified the way Jellyfin's Identify does (see <see cref="IdentifyAsync"/>).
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
            || Identity.IsLocked(episode, _libraryManager.GetItemById)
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

    /// <summary>Stores the matched numbers on an episode and queues a full refresh of it.</summary>
    /// <returns>False when the episode was already refreshed for a match recently, or is locked; see <see cref="Identity.IsLocked"/>.</returns>
    public bool ApplyAndRefresh(Episode episode, HashMatch match)
    {
        if (Identity.IsLocked(episode, _libraryManager.GetItemById) || !MarkRefreshed(episode.Id))
        {
            return false;
        }

        // Set on the item itself so the values are part of the provider query
        // even in setups where local providers are skipped on a replace-all refresh.
        episode.ParentIndexNumber = match.Season;
        episode.IndexNumber = match.Episode;
        episode.IndexNumberEnd = match.EpisodeEnd;

        _logger.LogInformation("Refreshing {Path} after hash match ({ImdbId})", episode.Path, match.ImdbId);
        var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
            ReplaceAllMetadata = true,
        };
        _providerManager.QueueRefresh(episode.Id, options, RefreshPriority.Normal);
        return true;
    }

    /// <summary>
    /// Identifies a movie or series as chosen, the way Jellyfin's Identify does:
    /// the item is given the choice's ids in place of all it had (a refresh never
    /// removes an id), then refreshed with every value and image replaced and
    /// nothing of the old identity kept. For a series that carries on to every
    /// season and episode, which are then looked up as episodes of the chosen series.
    /// </summary>
    /// <param name="item">The movie or series.</param>
    /// <param name="choice">What it is; see <see cref="Identity.Choice"/>.</param>
    /// <param name="byUser">Asked for by the user, rather than by the plugin on its own: done whenever asked, and first.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// False when the item is locked in Jellyfin, which the plugin never changes, even when asked;
    /// or when the plugin identified it recently and leaves it for now.
    /// </returns>
    public async Task<bool> IdentifyAsync(BaseItem item, RemoteSearchResult choice, bool byUser, CancellationToken cancellationToken)
    {
        // The instance the library keeps, which the refresh reads, rather than a copy of it.
        var target = _libraryManager.GetItemById(item.Id) ?? item;
        if (target.IsLocked)
        {
            _logger.LogInformation("{Path} is locked in Jellyfin: left as it is", target.Path);
            return false;
        }

        if (!MarkRefreshed(item.Id) && !byUser)
        {
            return false;
        }
        target.ProviderIds = Identity.IdsOf(choice);
        await target.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Identifying {Path} as IMDb {ImdbId}, TMDb {TmdbId} \"{Name}\"",
            target.Path,
            choice.GetProviderId(MetadataProvider.Imdb),
            choice.GetProviderId(MetadataProvider.Tmdb) ?? "unknown",
            choice.Name);
        _providerManager.QueueRefresh(target.Id, Identity.IdentifyOptions(new DirectoryService(_fileSystem), choice), byUser ? RefreshPriority.High : RefreshPriority.Normal);
        return true;
    }

    // Guards against refresh loops should the values not stick for any reason.
    private bool RecentlyRefreshed(Guid itemId)
        => _refreshed.TryGetValue(itemId, out var at) && DateTime.UtcNow - at < _cooldown;

    // False when the item was refreshed for a match within the cooldown; otherwise notes that it is now.
    private bool MarkRefreshed(Guid itemId)
    {
        if (RecentlyRefreshed(itemId))
        {
            return false;
        }

        if (_refreshed.Count >= MaxTracked)
        {
            _refreshed.Clear();
        }

        _refreshed[itemId] = DateTime.UtcNow;
        return true;
    }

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
