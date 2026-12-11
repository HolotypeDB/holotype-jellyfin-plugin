using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Api;
using Jellyfin.Plugin.Holotype.Configuration;
using Jellyfin.Plugin.Holotype.Matching;
using Jellyfin.Plugin.Holotype.ScheduledTasks;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Holotype.Tests;

public sealed class DifferencesTests : IDisposable
{
    private const string RightImdb = "tt0850978";
    private const string RightTmdb = "46083";
    private const string WrongTmdb = "61789";

    private readonly string _dir = Directory.CreateTempSubdirectory("holotype-test-").FullName;
    private readonly PluginConfiguration _config = new();
    private readonly List<ItemLookupInfo> _asked = new();
    private DateTime _now = new(2026, 12, 11, 4, 0, 0, DateTimeKind.Utc);

    public DifferencesTests()
    {
        // What TMDb has: the right show for its IMDb id, and the show a title search once found.
        Answers[ItemKind.Series + ":imdb:" + RightImdb] = [Result(RightTmdb, "Not Born Beautiful", 2005, RightImdb)];
        Answers[ItemKind.Series + ":tmdb:" + RightTmdb] = [Result(RightTmdb, "Not Born Beautiful", 2005)];
        Answers[ItemKind.Series + ":tmdb:" + WrongTmdb] = [Result(WrongTmdb, "WWII in HD", 2009)];
    }

    /// <summary>Gets what the fake TMDb answers, by kind, provider and id; anything else finds nothing.</summary>
    private Dictionary<string, RemoteSearchResult[]> Answers { get; } = new();

    private bool TmdbFails { get; set; }

    public void Dispose() => Directory.Delete(_dir, true);

    private static RemoteSearchResult Result(string tmdbId, string name, int year, string? imdbId = null)
    {
        var result = new RemoteSearchResult { Name = name, ProductionYear = year };
        result.SetProviderId(MetadataProvider.Tmdb, tmdbId);
        if (imdbId is not null)
        {
            result.SetProviderId(MetadataProvider.Imdb, imdbId);
        }

        return result;
    }

    private TmdbLookup Tmdb() => new(
        Path.Combine(_dir, "tmdb.json"),
        (kind, info, _) =>
        {
            _asked.Add(info);
            if (TmdbFails)
            {
                throw new InvalidOperationException("TMDb is down");
            }

            var (provider, id) = info.ProviderIds.Single();
            return Task.FromResult<IEnumerable<RemoteSearchResult>>(Answers.GetValueOrDefault(kind + ":" + provider.ToLowerInvariant() + ":" + id) ?? []);
        },
        () => _now,
        NullLogger.Instance);

    private DifferenceStore Store() => new(Path.Combine(_dir, "differences.json"), () => _now, NullLogger.Instance);

    private DifferenceChecker Checker(DifferenceStore store) => new(Tmdb(), store, () => _config, NullLogger.Instance);

    private static Series Show(string? imdb, string? tmdb, string? tvdb = null)
    {
        var series = new Series { Id = Guid.NewGuid(), Name = "WWII in HD", ProductionYear = 2009, Path = "/tv/Не родись красивой HD" };
        foreach (var (provider, id) in new[] { (MetadataProvider.Imdb, imdb), (MetadataProvider.Tmdb, tmdb), (MetadataProvider.Tvdb, tvdb) })
        {
            if (id is not null)
            {
                series.SetProviderId(provider, id);
            }
        }

        return series;
    }

    private static HashMatch Match(string imdb = RightImdb) => new() { Kind = HashMatch.KindEpisode, ImdbId = imdb, Title = "Не родись красивой", Year = 2005, Season = 1, Episode = 5 };

    private static Difference Found(Guid itemId, string? libraryTmdb = WrongTmdb, string? holotypeTmdb = RightTmdb) => new()
    {
        ItemId = itemId,
        Kind = ItemKind.Series,
        Library = new LibraryIdentity { ImdbId = RightImdb, TmdbId = libraryTmdb },
        Holotype = new HolotypeIdentity { ImdbId = RightImdb, TmdbId = holotypeTmdb },
    };

    [Theory]
    [InlineData(null, null, RightTmdb, false)] // Jellyfin has nothing to compare
    [InlineData(RightImdb, null, RightTmdb, false)]
    [InlineData(RightImdb, RightTmdb, RightTmdb, false)]
    [InlineData(" TT0850978 ", RightTmdb, RightTmdb, false)] // written otherwise, the same id
    [InlineData(RightImdb, WrongTmdb, RightTmdb, true)] // the right IMDb id, the TMDb id of a title search
    [InlineData(null, WrongTmdb, RightTmdb, true)]
    [InlineData("tt0000001", null, RightTmdb, true)]
    [InlineData("tt0000001", RightTmdb, null, true)] // TMDb has no entry for the match: the IMDb ids still count
    [InlineData(RightImdb, WrongTmdb, null, false)] // nor can its TMDb id be compared
    [InlineData(null, WrongTmdb, null, false)]
    public void DiffersOnlyInIdsBothSidesHave(string? itemImdb, string? itemTmdb, string? matchTmdb, bool differs)
        => Assert.Equal(differs, Identity.Differs(itemImdb, itemTmdb, RightImdb, matchTmdb));

    [Fact]
    public void IdentifiedMeansAnImdbTmdbOrTvdbId()
    {
        Assert.False(Identity.IsIdentified(Show(null, null)));
        var blank = Show(null, null);
        (blank.ProviderIds["Imdb"], blank.ProviderIds["Tmdb"]) = (" ", string.Empty);
        Assert.False(Identity.IsIdentified(blank));
        Assert.True(Identity.IsIdentified(Show(RightImdb, null)));
        Assert.True(Identity.IsIdentified(Show(null, WrongTmdb)));
        Assert.True(Identity.IsIdentified(Show(null, null, "214071")));

        var other = Show(null, null);
        other.SetProviderId("TvRage", "123");
        Assert.False(Identity.IsIdentified(other));
    }

    [Fact]
    public void IdentifiesAsIdentifyDoesWithTmdbsEntry()
    {
        var choice = Identity.Choice(RightImdb, new TmdbEntry { Id = RightTmdb, Name = "Not Born Beautiful", Year = 2005 }, "Не родись красивой", 2006);
        Assert.Equal("Not Born Beautiful", choice.Name);
        Assert.Equal(2005, choice.ProductionYear);
        Assert.Equal("TheMovieDb", choice.SearchProviderName);

        // In place of every id the item had: a refresh never removes one.
        var ids = Identity.IdsOf(choice);
        Assert.Equal(2, ids.Count);
        Assert.Equal(RightImdb, ids["Imdb"]);
        Assert.Equal(RightTmdb, ids["tmdb"]);

        var options = Identity.IdentifyOptions(null!, choice);
        Assert.Same(choice, options.SearchResult);
        Assert.True(options.ReplaceAllMetadata);
        Assert.True(options.ReplaceAllImages);
        Assert.True(options.RemoveOldMetadata);
        Assert.Equal(MetadataRefreshMode.FullRefresh, options.MetadataRefreshMode);
        Assert.Equal(MetadataRefreshMode.FullRefresh, options.ImageRefreshMode);
    }

    [Fact]
    public void WithoutATmdbEntryIdentifiesByImdbIdAndHolotypesTitle()
    {
        foreach (var none in new[] { null, new TmdbEntry { Asked = DateTime.UtcNow } })
        {
            var choice = Identity.Choice(RightImdb, none, "Не родись красивой", 2005);
            Assert.Equal("Не родись красивой", choice.Name);
            Assert.Equal(2005, choice.ProductionYear);
            Assert.Null(choice.SearchProviderName);
            Assert.Equal(new[] { "Imdb" }, Identity.IdsOf(choice).Keys);
        }
    }

    [Fact]
    public async Task AsksTmdbByImdbIdAloneAndKeepsTheAnswer()
    {
        var tmdb = Tmdb();
        var entry = await tmdb.ForImdbAsync(ItemKind.Series, RightImdb, "ru", CancellationToken.None);
        Assert.Equal((RightTmdb, "Not Born Beautiful", 2005), (entry.Id, entry.Name, entry.Year));

        // Only the IMDb id, and a name no title search finds anything else by.
        var asked = Assert.IsType<SeriesInfo>(Assert.Single(_asked));
        Assert.Equal(RightImdb, asked.GetProviderId(MetadataProvider.Imdb));
        Assert.Single(asked.ProviderIds);
        Assert.Equal(RightImdb, asked.Name);
        Assert.Equal("ru", asked.MetadataLanguage);

        // Kept for a month, in a file another instance reads.
        _now += TimeSpan.FromDays(29);
        Assert.Equal(RightTmdb, (await Tmdb().ForImdbAsync(ItemKind.Series, RightImdb, null, CancellationToken.None)).Id);
        Assert.Single(_asked);

        _now += TimeSpan.FromDays(2);
        Assert.Equal(RightTmdb, (await tmdb.ForImdbAsync(ItemKind.Series, RightImdb, null, CancellationToken.None)).Id);
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public async Task KeepsThatTmdbHasNoEntryForADayAndAFailureNotAtAll()
    {
        var tmdb = Tmdb();
        Assert.Null((await tmdb.ForImdbAsync(ItemKind.Movie, "tt0000001", null, CancellationToken.None)).Id);
        Assert.IsType<MovieInfo>(Assert.Single(_asked));
        _now += TimeSpan.FromHours(23);
        Assert.Null((await tmdb.ForImdbAsync(ItemKind.Movie, "tt0000001", null, CancellationToken.None)).Id);
        Assert.Single(_asked);
        _now += TimeSpan.FromHours(2);
        await tmdb.ForImdbAsync(ItemKind.Movie, "tt0000001", null, CancellationToken.None);
        Assert.Equal(2, _asked.Count);

        TmdbFails = true;
        Assert.Null((await tmdb.ForImdbAsync(ItemKind.Movie, "tt0000002", null, CancellationToken.None)).Id);
        TmdbFails = false;
        Answers[ItemKind.Movie + ":imdb:tt0000002"] = [Result("2", "Found Later", 2001)];
        Assert.Equal("2", (await tmdb.ForImdbAsync(ItemKind.Movie, "tt0000002", null, CancellationToken.None)).Id);
    }

    [Fact]
    public async Task AnEntryAskedForByIdIsThatEntry()
    {
        // As when TMDb does not answer for the id and the provider searches by title instead.
        Answers[ItemKind.Movie + ":tmdb:5"] = [Result("6", "Another Film", 1999)];
        Assert.Null((await Tmdb().ForTmdbAsync(ItemKind.Movie, "5", null, CancellationToken.None)).Id);

        var wwii = await Tmdb().ForTmdbAsync(ItemKind.Series, WrongTmdb, null, CancellationToken.None);
        Assert.Equal((WrongTmdb, "WWII in HD", 2009), (wwii.Id, wwii.Name, wwii.Year));
    }

    [Fact]
    public void RecordsADifferenceOnceAndKeepsTheDecision()
    {
        var store = Store();
        var id = Guid.NewGuid();
        Assert.True(store.Record(Found(id)));
        Assert.Equal(DifferenceStatus.Review, store.Get(id)!.Status);
        Assert.Equal(_now, store.Get(id)!.Found);

        _now += TimeSpan.FromDays(1);
        Assert.False(store.Record(Found(id)));
        Assert.True(store.Decide(id, DifferenceStatus.Kept));
        Assert.False(store.Record(Found(id)));
        Assert.Equal(DifferenceStatus.Kept, store.Get(id)!.Status);
        Assert.Equal(_now, store.Get(id)!.Decided);
        Assert.Single(store.List());

        // Either side changing raises it again.
        Assert.True(store.Record(Found(id, libraryTmdb: "1")));
        Assert.Equal(DifferenceStatus.Review, store.Get(id)!.Status);
        Assert.Null(store.Get(id)!.Decided);
        store.Decide(id, DifferenceStatus.Kept);
        Assert.True(store.Record(Found(id, libraryTmdb: "1", holotypeTmdb: "2")));
        Assert.Single(store.List());

        // As read back by another instance.
        store.Decide(id, DifferenceStatus.Kept);
        Assert.Equal(DifferenceStatus.Kept, Store().Get(id)!.Status);

        Assert.False(store.Decide(Guid.NewGuid(), DifferenceStatus.Kept));
        Assert.Throws<ArgumentException>(() => store.Decide(id, "maybe"));
    }

    [Fact]
    public void ClearingDropsWhatIsUndecidedOrKeptAndKeepsWhatWasApplied()
    {
        var store = Store();
        var (review, kept, applied) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var id in new[] { review, kept, applied })
        {
            store.Record(Found(id));
        }

        store.Decide(kept, DifferenceStatus.Kept);
        store.Decide(applied, DifferenceStatus.Applied);
        foreach (var id in new[] { review, kept, applied })
        {
            store.Clear(id);
        }

        Assert.Equal(new[] { applied }, store.List().Select(d => d.ItemId));
    }

    [Fact]
    public void ComparesAnItemAgainWhenItsIdsChangeOrAfterAMonth()
    {
        var store = Store();
        var (id, gone) = (Guid.NewGuid(), Guid.NewGuid());
        var every = TimeSpan.FromDays(30);
        Assert.True(store.IsDue(id, "a", every));
        store.MarkChecked(id, "a");
        store.MarkChecked(gone, "a");
        store.Record(Found(gone));
        Assert.False(store.IsDue(id, "a", every));
        Assert.True(store.IsDue(id, "b", every));
        _now += TimeSpan.FromDays(30);
        Assert.True(store.IsDue(id, "a", every));

        store.Flush();
        var again = Store();
        _now -= TimeSpan.FromDays(1);
        Assert.False(again.IsDue(id, "a", every));

        // Items no longer in the library are forgotten.
        again.KeepOnly(new HashSet<Guid> { id });
        Assert.Empty(again.List());
        Assert.True(again.IsDue(gone, "a", every));
        Assert.False(again.IsDue(id, "a", every));
    }

    [Fact]
    public async Task FindsTheRightImdbIdWithATitleSearchsTmdbId()
    {
        // The series the plugin gave the right IMDb id, which kept the TMDb id of a title search that TMDb looks up first.
        var store = Store();
        var checker = Checker(store);
        var show = Show(RightImdb, WrongTmdb, "999");
        Assert.True(checker.IsDue(show));
        Assert.True(await checker.CheckAsync(show, Match(), "/tv/Не родись красивой HD/s01e05.avi", CancellationToken.None));

        var d = Assert.Single(store.List());
        Assert.Equal((show.Id, ItemKind.Series, "WWII in HD", 2009, show.Path), (d.ItemId, d.Kind, d.Name, d.Year, d.Path));
        Assert.Equal((RightImdb, WrongTmdb, "999", "WWII in HD", 2009), (d.Library.ImdbId, d.Library.TmdbId, d.Library.TvdbId, d.Library.TmdbName, d.Library.TmdbYear));
        Assert.Equal((RightImdb, "Не родись красивой", 2005, RightTmdb, "Not Born Beautiful", 2005), (d.Holotype.ImdbId, d.Holotype.Title, d.Holotype.Year, d.Holotype.TmdbId, d.Holotype.TmdbName, d.Holotype.TmdbYear));
        Assert.Equal("/tv/Не родись красивой HD/s01e05.avi", d.Holotype.File);
        Assert.Equal(DifferenceStatus.Review, d.Status);

        // Once: not due again while its ids stay, and not new when compared anyway.
        Assert.False(checker.IsDue(show));
        Assert.False(await checker.CheckAsync(show, Match(), null, CancellationToken.None));
        Assert.Single(store.List());
    }

    [Fact]
    public async Task NothingIsRecordedWhenNoIdBothSidesHaveDiffers()
    {
        var store = Store();
        var checker = Checker(store);
        var right = Show(RightImdb, RightTmdb);
        Assert.False(await checker.CheckAsync(right, Match(), null, CancellationToken.None));

        // TMDb has no entry for the match: only the IMDb ids can be compared.
        var unknownToTmdb = Show("tt0000009", WrongTmdb);
        Assert.False(await checker.CheckAsync(unknownToTmdb, Match("tt0000009"), null, CancellationToken.None));
        Assert.Empty(store.List());

        // Fixed by hand meanwhile: the difference goes.
        store.Record(Found(right.Id));
        Assert.False(await checker.CheckAsync(right, Match(), null, CancellationToken.None));
        Assert.Empty(store.List());
        Assert.False(checker.IsDue(right));
    }

    [Fact]
    public async Task AnotherImdbIdIsADifferenceWhateverTmdbSays()
    {
        var store = Store();
        TmdbFails = true;
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Some Film", Path = "/movies/film.mkv" };
        movie.SetProviderId(MetadataProvider.Imdb, "tt0000001");
        Assert.True(await Checker(store).CheckAsync(movie, new HashMatch { Kind = HashMatch.KindMovie, ImdbId = "tt0111161" }, movie.Path, CancellationToken.None));
        var d = Assert.Single(store.List());
        Assert.Equal(ItemKind.Movie, d.Kind);
        Assert.Null(d.Holotype.TmdbId);
        Assert.Null(d.Holotype.Title);
    }

    [Fact]
    public void ComparesNothingWhenTurnedOff()
    {
        _config.CheckIdentified = false;
        Assert.False(Checker(Store()).IsDue(Show(RightImdb, WrongTmdb)));
    }

    [Fact]
    public async Task LeavesALockedItemAloneAndUnlisted()
    {
        var store = Store();
        var checker = Checker(store);
        var show = Show(RightImdb, WrongTmdb);
        Assert.True(await checker.CheckAsync(show, Match(), "/tv/Не родись красивой HD/e05.avi", CancellationToken.None));
        Assert.Single(DifferencesController.Listed(store.List(), id => id == show.Id ? show : null));

        // Locked in Jellyfin since: not listed, not compared, and forgotten when it would be.
        show.IsLocked = true;
        Assert.Empty(DifferencesController.Listed(store.List(), id => id == show.Id ? show : null));
        Assert.False(await checker.CheckAsync(show, Match(), "/tv/Не родись красивой HD/e05.avi", CancellationToken.None));
        var never = Show(RightImdb, WrongTmdb);
        Assert.True(checker.IsDue(never));
        never.IsLocked = true;
        Assert.False(checker.IsDue(never));
        Assert.Empty(store.List());
        Assert.True(store.IsDue(show.Id, Identity.Signature(show), TimeSpan.FromDays(30)));
    }

    [Fact]
    public void AnEpisodeOfALockedSeasonOrSeriesIsLeftAloneToo()
    {
        var series = Show(RightImdb, RightTmdb);
        var season = new Season { Id = Guid.NewGuid() };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, SeasonId = season.Id };
        var items = new Dictionary<Guid, BaseItem> { [series.Id] = series, [season.Id] = season };
        BaseItem? Find(Guid id) => items.GetValueOrDefault(id);

        Assert.False(Identity.IsLocked(episode, Find));
        season.IsLocked = true;
        Assert.True(Identity.IsLocked(episode, Find));
        season.IsLocked = false;
        series.IsLocked = true;
        Assert.True(Identity.IsLocked(episode, Find));
        Assert.True(Identity.IsLocked(series, Find));
        series.IsLocked = false;
        episode.IsLocked = true;
        Assert.True(Identity.IsLocked(episode, Find));

        // An episode not yet in the library has no season or series to look at.
        Assert.False(Identity.IsLocked(new Episode(), _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void ListsWhatIsToDecideOnFirst()
    {
        var store = Store();
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            store.Record(Found(id));
            _now += TimeSpan.FromHours(1);
        }

        store.Decide(ids[0], DifferenceStatus.Applied);
        store.Decide(ids[1], DifferenceStatus.Kept);
        Assert.Equal(new[] { ids[3], ids[2], ids[1], ids[0] }, DifferencesController.Ordered(store.List()).Select(d => d.ItemId));
    }

    [Fact]
    public void OnlyAdministratorsSeeAndDecide()
    {
        var authorize = typeof(DifferencesController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal(Policies.RequiresElevation, authorize?.Policy);
        Assert.DoesNotContain(typeof(DifferencesController).GetMethods(), m => m.GetCustomAttribute<AllowAnonymousAttribute>() is not null);
    }

    [Fact]
    public void AnnouncesEachDifferenceOnceWhoeverFoundIt()
    {
        var store = Store();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        store.Record(Found(first));
        store.Record(Found(second));
        store.Decide(second, DifferenceStatus.Kept);
        Assert.Equal(1, store.Announce());
        Assert.Equal(0, store.Announce());

        // Not again when found again or reopened; again when either side changed.
        store.Record(Found(first));
        store.Decide(second, DifferenceStatus.Review);
        Assert.Equal(1, Store().Announce());
        store = Store();
        Assert.Equal(0, store.Announce());
        store.Record(Found(first, libraryTmdb: "1"));
        Assert.Equal(1, store.Announce());
    }

    [Fact]
    public void TellsJellyfinsActivityOncePerRunThatFoundNewOnes()
    {
        Assert.Null(MatchUnidentifiedTask.Notice(0));
        var one = MatchUnidentifiedTask.Notice(1)!;
        Assert.Equal("Holotype: 1 movie or series is identified differently from Holotype", one.Name);
        Assert.Equal("HolotypeDifferences", one.Type);
        Assert.Contains("Dashboard → Plugins → Holotype", one.ShortOverview, StringComparison.Ordinal);
        Assert.Equal("Holotype: 3 movies or series are identified differently from Holotype", MatchUnidentifiedTask.Notice(3)!.Name);
    }
}
