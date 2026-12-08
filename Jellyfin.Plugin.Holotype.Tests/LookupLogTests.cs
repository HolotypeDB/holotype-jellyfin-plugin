using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Api;
using Jellyfin.Plugin.Holotype.Configuration;
using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Holotype.Tests;

public sealed class LookupLogTests : IDisposable
{
    // The fingerprint of the file WriteFile makes of "hello world".
    private const string HelloHash = "6f77206f6cd2d1da";

    private readonly string _dir = Directory.CreateTempSubdirectory("holotype-log-test-").FullName;
    private readonly PluginConfiguration _config = new() { ServerUrl = "http://hash.test:8080/" };
    private readonly Dictionary<string, string> _responses = new();
    private readonly Dictionary<string, LibraryRecord> _library = new();
    private readonly ListLogger<LookupLog> _logger = new();
    private bool _serverDown;

    public void Dispose() => Directory.Delete(_dir, true);

    private string LogDir => Path.Combine(_dir, "data", "holotype");

    private LookupLog Log() => new(LogDir, _logger, () => _config);

    private HashLookupService Service(LookupLog? log = null) =>
        new(
            new Factory(this),
            NullLogger<HashLookupService>.Instance,
            () => _config,
            FileHasher.Algorithms,
            path => _library.GetValueOrDefault(path),
            log ?? Log());

    private string WriteFile(string name, string content = "hello world", int size = 128 * 1024)
    {
        var path = Path.Combine(_dir, name);
        var data = new byte[size];
        Encoding.UTF8.GetBytes(content).CopyTo(data, 0);
        File.WriteAllBytes(path, data);
        return path;
    }

    // Every line of every lookup file, parsed.
    private List<JsonElement> Entries() =>
        Directory.Exists(LogDir)
            ? Directory.GetFiles(LogDir, "lookups-*.jsonl").SelectMany(File.ReadAllLines).Select(l => JsonDocument.Parse(l).RootElement).ToList()
            : new List<JsonElement>();

    [Fact]
    public async Task RecordsAMatchWithWhatTheLibraryHad()
    {
        _responses[HelloHash] = """{"hash":"6f77206f6cd2d1da","hashVersion":2,"kind":"episode","imdbId":"tt0903747","title":"Во все тяжкие","year":2008,"season":2,"episode":5}""";
        var path = WriteFile("e.mkv");
        _library[path] = new LibraryRecord
        {
            ItemId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            Type = "episode",
            Name = "Episode 5",
            SeriesName = "Breaking Bad",
            SeriesImdbId = "tt0903747",
            Season = 1,
            Episode = 5,
        };
        var service = Service();

        Assert.NotNull(await service.LookupFileAsync(path, CancellationToken.None, purpose: LookupPurpose.Episode));
        var entry = Assert.Single(Entries());
        Assert.Equal(path, entry.GetProperty("path").GetString());
        Assert.Equal(128 * 1024, entry.GetProperty("size").GetInt64());
        Assert.Equal("episode", entry.GetProperty("purpose").GetString());
        Assert.Equal("matched", entry.GetProperty("outcome").GetString());
        Assert.Equal(HelloHash, entry.GetProperty("hash").GetString());
        Assert.Equal(2, entry.GetProperty("hashVersion").GetInt32());
        Assert.False(entry.GetProperty("cached").GetBoolean());
        Assert.Equal("tt0903747", entry.GetProperty("match").GetProperty("imdbId").GetString());
        Assert.Equal(2, entry.GetProperty("match").GetProperty("season").GetInt32());
        Assert.Equal("tt0903747", entry.GetProperty("library").GetProperty("seriesImdbId").GetString());
        Assert.Equal(1, entry.GetProperty("library").GetProperty("season").GetInt32());
        // The same series, another season: the match contradicts the library.
        Assert.Equal("different", entry.GetProperty("verdict").GetString());
        Assert.False(entry.TryGetProperty("error", out _)); // what is not known is left out

        // Titles stay readable, and every entry is one line.
        var text = File.ReadAllText(Log().FileFor(DateTime.UtcNow));
        Assert.Contains("Во все тяжкие", text, StringComparison.Ordinal);
        Assert.Single(text.TrimEnd('\n').Split('\n'));

        // In Jellyfin's log too.
        var line = Assert.Single(_logger.Lines, l => l.Message.StartsWith("Hash lookup", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains(path, line.Message, StringComparison.Ordinal);
        Assert.Contains("episode tt0903747 \"Во все тяжкие\" (2008) S02E05", line.Message, StringComparison.Ordinal);
        Assert.Equal(
            $"Hash lookup matched: {path} (hash {HelloHash} v2, for the episode reader) | server: episode tt0903747 \"Во все тяжкие\" (2008) S02E05"
            + " | library: episode \"Episode 5\" of \"Breaking Bad\" S01E05, tt0903747 | the match differs from what the library had",
            line.Message);

        // Asked again within minutes: recorded again, with the answer marked as kept.
        _library[path] = new LibraryRecord { Type = "episode", Name = "file" };
        await service.LookupFileAsync(path, CancellationToken.None, purpose: LookupPurpose.Series);
        var again = Entries()[1];
        Assert.True(again.GetProperty("cached").GetBoolean());
        Assert.Equal("series", again.GetProperty("purpose").GetString());
        Assert.Equal("new", again.GetProperty("verdict").GetString());
        Assert.EndsWith(
            "for the series reader, answer from the plugin's cache) | server: episode tt0903747 \"Во все тяжкие\" (2008) S02E05"
            + " | library: episode \"file\" of no series, no episode number, series without an IMDb id | the match is new to the library",
            _logger.Lines[^1].Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordsEveryOutcome()
    {
        var service = Service();
        var unknown = WriteFile("unknown.mkv", "unknown");
        var tiny = WriteFile("tiny.mkv", size: 1000);
        var missing = Path.Combine(_dir, "missing.mkv");
        _library[unknown] = new LibraryRecord { Type = "movie", Name = "Unknown Film", ImdbId = "tt0000001" };

        await service.LookupFileAsync(unknown, CancellationToken.None);
        await service.LookupFileAsync(tiny, CancellationToken.None);
        await service.LookupFileAsync(missing, CancellationToken.None);
        _serverDown = true;
        await service.LookupFileAsync(WriteFile("other.mkv", "other"), CancellationToken.None, fresh: true);

        var entries = Entries();
        Assert.Equal(new[] { "notFound", "tooSmall", "unreadable", "failed" }, entries.Select(e => e.GetProperty("outcome").GetString()));
        // Without a match there is nothing to compare, but what the library had is kept.
        Assert.False(entries[0].TryGetProperty("verdict", out _));
        Assert.Equal("tt0000001", entries[0].GetProperty("library").GetProperty("imdbId").GetString());
        Assert.False(entries[1].TryGetProperty("hash", out _));
        Assert.Equal(1000, entries[1].GetProperty("size").GetInt64());
        Assert.Equal("the file does not exist", entries[2].GetProperty("error").GetString());
        Assert.True(entries[3].TryGetProperty("hash", out _)); // fingerprinted, the server not reached
        Assert.Contains("500", entries[3].GetProperty("error").GetString(), StringComparison.Ordinal);

        // Problems are warnings in Jellyfin's log; the rest is information.
        var levels = _logger.Lines.Where(l => l.Message.StartsWith("Hash lookup", StringComparison.Ordinal)).Select(l => l.Level);
        Assert.Equal(new[] { LogLevel.Information, LogLevel.Information, LogLevel.Warning, LogLevel.Warning }, levels);
    }

    [Fact]
    public async Task NothingIsRecordedWithoutAValidServer()
    {
        _config.ServerUrl = "not a url";
        await Service().LookupFileAsync(WriteFile("m.mkv"), CancellationToken.None);
        Assert.Empty(Entries());
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task TheFileCanBeTurnedOff()
    {
        _config.WriteLookupLog = false;
        await Service().LookupFileAsync(WriteFile("m.mkv"), CancellationToken.None);
        Assert.False(Directory.Exists(LogDir));
        Assert.Single(_logger.Lines); // Jellyfin's log has it all the same
    }

    [Fact]
    public async Task AFileThatCannotBeWrittenDoesNotStopLookups()
    {
        // A file where the folder should be.
        Directory.CreateDirectory(Path.GetDirectoryName(LogDir)!);
        File.WriteAllText(LogDir, "in the way");
        _responses[HelloHash] = """{"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";
        var service = Service();

        Assert.NotNull(await service.LookupFileAsync(WriteFile("a.mkv"), CancellationToken.None));
        Assert.NotNull(await service.LookupFileAsync(WriteFile("b.mkv"), CancellationToken.None));
        Assert.Single(_logger.Lines, l => l.Message.StartsWith("Holotype cannot write", StringComparison.Ordinal)); // said once
    }

    [Fact]
    public async Task ALibraryThatCannotBeReadDoesNotStopLookups()
    {
        _responses[HelloHash] = """{"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";
        var service = new HashLookupService(
            new Factory(this),
            NullLogger<HashLookupService>.Instance,
            () => _config,
            FileHasher.Algorithms,
            _ => throw new InvalidOperationException("database is locked"),
            Log());

        Assert.NotNull(await service.LookupFileAsync(WriteFile("m.mkv"), CancellationToken.None));
        var entry = Assert.Single(Entries());
        Assert.False(entry.TryGetProperty("library", out _));
        Assert.Equal("new", entry.GetProperty("verdict").GetString());
    }

    [Theory]
    // Movies, by their IMDb id.
    [InlineData("movie", "tt1", null, null, null, "movie", "tt1", null, null, "same")]
    [InlineData("movie", null, null, null, null, "movie", "tt1", null, null, "new")]
    [InlineData("movie", "tt2", null, null, null, "movie", "tt1", null, null, "different")]
    [InlineData("movie", "TT1", null, null, null, "movie", "tt1", null, null, "same")]
    [InlineData("video", "tt1", null, null, null, "movie", "tt1", null, null, "same")]
    [InlineData("episode", null, "tt1", 1, 1, "movie", "tt1", null, null, "different")]
    // Episodes, by their series' IMDb id and their numbers.
    [InlineData("episode", null, "tt9", 2, 5, "episode", "tt9", 2, 5, "same")]
    [InlineData("episode", null, null, 2, 5, "episode", "tt9", 2, 5, "new")]
    [InlineData("episode", null, "tt9", null, null, "episode", "tt9", 2, 5, "new")]
    [InlineData("episode", null, "tt8", null, null, "episode", "tt9", 2, 5, "different")]
    [InlineData("episode", null, "tt9", 2, 6, "episode", "tt9", 2, 5, "different")]
    [InlineData("movie", "tt9", null, null, null, "episode", "tt9", 2, 5, "different")]
    public void ComparesAMatchWithTheLibrary(
        string type, string? imdb, string? seriesImdb, int? season, int? episode,
        string kind, string matchImdb, int? matchSeason, int? matchEpisode, string want)
    {
        var library = new LibraryRecord { Type = type, ImdbId = imdb, SeriesImdbId = seriesImdb, Season = season, Episode = episode };
        var match = new HashMatch { Kind = kind, ImdbId = matchImdb, Season = matchSeason, Episode = matchEpisode };
        Assert.Equal(want, LookupVerdict.Of(match, library));
    }

    [Fact]
    public void NoMatchIsNoVerdictAndNoItemMakesItNew()
    {
        Assert.Null(LookupVerdict.Of(null, new LibraryRecord { Type = "movie", ImdbId = "tt1" }));
        Assert.Equal("new", LookupVerdict.Of(new HashMatch { Kind = "movie", ImdbId = "tt1" }, null));
    }

    [Fact]
    public void DescribesLibraryItems()
    {
        Assert.Null(LibraryRecord.Of(null, _ => null));

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Some Movie", ProductionYear = 1994 };
        movie.SetProviderId(MetadataProvider.Imdb, "tt0111161");
        movie.SetProviderId(MetadataProvider.Tmdb, "278");
        var record = LibraryRecord.Of(movie, _ => null)!;
        Assert.Equal(("movie", "Some Movie", 1994, "tt0111161"), (record.Type, record.Name, record.Year, record.ImdbId));
        Assert.Equal("278", record.ProviderIds!["Tmdb"]);
        Assert.Null(record.SeriesImdbId);

        var series = new Series { Id = Guid.NewGuid(), Name = "Some Show" };
        series.SetProviderId(MetadataProvider.Imdb, "tt0903747");
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Pilot", SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1 };
        record = LibraryRecord.Of(episode, id => id == series.Id ? series : null)!;
        Assert.Equal(("episode", "Pilot", "Some Show", "tt0903747", 1, 1), (record.Type, record.Name, record.SeriesName, record.SeriesImdbId, record.Season, record.Episode));
        Assert.Null(record.ImdbId);
        Assert.Null(record.ProviderIds);

        // An episode not yet placed in a series.
        record = LibraryRecord.Of(new Episode { Id = Guid.NewGuid(), Name = "Loose" }, _ => throw new InvalidOperationException("not asked"))!;
        Assert.Null(record.SeriesImdbId);
    }

    [Fact]
    public void WritesOneFilePerMonth()
    {
        var log = Log();
        Assert.Equal(Path.Combine(LogDir, "lookups-2026-12.jsonl"), log.FileFor(new DateTime(2026, 12, 31, 23, 59, 0, DateTimeKind.Utc)));
        Assert.Equal(Path.Combine(LogDir, "lookups-2027-01.jsonl"), log.FileFor(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public async Task ConcurrentLookupsWriteWholeLines()
    {
        _responses[HelloHash] = """{"kind":"movie","imdbId":"tt0111161","title":"Some Movie"}""";
        var service = Service();
        var files = Enumerable.Range(0, 40).Select(i => WriteFile($"m{i}.mkv")).ToArray();
        await Task.WhenAll(files.Select(f => Task.Run(() => service.LookupFileAsync(f, CancellationToken.None, fresh: true))));
        Assert.Equal(files.Order(), Entries().Select(e => e.GetProperty("path").GetString()).Order());
    }

    [Fact]
    public async Task DryRunLookupsAreMarked()
    {
        _responses[HelloHash] = """{"kind":"movie","imdbId":"tt0111161","title":"Some Movie","year":1994}""";
        var path = WriteFile("m.mkv");
        var service = Service();

        _config.DryRun = true;
        Assert.NotNull(await service.LookupFileAsync(path, CancellationToken.None)); // the answer is still there
        _config.DryRun = false;
        await service.LookupFileAsync(path, CancellationToken.None);

        var entries = Entries();
        Assert.True(entries[0].GetProperty("dryRun").GetBoolean());
        Assert.False(entries[1].TryGetProperty("dryRun", out _));
        var lines = _logger.Lines.Where(l => l.Message.StartsWith("Hash lookup", StringComparison.Ordinal)).ToList();
        Assert.Contains("for the movie reader, dry run: nothing changed) | server: movie tt0111161", lines[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("dry run", lines[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReportListsHowEveryFileWouldBeIdentified()
    {
        _responses[HelloHash] = """{"kind":"movie","imdbId":"tt0111161","title":"The Shawshank Redemption","year":1994}""";
        var known = WriteFile("a-known.mkv");
        var unknown = WriteFile("b-unknown.mkv", "unknown");
        var tiny = WriteFile("c-tiny.mkv", size: 1000);
        var missing = Path.Combine(_dir, "d-missing.mkv");
        _library[known] = new LibraryRecord { Type = "movie", Name = "Rita Hayworth", ImdbId = "tt0000002" };

        var report = await IdentificationReport.BuildAsync(Service(), new[] { known, unknown, tiny, missing }, new SyncProgress(_ => { }), CancellationToken.None);

        Assert.True(report.Complete);
        Assert.Equal(4, report.Files);
        Assert.Equal("http://hash.test:8080/", report.Server);
        Assert.Equal(new[] { known, unknown, tiny, missing }, report.Entries.Select(e => e.Path));
        Assert.All(report.Entries, e => Assert.Equal((LookupPurpose.Report, true), (e.Purpose, e.DryRun)));
        Assert.Equal(
            new Dictionary<string, int> { ["matched"] = 1, ["notFound"] = 1, ["tooSmall"] = 1, ["unreadable"] = 1 },
            report.Outcomes);
        Assert.Equal(new Dictionary<string, int> { ["different"] = 1 }, report.Verdicts);
        Assert.Equal("tt0000002", report.Entries[0].Library!.ImdbId);
        Assert.Equal(
            "4 of 4 files looked up: 1 known (0 as the library has them, 0 new to it, 1 different from it), 1 unknown, 2 not asked",
            ReportStore.Summary(report));

        // Every lookup is in the lookup log as well, marked as changing nothing.
        Assert.Equal(4, Entries().Count(e => e.GetProperty("purpose").GetString() == "report" && e.GetProperty("dryRun").GetBoolean()));
        Assert.Contains(_logger.Lines, l => l.Message.Contains("for the task that identifies every file, dry run: nothing changed", StringComparison.Ordinal));

        // Kept for the settings page, and served to it.
        var store = new ReportStore(LogDir);
        var controller = new ReportController(store) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        Assert.IsType<NotFoundResult>(controller.GetReport());
        store.Save(report);
        var kept = store.Load()!;
        Assert.Equal(report.Outcomes, kept.Outcomes);
        Assert.Equal("The Shawshank Redemption", kept.Entries[0].Match!.Title);
        Assert.False(File.Exists(store.FilePath + ".tmp"));
        var served = Assert.IsType<PhysicalFileResult>(controller.GetReport());
        Assert.Equal((store.FilePath, "application/json"), (served.FileName, served.ContentType));
        // Never kept by the browser, which would show the list from before the next run.
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task TheReportEndsWhereTheTaskWasStopped()
    {
        var files = new[] { WriteFile("a.mkv", "a"), WriteFile("b.mkv", "b"), WriteFile("c.mkv", "c") };
        using var stop = new CancellationTokenSource();

        var report = await IdentificationReport.BuildAsync(Service(), files, new SyncProgress(_ => stop.Cancel()), stop.Token);

        Assert.False(report.Complete);
        Assert.Equal(3, report.Files);
        Assert.Equal(files[0], Assert.Single(report.Entries).Path);
        Assert.StartsWith("1 of 3 files looked up (stopped before the end): ", ReportStore.Summary(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReportNeedsAValidServer()
    {
        _config.ServerUrl = "not a url";
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => IdentificationReport.BuildAsync(Service(), new[] { WriteFile("a.mkv") }, new SyncProgress(_ => { }), CancellationToken.None));
    }

    // Reports at once, where Progress<T> would post to the thread pool.
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class Factory(LookupLogTests test) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(test), disposeHandler: true);
    }

    private sealed class Handler(LookupLogTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (test._serverDown)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            var hash = request.RequestUri!.Segments[^1];
            lock (test._responses)
            {
                return Task.FromResult(test._responses.TryGetValue(hash, out var json)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
