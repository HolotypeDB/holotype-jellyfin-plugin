using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Configuration;
using Jellyfin.Plugin.Holotype.Matching;
using Jellyfin.Plugin.Holotype.Providers;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Holotype.Tests;

public sealed class HashLookupServiceTests : IDisposable
{
    // The fingerprint of the file WriteFile makes of "hello world".
    private const string HelloHash = "6f77206f6cd2d1da";
    private const string HelloV2 = HelloHash + "?v=2";

    // A stand-in for a later algorithm: every file hashes to the same value.
    private static readonly string _v4Hash = new('4', 16);
    private static readonly HashAlgorithm _v4 = new(4, "test4", 4, 0, (_, _, _) => Task.FromResult(_v4Hash));

    private readonly string _dir = Directory.CreateTempSubdirectory("holotype-test-").FullName;
    private readonly FakeHandler _handler = new();
    private readonly PluginConfiguration _config = new() { ServerUrl = "http://hash.test:8080/" };

    public void Dispose() => Directory.Delete(_dir, true);

    private HashLookupService Service(params HashAlgorithm[] algorithms) =>
        new(
            new FakeFactory(_handler),
            NullLogger<HashLookupService>.Instance,
            () => _config,
            algorithms.Length > 0 ? algorithms : FileHasher.Algorithms);

    private string[] LookupRequests() =>
        _handler.Requests.Where(r => r.Contains("/lookup/", StringComparison.Ordinal)).Select(r => r[(r.LastIndexOf('/') + 1)..]).ToArray();

    // Writes a file that starts with the content and is 128 KiB long, the
    // smallest size that has a fingerprint.
    private string WriteFile(string relative, string content = "hello world", int size = 128 * 1024)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        Encoding.UTF8.GetBytes(content).CopyTo(data, 0);
        File.WriteAllBytes(path, data);
        return path;
    }

    // Writes a file of the given size that starts with the content and has
    // nothing else written, so that a large one takes no disk space.
    private string WriteSparseFile(string relative, string content, long size)
    {
        var path = Path.Combine(_dir, relative);
        using (var stream = File.Create(path))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
            stream.SetLength(size);
        }

        return path;
    }

    private static ItemInfo Info(MediaBrowser.Controller.Entities.BaseItem item) => new(item);

    [Fact]
    public async Task ResolvesAndCachesMatch()
    {
        _handler.Responses[HelloV2] = """{"hash":"x","hashVersion":2,"kind":"movie","imdbId":"tt0111161","title":"Some Movie","year":1994,"season":null,"episode":null,"episodeEnd":null,"extra":{"later":"properties"}}""";
        var service = Service();
        var path = WriteFile("movie.mkv");

        var match = await service.LookupFileAsync(path, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Equal("tt0111161", match.ImdbId);
        Assert.Equal(1994, match.Year);
        Assert.Equal(2, match.HashVersion);
        // The algorithm version is part of the question; with a single known
        // algorithm nothing else is asked.
        Assert.Equal("http://hash.test:8080/v1/lookup/" + HelloHash + "?v=2", Assert.Single(_handler.Requests));

        await service.LookupFileAsync(path, CancellationToken.None);
        Assert.Single(_handler.Requests); // second lookup served from cache

        await service.LookupFileAsync(path, CancellationToken.None, fresh: true);
        Assert.Equal(2, _handler.Requests.Count); // unless a fresh answer is asked for
    }

    [Fact]
    public async Task UnknownHashAndServerErrorsAreNoMatch()
    {
        var service = Service();
        Assert.Null(await service.LookupFileAsync(WriteFile("unknown.mkv"), CancellationToken.None)); // 404

        _handler.Fail = true;
        Assert.Null(await service.LookupFileAsync(WriteFile("other.mkv", "different"), CancellationToken.None));
        Assert.Null(await service.LookupFileAsync(Path.Combine(_dir, "missing.mkv"), CancellationToken.None));
        Assert.DoesNotContain(_handler.Requests, r => r.Contains("/api/", StringComparison.Ordinal)); // a 404 of its own is no reason to ask elsewhere
    }

    [Fact]
    public async Task AsksAServerFromBeforeV1UnderApi()
    {
        _handler.UnderApiOnly = true;
        _handler.Info = """{"storedVersions":[4,2]}""";
        _handler.Responses[HelloV2] = """{"hashVersion":2,"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";
        var service = Service(_v4, FileHasher.V2);

        Assert.Equal("tt0111161", (await service.LookupFileAsync(WriteFile("movie.mkv"), CancellationToken.None))?.ImdbId);
        Assert.Equal(
            new[] { "http://hash.test:8080/v1/info", "http://hash.test:8080/api/v1/info" },
            _handler.Requests.Where(r => r.EndsWith("/info", StringComparison.Ordinal)));
        Assert.Equal(new[] { _v4Hash + "?v=4", HelloV2 }, LookupRequests());
        Assert.All(_handler.Requests.Skip(1), r => Assert.StartsWith("http://hash.test:8080/api/v1/", r, StringComparison.Ordinal)); // from then on

        _handler.Requests.Clear();
        Assert.Null(await service.LookupFileAsync(WriteFile("other.mkv", "different"), CancellationToken.None));
        Assert.All(_handler.Requests, r => Assert.StartsWith("http://hash.test:8080/api/v1/lookup/", r, StringComparison.Ordinal));
    }

    [Fact]
    public async Task FilesTooSmallForAFingerprintAreNotLookedUp()
    {
        var service = Service();
        Assert.Null(await service.LookupFileAsync(WriteFile("tiny.mkv", size: (128 * 1024) - 1), CancellationToken.None));
        Assert.Null(await service.LookupFileAsync(WriteFile("empty.mkv", string.Empty, 0), CancellationToken.None));
        Assert.Empty(LookupRequests());
    }

    [Fact]
    public async Task FallsBackToAnOlderAlgorithmVersion()
    {
        // The database was filled before version 4 existed.
        _handler.Info = """{"currentVersion":4,"storedVersions":[4,2]}""";
        _handler.Responses[HelloV2] = """{"hashVersion":2,"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";
        var service = Service(_v4, FileHasher.V2);
        var path = WriteFile("movie.mkv");

        var match = await service.LookupFileAsync(path, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Equal("tt0111161", match.ImdbId);
        Assert.Equal(2, match.HashVersion);
        Assert.Equal(new[] { _v4Hash + "?v=4", HelloV2 }, LookupRequests()); // newest first

        // Both the miss and the hit are cached.
        await service.LookupFileAsync(path, CancellationToken.None);
        Assert.Equal(2, LookupRequests().Length);
    }

    [Fact]
    public async Task NewestAlgorithmVersionWins()
    {
        _handler.Info = """{"storedVersions":[4,2]}""";
        _handler.Responses[_v4Hash + "?v=4"] = """{"hashVersion":4,"kind":"movie","imdbId":"tt0000004","title":"From Version Four"}""";
        _handler.Responses[HelloV2] = """{"hashVersion":2,"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";

        var match = await Service(_v4, FileHasher.V2).LookupFileAsync(WriteFile("movie.mkv"), CancellationToken.None);
        Assert.Equal("tt0000004", match?.ImdbId);
        Assert.Equal(new[] { _v4Hash + "?v=4" }, LookupRequests()); // the old version is not even computed
    }

    [Fact]
    public async Task SkipsAlgorithmVersionsTheServerHasNoEntriesFor()
    {
        _handler.Info = """{"storedVersions":[2]}""";
        _handler.Responses[HelloV2] = """{"hashVersion":2,"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";
        var service = Service(_v4, FileHasher.V2);

        Assert.NotNull(await service.LookupFileAsync(WriteFile("movie.mkv"), CancellationToken.None));
        Assert.Null(await service.LookupFileAsync(WriteFile("other.mkv", "different"), CancellationToken.None));
        Assert.DoesNotContain(LookupRequests(), r => r.EndsWith("?v=4", StringComparison.Ordinal));
        Assert.Single(_handler.Requests, r => r.EndsWith("/v1/info", StringComparison.Ordinal)); // asked once, then cached
    }

    [Fact]
    public async Task TheReportAsksAgainWhichVersionsTheServerHas()
    {
        // Version 4 entries reach the server after it was last asked: the
        // report, started by hand to see what the server says now, finds them.
        _handler.Info = """{"storedVersions":[2]}""";
        var service = Service(_v4, FileHasher.V2);
        var path = WriteFile("movie.mkv");
        Assert.Null(await service.LookupFileAsync(path, CancellationToken.None));

        _handler.Info = """{"storedVersions":[4,2]}""";
        _handler.Responses[_v4Hash + "?v=4"] = """{"hashVersion":4,"kind":"movie","imdbId":"tt0000004"}""";
        var report = await IdentificationReport.BuildAsync(service, new[] { path }, new Progress<double>(), CancellationToken.None);

        Assert.Equal("tt0000004", Assert.Single(report.Entries).Match?.ImdbId);
        Assert.Equal(2, _handler.Requests.Count(r => r.EndsWith("/v1/info", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TriesEveryAlgorithmVersionWhenTheServerCannotSayWhatItStores()
    {
        _handler.Responses[HelloV2] = """{"hashVersion":2,"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";

        Assert.NotNull(await Service(_v4, FileHasher.V2).LookupFileAsync(WriteFile("movie.mkv"), CancellationToken.None)); // info is a 404
        Assert.Equal(new[] { _v4Hash + "?v=4", HelloV2 }, LookupRequests());
    }

    [Fact]
    public async Task LooksALargeFileUpWithVersionThreeWhenVersionTwoFindsNothing()
    {
        // Version 3 entries come from an imported list of files of over 50 MiB.
        _handler.Info = """{"storedVersions":[3,2]}""";
        var path = WriteSparseFile("film.avi", "hello world", 700L * 1024 * 1024);
        var head = new byte[1024 * 1024];
        using (var file = File.OpenRead(path))
        {
            file.ReadExactly(head);
        }

        var sha1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(head));
        _handler.Responses[sha1 + "?v=3"] = """{"hash":"x","hashVersion":3,"kind":"movie","imdbId":"tt0111161","title":"","year":null}""";

        var entry = await Service().LookupAsync(path, CancellationToken.None);
        Assert.NotNull(entry?.Match);
        Assert.Equal("tt0111161", entry.Match.ImdbId);
        Assert.Equal((sha1, 3), (entry.Hash, entry.HashVersion));
        var requests = LookupRequests();
        Assert.Equal(2, requests.Length);
        Assert.EndsWith("?v=2", requests[0], StringComparison.Ordinal); // version 2 first
        Assert.Equal(sha1 + "?v=3", requests[1]);
    }

    [Fact]
    public async Task SmallFilesAreNotLookedUpWithVersionThree()
    {
        // Under 50 MiB only version 2 applies: the server is not even asked
        // which versions it has.
        _handler.Info = """{"storedVersions":[3,2]}""";
        var path = WriteSparseFile("clip.avi", "hello world", (50L * 1024 * 1024) - 1);

        Assert.Null(await Service().LookupFileAsync(path, CancellationToken.None));
        var request = Assert.Single(_handler.Requests);
        Assert.EndsWith("?v=2", request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AServerThatRefusesVersionThreeHasNoMatchForIt()
    {
        // A server older than version 3 says neither which versions it has
        // nor takes a fingerprint of 40 hex digits: the file is unknown to it,
        // not an error.
        var path = WriteSparseFile("film.avi", "hello world", 700L * 1024 * 1024);
        _handler.Refused.Add("?v=3");

        var entry = await Service().LookupAsync(path, CancellationToken.None);
        Assert.NotNull(entry);
        Assert.Null(entry.Match);
        Assert.Equal(LookupOutcome.NotFound, entry.Outcome);
        Assert.Equal(2, entry.HashVersion);
        var requests = LookupRequests();
        Assert.Equal(2, requests.Length);
        Assert.EndsWith("?v=3", requests[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AsksThePublicDatabaseWithoutAServerUrl(string url)
    {
        _config.ServerUrl = url;
        await Service().LookupFileAsync(WriteFile("movie.mkv"), CancellationToken.None);
        Assert.Equal("https://api.holotype.info/v1/lookup/" + HelloV2, Assert.Single(_handler.Requests));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://host/")]
    public async Task DoesNothingWithAnInvalidServerUrl(string url)
    {
        _config.ServerUrl = url;
        Assert.Null(await Service().LookupFileAsync(WriteFile("movie.mkv"), CancellationToken.None));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("""{"kind":"movie","imdbId":"tt0111161","title":"Some Movie","year":1994}""")]
    [InlineData("""{"kind":"movie","imdbId":"tt0111161","title":"","year":null}""")] // the server may know only the IMDb id
    public async Task MovieProviderSetsImdbIdOnly(string answer)
    {
        _handler.Responses[HelloV2] = answer;
        var result = await new HashMovieProvider(Service()).GetMetadata(Info(new Movie { Path = WriteFile("m.mkv") }), null!, CancellationToken.None);

        Assert.True(result.HasMetadata);
        Assert.Equal("tt0111161", result.Item.GetProviderId(MetadataProvider.Imdb));
        Assert.Single(result.Item.ProviderIds);
        Assert.Null(result.Item.Name);
        Assert.Null(result.Item.ProductionYear);
    }

    [Fact]
    public async Task MovieProviderIgnoresEpisodeMatches()
    {
        _handler.Responses[HelloV2] = """{"kind":"episode","imdbId":"tt0903747","title":"Some Show","season":1,"episode":2}""";
        var result = await new HashMovieProvider(Service()).GetMetadata(Info(new Movie { Path = WriteFile("m.mkv") }), null!, CancellationToken.None);
        Assert.False(result.HasMetadata);
    }

    [Fact]
    public async Task EpisodeProviderSetsNumbersButNotTheSeriesId()
    {
        _handler.Responses[HelloV2] = """{"kind":"episode","imdbId":"tt0903747","title":"Some Show","season":2,"episode":5,"episodeEnd":6}""";
        var result = await new HashEpisodeProvider(Service(), null).GetMetadata(Info(new Episode { Path = WriteFile("e.mkv") }), null!, CancellationToken.None);

        Assert.True(result.HasMetadata);
        Assert.Equal(2, result.Item.ParentIndexNumber);
        Assert.Equal(5, result.Item.IndexNumber);
        Assert.Equal(6, result.Item.IndexNumberEnd);
        Assert.Empty(result.Item.ProviderIds);
    }

    [Fact]
    public async Task SeriesProviderIdentifiesFolderThroughItsEpisodes()
    {
        WriteFile("Show/Season 1/a-unknown.mkv", "unknown content");
        WriteFile("Show/Season 1/b-known.mkv");
        WriteFile("Show/Season 1/b-known.sample.mkv");
        WriteFile("Show/Season 1/b-known.srt");
        _handler.Responses[HelloV2] = """{"kind":"episode","imdbId":"tt0903747","title":"Some Show","year":2008,"season":1,"episode":2}""";

        var files = HashSeriesProvider.FindEpisodeFiles(Path.Combine(_dir, "Show"));
        Assert.Equal(new[] { "a-unknown.mkv", "b-known.mkv" }, files.Select(Path.GetFileName));

        var provider = new HashSeriesProvider(Service());
        var info = Info(new Series { Path = Path.Combine(_dir, "Show") });
        var result = await provider.GetMetadata(info, null!, CancellationToken.None);
        Assert.True(result.HasMetadata);
        Assert.Equal("tt0903747", result.Item.GetProviderId(MetadataProvider.Imdb));
        Assert.Single(result.Item.ProviderIds);
        Assert.Null(result.Item.Name);
        Assert.Null(result.Item.ProductionYear);

        _config.SeriesProbeFiles = 1; // only the unknown file is tried
        result = await provider.GetMetadata(info, null!, CancellationToken.None);
        Assert.False(result.HasMetadata);
    }

    [Fact]
    public async Task InADryRunTheReadersLookUpButReturnNothing()
    {
        _config.DryRun = true;
        _handler.Responses[HelloV2] = """{"kind":"movie","imdbId":"tt0111161","title":"Some Movie","year":1994}""";
        var movie = await new HashMovieProvider(Service()).GetMetadata(Info(new Movie { Path = WriteFile("m.mkv") }), null!, CancellationToken.None);
        Assert.False(movie.HasMetadata);
        Assert.Single(LookupRequests()); // asked all the same

        _handler.Responses[HelloV2] = """{"kind":"episode","imdbId":"tt0903747","title":"Some Show","season":2,"episode":5}""";
        var episode = await new HashEpisodeProvider(Service(), null).GetMetadata(Info(new Episode { Path = WriteFile("e.mkv") }), null!, CancellationToken.None);
        Assert.False(episode.HasMetadata);

        WriteFile("Show/Season 1/e01.mkv");
        var series = await new HashSeriesProvider(Service()).GetMetadata(Info(new Series { Path = Path.Combine(_dir, "Show") }), null!, CancellationToken.None);
        Assert.False(series.HasMetadata);
        Assert.Equal(3, LookupRequests().Length);

        _config.DryRun = false;
        Assert.True((await new HashEpisodeProvider(Service(), null).GetMetadata(Info(new Episode { Path = WriteFile("e.mkv") }), null!, CancellationToken.None)).HasMetadata);
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Dictionary<string, string> Responses { get; } = new();

        public List<string> Requests { get; } = new();

        public bool Fail { get; set; }

        /// <summary>Gets or sets the body of /v1/info; null answers 404.</summary>
        public string? Info { get; set; }

        /// <summary>Gets or sets a value indicating whether the API is under /api/v1/ only, as on a server from before /v1/.</summary>
        public bool UnderApiOnly { get; set; }

        /// <summary>Gets the queries ("?v=3") answered 400, as a server answers a version it does not take.</summary>
        public HashSet<string> Refused { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            if (Fail)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            if (UnderApiOnly && !request.RequestUri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            {
                // A path the server does not have: its 404 is plain text.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found\n") });
            }

            if (Refused.Contains(request.RequestUri.Query))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            }

            // Responses are keyed by "<hash>?v=<version>".
            var key = request.RequestUri.Segments[^1] + request.RequestUri.Query;
            string? json = null;
            var found = key == "info" ? (json = Info) is not null : Responses.TryGetValue(key, out json);
            return Task.FromResult(found
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json!, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":"not found"}""", Encoding.UTF8, "application/json") });
        }
    }
}
