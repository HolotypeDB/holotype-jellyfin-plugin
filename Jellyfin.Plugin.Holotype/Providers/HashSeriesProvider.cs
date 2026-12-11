using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// Identifies a series folder through the hashes of the episode files in it:
/// the first file known to the server gives the series' IMDb id, and nothing
/// else; the internet providers supply its title, year and the rest.
/// <para>
/// Only for a series Jellyfin has not identified: one with an IMDb, TMDb or TVDB
/// id is left as it is and only compared with the match, which records any
/// difference for the user to decide on.
/// </para>
/// </summary>
public class HashSeriesProvider : ILocalMetadataProvider<Series>, IHasOrder
{
    private static readonly HashSet<string> _videoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg", ".webm", ".flv", ".ogm", ".divx",
    };

    private readonly HashLookupService _lookup;
    private readonly Func<string, BaseItem?> _findItem;
    private readonly DifferenceChecker? _checker;

    public HashSeriesProvider(HashLookupService lookup, ILibraryManager libraryManager, DifferenceChecker checker)
        : this(lookup, path => libraryManager.FindByPath(path, true), checker)
    {
    }

    internal HashSeriesProvider(HashLookupService lookup, Func<string, BaseItem?>? findItem = null, DifferenceChecker? checker = null)
    {
        _lookup = lookup;
        _findItem = findItem ?? (_ => null);
        _checker = checker;
    }

    public string Name => Plugin.ProviderName;

    public int Order => 100;

    public async Task<MetadataResult<Series>> GetMetadata(ItemInfo info, IDirectoryService directoryService, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<Series>();
        if (string.IsNullOrEmpty(info.Path) || !Directory.Exists(info.Path))
        {
            return result;
        }

        // Locked in Jellyfin: left alone, not even looked up. Jellyfin runs local providers for locked items too.
        var known = _findItem(info.Path);
        if (known?.IsLocked == true)
        {
            return result;
        }

        var probes = Math.Clamp(_lookup.Configuration.SeriesProbeFiles, 1, 20);
        foreach (var file in FindEpisodeFiles(info.Path).Take(probes))
        {
            var match = await _lookup.LookupFileAsync(file, cancellationToken, purpose: LookupPurpose.Series).ConfigureAwait(false);
            if (match is null || match.Kind != HashMatch.KindEpisode)
            {
                continue;
            }

            if (known is not null && Identity.IsIdentified(known))
            {
                if (_checker is not null && _checker.IsDue(known))
                {
                    await _checker.CheckAsync(known, match, file, cancellationToken).ConfigureAwait(false);
                }

                break;
            }

            // In dry run mode the first match is recorded, as the lookups were, and not used.
            if (_lookup.DryRun)
            {
                break;
            }

            var series = new Series();
            series.SetProviderId(MetadataProvider.Imdb, match.ImdbId);
            result.Item = series;
            result.HasMetadata = true;
            break;
        }

        return result;
    }

    /// <summary>Lists the video files of a series folder in a stable order, samples excluded.</summary>
    internal static IReadOnlyList<string> FindEpisodeFiles(string seriesPath)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 3,
            IgnoreInaccessible = true,
        };
        try
        {
            return Directory.EnumerateFiles(seriesPath, "*", options)
                .Where(f => _videoExtensions.Contains(Path.GetExtension(f))
                            && !Path.GetFileNameWithoutExtension(f).Contains("sample", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }
}
