using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>Where a difference stands: waiting for a decision, or decided one way or the other.</summary>
public static class DifferenceStatus
{
    /// <summary>Found and not decided on yet.</summary>
    public const string Review = "review";

    /// <summary>Jellyfin's identity was kept.</summary>
    public const string Kept = "kept";

    /// <summary>Holotype's identity was put on the item.</summary>
    public const string Applied = "applied";

    internal static bool IsValid(string? status) => status is Review or Kept or Applied;
}

/// <summary>What Jellyfin has for a movie or series.</summary>
public sealed class LibraryIdentity
{
    [JsonPropertyName("imdbId")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("tmdbId")]
    public string? TmdbId { get; set; }

    [JsonPropertyName("tvdbId")]
    public string? TvdbId { get; set; }

    /// <summary>Gets or sets what TMDb calls the entry of <see cref="TmdbId"/>, if it could say.</summary>
    [JsonPropertyName("tmdbName")]
    public string? TmdbName { get; set; }

    [JsonPropertyName("tmdbYear")]
    public int? TmdbYear { get; set; }
}

/// <summary>What Holotype found a movie or series to be.</summary>
public sealed class HolotypeIdentity
{
    [JsonPropertyName("imdbId")]
    public string ImdbId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    /// <summary>Gets or sets the file whose fingerprint matched: the movie's, or one of the series' episodes.</summary>
    [JsonPropertyName("file")]
    public string? File { get; set; }

    /// <summary>Gets or sets TMDb's entry for <see cref="ImdbId"/>; null when TMDb has none.</summary>
    [JsonPropertyName("tmdbId")]
    public string? TmdbId { get; set; }

    [JsonPropertyName("tmdbName")]
    public string? TmdbName { get; set; }

    [JsonPropertyName("tmdbYear")]
    public int? TmdbYear { get; set; }
}

/// <summary>A movie or series that Jellyfin identified differently from what Holotype found.</summary>
public sealed class Difference
{
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; set; }

    /// <summary>Gets or sets <see cref="ItemKind.Movie"/> or <see cref="ItemKind.Series"/>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>Gets or sets the item's name in the library.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("library")]
    public LibraryIdentity Library { get; set; } = new();

    [JsonPropertyName("holotype")]
    public HolotypeIdentity Holotype { get; set; } = new();

    /// <summary>Gets or sets a <see cref="DifferenceStatus"/>.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = DifferenceStatus.Review;

    [JsonPropertyName("found")]
    public DateTime Found { get; set; }

    [JsonPropertyName("decided")]
    public DateTime? Decided { get; set; }

    /// <summary>Gets or sets a value indicating whether Jellyfin's activity has said that the difference was found.</summary>
    [JsonPropertyName("announced")]
    public bool Announced { get; set; }

    /// <summary>Gets a value indicating whether both differ in the same ids as another difference of the item.</summary>
    internal bool SameAs(Difference other)
        => Same(Library.ImdbId, other.Library.ImdbId) && Same(Library.TmdbId, other.Library.TmdbId)
           && Same(Holotype.ImdbId, other.Holotype.ImdbId) && Same(Holotype.TmdbId, other.Holotype.TmdbId);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>When an item was last compared with Holotype, and with which ids.</summary>
public sealed class CheckedItem
{
    /// <summary>Gets or sets the item's ids then, as <see cref="Identity.Signature"/> gives them.</summary>
    [JsonPropertyName("ids")]
    public string Ids { get; set; } = string.Empty;

    [JsonPropertyName("at")]
    public DateTime At { get; set; }
}

/// <summary>
/// The movies and series identified differently from Holotype, each recorded
/// once and kept with what was decided about it, and when each item was last
/// compared. Kept in a file next to the lookup log; a reader never sees half a file.
/// </summary>
public class DifferenceStore
{
    private static readonly TimeSpan _saveChecksEvery = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions _json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Func<DateTime> _now;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Contents? _contents;
    private bool _unsaved;
    private DateTime _saved;

    public DifferenceStore(LookupLog lookupLog, ILogger<DifferenceStore> logger)
        : this(System.IO.Path.Combine(lookupLog.Directory, "differences.json"), () => DateTime.UtcNow, logger)
    {
    }

    internal DifferenceStore(string filePath, Func<DateTime> now, ILogger logger)
    {
        FilePath = filePath;
        _now = now;
        _logger = logger;
    }

    /// <summary>Gets the file the differences are kept in.</summary>
    public string FilePath { get; }

    /// <summary>Returns every difference kept, whatever its status.</summary>
    public IReadOnlyList<Difference> List()
    {
        lock (_gate)
        {
            return Load().Differences.ToList();
        }
    }

    /// <summary>Returns the difference kept for an item, if any.</summary>
    public Difference? Get(Guid itemId)
    {
        lock (_gate)
        {
            return Load().Differences.FirstOrDefault(d => d.ItemId == itemId);
        }
    }

    /// <summary>
    /// Records a difference found. One already kept for the item in the same
    /// ids keeps its status, a decision included; one in other ids gives way to
    /// this one, to be decided anew.
    /// </summary>
    /// <returns>True when the difference is new and waits for a decision.</returns>
    public bool Record(Difference found)
    {
        lock (_gate)
        {
            var differences = Load().Differences;
            var kept = differences.FirstOrDefault(d => d.ItemId == found.ItemId);
            if (kept is not null && kept.SameAs(found))
            {
                // The names may have changed meanwhile, the decision stands.
                (kept.Name, kept.Year, kept.Path, kept.Holotype.File) = (found.Name, found.Year, found.Path, found.Holotype.File);
                Save();
                return false;
            }

            if (kept is not null)
            {
                differences.Remove(kept);
            }

            found.Status = DifferenceStatus.Review;
            found.Found = _now();
            found.Decided = null;
            found.Announced = false;
            differences.Add(found);
            Save();
            return true;
        }
    }

    /// <summary>
    /// Notes that an item is no longer identified differently: a difference
    /// waiting for a decision or kept as Jellyfin had it is dropped, one applied
    /// stays in the list as done.
    /// </summary>
    public void Clear(Guid itemId)
    {
        lock (_gate)
        {
            if (Load().Differences.RemoveAll(d => d.ItemId == itemId && d.Status != DifferenceStatus.Applied) > 0)
            {
                Save();
            }
        }
    }

    /// <summary>Records a decision about an item's difference; false when there is none for it.</summary>
    public bool Decide(Guid itemId, string status)
    {
        if (!DifferenceStatus.IsValid(status))
        {
            throw new ArgumentException("Not a status: " + status, nameof(status));
        }

        lock (_gate)
        {
            var kept = Load().Differences.FirstOrDefault(d => d.ItemId == itemId);
            if (kept is null)
            {
                return false;
            }

            kept.Status = status;
            kept.Decided = status == DifferenceStatus.Review ? null : _now();
            Save();
            return true;
        }
    }

    /// <summary>
    /// Notes that the differences found since the last time, by the daily task
    /// or a metadata reader, and still to decide on, are announced now.
    /// </summary>
    /// <returns>How many there are.</returns>
    public int Announce()
    {
        lock (_gate)
        {
            var fresh = Load().Differences.Where(d => d.Status == DifferenceStatus.Review && !d.Announced).ToList();
            fresh.ForEach(d => d.Announced = true);
            if (fresh.Count > 0)
            {
                Save();
            }

            return fresh.Count;
        }
    }

    /// <summary>Forgets an item: its difference, whatever was decided, and when it was compared.</summary>
    public void Forget(Guid itemId)
    {
        lock (_gate)
        {
            var contents = Load();
            if (contents.Differences.RemoveAll(d => d.ItemId == itemId) > 0 | contents.Checked.Remove(itemId))
            {
                Save();
            }
        }
    }

    /// <summary>Forgets the items no longer in the library: their differences and when they were compared.</summary>
    public void KeepOnly(IReadOnlySet<Guid> itemIds)
    {
        lock (_gate)
        {
            var contents = Load();
            var gone = contents.Checked.Keys.Where(id => !itemIds.Contains(id)).ToList();
            gone.ForEach(id => contents.Checked.Remove(id));
            if (contents.Differences.RemoveAll(d => !itemIds.Contains(d.ItemId)) > 0 || gone.Count > 0)
            {
                Save();
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether an item is due to be compared with
    /// Holotype: it never was, its ids changed since, or it was longer ago than given.
    /// </summary>
    public bool IsDue(Guid itemId, string ids, TimeSpan every)
    {
        lock (_gate)
        {
            return !Load().Checked.TryGetValue(itemId, out var last) || last.Ids != ids || _now() - last.At >= every;
        }
    }

    /// <summary>Notes that an item was compared with Holotype now, with these ids. Saved within seconds, or by <see cref="Flush"/>.</summary>
    public void MarkChecked(Guid itemId, string ids)
    {
        lock (_gate)
        {
            Load().Checked[itemId] = new CheckedItem { Ids = ids, At = _now() };
            _unsaved = true;
            if (_now() - _saved >= _saveChecksEvery)
            {
                Save();
            }
        }
    }

    /// <summary>Saves what is not saved yet.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_unsaved)
            {
                Save();
            }
        }
    }

    private Contents Load()
    {
        if (_contents is not null)
        {
            return _contents;
        }

        _contents = new Contents();
        try
        {
            if (File.Exists(FilePath))
            {
                using var stream = File.OpenRead(FilePath);
                _contents = JsonSerializer.Deserialize<Contents>(stream, _json) ?? new Contents();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Could not read the differences kept in {Path}; starting a new list: {Message}", FilePath, ex.Message);
        }

        return _contents;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_contents, _json));
            File.Move(temporary, FilePath, overwrite: true);
            _unsaved = false;
            _saved = _now();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not keep the differences in {Path}: {Message}", FilePath, ex.Message);
        }
    }

    private sealed class Contents
    {
        [JsonPropertyName("differences")]
        public List<Difference> Differences { get; set; } = new();

        [JsonPropertyName("checked")]
        public Dictionary<Guid, CheckedItem> Checked { get; set; } = new();
    }
}
