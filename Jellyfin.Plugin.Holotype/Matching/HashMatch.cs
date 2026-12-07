using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>A lookup result from the Holotype server.</summary>
public sealed class HashMatch
{
    public const string KindMovie = "movie";
    public const string KindEpisode = "episode";

    [JsonPropertyName("hash")]
    public string Hash { get; set; } = string.Empty;

    /// <summary>Gets or sets the version of the algorithm that produced <see cref="Hash"/>.</summary>
    [JsonPropertyName("hashVersion")]
    public int HashVersion { get; set; }

    /// <summary>Gets or sets "movie" or "episode".</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the IMDb id of the movie, or of the series for an episode.</summary>
    [JsonPropertyName("imdbId")]
    public string ImdbId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("season")]
    public int? Season { get; set; }

    [JsonPropertyName("episode")]
    public int? Episode { get; set; }

    [JsonPropertyName("episodeEnd")]
    public int? EpisodeEnd { get; set; }
}
