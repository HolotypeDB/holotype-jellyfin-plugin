using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Holotype.Providers;

/// <summary>
/// Supplies the IMDb id of a movie from its file hash, and nothing else. As a
/// local metadata provider it runs before the internet providers, which then
/// look the movie up by that id instead of searching by file name, and supply
/// its title, year and the rest in the library's language.
/// <para>
/// Only for a movie Jellyfin has not identified: one with an IMDb, TMDb or TVDB
/// id is left as it is and only compared with the match, which records any
/// difference for the user to decide on. A movie locked in Jellyfin is left
/// alone: not even looked up. Jellyfin runs local providers for locked items too.
/// </para>
/// </summary>
public class HashMovieProvider : ILocalMetadataProvider<Movie>, IHasOrder
{
    private readonly HashLookupService _lookup;
    private readonly Func<string, BaseItem?> _findItem;
    private readonly DifferenceChecker? _checker;

    public HashMovieProvider(HashLookupService lookup, ILibraryManager libraryManager, DifferenceChecker checker)
        : this(lookup, path => libraryManager.FindByPath(path, false), checker)
    {
    }

    internal HashMovieProvider(HashLookupService lookup, Func<string, BaseItem?>? findItem = null, DifferenceChecker? checker = null)
    {
        _lookup = lookup;
        _findItem = findItem ?? (_ => null);
        _checker = checker;
    }

    public string Name => Plugin.ProviderName;

    // Jellyfin uses the first local provider that returns metadata and skips
    // the rest, so sort after NFO files: when one exists it is the richer source.
    public int Order => 100;

    public async Task<MetadataResult<Movie>> GetMetadata(ItemInfo info, IDirectoryService directoryService, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<Movie>();
        if (info.VideoType != VideoType.VideoFile || info.IsPlaceHolder || string.IsNullOrEmpty(info.Path))
        {
            return result;
        }

        var movie = _findItem(info.Path);
        if (movie?.IsLocked == true)
        {
            return result;
        }

        var match = await _lookup.LookupFileAsync(info.Path, cancellationToken, purpose: LookupPurpose.Movie).ConfigureAwait(false);
        if (match is null || match.Kind != HashMatch.KindMovie)
        {
            return result;
        }

        if (movie is not null && Identity.IsIdentified(movie))
        {
            if (_checker is not null && _checker.IsDue(movie))
            {
                await _checker.CheckAsync(movie, match, info.Path, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        // In dry run mode the match is only recorded, as the lookup was.
        if (_lookup.DryRun)
        {
            return result;
        }

        var found = new Movie();
        found.SetProviderId(MetadataProvider.Imdb, match.ImdbId);
        result.Item = found;
        result.HasMetadata = true;
        return result;
    }
}
