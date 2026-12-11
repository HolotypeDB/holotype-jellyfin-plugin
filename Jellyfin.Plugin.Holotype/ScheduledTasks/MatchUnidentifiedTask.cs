using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Holotype.Matching;
using Jellyfin.Plugin.Holotype.Providers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.ScheduledTasks;

/// <summary>
/// Looks again at the library every day. The hash database grows over time, so
/// a file unknown when it was scanned may be known today; items already in the
/// library when the plugin was installed are picked up the same way.
/// <para>
/// Movies and series Jellyfin could not identify (no IMDb, TMDb or TVDB id), and
/// episodes without a number, are identified by their files and refreshed. Movies
/// and series Jellyfin did identify are only compared with what Holotype has:
/// those identified differently are listed on the plugin's page, for the user to
/// decide on, and an entry in Jellyfin's activity says how many were found.
/// </para>
/// </summary>
public class MatchUnidentifiedTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly HashLookupService _lookup;
    private readonly MatchRefresher _refresher;
    private readonly DifferenceChecker _checker;
    private readonly TmdbLookup _tmdb;
    private readonly IActivityManager _activity;
    private readonly ILogger<MatchUnidentifiedTask> _logger;

    public MatchUnidentifiedTask(
        ILibraryManager libraryManager,
        HashLookupService lookup,
        MatchRefresher refresher,
        DifferenceChecker checker,
        TmdbLookup tmdb,
        IActivityManager activity,
        ILogger<MatchUnidentifiedTask> logger)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _refresher = refresher;
        _checker = checker;
        _tmdb = tmdb;
        _activity = activity;
        _logger = logger;
    }

    public string Name => "Match unidentified items by hash, compare the identified ones";

    public string Key => "HolotypeMatchUnidentified";

    public string Description =>
        "Identifies movies and series that Jellyfin could not (no IMDb, TMDb or TVDB id), and episodes without an episode number, "
        + "by the Holotype database, and refreshes them. Movies and series that Jellyfin identified are only compared: those identified "
        + "differently from Holotype are listed under Dashboard → Plugins → Holotype to decide on. In dry run mode it only records what it finds.";

    public string Category => "Library";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks,
        };
    }

    /// <summary>
    /// The entry for Jellyfin's activity after a run, for the differences found
    /// since the last one, by the task or the metadata readers; null when none were.
    /// </summary>
    internal static ActivityLog? Notice(int newDifferences)
    {
        if (newDifferences <= 0)
        {
            return null;
        }

        var one = newDifferences == 1;
        return new ActivityLog("Holotype: " + (one ? "1 movie or series is" : newDifferences + " movies or series are") + " identified differently from Holotype", "HolotypeDifferences", Guid.Empty)
        {
            ShortOverview = "To decide on under Dashboard → Plugins → Holotype",
            Overview = "Jellyfin identified " + (one ? "a movie or series" : "these movies or series") + " otherwise than the Holotype database has "
                       + (one ? "its files" : "their files") + ". Nothing was changed: the list under Dashboard → Plugins → Holotype shows both, "
                       + "to use Holotype's identity or keep Jellyfin's.",
            LogSeverity = LogLevel.Information,
        };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var moviesAndSeries = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsVirtualItem = false,
            Recursive = true,
        });
        var candidates = moviesAndSeries.Concat(_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
        }).Where(e => e.IndexNumber is null)).ToList();

        // Read once: a run is either a dry run or not, whatever the settings say meanwhile.
        var dryRun = _lookup.DryRun;
        var (matched, compared, newDifferences) = (0, 0, 0);
        for (var i = 0; i < candidates.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = candidates[i];
            if (!string.IsNullOrEmpty(item.Path) && !Identity.IsLocked(item, _libraryManager.GetItemById))
            {
                if (item is Episode episode)
                {
                    var (match, _, _) = await FindMatchAsync(item, dryRun, LookupPurpose.Task, cancellationToken).ConfigureAwait(false);
                    if (match is not null && (dryRun || _refresher.ApplyAndRefresh(episode, match)))
                    {
                        matched++;
                    }
                }
                else if (!Identity.IsIdentified(item))
                {
                    var (match, _, _) = await FindMatchAsync(item, dryRun, LookupPurpose.Task, cancellationToken).ConfigureAwait(false);
                    if (match is not null && (dryRun || await IdentifyAsync(item, match, cancellationToken).ConfigureAwait(false)))
                    {
                        matched++;
                    }
                }
                else if (_checker.IsDue(item))
                {
                    compared++;
                    var (match, file, answered) = await FindMatchAsync(item, dryRun, LookupPurpose.Check, cancellationToken).ConfigureAwait(false);
                    if (match is not null)
                    {
                        newDifferences += await _checker.CheckAsync(item, match, file, cancellationToken).ConfigureAwait(false) ? 1 : 0;
                    }
                    else if (answered)
                    {
                        _checker.Unknown(item);
                    }
                }
            }

            progress.Report(100.0 * (i + 1) / candidates.Count);
        }

        // Locked items are left alone, and no longer listed.
        _checker.Store.KeepOnly(moviesAndSeries.Where(m => !m.IsLocked).Select(m => m.Id).ToHashSet());
        _checker.Store.Flush();

        var toDecide = _checker.Store.List().Count(d => d.Status == DifferenceStatus.Review);
        _logger.LogInformation(
            "Holotype checked {Count} items and {Verb} {Matched}{DryRun}. {Compared} identified movies and series compared with Holotype, {New} newly found identified differently, {ToDecide} to decide on",
            candidates.Count,
            dryRun ? "would identify" : "identified",
            matched,
            dryRun ? "; dry run, nothing changed" : string.Empty,
            compared,
            newDifferences,
            toDecide);

        if (Notice(_checker.Store.Announce()) is { } notice)
        {
            await _activity.CreateAsync(notice).ConfigureAwait(false);
        }
    }

    // Identifies a movie or series Jellyfin could not, by TMDb's entry for the matched IMDb id when it has one.
    private async Task<bool> IdentifyAsync(BaseItem item, HashMatch match, CancellationToken cancellationToken)
    {
        var language = string.IsNullOrWhiteSpace(item.PreferredMetadataLanguage) ? null : item.PreferredMetadataLanguage;
        var tmdb = await _tmdb.ForImdbAsync(ItemKind.Of(item)!, match.ImdbId, language, cancellationToken).ConfigureAwait(false);
        return await _refresher.IdentifyAsync(item, Identity.Choice(match.ImdbId, tmdb, match.Title, match.Year), byUser: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Looks an item's files up: a series' first few episode files until one
    /// matches, a movie's or episode's own file. Answered is false when one of
    /// them could not be read or the server not asked, so that nothing is concluded.
    /// </summary>
    private async Task<(HashMatch? Match, string? File, bool Answered)> FindMatchAsync(BaseItem item, bool dryRun, string purpose, CancellationToken cancellationToken)
    {
        switch (item)
        {
            case Series:
                var probes = Math.Clamp(_lookup.Configuration.SeriesProbeFiles, 1, 20);
                var answered = true;
                foreach (var file in HashSeriesProvider.FindEpisodeFiles(item.Path).Take(probes))
                {
                    var entry = await _lookup.LookupAsync(file, cancellationToken, fresh: true, purpose: purpose, dryRun: dryRun).ConfigureAwait(false);
                    answered &= Answered(entry);
                    if (entry?.Match?.Kind == HashMatch.KindEpisode)
                    {
                        return (entry.Match, file, true);
                    }
                }

                return (null, null, answered);

            case Video { VideoType: VideoType.VideoFile } video:
                var found = await _lookup.LookupAsync(video.Path, cancellationToken, fresh: true, purpose: purpose, dryRun: dryRun).ConfigureAwait(false);
                var match = found?.Match;
                var wanted = item is Movie ? HashMatch.KindMovie : HashMatch.KindEpisode;
                return match?.Kind == wanted && (item is Movie || (match.Season is not null && match.Episode is not null))
                    ? (match, video.Path, true)
                    : (null, null, Answered(found));

            default:
                return (null, null, false);
        }
    }

    private static bool Answered(LookupEntry? entry) => entry is not null && entry.Outcome is not (LookupOutcome.Failed or LookupOutcome.Unreadable);
}
