using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// Compares a movie or series that Jellyfin has identified with what Holotype
/// found, and records it when they differ, for the user to decide. Changes
/// nothing in the library.
/// </summary>
public class DifferenceChecker
{
    /// <summary>How long an item whose ids have not changed is not compared again.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromDays(30);

    private readonly TmdbLookup _tmdb;
    private readonly DifferenceStore _store;
    private readonly Func<PluginConfiguration> _config;
    private readonly ILogger _logger;

    public DifferenceChecker(TmdbLookup tmdb, DifferenceStore store, ILogger<DifferenceChecker> logger)
        : this(tmdb, store, () => Plugin.Instance?.Configuration ?? new PluginConfiguration(), logger)
    {
    }

    internal DifferenceChecker(TmdbLookup tmdb, DifferenceStore store, Func<PluginConfiguration> config, ILogger logger)
    {
        _tmdb = tmdb;
        _store = store;
        _config = config;
        _logger = logger;
    }

    /// <summary>Gets the store the differences are recorded in.</summary>
    public DifferenceStore Store => _store;

    /// <summary>Gets a value indicating whether identified movies and series are compared with Holotype at all.</summary>
    public bool Enabled => _config().CheckIdentified;

    /// <summary>Gets a value indicating whether an item is to be compared now: it never was, its ids changed, or a month has passed.</summary>
    public bool IsDue(BaseItem item) => Enabled && !item.IsLocked && _store.IsDue(item.Id, Identity.Signature(item), Every);

    /// <summary>Notes that an item was compared and Holotype knows none of its files.</summary>
    public void Unknown(BaseItem item) => _store.MarkChecked(item.Id, Identity.Signature(item));

    /// <summary>
    /// Compares an identified movie or series with a match of its files and
    /// records the difference, if any. Never throws but for cancellation.
    /// </summary>
    /// <param name="item">The movie or series.</param>
    /// <param name="match">What Holotype found its file, or one of its episode files, to be.</param>
    /// <param name="file">The file that matched.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when a new difference was recorded, to be decided on.</returns>
    public async Task<bool> CheckAsync(BaseItem item, HashMatch match, string? file, CancellationToken cancellationToken)
    {
        var kind = ItemKind.Of(item);
        if (kind is null)
        {
            return false;
        }

        // Locked in Jellyfin: left alone, and no longer listed.
        if (item.IsLocked)
        {
            _store.Forget(item.Id);
            return false;
        }

        try
        {
            var signature = Identity.Signature(item);
            var (imdbId, tmdbId) = (Identity.Id(item, MetadataProvider.Imdb), Identity.Id(item, MetadataProvider.Tmdb));
            // The names are shown in the item's own language if it has one, otherwise in the server's.
            var language = string.IsNullOrWhiteSpace(item.PreferredMetadataLanguage) ? null : item.PreferredMetadataLanguage;
            var tmdb = await _tmdb.ForImdbAsync(kind, match.ImdbId, language, cancellationToken).ConfigureAwait(false);
            _store.MarkChecked(item.Id, signature);
            if (!Identity.Differs(imdbId, tmdbId, match.ImdbId, tmdb.Id))
            {
                _store.Clear(item.Id);
                return false;
            }

            // What the library's TMDb id stands for, to show next to TMDb's entry for the match.
            var current = tmdbId is null ? null : await _tmdb.ForTmdbAsync(kind, tmdbId, language, cancellationToken).ConfigureAwait(false);
            var isNew = _store.Record(new Difference
            {
                ItemId = item.Id,
                Kind = kind,
                Path = item.Path,
                Name = item.Name,
                Year = item.ProductionYear,
                Library = new LibraryIdentity
                {
                    ImdbId = imdbId,
                    TmdbId = tmdbId,
                    TvdbId = Identity.Id(item, MetadataProvider.Tvdb),
                    TmdbName = current?.Id is null ? null : current.Name,
                    TmdbYear = current?.Id is null ? null : current.Year,
                },
                Holotype = new HolotypeIdentity
                {
                    ImdbId = match.ImdbId,
                    Title = string.IsNullOrWhiteSpace(match.Title) ? null : match.Title,
                    Year = match.Year,
                    File = file,
                    TmdbId = tmdb.Id,
                    TmdbName = tmdb.Id is null ? null : tmdb.Name,
                    TmdbYear = tmdb.Id is null ? null : tmdb.Year,
                },
            });
            if (isNew)
            {
                _logger.LogInformation(
                    "{Path} is identified differently from Holotype: Jellyfin has IMDb {LibraryImdb}, TMDb {LibraryTmdb}; Holotype has IMDb {Imdb}, TMDb {Tmdb}",
                    item.Path,
                    imdbId ?? "none",
                    tmdbId ?? "none",
                    match.ImdbId,
                    tmdb.Id ?? "none");
            }

            return isNew;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not compare {Path} with Holotype", item.Path);
            return false;
        }
    }
}
