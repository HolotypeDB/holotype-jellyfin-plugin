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
        "Checks movies and series without an IMDb id, and episodes without an episode number, against the Holotype server and refreshes the ones it knows. In dry run mode it only records what it finds.";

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

        // Read once: a run is either a dry run or not, whatever the settings say meanwhile.
        var dryRun = _lookup.DryRun;
        var matched = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = candidates[i];
            if (!string.IsNullOrEmpty(item.Path) && !item.IsLocked)
            {
                var match = await FindMatchAsync(item, dryRun, cancellationToken).ConfigureAwait(false);
                if (match is not null && (dryRun || _refresher.ApplyAndRefresh(item, match)))
                {
                    matched++;
                }
            }

            progress.Report(100.0 * (i + 1) / candidates.Count);
        }

        if (dryRun)
        {
            _logger.LogInformation("Holotype checked {Count} unidentified items and would match {Matched}; dry run, nothing changed", candidates.Count, matched);
        }
        else
        {
            _logger.LogInformation("Holotype checked {Count} unidentified items and matched {Matched}", candidates.Count, matched);
        }
    }

    private async Task<HashMatch?> FindMatchAsync(BaseItem item, bool dryRun, CancellationToken cancellationToken)
    {
        switch (item)
        {
            case Series:
                var probes = Math.Clamp(_lookup.Configuration.SeriesProbeFiles, 1, 20);
                foreach (var file in HashSeriesProvider.FindEpisodeFiles(item.Path).Take(probes))
                {
                    var found = (await _lookup.LookupAsync(file, cancellationToken, fresh: true, purpose: LookupPurpose.Task, dryRun: dryRun).ConfigureAwait(false))?.Match;
                    if (found?.Kind == HashMatch.KindEpisode)
                    {
                        return found;
                    }
                }

                return null;

            case Video { VideoType: VideoType.VideoFile } video:
                var match = (await _lookup.LookupAsync(video.Path, cancellationToken, fresh: true, purpose: LookupPurpose.Task, dryRun: dryRun).ConfigureAwait(false))?.Match;
                var wanted = item is Movie ? HashMatch.KindMovie : HashMatch.KindEpisode;
                return match?.Kind == wanted && (item is Movie || (match.Season is not null && match.Episode is not null)) ? match : null;

            default:
                return null;
        }
    }
}
