using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Holotype.Providers;

/// <summary>
/// Supplies season and episode numbers from the file hash. The series itself
/// is identified by <see cref="HashSeriesProvider"/>; the IMDb id stored on the
/// server belongs to the series and is therefore not put on the episode.
/// An episode that is locked in Jellyfin, or whose season or series is, is
/// left alone: not even looked up.
/// </summary>
public class HashEpisodeProvider : ILocalMetadataProvider<Episode>, IHasOrder
{
    private readonly HashLookupService _lookup;
    private readonly MatchRefresher? _refresher;
    private readonly Func<string, BaseItem?> _findItem;
    private readonly Func<Guid, BaseItem?> _findById;

    public HashEpisodeProvider(HashLookupService lookup, MatchRefresher? refresher, ILibraryManager libraryManager)
        : this(lookup, refresher, path => libraryManager.FindByPath(path, false), libraryManager.GetItemById)
    {
    }

    internal HashEpisodeProvider(HashLookupService lookup, MatchRefresher? refresher, Func<string, BaseItem?>? findItem = null, Func<Guid, BaseItem?>? findById = null)
    {
        _lookup = lookup;
        _refresher = refresher;
        _findItem = findItem ?? (_ => null);
        _findById = findById ?? (_ => null);
    }

    public string Name => Plugin.ProviderName;

    public int Order => 100;

    public async Task<MetadataResult<Episode>> GetMetadata(ItemInfo info, IDirectoryService directoryService, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<Episode>();
        if (info.VideoType != VideoType.VideoFile || info.IsPlaceHolder || string.IsNullOrEmpty(info.Path))
        {
            return result;
        }

        if (_findItem(info.Path) is { } episode && Identity.IsLocked(episode, _findById))
        {
            return result;
        }

        var match = await _lookup.LookupFileAsync(info.Path, cancellationToken, purpose: LookupPurpose.Episode).ConfigureAwait(false);
        // In dry run mode the match is only recorded, as the lookup was.
        if (match is null || match.Kind != HashMatch.KindEpisode || match.Season is null || match.Episode is null || _lookup.DryRun)
        {
            return result;
        }

        // The internet providers of this refresh still query with the numbers
        // parsed from the file name; see MatchRefresher.
        _refresher?.FollowUpIfNumbersDiffer(info.Path, match);

        result.Item = new Episode
        {
            ParentIndexNumber = match.Season,
            IndexNumber = match.Episode,
            IndexNumberEnd = match.EpisodeEnd,
        };
        result.HasMetadata = true;
        return result;
    }
}
