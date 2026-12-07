using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Holotype.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>The public Holotype database, used when no server URL is set.</summary>
    public const string PublicServerUrl = "https://api.holotype.info";

    /// <summary>
    /// Gets or sets the base URL of a Holotype server of one's own, e.g.
    /// http://holotype:8080. Empty means the public database, <see cref="PublicServerUrl"/>,
    /// which is not stored here so that a plugin update can move it.
    /// </summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>Returns the server lookups go to: <see cref="ServerUrl"/>, or the public database when it is empty.</summary>
    public string GetServerUrl() => string.IsNullOrWhiteSpace(ServerUrl) ? PublicServerUrl : ServerUrl;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin only looks files up
    /// and records what it finds, without changing anything in the library:
    /// its metadata readers return nothing and no item is refreshed for a match.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the title and year stored on
    /// the Holotype server are applied to matched items. Off by default so
    /// that the regular metadata providers supply a title in the library's
    /// language; the hash match then only contributes the IMDb id.
    /// </summary>
    public bool UseServerTitle { get; set; }

    /// <summary>Gets or sets how many video files of a series folder are tried when identifying the series.</summary>
    public int SeriesProbeFiles { get; set; } = 3;

    /// <summary>Gets or sets the timeout for one lookup request, in seconds.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Gets or sets a value indicating whether every file that is fingerprinted
    /// is recorded as a line of JSON in Jellyfin's data folder, under
    /// holotype/lookups-YYYY-MM.jsonl, for assessing the matches later.
    /// Jellyfin's log has a line per file either way.
    /// </summary>
    public bool WriteLookupLog { get; set; } = true;
}
