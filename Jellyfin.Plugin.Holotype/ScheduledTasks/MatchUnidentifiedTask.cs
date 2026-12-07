using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Holotype.Matching;
using Jellyfin.Plugin.Holotype.Providers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.ScheduledTasks;

/// <summary>
/// Looks again at items that are still unidentified. The hash database grows
/// over time, so a file unknown when it was scanned may be known today; items
/// already in the library when the plugin was installed are picked up the same way.
/// </summary>
public class MatchUnidentifiedTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly HashLookupService _lookup;
    private readonly MatchRefresher _refresher;
    private readonly ILogger<MatchUnidentifiedTask> _logger;

    public MatchUnidentifiedTask(ILibraryManager libraryManager, HashLookupService lookup, MatchRefresher refresher, ILogger<MatchUnidentifiedTask> logger)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _refresher = refresher;
        _logger = logger;
    }

    public string Name => "Match unidentified items by hash";

    public string Key => "HolotypeMatchUnidentified";

    public string Description =>
        "Checks movies and series without an IMDb id, and episodes without an episode number, against the Holotype server and refreshes the ones it knows.";

    public string Category => "Library";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks,
        };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var candidates = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            HasImdbId = false,
            IsVirtualItem = false,
            Recursive = true,
        }).Concat(_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
        }).Where(e => e.IndexNumber is null)).ToList();

        var matched = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = candidates[i];
            if (!string.IsNullOrEmpty(item.Path) && !item.IsLocked)
            {
                var match = await FindMatchAsync(item, cancellationToken).ConfigureAwait(false);
                if (match is not null && _refresher.ApplyAndRefresh(item, match))
                {
                    matched++;
                }
            }

            progress.Report(100.0 * (i + 1) / candidates.Count);
        }

        _logger.LogInformation("Holotype checked {Count} unidentified items and matched {Matched}", candidates.Count, matched);
    }

    private async Task<HashMatch?> FindMatchAsync(BaseItem item, CancellationToken cancellationToken)
    {
        switch (item)
        {
            case Series:
                var probes = Math.Clamp(_lookup.Configuration.SeriesProbeFiles, 1, 20);
                foreach (var file in HashSeriesProvider.FindEpisodeFiles(item.Path).Take(probes))
                {
                    var found = await _lookup.LookupFileAsync(file, cancellationToken, fresh: true, purpose: LookupPurpose.Task).ConfigureAwait(false);
                    if (found?.Kind == HashMatch.KindEpisode)
                    {
                        return found;
                    }
                }

                return null;

            case Video { VideoType: VideoType.VideoFile } video:
                var match = await _lookup.LookupFileAsync(video.Path, cancellationToken, fresh: true, purpose: LookupPurpose.Task).ConfigureAwait(false);
                var wanted = item is Movie ? HashMatch.KindMovie : HashMatch.KindEpisode;
                return match?.Kind == wanted && (item is Movie || (match.Season is not null && match.Episode is not null)) ? match : null;

            default:
                return null;
        }
    }
}
