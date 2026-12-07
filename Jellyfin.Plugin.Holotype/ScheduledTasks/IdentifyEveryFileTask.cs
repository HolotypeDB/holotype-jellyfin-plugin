using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.ScheduledTasks;

/// <summary>
/// Looks every movie and episode file up and keeps a report of how each would
/// be identified, which the plugin's settings page lists. Changes nothing in
/// the library, in dry run mode or not; it only runs when started.
/// </summary>
public class IdentifyEveryFileTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly HashLookupService _lookup;
    private readonly ReportStore _reports;
    private readonly ILogger<IdentifyEveryFileTask> _logger;

    public IdentifyEveryFileTask(ILibraryManager libraryManager, HashLookupService lookup, ReportStore reports, ILogger<IdentifyEveryFileTask> logger)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _reports = reports;
        _logger = logger;
    }

    public string Name => "Identify every file, changing nothing";

    public string Key => "HolotypeIdentifyEveryFile";

    public string Description =>
        "Looks every movie and episode file up in the Holotype database and lists how each would be identified, under Dashboard → Plugins → Holotype. Changes nothing in the library.";

    public string Category => "Library";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var paths = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                IsVirtualItem = false,
                Recursive = true,
            })
            .OfType<Video>()
            .Where(v => v.VideoType == VideoType.VideoFile && !v.IsPlaceHolder && !string.IsNullOrEmpty(v.Path))
            .Select(v => v.Path)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var report = await IdentificationReport.BuildAsync(_lookup, paths, progress, cancellationToken).ConfigureAwait(false);
        _reports.Save(report);
        _logger.LogInformation("Holotype identified the library's files, changing nothing: {Summary}. The list is under Dashboard → Plugins → Holotype", ReportStore.Summary(report));
        cancellationToken.ThrowIfCancellationRequested();
    }
}
