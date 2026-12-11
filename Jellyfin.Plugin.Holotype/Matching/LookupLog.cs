using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Holotype.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>What a file was looked up for: which part of Jellyfin asked.</summary>
public static class LookupPurpose
{
    /// <summary>The metadata reader of a movie.</summary>
    public const string Movie = "movie";

    /// <summary>The metadata reader of an episode.</summary>
    public const string Episode = "episode";

    /// <summary>The metadata reader of a series, trying the series' episode files.</summary>
    public const string Series = "series";

    /// <summary>The scheduled task that re-checks unidentified items.</summary>
    public const string Task = "task";

    /// <summary>The scheduled task that identifies every file, changing nothing.</summary>
    public const string Report = "report";

    /// <summary>A comparison of a movie or series Jellyfin identified with what Holotype has, changing nothing.</summary>
    public const string Check = "check";
}

/// <summary>How a lookup of one file ended.</summary>
public static class LookupOutcome
{
    /// <summary>The server knows the file.</summary>
    public const string Matched = "matched";

    /// <summary>The file was fingerprinted; the server does not know it.</summary>
    public const string NotFound = "notFound";

    /// <summary>The file is too small to have a fingerprint.</summary>
    public const string TooSmall = "tooSmall";

    /// <summary>The file could not be read.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>The file was fingerprinted; the server could not be asked.</summary>
    public const string Failed = "failed";
}

/// <summary>How a match compares with what the library already said of the file.</summary>
public static class LookupVerdict
{
    /// <summary>The library had the same identity.</summary>
    public const string Same = "same";

    /// <summary>The library had no identity for the file, or not all of it, and none that contradicts the match.</summary>
    public const string New = "new";

    /// <summary>The library had another identity.</summary>
    public const string Different = "different";

    /// <summary>
    /// Compares a match with the library's record of the file. A movie is
    /// compared by its IMDb id; an episode by its series' IMDb id and its
    /// season and episode numbers. Null when there is no match.
    /// </summary>
    public static string? Of(HashMatch? match, LibraryRecord? library)
    {
        if (match is null)
        {
            return null;
        }

        if (library is null)
        {
            return New;
        }

        var isEpisode = match.Kind == HashMatch.KindEpisode;
        if (library.Type == (isEpisode ? "movie" : "episode"))
        {
            return Different;
        }

        (string? Library, string? Match)[] parts = isEpisode
            ? [(library.SeriesImdbId, match.ImdbId), (Text(library.Season), Text(match.Season)), (Text(library.Episode), Text(match.Episode))]
            : [(library.ImdbId, match.ImdbId)];
        if (parts.Any(p => p.Library is not null && p.Match is not null && !string.Equals(p.Library, p.Match, StringComparison.OrdinalIgnoreCase)))
        {
            return Different;
        }

        return parts.All(p => p.Library is not null) ? Same : New;
    }

    private static string? Text(int? n) => n?.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One lookup of one file, as the lookup log keeps it.</summary>
public sealed class LookupEntry
{
    [JsonPropertyName("time")]
    public DateTime Time { get; set; }

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>Gets or sets which part of Jellyfin asked; see <see cref="LookupPurpose"/>.</summary>
    [JsonPropertyName("purpose")]
    public string Purpose { get; set; } = string.Empty;

    /// <summary>Gets or sets how the lookup ended; see <see cref="LookupOutcome"/>.</summary>
    [JsonPropertyName("outcome")]
    public string Outcome { get; set; } = string.Empty;

    /// <summary>Gets or sets the fingerprint that matched, or else the newest one computed.</summary>
    [JsonPropertyName("hash")]
    public string? Hash { get; set; }

    [JsonPropertyName("hashVersion")]
    public int? HashVersion { get; set; }

    /// <summary>Gets or sets whether the server's answer was one the plugin had kept from a lookup minutes before.</summary>
    [JsonPropertyName("cached")]
    public bool? Cached { get; set; }

    /// <summary>Gets or sets why the file could not be read or the server not asked.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>Gets or sets what the server said the file is.</summary>
    [JsonPropertyName("match")]
    public HashMatch? Match { get; set; }

    /// <summary>Gets or sets what the library said of the file before; null if it has no item for it yet.</summary>
    [JsonPropertyName("library")]
    public LibraryRecord? Library { get; set; }

    /// <summary>Gets or sets how the match compares with the library; see <see cref="LookupVerdict"/>.</summary>
    [JsonPropertyName("verdict")]
    public string? Verdict { get; set; }

    /// <summary>
    /// Gets or sets whether the lookup changed nothing in the library, a match
    /// included: true in dry run mode and for the task that identifies every
    /// file; absent otherwise.
    /// </summary>
    [JsonPropertyName("dryRun")]
    public bool? DryRun { get; set; }
}

/// <summary>
/// Keeps a record of every file the plugin fingerprints, so that how much it
/// matches, and how its matches compare with what the library had, can be
/// assessed later: a line in Jellyfin's log, and a line of JSON in a file of
/// its own per month, in Jellyfin's data folder.
/// </summary>
public sealed class LookupLog
{
    private static readonly JsonSerializerOptions _json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Titles in any script stay readable in the file.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ILogger<LookupLog> _logger;
    private readonly Func<PluginConfiguration> _config;
    private readonly object _gate = new();
    private string? _announced;
    private bool _failing;

    public LookupLog(IApplicationPaths paths, ILogger<LookupLog> logger)
        : this(FolderIn(paths.DataPath), logger, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal LookupLog(string directory, ILogger<LookupLog> logger, Func<PluginConfiguration> config)
    {
        Directory = directory;
        _logger = logger;
        _config = config;
    }

    /// <summary>
    /// Returns the folder in Jellyfin's data folder the files go to. The files
    /// written while the plugin was called Hash Matcher are moved there first,
    /// so that they stay together with the later ones.
    /// </summary>
    internal static string FolderIn(string dataPath)
    {
        var folder = System.IO.Path.Combine(dataPath, "holotype");
        var former = System.IO.Path.Combine(dataPath, "hash-matcher");
        try
        {
            if (!System.IO.Directory.Exists(folder) && System.IO.Directory.Exists(former))
            {
                System.IO.Directory.Move(former, folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The former files stay where they are; new ones go to the new folder.
        }

        return folder;
    }

    /// <summary>Gets the folder the files are written to.</summary>
    public string Directory { get; }

    /// <summary>Gets the file an entry made at the given time goes to.</summary>
    public string FileFor(DateTime time) =>
        System.IO.Path.Combine(Directory, "lookups-" + time.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".jsonl");

    /// <summary>Records a lookup. Never throws.</summary>
    public void Write(LookupEntry entry)
    {
        var problem = entry.Outcome is LookupOutcome.Unreadable or LookupOutcome.Failed;
        var hash = entry.Hash is null ? "no hash" : "hash " + entry.Hash + " v" + entry.HashVersion?.ToString(CultureInfo.InvariantCulture);
        var verdict = entry.Verdict switch
        {
            null => "no match to compare",
            LookupVerdict.Same => "the match is what the library had",
            LookupVerdict.New => "the match is new to the library",
            _ => "the match differs from what the library had",
        };

        // ":l" keeps Jellyfin's logger from putting every value in quotes.
        _logger.Log(
            problem ? LogLevel.Warning : LogLevel.Information,
            "Hash lookup {Outcome:l}: {Path:l} ({Hash:l}, for the {Asker:l}{Cached:l}{DryRun:l}) | server: {Server:l} | library: {Library:l} | {Verdict:l}",
            entry.Outcome,
            entry.Path,
            hash,
            entry.Purpose switch
            {
                LookupPurpose.Task => "scheduled task",
                LookupPurpose.Report => "task that identifies every file",
                LookupPurpose.Check => "comparison with what Jellyfin identified",
                _ => entry.Purpose + " reader",
            },
            entry.Cached == true ? ", answer from the plugin's cache" : string.Empty,
            entry.DryRun == true ? ", dry run: nothing changed" : string.Empty,
            DescribeServer(entry),
            DescribeLibrary(entry.Library),
            verdict);

        if (!_config().WriteLookupLog)
        {
            return;
        }

        var file = FileFor(entry.Time);
        var line = JsonSerializer.Serialize(entry, _json) + "\n";
        lock (_gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                File.AppendAllText(file, line);
                if (_announced != file)
                {
                    _announced = file;
                    _logger.LogInformation("Holotype records every file it fingerprints in {File}", file);
                }

                _failing = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Said once, not for every file, until writing works again.
                if (!_failing)
                {
                    _failing = true;
                    _logger.LogWarning("Holotype cannot write its lookup log {File}: {Message}", file, ex.Message);
                }
            }
        }
    }

    private static string DescribeServer(LookupEntry entry) => entry.Outcome switch
    {
        LookupOutcome.Matched when entry.Match is { } m => m.Kind + " " + m.ImdbId + Quoted(m.Title) + Year(m.Year) + Numbers(m.Season, m.Episode, m.EpisodeEnd),
        LookupOutcome.NotFound => "unknown file",
        LookupOutcome.TooSmall => "not asked, the file is too small to fingerprint",
        _ => "not asked, " + entry.Error,
    };

    private static string DescribeLibrary(LibraryRecord? library)
    {
        if (library is null)
        {
            return "no item for the file yet";
        }

        var isEpisode = library.Type == "episode";
        var text = library.Type + " \"" + library.Name + "\"" + Year(library.Year);
        if (isEpisode)
        {
            text += (library.SeriesName is null ? " of no series" : " of \"" + library.SeriesName + "\"")
                    + (library.Season is null && library.Episode is null ? ", no episode number" : Numbers(library.Season, library.Episode, library.EpisodeEnd));
        }

        var id = isEpisode ? library.SeriesImdbId : library.ImdbId;
        return text + ", " + (id ?? (isEpisode ? "series without an IMDb id" : "no IMDb id"));
    }

    // An entry may come without a title, when the server knows only the IMDb id.
    private static string Quoted(string? title) => string.IsNullOrEmpty(title) ? string.Empty : " \"" + title + "\"";

    private static string Year(int? year) => year is null ? string.Empty : " (" + year.Value.ToString(CultureInfo.InvariantCulture) + ")";

    private static string Numbers(int? season, int? episode, int? episodeEnd)
    {
        if (season is null && episode is null)
        {
            return string.Empty;
        }

        var text = " S" + (season?.ToString("00", CultureInfo.InvariantCulture) ?? "?") + "E" + (episode?.ToString("00", CultureInfo.InvariantCulture) ?? "?");
        return episodeEnd is { } end && end != episode ? text + "-E" + end.ToString("00", CultureInfo.InvariantCulture) : text;
    }
}
