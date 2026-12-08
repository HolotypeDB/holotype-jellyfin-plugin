using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// How every movie and episode file of the library would be identified, as the
/// task that identifies every file found it, without changing anything.
/// </summary>
public sealed class IdentificationReport
{
    [JsonPropertyName("started")]
    public DateTime Started { get; set; }

    [JsonPropertyName("finished")]
    public DateTime Finished { get; set; }

    /// <summary>Gets or sets the server the files were looked up on.</summary>
    [JsonPropertyName("server")]
    public string Server { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether every file was looked up; false when the task was stopped.</summary>
    [JsonPropertyName("complete")]
    public bool Complete { get; set; }

    /// <summary>Gets or sets how many movie and episode files the library has.</summary>
    [JsonPropertyName("files")]
    public int Files { get; set; }

    /// <summary>Gets or sets how many lookups ended which way; see <see cref="LookupOutcome"/>.</summary>
    [JsonPropertyName("outcomes")]
    public SortedDictionary<string, int> Outcomes { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets how many matches compare which way with the library; see <see cref="LookupVerdict"/>.</summary>
    [JsonPropertyName("verdicts")]
    public SortedDictionary<string, int> Verdicts { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets one lookup per file, in the order of their paths.</summary>
    [JsonPropertyName("entries")]
    public List<LookupEntry> Entries { get; set; } = new();

    /// <summary>
    /// Looks every file up, changing nothing, and reports what was found.
    /// Stops early, with <see cref="Complete"/> false, when cancelled.
    /// </summary>
    /// <exception cref="InvalidOperationException">No valid server URL is set.</exception>
    internal static async Task<IdentificationReport> BuildAsync(HashLookupService lookup, IReadOnlyList<string> paths, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!HashLookupService.TryGetBaseUri(lookup.Configuration.GetServerUrl(), out var server))
        {
            throw new InvalidOperationException("The server URL in the plugin's settings is not a valid http or https address.");
        }

        // Started by hand to see what the server says now, which may have entries
        // of another version since it was last asked.
        lookup.ForgetStoredVersions();
        var report = new IdentificationReport { Started = DateTime.UtcNow, Server = server.ToString(), Files = paths.Count, Complete = true };
        for (var i = 0; i < paths.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                report.Complete = false;
                break;
            }

            LookupEntry? entry;
            try
            {
                entry = await lookup.LookupAsync(paths[i], cancellationToken, fresh: true, purpose: LookupPurpose.Report, dryRun: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                report.Complete = false;
                break;
            }

            if (entry is not null)
            {
                report.Entries.Add(entry);
                Count(report.Outcomes, entry.Outcome);
                Count(report.Verdicts, entry.Verdict);
            }

            progress.Report(100.0 * (i + 1) / paths.Count);
        }

        report.Finished = DateTime.UtcNow;
        return report;
    }

    private static void Count(SortedDictionary<string, int> counts, string? key)
    {
        if (!string.IsNullOrEmpty(key))
        {
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
    }
}

/// <summary>Keeps the latest <see cref="IdentificationReport"/>, next to the lookup log.</summary>
public sealed class ReportStore
{
    private static readonly JsonSerializerOptions _json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public ReportStore(LookupLog lookupLog)
        : this(lookupLog.Directory)
    {
    }

    internal ReportStore(string directory)
    {
        FilePath = System.IO.Path.Combine(directory, "report.json");
    }

    /// <summary>Gets the file the latest report is kept in.</summary>
    public string FilePath { get; }

    /// <summary>Replaces the kept report with this one; a reader never sees half a file.</summary>
    public void Save(IdentificationReport report)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + ".tmp";
        using (var stream = File.Create(temporary))
        {
            JsonSerializer.Serialize(stream, report, _json);
        }

        File.Move(temporary, FilePath, overwrite: true);
    }

    /// <summary>Reads the kept report; null when there is none yet.</summary>
    public IdentificationReport? Load()
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        using var stream = File.OpenRead(FilePath);
        return JsonSerializer.Deserialize<IdentificationReport>(stream, _json);
    }

    /// <summary>Describes a report in a line, for Jellyfin's log.</summary>
    internal static string Summary(IdentificationReport report)
    {
        int Outcome(string key) => report.Outcomes.GetValueOrDefault(key);
        int Verdict(string key) => report.Verdicts.GetValueOrDefault(key);
        var notAsked = report.Entries.Count - Outcome(LookupOutcome.Matched) - Outcome(LookupOutcome.NotFound);
        return $"{report.Entries.Count} of {report.Files} files looked up{(report.Complete ? string.Empty : " (stopped before the end)")}: "
               + $"{Outcome(LookupOutcome.Matched)} known ({Verdict(LookupVerdict.Same)} as the library has them, {Verdict(LookupVerdict.New)} new to it, "
               + $"{Verdict(LookupVerdict.Different)} different from it), {Outcome(LookupOutcome.NotFound)} unknown, {notAsked} not asked";
    }
}
