using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// Fingerprints local files and resolves them on the Holotype server.
/// A file is tried with every known algorithm version in turn, in the order
/// of <see cref="FileHasher.Algorithms"/>, until one matches.
/// Never throws for an unreachable server or unreadable file: a failed lookup
/// is simply "no match", so library scans carry on.
/// </summary>
public class HashLookupService
{
    // A series folder is probed through the same files its episodes are later
    // matched by; short-lived caches avoid hashing and asking twice in a scan.
    private static readonly TimeSpan _matchTtl = TimeSpan.FromMinutes(10);
    private const int MaxCacheEntries = 5000;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HashLookupService> _logger;
    private readonly Func<PluginConfiguration> _config;
    private readonly IReadOnlyList<HashAlgorithm> _algorithms;
    private readonly Func<string, LibraryRecord?> _library;
    private readonly LookupLog? _lookupLog;
    private readonly ConcurrentDictionary<(string Path, int Version), (long Size, DateTime Modified, string Hash)> _hashes = new();
    private readonly ConcurrentDictionary<(int Version, string Hash), (DateTime Expires, HashMatch? Match)> _matches = new();
    private (DateTime Expires, Uri Server, HashSet<int> Versions)? _storedVersions;
    private Uri? _serverUnderApi;

    public HashLookupService(IHttpClientFactory httpClientFactory, ILogger<HashLookupService> logger, ILibraryManager libraryManager, LookupLog lookupLog)
        : this(
            httpClientFactory,
            logger,
            () => Plugin.Instance?.Configuration ?? new PluginConfiguration(),
            FileHasher.Algorithms,
            path => LibraryRecord.Of(libraryManager.FindByPath(path, false), libraryManager.GetItemById),
            lookupLog)
    {
    }

    internal HashLookupService(
        IHttpClientFactory httpClientFactory,
        ILogger<HashLookupService> logger,
        Func<PluginConfiguration> config,
        IReadOnlyList<HashAlgorithm> algorithms,
        Func<string, LibraryRecord?>? library = null,
        LookupLog? lookupLog = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _config = config;
        _algorithms = algorithms;
        _library = library ?? (_ => null);
        _lookupLog = lookupLog;
    }

    /// <summary>Gets the current plugin configuration.</summary>
    public PluginConfiguration Configuration => _config();

    /// <summary>Gets a value indicating whether matches are only recorded, not put in the library.</summary>
    public bool DryRun => _config().DryRun;

    /// <summary>Returns what the given media file is, or null when unknown.</summary>
    /// <param name="path">The media file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="fresh">Ask the server even if an answer for this file is cached.</param>
    /// <param name="purpose">What the file is looked up for, as the lookup log records it; see <see cref="LookupPurpose"/>.</param>
    public async Task<HashMatch?> LookupFileAsync(string path, CancellationToken cancellationToken, bool fresh = false, string purpose = LookupPurpose.Movie)
        => (await LookupAsync(path, cancellationToken, fresh, purpose).ConfigureAwait(false))?.Match;

    /// <summary>
    /// Looks a file up and returns the whole record of it, as the lookup log
    /// keeps it, or null when no valid server URL is set.
    /// </summary>
    /// <param name="path">The media file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="fresh">Ask the server even if an answer for this file is cached.</param>
    /// <param name="purpose">What the file is looked up for; see <see cref="LookupPurpose"/>.</param>
    /// <param name="dryRun">The caller changes nothing whatever the answer, in dry run mode or not.</param>
    internal async Task<LookupEntry?> LookupAsync(string path, CancellationToken cancellationToken, bool fresh = false, string purpose = LookupPurpose.Movie, bool dryRun = false)
    {
        var config = _config();
        if (!TryGetBaseUri(config.GetServerUrl(), out var baseUri))
        {
            _logger.LogDebug("Holotype has no valid server URL configured; skipping {Path}", path);
            return null;
        }

        // Every file that gets this far is recorded, however its lookup ends.
        var entry = new LookupEntry { Path = path, Purpose = purpose, DryRun = dryRun || config.DryRun ? true : null };
        HashMatch? found = null;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                throw new FileNotFoundException("the file does not exist", path);
            }

            var stored = await GetStoredVersionsAsync(baseUri, file.Length, config.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            foreach (var algorithm in _algorithms)
            {
                // No entry on the server was made with this version: do not read the file for it.
                if (stored is not null && !stored.Contains(algorithm.Version))
                {
                    continue;
                }

                var (hash, size) = await GetHashAsync(path, algorithm, cancellationToken).ConfigureAwait(false);
                entry.Size = size;
                if (hash is null)
                {
                    continue;
                }

                // The first fingerprint computed stands for the file unless a later one matches.
                if (entry.Hash is null)
                {
                    (entry.Hash, entry.HashVersion) = (hash, algorithm.Version);
                }

                var (match, cached) = await ResolveAsync(baseUri, algorithm, hash, config.RequestTimeoutSeconds, fresh, cancellationToken).ConfigureAwait(false);
                entry.Cached = cached;
                if (match is not null)
                {
                    (entry.Hash, entry.HashVersion) = (hash, algorithm.Version);
                    found = match;
                    break;
                }
            }

            entry.Outcome = found is not null ? LookupOutcome.Matched : entry.Hash is null ? LookupOutcome.TooSmall : LookupOutcome.NotFound;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (entry.Outcome, entry.Error) = (LookupOutcome.Unreadable, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                   && !cancellationToken.IsCancellationRequested)
        {
            // Not cached: the server may be back for the next file.
            (entry.Outcome, entry.Error) = (LookupOutcome.Failed, ex.Message);
        }

        Record(entry, found);
        return entry;
    }

    /// <summary>Adds what the library says of the file to a lookup and records it. Never throws.</summary>
    private void Record(LookupEntry entry, HashMatch? match)
    {
        entry.Time = DateTime.UtcNow;
        entry.Match = match;
        try
        {
            entry.Library = _library(entry.Path);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not read the library's item for {Path}: {Message}", entry.Path, ex.Message);
        }

        entry.Verdict = LookupVerdict.Of(match, entry.Library);
        if (_lookupLog is not null)
        {
            _lookupLog.Write(entry);
        }
        else if (match is not null)
        {
            _logger.LogInformation("Hash match for {Path}: {Kind} {ImdbId} \"{Title}\"", entry.Path, match.Kind, match.ImdbId, match.Title);
        }
    }

    private async Task<(HashMatch? Match, bool Cached)> ResolveAsync(Uri baseUri, HashAlgorithm algorithm, string hash, int timeoutSeconds, bool fresh, CancellationToken cancellationToken)
    {
        var key = (algorithm.Version, hash);
        if (!fresh && _matches.TryGetValue(key, out var cached) && cached.Expires > DateTime.UtcNow)
        {
            return (cached.Match, true);
        }

        var match = await QueryAsync(baseUri, algorithm, hash, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (_matches.Count >= MaxCacheEntries)
        {
            _matches.Clear();
        }

        _matches[key] = (DateTime.UtcNow + _matchTtl, match);
        return (match, false);
    }

    /// <summary>
    /// Asks the server which algorithm versions it has entries for, so that a
    /// file is not read once per version when only one of them can match.
    /// Returns null (try every version) when there is nothing to choose between,
    /// as for a file too small for all versions but one, or the server cannot say.
    /// </summary>
    private async Task<HashSet<int>?> GetStoredVersionsAsync(Uri baseUri, long fileSize, int timeoutSeconds, CancellationToken cancellationToken)
    {
        if (_algorithms.Count(a => fileSize >= a.MinFileBytes) < 2)
        {
            return null;
        }

        if (_storedVersions is { } known && known.Server == baseUri && known.Expires > DateTime.UtcNow)
        {
            return known.Versions;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 120)));
            using var response = await GetAsync(baseUri, "info", timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var info = await response.Content.ReadFromJsonAsync<ServerInfo>(timeout.Token).ConfigureAwait(false);
            if (info?.StoredVersions is null)
            {
                return null;
            }

            var versions = new HashSet<int>(info.StoredVersions);
            _storedVersions = (DateTime.UtcNow + _matchTtl, baseUri, versions);
            return versions;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                   && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Could not read the server's stored hash versions: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>Forgets which algorithm versions the server has entries for: the next lookup of a large file asks again.</summary>
    internal void ForgetStoredVersions() => _storedVersions = null;

    internal static bool TryGetBaseUri(string? serverUrl, out Uri baseUri)
    {
        baseUri = null!;
        if (string.IsNullOrWhiteSpace(serverUrl)
            || !Uri.TryCreate(serverUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        baseUri = uri;
        return true;
    }

    /// <summary>Fingerprints a file, or returns null for one too small; with the file's size either way.</summary>
    private async Task<(string? Hash, long Size)> GetHashAsync(string path, HashAlgorithm algorithm, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            throw new FileNotFoundException("the file does not exist", path);
        }

        var (size, modified) = (file.Length, file.LastWriteTimeUtc);
        var key = (path, algorithm.Version);
        if (_hashes.TryGetValue(key, out var known) && known.Size == size && known.Modified == modified)
        {
            return (known.Hash, size);
        }

        var hash = await algorithm.HashFileAsync(path, cancellationToken).ConfigureAwait(false);
        if (hash is null)
        {
            return (null, size);
        }

        if (_hashes.Count >= MaxCacheEntries)
        {
            _hashes.Clear();
        }

        _hashes[key] = (size, modified, hash);
        return (hash, size);
    }

    private async Task<HashMatch?> QueryAsync(Uri baseUri, HashAlgorithm algorithm, string hash, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 120)));

        using var response = await GetAsync(baseUri, "lookup/" + hash + "?v=" + algorithm.Version.ToString(CultureInfo.InvariantCulture), timeout.Token)
            .ConfigureAwait(false);

        // 400: the server does not take fingerprints of this version, as one
        // older than the version does not. It has none of them either.
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var match = await response.Content.ReadFromJsonAsync<HashMatch>(timeout.Token).ConfigureAwait(false);
        if (match is null || string.IsNullOrEmpty(match.ImdbId) || !new[] { HashMatch.KindMovie, HashMatch.KindEpisode }.Contains(match.Kind))
        {
            throw new System.Text.Json.JsonException("Unexpected lookup response.");
        }

        return match;
    }

    /// <summary>
    /// Asks the server for a path of its API, which is under v1/. A server from
    /// before December 2026 has it under api/v1/ only, where every server has it
    /// too: such a server is asked again there, and from then on.
    /// </summary>
    private async Task<HttpResponseMessage> GetAsync(Uri baseUri, string path, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        if (_serverUnderApi != baseUri)
        {
            var response = await client.GetAsync(new Uri(baseUri, "v1/" + path), HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            // The server's own 404s, for a hash it does not know, are JSON; one
            // for a path it does not have is not.
            if (response.StatusCode != HttpStatusCode.NotFound || response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                return response;
            }

            response.Dispose();
            _serverUnderApi = baseUri;
            _logger.LogInformation("{Server} answers under api/v1/ only: it is a Holotype server from before December 2026", baseUri);
        }

        return await client.GetAsync(new Uri(baseUri, "api/v1/" + path), HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed class ServerInfo
    {
        [System.Text.Json.Serialization.JsonPropertyName("storedVersions")]
        public int[]? StoredVersions { get; set; }
    }
}
