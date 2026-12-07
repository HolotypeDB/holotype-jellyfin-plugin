using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Holotype.Providers;

/// <summary>
/// Supplies the IMDb id of a movie from its file hash. As a local metadata
/// provider it runs before the internet providers, which then look the movie
/// up by that id instead of searching by file name.
/// </summary>
public class HashMovieProvider : ILocalMetadataProvider<Movie>, IHasOrder
{
    private readonly HashLookupService _lookup;

    public HashMovieProvider(HashLookupService lookup)
    {
        _lookup = lookup;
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

        var match = await _lookup.LookupFileAsync(info.Path, cancellationToken, purpose: LookupPurpose.Movie).ConfigureAwait(false);
        // In dry run mode the match is only recorded, as the lookup was.
        if (match is null || match.Kind != HashMatch.KindMovie || _lookup.DryRun)
        {
            return result;
        }

        var movie = new Movie();
        movie.SetProviderId(MetadataProvider.Imdb, match.ImdbId);
        // An entry may come without a title, when the server knows only the IMDb id.
        if (_lookup.Configuration.UseServerTitle && !string.IsNullOrEmpty(match.Title))
        {
            movie.Name = match.Title;
            movie.ProductionYear = match.Year;
        }

        result.Item = movie;
        result.HasMetadata = true;
        return result;
    }
}
