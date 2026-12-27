using System.Reflection;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

/// <summary>Rolling Shows and Movies for titles Sonarr and Radarr don't have.</summary>
[TestClass]
public class JellyfinOnlyTests : TempFolderTest
{
    /// <summary>Answers the named methods; everything else gets an empty answer.</summary>
    public class Stub : DispatchProxy
    {
        public Dictionary<string, Func<object?[], object?>> Answers { get; } = [];

        public List<string> Calls { get; } = [];

        public static (T Fake, Stub Stub) Of<T>() where T : class
        {
            var fake = Create<T, Stub>();

            return (fake, (Stub)(object)fake);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);

            if (Answers.TryGetValue(method.Name, out var answer))
            {
                return answer(args ?? []);
            }

            var type = method.ReturnType;

            if (type == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var result = type.GetGenericArguments()[0];

                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result).Invoke(null, [Empty(result)]);
            }

            return type == typeof(void) ? null : Empty(type);
        }

        private static object? Empty(Type type) =>
            type.IsValueType ? Activator.CreateInstance(type)
            : type.IsGenericType && type.GetGenericArguments().Length == 1 ? Array.CreateInstance(type.GetGenericArguments()[0], 0) is var array && type.IsInstanceOfType(array) ? array : Activator.CreateInstance(type)
            : null;
    }

    private readonly List<JellyfinFileItem> _shows = [];
    private readonly List<JellyfinFileItem> _episodes = [];
    private readonly List<JellyfinFileItem> _movies = [];
    private readonly List<SonarrShow> _sonarrShows = [];
    private readonly List<ArrKnownTitle> _radarrMovies = [];
    private readonly List<WatchRecord> _records = [];
    private readonly List<string> _watchedEpisodes = [];

    private Stub _sonarr = null!;
    private Stub _arr = null!;
    private Stub _radarr = null!;
    private bool _jellyfinIsSetUp;

    private string Library => Path.Combine(Folder, "Films");

    private string Downloads => Path.Combine(Folder, "Torrents");

    private DriveSettings Settings =>
        new(new SimplifiarrSettings { DriveProfiles = [new DriveProfile { Name = "D", DownloadPath = Downloads, MovieLibraryPath = Library }], JellyfinUrl = _jellyfinIsSetUp ? "http://jellyfin.example.org" : string.Empty, JellyfinApiKey = _jellyfinIsSetUp ? "test" : string.Empty });

    private string FileAt(params string[] parts)
    {
        var path = Path.Combine([Folder, .. parts]);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, path);

        return path;
    }

    private JellyfinFileItem AddMovie(string id, string name, string path, string tmdb = "")
    {
        var movie = new JellyfinFileItem(id, name, path, 1983, AddedUtc: DateTime.UtcNow.AddYears(-1), TmdbId: tmdb) { Files = [path] };
        _movies.Add(movie);
        _records.Add(new WatchRecord { Path = path, WatchedOn = { ["Sam"] = DateTime.UtcNow.AddDays(-30) }, StartedBy = ["Sam"] });

        return movie;
    }

    private (JellyfinOnlyService Service, IJellyfinClient Jellyfin, ISonarrShowClient Sonarr, IRadarrMovieClient Radarr) Build()
    {
        var (jellyfin, jellyfinStub) = Stub.Of<IJellyfinClient>();
        var (sonarr, sonarrStub) = Stub.Of<ISonarrShowClient>();
        var (radarr, radarrStub) = Stub.Of<IRadarrMovieClient>();

        jellyfinStub.Answers[nameof(IJellyfinClient.GetFileItemsAsync)] = args =>
            Task.FromResult<IReadOnlyList<JellyfinFileItem>>((args[0] as string) switch { "Series" => _shows, "Episode" => _episodes, _ => _movies });
        jellyfinStub.Answers[nameof(IJellyfinClient.GetLibraryFoldersAsync)] = _ => Task.FromResult<IReadOnlyList<string>>([Library]);
        jellyfinStub.Answers[nameof(IJellyfinClient.GetLibraryItemsAsync)] = _ =>
            Task.FromResult<IReadOnlyList<JellyfinItem>>(_movies.Select(movie => new JellyfinItem(movie.Id, movie.Name, "Movie", movie.Path)).ToList());
        jellyfinStub.Answers[nameof(IJellyfinClient.GetUsersAsync)] = _ => Task.FromResult<IReadOnlyList<(string Id, string Name)>>([("sam", "Sam")]);
        jellyfinStub.Answers[nameof(IJellyfinClient.GetWatchedEpisodePathsAsync)] = _ => Task.FromResult<IReadOnlyList<string>>(_watchedEpisodes);
        sonarrStub.Answers[nameof(ISonarrShowClient.GetShowsAsync)] = _ => Task.FromResult<IReadOnlyList<SonarrShow>>(_sonarrShows);
        radarrStub.Answers[nameof(IRadarrMovieClient.GetKnownMoviesAsync)] = _ => Task.FromResult<IReadOnlyList<ArrKnownTitle>>(_radarrMovies);

        _sonarr = sonarrStub;
        _radarr = radarrStub;

        return (new JellyfinOnlyService(jellyfin, sonarr, radarr, Settings), jellyfin, sonarr, radarr);
    }

    private RollingMovieService MovieService()
    {
        var (only, _, _, radarr) = Build();
        var (arr, arrStub) = Stub.Of<IArrPathService>();
        var (watch, watchStub) = Stub.Of<IWatchHistoryService>();

        watchStub.Answers["get_Records"] = _ => _records;
        _arr = arrStub;

        return new RollingMovieService(
            radarr, arr, watch, Stub.Of<ISeerrClient>().Fake, Stub.Of<IIgnoredItemsService>().Fake, Stub.Of<IStorageService>().Fake,
            new FakeTorrentClient(), Stub.Of<IRollingShowService>().Fake, Settings, new HistoryService(Settings), only)
        {
            DeleteFolder = (path, _) =>
            {
                if (Directory.Exists(path)) { Directory.Delete(path, true); } else { File.Delete(path); }
                return Task.FromResult<string?>(string.Empty);
            }
        };
    }

    [TestMethod]
    public async Task Only_shows_sonarr_does_not_have_are_listed()
    {
        _shows.Add(new JellyfinFileItem("a", "Low Tide", Path.GetDirectoryName(FileAt("TV", "Low Tide", "1.mkv"))!));
        _shows.Add(new JellyfinFileItem("b", "Pier", Path.GetDirectoryName(FileAt("TV", "Pier", "1.mkv"))!, TvdbId: "7"));
        _shows.Add(new JellyfinFileItem("c", "Gulls", Path.GetDirectoryName(FileAt("TV", "Gulls", "1.mkv"))!));
        _shows.Add(new JellyfinFileItem("d", "Night Shift", Path.GetDirectoryName(FileAt("Torrents", "Night Shift", "1.mkv"))!));
        _shows.Add(new JellyfinFileItem("e", "Lantern Bay", Path.Combine(Folder, "TV", "Lantern Bay")));

        _sonarrShows.Add(new SonarrShow(1, "The Pier", "/tv/The Pier", TvdbId: "7"));
        _sonarrShows.Add(new SonarrShow(2, "Gulls", "/tv/Gulls"));

        var shows = await Build().Service.GetShowsAsync();

        Assert.AreEqual("Low Tide", shows.Single().Title, "Not the ones Sonarr has (by id or folder name), in a downloads folder, or not on disk.");
    }

    [TestMethod]
    public async Task Nothing_counts_as_only_in_jellyfin_when_sonarr_does_not_answer()
    {
        _shows.Add(new JellyfinFileItem("a", "Low Tide", Path.GetDirectoryName(FileAt("TV", "Low Tide", "1.mkv"))!));

        var (service, _, _, _) = Build();
        _sonarr.Answers[nameof(ISonarrShowClient.GetShowsAsync)] = _ => Task.FromException<IReadOnlyList<SonarrShow>>(new HttpRequestException("down"));

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => service.GetShowsAsync());
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => service.GetEpisodesAsync("a"));
    }

    [TestMethod]
    public async Task Once_watched_deletes_only_watched_episodes_and_never_asks_sonarr()
    {
        var watched = FileAt("TV", "Low Tide", "Season 1950", "1.mkv");
        var unwatched = FileAt("TV", "Low Tide", "Season 1950", "2.mkv");
        var special = FileAt("TV", "Low Tide", "Specials", "1.mkv");
        var show = Path.Combine(Folder, "TV", "Low Tide");
        var aired = new DateTime(1950, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        _shows.Add(new JellyfinFileItem("a", "Low Tide", show));
        _episodes.Add(new JellyfinFileItem("1", "One", watched, Season: 1950, Number: 1, PremieredUtc: aired));
        _episodes.Add(new JellyfinFileItem("2", "Two", unwatched, Season: 1950, Number: 2, PremieredUtc: aired));
        _episodes.Add(new JellyfinFileItem("3", "Extra", special, Season: 0, Number: 1, PremieredUtc: aired));
        _watchedEpisodes.AddRange([watched, special]);

        var (only, jellyfin, sonarr, _) = Build();
        var service =
            new RollingShowService(sonarr, jellyfin, Settings, new FakeTorrentClient(), new HistoryService(Settings), only)
            {
                DeleteFile = (path, _) => { File.Delete(path); return Task.FromResult<string?>(string.Empty); }
            };

        var rule = new RollingShowRule { JellyfinId = "a", SeriesTitle = "Low Tide", SeriesPath = show, UnwatchedAfterDays = 30 };
        rule.SetOnceWatched();

        Assert.AreEqual("Keeps each episode until it's been watched", RollingShowPlanner.Describe(rule));

        service.Save(rule);
        await service.RunRuleAsync(rule.Id);

        Assert.IsFalse(File.Exists(watched));
        Assert.IsTrue(File.Exists(unwatched), "However long ago it aired.");
        Assert.IsTrue(File.Exists(special));
        Assert.DoesNotContain(nameof(ISonarrShowClient.UnmonitorAsync), _sonarr.Calls);
        Assert.DoesNotContain(nameof(ISonarrShowClient.RescanAsync), _sonarr.Calls);

        // Added to Sonarr since: the rule stops, rather than let it download again.
        _watchedEpisodes.Add(unwatched);
        _sonarrShows.Add(new SonarrShow(1, "Low Tide", show));

        StringAssert.Contains(await service.RunRuleAsync(rule.Id), "in Sonarr now");
        Assert.IsTrue(File.Exists(unwatched));
    }

    [TestMethod]
    public async Task A_movie_goes_with_its_folder_only_when_the_folder_is_its_own()
    {
        var alone = FileAt("Films", "Low Tide (1983)", "Low Tide.mkv");
        FileAt("Films", "Low Tide (1983)", "Low Tide.srt");
        var pairA = FileAt("Films", "Pier Pack", "Pier.mkv");
        var pairB = FileAt("Films", "Pier Pack", "Night Pier.mkv");
        var mixed = FileAt("Films", "Odds", "Harbour Lights.mkv");
        var notAFilms = FileAt("Films", "Odds", "save.chd");
        var loose = FileAt("Films", "Gulls.mkv");
        var inDownloads = FileAt("Torrents", "Night Shift", "Night Shift.mkv");
        var inRadarr = FileAt("Films", "Lantern Bay (1983)", "Lantern Bay.mkv");

        AddMovie("low", "Low Tide", alone);
        AddMovie("pier", "Pier", pairA);
        AddMovie("night", "Night Pier", pairB);
        AddMovie("gulls", "Gulls", loose);
        AddMovie("harbour", "Harbour Lights", mixed);
        AddMovie("game", "Night Pier Racing", FileAt("Films", "psx", "Night Pier Racing.bin"));
        AddMovie("shift", "Night Shift", inDownloads);
        AddMovie("bay", "Lantern Bay", inRadarr, tmdb: "9");
        _radarrMovies.Add(new ArrKnownTitle("/movies/Elsewhere", TmdbId: "9"));

        var service = MovieService();

        CollectionAssert.AreEquivalent(
            new[] { "Low Tide", "Pier", "Night Pier", "Gulls", "Harbour Lights" },
            (await service.GetMoviesAsync()).Select(movie => movie.Title).ToArray());

        var rule = new RollingMovieRule { JellyfinMovies = { ["low"] = "Low Tide", ["pier"] = "Pier", ["gulls"] = "Gulls", ["harbour"] = "Harbour Lights" }, DaysAfterWatched = 14, WatchedBy = MovieWatcher.Anyone };
        service.Save(rule);

        StringAssert.Contains(await service.RunRuleAsync(rule.Id), "Deleted 4 movie(s)");

        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(alone)), "Its own folder goes whole.");
        Assert.IsFalse(File.Exists(pairA));
        Assert.IsTrue(File.Exists(pairB), "The other movie in the folder stays.");
        Assert.IsFalse(File.Exists(loose));
        Assert.IsFalse(File.Exists(mixed));
        Assert.IsTrue(File.Exists(notAFilms), "Nor anything that isn't the film's.");
        Assert.IsTrue(Directory.Exists(Library), "Never the library itself.");
        Assert.IsTrue(File.Exists(inRadarr));
        Assert.DoesNotContain(nameof(IArrPathService.RemoveAsync), _arr.Calls);
    }

    [TestMethod]
    public async Task A_folder_rule_covers_movies_radarr_lacks_only_when_asked_to()
    {
        AddMovie("low", "Low Tide", FileAt("Films", "Low Tide (1983)", "Low Tide.mkv"));

        var service = MovieService();
        var rule = new RollingMovieRule { Folders = [Library], DaysAfterWatched = 14, WatchedBy = MovieWatcher.Anyone };

        Assert.AreEqual(0, (await service.PreviewAsync(rule)).Plan.Matched, "A rule from before doesn't start deleting more.");

        rule.IncludeJellyfinOnly = true;
        Assert.HasCount(1, (await service.PreviewAsync(rule)).Plan.Deletions);
    }

    [TestMethod]
    public async Task A_movie_missing_from_the_watch_history_is_left_alone()
    {
        AddMovie("low", "Low Tide", FileAt("Films", "Low Tide (1983)", "Low Tide.mkv"));
        _records.Clear();

        var rule = new RollingMovieRule { JellyfinMovies = { ["low"] = "Low Tide" }, UnwatchedMonths = 6 };

        var plan = (await MovieService().PreviewAsync(rule)).Plan;

        Assert.IsEmpty(plan.Deletions);
        Assert.AreEqual(1, plan.NotInHistory);
    }

    [TestMethod]
    public async Task A_radarr_movie_missing_from_the_watch_history_is_left_alone_too()
    {
        _jellyfinIsSetUp = true;

        var file = FileAt("Films", "Harbour (2020)", "Harbour.mkv");
        var folder = Path.GetDirectoryName(file)!;
        var service = MovieService();

        _radarr.Answers[nameof(IRadarrMovieClient.GetMoviesWithFilesAsync)] = _ =>
            Task.FromResult<IReadOnlyList<RollingMovie>>([new RollingMovie(1, "Harbour", 2020, folder, 5, DateTime.UtcNow.AddYears(-1), [])]);

        var rule = new RollingMovieRule { MovieIds = [1], UnwatchedMonths = 6, DaysAfterAdded = 30 };
        service.Save(rule);

        Assert.AreEqual("Nothing to delete. 1 left alone: not in Jellyfin's watch history.", await service.RunRuleAsync(rule.Id));
        Assert.IsTrue(File.Exists(file));
        Assert.DoesNotContain(nameof(IArrPathService.RemoveAsync), _arr.Calls);

        // Once Jellyfin has it, the rule works as before.
        _records.Add(new WatchRecord { Path = file });
        Assert.HasCount(1, (await service.PreviewAsync(rule)).Plan.Deletions);
    }

    [TestMethod]
    public async Task An_episode_anyone_marked_a_favorite_stays_and_nothing_goes_when_jellyfin_cannot_say()
    {
        var show = Path.Combine(Folder, "TV", "Low Tide");
        var sonarr = new FakeSonarrShows();

        for (var number = 1; number <= 4; number++)
        {
            sonarr.Episodes.Add(new ShowEpisode(number, number, 1, number, $"Episode {number}", DateTime.UtcNow.AddDays(number - 100), FileAt("TV", "Low Tide", "Season 1", $"E{number}.mkv"), 9, true));
        }

        var (jellyfin, stub) = Stub.Of<IJellyfinClient>();
        stub.Answers[nameof(IJellyfinClient.GetUsersAsync)] = _ => Task.FromResult<IReadOnlyList<(string Id, string Name)>>([("sam", "Sam"), ("alex", "Alex")]);

        var settings = new DriveSettings(new SimplifiarrSettings { JellyfinUrl = "http://jellyfin.example.org", JellyfinApiKey = "test" });
        var service =
            new RollingShowService(sonarr, jellyfin, settings, new FakeTorrentClient(), new HistoryService(settings))
            {
                DeleteFile = (path, _) => { File.Delete(path); return Task.FromResult<string?>(string.Empty); }
            };

        var rule = new RollingShowRule { SeriesId = 1, SeriesTitle = "Low Tide", SeriesPath = show, KeepLatest = 1 };
        service.Save(rule);

        stub.Answers[nameof(IJellyfinClient.GetFavoriteEpisodesAsync)] = _ => Task.FromException<IReadOnlyList<JellyfinFavoriteEpisode>>(new HttpRequestException("down"));

        StringAssert.Contains(await service.RunRuleAsync(rule.Id), "down");
        Assert.HasCount(4, await sonarr.GetEpisodesWithFilesAsync(1));
        Assert.IsEmpty(sonarr.Unmonitored);

        // Alex, not Sam, and Jellyfin sees the library under another path.
        stub.Answers[nameof(IJellyfinClient.GetFavoriteEpisodesAsync)] = args =>
            Task.FromResult<IReadOnlyList<JellyfinFavoriteEpisode>>(args[0] is "alex" ? [new("/media/tv/Low Tide/Season 1/E2.mkv", 1, 2)] : []);

        Assert.AreEqual(1, (await service.PreviewAsync(rule)).Favorites);

        await service.RunRuleAsync(rule.Id);

        CollectionAssert.AreEqual(new[] { 2, 4 }, (await sonarr.GetEpisodesWithFilesAsync(1)).Select(episode => episode.Number).ToArray());
        CollectionAssert.AreEquivalent(new[] { 1, 3 }, sonarr.Unmonitored, "Sonarr keeps looking after the favorite.");
    }

    [TestMethod]
    public void A_favorite_is_matched_by_path_file_name_or_number_within_its_own_show()
    {
        var rule = new RollingShowRule { SeriesPath = @"D:\TV\Low Tide" };
        var episode = new ShowEpisode(1, 1, 1, 2, "Two", null, @"D:\TV\Low Tide\Season 1\E2.mkv", 9, true);

        bool Matches(string path, int season = 0, int number = 0) =>
            RollingShowPlanner.IsFavorite(rule, episode, [new JellyfinFavoriteEpisode(path, season, number)]);

        Assert.IsTrue(Matches(@"d:\tv\low tide\season 1\e2.mkv"));
        Assert.IsTrue(Matches("/tv/Low Tide/Season 1/E2.mkv"));
        Assert.IsTrue(Matches("/tv/Low Tide/Season 1/Old name.mkv", 1, 2), "Sonarr has just replaced the file.");
        Assert.IsFalse(Matches("/tv/Low Tide/Season 1/Old name.mkv"));
        Assert.IsFalse(Matches("/tv/Low Tide/Season 2/Other.mkv", 2, 2));
        Assert.IsFalse(Matches("/tv/Pier/Season 1/E2.mkv", 1, 2), "Another show's.");
    }
}
