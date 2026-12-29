using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

/// <summary>A Sonarr with one show, that matches and renames files the way the real one does.</summary>
internal sealed class MatchingSonarr : HttpMessageHandler
{
    public sealed class File
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Minutes { get; set; }
        public string Quality { get; set; } = "HDTV-720p";
    }

    public sealed class Episode
    {
        public int Id { get; init; }
        public int Number { get; init; }
        public string Title { get; init; } = string.Empty;
        public int FileId { get; set; }
        public int Runtime { get; set; } = 22;
        public string Aired { get; set; } = "2004-01-01T00:00:00Z";
    }

    public string Folder { get; set; } = "/shows/Tide Tables";

    public List<File> Files { get; } = [];

    public List<Episode> Episodes { get; } = [];

    public List<string> Commands { get; } = [];

    public bool Renames { get; set; } = true;

    /// <summary>Leaves the title out of names, so a file's new name can be one another file still has.</summary>
    public bool NamesHaveTitles { get; set; } = true;

    /// <summary>A file Sonarr fails on, as it does for one it can't read.</summary>
    public string? Refuses { get; set; }

    public string CommandStatus { get; set; } = "completed";

    private int _nextId = 100;

    public Episode Add(int number, string title, string? file = null, int minutes = 22)
    {
        var episode = new Episode { Id = number, Number = number, Title = title };

        if (file is not null)
        {
            Files.Add(new File { Id = ++_nextId, Name = file, Minutes = minutes });
            episode.FileId = _nextId;
        }

        Episodes.Add(episode);

        return episode;
    }

    public string Held(string name) =>
        string.Join(",", Episodes.Where(episode => episode.FileId == Files.Single(file => file.Name == name).Id).Select(episode => episode.Number));

    private string NameFor(File file)
    {
        var held = Episodes.Where(episode => episode.FileId == file.Id).ToList();

        return $"Tide Tables - S01E{held[0].Number:00}{(held.Count > 1 ? $"-E{held[^1].Number:00}" : "")}{(NamesHaveTitles ? " - " + string.Join(" + ", held.Select(episode => episode.Title)) : "")}.mkv";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        object? answer = request.RequestUri!.AbsolutePath switch
        {
            "/api/v3/series" => new[] { new { id = 7, title = "Tide Tables", path = Folder, seriesType = "standard", statistics = new { episodeFileCount = Files.Count } } },
            "/api/v3/series/7" => new { id = 7, title = "Tide Tables", path = Folder },
            "/api/v3/episodefile" => Files.Select(file => new { id = file.Id, seasonNumber = 1, relativePath = file.Name, path = $"{Folder}/{file.Name}", size = 1_000_000L * file.Minutes + file.Quality.Length, mediaInfo = new { runTime = file.Minutes > 0 ? $"{file.Minutes}:05" : null } }),
            "/api/v3/episode" => Episodes.Select(episode => new { id = episode.Id, seasonNumber = 1, episodeNumber = episode.Number, title = episode.Title, episodeFileId = episode.FileId, runtime = episode.Runtime, airDateUtc = episode.Aired }),
            "/api/v3/config/naming" => new { renameEpisodes = Renames },
            "/api/v3/manualimport" => Files.Select(file => new { path = $"{Folder}/{file.Name}", episodeFileId = file.Id, quality = new { quality = new { name = file.Quality } }, languages = new[] { new { id = 1 } }, releaseGroup = "GROUP", indexerFlags = 0, releaseType = "singleEpisode" }),
            "/api/v3/rename" => Renames ? Files.Where(file => file.Name != NameFor(file)).Select(file => new { episodeFileId = file.Id, existingPath = file.Name, newPath = NameFor(file) }) : [],
            "/api/v3/command" => Run(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!),
            "/api/v3/command/1" => new { id = 1, status = CommandStatus },
            _ => null
        };

        return new HttpResponseMessage(answer is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json")
        };
    }

    private object Run(JsonNode command)
    {
        Commands.Add((string)command["name"]!);

        if (CommandStatus != "completed")
        {
            return new { id = 1, status = "queued" };
        }

        switch ((string)command["name"]!)
        {
            case "ManualImport":
                foreach (var sent in command["files"]!.AsArray())
                {
                    var file = Files.Single(file => $"{Folder}/{file.Name}" == (string)sent!["path"]!);

                    if (file.Name == Refuses)
                    {
                        continue;
                    }

                    // The old row goes, with its episodes; a new one is made.
                    Episodes.Where(episode => episode.FileId == file.Id).ToList().ForEach(episode => episode.FileId = 0);
                    file.Id = ++_nextId;
                    file.Quality = (string)sent!["quality"]!["quality"]!["name"]!;

                    foreach (var id in sent["episodeIds"]!.AsArray())
                    {
                        Episodes.Single(episode => episode.Id == (int)id!).FileId = file.Id;
                    }
                }

                break;

            case "RenameFiles":
                foreach (var id in command["files"]!.AsArray().Select(id => (int)id!).Order())
                {
                    var file = Files.Single(file => file.Id == id);
                    var name = NameFor(file);

                    if (Files.All(other => other.Name != name))
                    {
                        if (System.IO.File.Exists(Path.Combine(Folder, file.Name)))
                        {
                            System.IO.File.Move(Path.Combine(Folder, file.Name), Path.Combine(Folder, name));
                        }

                        file.Name = name;
                    }
                }

                break;
        }

        return new { id = 1, status = "queued" };
    }
}

[TestClass]
public class DoubleEpisodeTests : TempFolderTest
{
    private sealed class Quiet(List<string> asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked.Add(request.RequestUri!.AbsolutePath);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    private readonly MatchingSonarr _sonarr = new();
    private readonly FakeTorrentClient _torrents = new();
    private readonly List<string> _jellyfin = [];
    private readonly HashSet<string> _gone = [];
    private HistoryService _history = default!;
    private DoubleEpisodeService _service = default!;
    private readonly Dictionary<string, int> _minutes = [];
    private string Library => Path.Combine(Folder, "TV");
    private string Second => Path.Combine(Folder, "TV2");

    [TestInitialize]
    public void Build()
    {
        SonarrMatchClient.Poll = TimeSpan.Zero;
        SonarrMatchClient.Timeout = TimeSpan.FromSeconds(30);

        var settings = new DriveSettings(new SimplifiarrSettings
        {
            SonarrUrl = "http://sonarr.test", SonarrApiKey = "key", DriveProfiles = [Profile("One", Library), Profile("Two", Second)], JellyfinUrl = "http://jellyfin.test", JellyfinApiKey = "key"
        });

        _history = new HistoryService(settings);

        _service = new DoubleEpisodeService(
            new SonarrMatchClient(new HttpClient(_sonarr), settings), settings, _torrents, new JellyfinClient(new HttpClient(new Quiet(_jellyfin)), settings), _history)
        {
            FileExists = path => !_gone.Contains(path),
            LengthOf = path => Task.FromResult(_minutes.TryGetValue(Path.GetFileName(path), out var minutes) ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null)
        };
    }

    private static DriveProfile Profile(string name, string library) =>
        new() { Name = name, Enabled = true, TvLibraryPath = library };

    private static string Name(int number) => $"tide.tables.s01e{number:00}.mkv";

    /// <summary>Seven episodes in six files: the third file holds a two-parter, so every name after it is one off.</summary>
    private void SeasonOneOff()
    {
        string[] titles = ["Low Water", "Driftwood", "The Lighthouse (1)", "The Lighthouse (2)", "Salt Marsh", "Harbour Master", "High Water"];

        for (var number = 1; number <= 7; number++)
        {
            _sonarr.Add(number, titles[number - 1], number <= 6 ? Name(number) : null, number == 3 ? 44 : 22);
        }
    }

    private async Task<DoubleEpisode> OnlyAsync() => (await _service.FindAsync()).Found.Single();

    [TestMethod]
    public async Task A_two_parter_in_one_file_is_flagged_and_the_later_files_move_up_with_it()
    {
        SeasonOneOff();

        var file = await OnlyAsync();

        Assert.IsNull(file.ProbablyOne);
        Assert.AreEqual(44, file.Minutes);
        Assert.AreEqual(22, file.UsualMinutes);
        Assert.AreEqual("S01E03-E04 - The Lighthouse (1) + The Lighthouse (2)", file.Options.Single().Label);
        Assert.HasCount(4, file.Options[0].Changes);
        Assert.IsEmpty(_sonarr.Commands, "Looking changes nothing.");

        var outcome = await _service.FixAsync(file, file.Options[0]);

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        Assert.AreEqual("3,4", _sonarr.Held("Tide Tables - S01E03-E04 - The Lighthouse (1) + The Lighthouse (2).mkv"));
        Assert.AreEqual("7", _sonarr.Held("Tide Tables - S01E07 - High Water.mkv"));
        Assert.AreEqual("1", _sonarr.Held(Name(1)), "Files that aren't part of it keep their names.");
        Assert.IsTrue(_sonarr.Files.All(sent => sent.Quality == "HDTV-720p"));
        CollectionAssert.Contains(_jellyfin, "/Library/Media/Updated");
        Assert.IsEmpty(_service.Last!.Found);
        Assert.IsEmpty(_service.Last.OldNames);
    }

    [TestMethod]
    public async Task Names_another_file_still_has_are_freed_round_by_round()
    {
        SeasonOneOff();
        _sonarr.NamesHaveTitles = false;
        _sonarr.Files.ForEach(file => file.Name = $"Tide Tables - S01E{_sonarr.Episodes.Single(episode => episode.FileId == file.Id).Number:00}.mkv");

        var file = await OnlyAsync();
        var outcome = await _service.FixAsync(file, file.Options[0]);

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        Assert.AreEqual("3,4", _sonarr.Held("Tide Tables - S01E03-E04.mkv"));
        Assert.AreEqual("7", _sonarr.Held("Tide Tables - S01E07.mkv"));
        Assert.IsGreaterThan(2, _sonarr.Commands.Count);
    }

    [TestMethod]
    public async Task With_renaming_off_only_the_matches_change_and_the_files_can_be_renamed_later()
    {
        SeasonOneOff();
        _sonarr.Renames = false;

        var file = await OnlyAsync();
        var outcome = await _service.FixAsync(file, file.Options[0]);

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        StringAssert.Contains(outcome.Message, "Rename Episodes is off");
        Assert.AreEqual("3,4", _sonarr.Held(Name(3)));
        Assert.IsEmpty(_jellyfin);

        var old = _service.Last!.OldNames.Single();
        Assert.HasCount(4, old.Files);

        StringAssert.Contains((await _service.RenameAsync(old)).Message, "Rename Episodes is off");
        CollectionAssert.AreEqual(new[] { "ManualImport" }, _sonarr.Commands, "The setting is Sonarr's owner's to change.");

        var record = (await _history.GetHistoryAsync()).Single();
        StringAssert.Contains((await _service.UndoAsync(record.Id)).Message, "already fit");
        file = await OnlyAsync();
        await _service.FixAsync(file, file.Options[0]);

        _sonarr.Renames = true;
        Assert.IsTrue((await _service.RenameAsync(old)).Succeeded);
        Assert.AreEqual("5", _sonarr.Held("Tide Tables - S01E05 - Salt Marsh.mkv"));
        Assert.IsEmpty(_service.Last!.OldNames);
    }

    [TestMethod]
    public async Task A_genuine_long_episode_is_not_called_a_double()
    {
        // Every episode has its own file: there is no room for a second one.
        for (var number = 1; number <= 6; number++)
        {
            _sonarr.Add(number, $"Chapter {number}", Name(number), number == 6 ? 45 : 22);
        }

        Assert.IsNotNull((await OnlyAsync()).ProbablyOne);

        // Room, but Sonarr lists the episode itself as that long.
        _sonarr.Add(7, "Chapter 7");
        Assert.IsNull((await OnlyAsync()).ProbablyOne);

        _sonarr.Episodes[5].Runtime = 45;
        StringAssert.Contains((await OnlyAsync()).ProbablyOne, "45 minutes");

        // Not aired yet: it can't be on file.
        _sonarr.Episodes[5].Runtime = 22;
        _sonarr.Episodes[6].Aired = "2999-01-01T00:00:00Z";
        Assert.IsEmpty((await OnlyAsync()).Options);
    }

    [TestMethod]
    public async Task One_you_said_is_a_single_stays_off_the_list_until_flagged_again()
    {
        SeasonOneOff();

        var file = await OnlyAsync();

        _service.Keep(file, true);
        Assert.IsTrue((await OnlyAsync()).Kept);

        _service.Keep(file, false);
        Assert.IsFalse((await OnlyAsync()).Kept);
    }

    [TestMethod]
    public async Task Either_half_can_be_the_one_without_a_file()
    {
        foreach (var number in Enumerable.Range(1, 6))
        {
            _sonarr.Add(number, $"Chapter {number}", number is 3 or 5 ? null : Name(number), number == 4 ? 44 : 22);
        }

        var labels = (await OnlyAsync()).Options.Select(option => option.Label[..10]).ToList();

        CollectionAssert.AreEqual(new[] { "S01E04-E05", "S01E03-E04" }, labels);
    }

    [TestMethod]
    public async Task Later_names_with_the_titles_they_are_matched_to_are_pointed_out()
    {
        SeasonOneOff();
        _sonarr.Files[4].Name = "Tide Tables S01E05 Salt Marsh.mkv";

        StringAssert.Contains((await OnlyAsync()).Options[0].Caution, "1 of the later files");
    }

    [TestMethod]
    public async Task What_changed_since_it_was_shown_is_not_fixed()
    {
        SeasonOneOff();

        var file = await OnlyAsync();
        _sonarr.Add(8, "Spring Tide", Name(8));
        _sonarr.Episodes[6].FileId = _sonarr.Files[^1].Id;

        Assert.IsFalse((await _service.FixAsync(file, file.Options[0])).Succeeded);
        Assert.IsEmpty(_sonarr.Commands);

        // A drive that is off: Sonarr would take its files for deleted.
        _sonarr.Files.RemoveAt(6);
        _sonarr.Episodes[6].FileId = 0;
        _gone.Add($"{_sonarr.Folder}/{Name(5)}");

        StringAssert.Contains((await _service.FixAsync(file, file.Options[0])).Message, "isn't there");
        Assert.IsEmpty(_sonarr.Commands);
    }

    [TestMethod]
    public async Task A_change_sonarr_only_half_makes_is_put_back()
    {
        SeasonOneOff();
        _sonarr.Refuses = Name(4);

        var file = await OnlyAsync();
        var outcome = await _service.FixAsync(file, file.Options[0]);

        Assert.IsFalse(outcome.Succeeded);
        CollectionAssert.DoesNotContain(_sonarr.Commands, "RenameFiles");
        Assert.AreEqual("3", _sonarr.Held(Name(3)));
        Assert.AreEqual("5", _sonarr.Held(Name(5)));
        Assert.AreEqual("6", _sonarr.Held(Name(6)));
    }

    [TestMethod]
    public async Task While_sonarr_may_still_be_at_it_nothing_else_is_asked()
    {
        SeasonOneOff();
        SonarrMatchClient.Timeout = TimeSpan.Zero;
        _sonarr.CommandStatus = "started";

        var file = await OnlyAsync();
        var outcome = await _service.FixAsync(file, file.Options[0]);

        Assert.IsFalse(outcome.Succeeded);
        StringAssert.Contains(outcome.Message, "hasn't said");
        Assert.HasCount(1, _sonarr.Commands);
    }

    [TestMethod]
    public async Task A_file_a_torrent_seeds_from_directly_keeps_its_name()
    {
        SeasonOneOff();
        _torrents.Torrents.Add(new TorrentRecord { ContentPath = $"{_sonarr.Folder}/{Name(4)}" });

        var file = await OnlyAsync();
        var outcome = await _service.FixAsync(file, file.Options[0]);

        StringAssert.Contains(outcome.Message, "a torrent seeds straight from");
        Assert.AreEqual("3,4", _sonarr.Held(Name(3)));
        CollectionAssert.DoesNotContain(_sonarr.Commands, "RenameFiles");

        // Not answering isn't the same as not seeding.
        _torrents.Torrents.Clear();
        _torrents.IsReachable = false;
        Assert.IsFalse((await _service.RenameAsync(_service.Last!.OldNames.Single())).Succeeded);

        _torrents.IsReachable = true;
        Assert.IsTrue((await _service.RenameAsync(_service.Last!.OldNames.Single())).Succeeded);
    }

    [TestMethod]
    public async Task A_fix_can_be_undone_once()
    {
        SeasonOneOff();

        var file = await OnlyAsync();
        await _service.FixAsync(file, file.Options[0]);

        var record = (await _history.GetHistoryAsync()).Single();
        var outcome = await _service.UndoAsync(record.Id);

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        Assert.AreEqual("3", _sonarr.Held("Tide Tables - S01E03 - The Lighthouse (1).mkv"));
        Assert.AreEqual("6", _sonarr.Held("Tide Tables - S01E06 - Harbour Master.mkv"));
        Assert.AreEqual(0, _sonarr.Episodes[6].FileId);
        Assert.IsFalse((await _service.UndoAsync(record.Id)).Succeeded);
    }

    // ------------------------------------------------------ other copies

    /// <summary>Sonarr's six files on disk, and next to them a copy it doesn't know.</summary>
    private void SeasonWithCopy(int copies, int doubleMinutes, string? folder = null)
    {
        SeasonOneOff();
        _sonarr.Folder = Path.Combine(Library, "Tide Tables");
        folder ??= _sonarr.Folder;
        Directory.CreateDirectory(_sonarr.Folder);
        Directory.CreateDirectory(Second);
        Directory.CreateDirectory(folder);
        _sonarr.Files.ForEach(file => File.WriteAllText(Path.Combine(_sonarr.Folder, file.Name), "web"));

        for (var number = 1; number <= copies; number++)
        {
            File.WriteAllText(Path.Combine(folder, Dvd(number)), $"dvd {number}");

            if (doubleMinutes > 0)
            {
                _minutes[Dvd(number)] = number == 3 ? doubleMinutes : 22;
            }
        }
    }

    private static string Dvd(int number, int? last = null) => $"Tide Tables S01E{number:00}{(last is null ? "" : $"-E{last:00}")} DVDRip.mkv";

    private static string[] DvdsIn(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*DVDRip*").Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    private static readonly string[] MovedAlong = [Dvd(1), Dvd(2), Dvd(3, 4), Dvd(5), Dvd(6), Dvd(7)];
    private static readonly string[] AsTheyWere = [.. Enumerable.Range(1, 6).Select(number => Dvd(number))];

    [TestMethod]
    public async Task A_copy_with_the_same_double_changes_along_and_back()
    {
        SeasonWithCopy(copies: 6, doubleMinutes: 44);
        File.WriteAllText(Path.Combine(_sonarr.Folder, "Tide Tables S01E05 DVDRip.en.srt"), "five");
        File.WriteAllText(Path.Combine(_sonarr.Folder, "Tide Tables S01E05 DVDRip.nfo"), "<episode>5</episode>");
        Directory.CreateDirectory(Path.Combine(_sonarr.Folder, "Tide Tables S01E05 DVDRip.trickplay"));

        var file = await OnlyAsync();
        var version = file.Options[0].Versions.Single();
        Assert.AreEqual(EpisodeVersionState.Moves, version.State, version.Why);

        var outcome = await _service.FixAsync(file, file.Options[0]);

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        CollectionAssert.AreEqual(MovedAlong, DvdsIn(_sonarr.Folder).Where(name => name.EndsWith(".mkv")).ToArray());
        Assert.AreEqual("dvd 5", File.ReadAllText(Path.Combine(_sonarr.Folder, Dvd(6))));
        Assert.AreEqual("five", File.ReadAllText(Path.Combine(_sonarr.Folder, "Tide Tables S01E06 DVDRip.en.srt")));
        Assert.IsTrue(File.Exists(Path.Combine(_sonarr.Folder, "Tide Tables S01E06 DVDRip.nfo.old")), "Jellyfin would believe the old number in it.");
        Assert.IsTrue(Directory.Exists(Path.Combine(_sonarr.Folder, "Tide Tables S01E06 DVDRip.trickplay")));
        Assert.AreEqual("3,4", _sonarr.Held("Tide Tables - S01E03-E04 - The Lighthouse (1) + The Lighthouse (2).mkv"));

        // The record has to survive the trip to disk.
        outcome = await _service.UndoAsync((await _history.GetHistoryAsync()).Single().Id);

        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        CollectionAssert.AreEqual(AsTheyWere, DvdsIn(_sonarr.Folder).Where(name => name.EndsWith(".mkv")).ToArray());
        Assert.AreEqual("dvd 5", File.ReadAllText(Path.Combine(_sonarr.Folder, Dvd(5))));
        Assert.IsTrue(File.Exists(Path.Combine(_sonarr.Folder, "Tide Tables S01E05 DVDRip.nfo")));
        Assert.AreEqual("3", _sonarr.Held("Tide Tables - S01E03 - The Lighthouse (1).mkv"));
    }

    [TestMethod]
    public async Task A_copy_with_the_halves_in_two_files_stays_as_it_is()
    {
        SeasonWithCopy(copies: 7, doubleMinutes: 22);
        var before = DvdsIn(_sonarr.Folder);

        var file = await OnlyAsync();
        Assert.AreEqual(EpisodeVersionState.Stays, file.Options[0].Versions.Single().State);

        Assert.IsTrue((await _service.FixAsync(file, file.Options[0])).Succeeded);
        CollectionAssert.AreEqual(before, DvdsIn(_sonarr.Folder));
    }

    [TestMethod]
    public async Task A_copy_in_another_library_is_found_too()
    {
        var folder = Path.Combine(Second, "Tide Tables (2004)", "Season 01");
        SeasonWithCopy(copies: 6, doubleMinutes: 45, folder);

        var file = await OnlyAsync();
        Assert.IsTrue((await _service.FixAsync(file, file.Options[0])).Succeeded);

        CollectionAssert.AreEqual(MovedAlong, DvdsIn(folder));
    }

    [TestMethod]
    public async Task A_copy_that_cant_be_told_has_to_be_chosen_first()
    {
        SeasonWithCopy(copies: 6, doubleMinutes: 0);

        var file = await OnlyAsync();
        var version = file.Options[0].Versions.Single();
        Assert.AreEqual(EpisodeVersionState.Unsure, version.State);

        Assert.IsFalse((await _service.FixAsync(file, file.Options[0])).Succeeded);
        Assert.IsEmpty(_sonarr.Commands);

        var outcome = await _service.FixAsync(file, file.Options[0], new Dictionary<string, bool> { [version.Id] = true });
        Assert.IsTrue(outcome.Succeeded, outcome.Message);
        CollectionAssert.AreEqual(MovedAlong, DvdsIn(_sonarr.Folder));
    }

    [TestMethod]
    public async Task A_copy_whose_last_number_is_taken_cant_change_along()
    {
        SeasonWithCopy(copies: 7, doubleMinutes: 44);

        var file = await OnlyAsync();
        Assert.AreEqual(EpisodeVersionState.Blocked, file.Options[0].Versions.Single().State);
        Assert.IsFalse((await _service.FixAsync(file, file.Options[0])).Succeeded);
        Assert.IsEmpty(_sonarr.Commands);
    }

    [TestMethod]
    public async Task Copies_get_their_names_back_when_sonarr_doesnt_make_the_change()
    {
        SeasonWithCopy(copies: 6, doubleMinutes: 44);
        _sonarr.Refuses = Name(4);

        var file = await OnlyAsync();
        var outcome = await _service.FixAsync(file, file.Options[0]);

        Assert.IsFalse(outcome.Succeeded);
        StringAssert.Contains(outcome.Message, "old names again");
        CollectionAssert.AreEqual(AsTheyWere, DvdsIn(_sonarr.Folder));
        Assert.AreEqual("dvd 4", File.ReadAllText(Path.Combine(_sonarr.Folder, Dvd(4))));
    }

    [TestMethod]
    public async Task Copies_never_change_without_sonarrs_own_files()
    {
        SeasonWithCopy(copies: 6, doubleMinutes: 44);
        var file = await OnlyAsync();

        _sonarr.Renames = false;
        StringAssert.Contains((await _service.FixAsync(file, file.Options[0])).Message, "Rename Episodes is off");

        // Sonarr's own file can't be renamed, so the copies aren't either.
        _sonarr.Renames = true;
        _torrents.Torrents.Add(new TorrentRecord { ContentPath = $"{_sonarr.Folder}/{Name(4)}" });
        StringAssert.Contains((await _service.FixAsync(file, file.Options[0])).Message, "a torrent seeds");

        Assert.IsEmpty(_sonarr.Commands);
        CollectionAssert.AreEqual(AsTheyWere, DvdsIn(_sonarr.Folder));
    }

    [TestMethod]
    public async Task Two_copies_in_one_folder_are_told_apart()
    {
        SeasonWithCopy(copies: 6, doubleMinutes: 44);

        for (var number = 1; number <= 7; number++)
        {
            var name = $"Tide Tables S01E{number:00} VHS.mkv";
            File.WriteAllText(Path.Combine(_sonarr.Folder, name), "vhs");
            _minutes[name] = 22;
        }

        var file = await OnlyAsync();
        CollectionAssert.AreEquivalent(new[] { EpisodeVersionState.Moves, EpisodeVersionState.Stays }, file.Options[0].Versions.Select(version => version.State).ToList());

        Assert.IsTrue((await _service.FixAsync(file, file.Options[0])).Succeeded);
        CollectionAssert.AreEqual(MovedAlong, DvdsIn(_sonarr.Folder));
        Assert.HasCount(7, Directory.GetFiles(_sonarr.Folder, "*VHS*"));
    }

    [TestMethod]
    public void A_name_that_cant_be_given_puts_every_other_one_back()
    {
        File.WriteAllText(Path.Combine(Folder, "a"), "a");
        File.WriteAllText(Path.Combine(Folder, "taken"), "taken");

        Assert.IsNotNull(EpisodeVersionFinder.Rename(
            [new(Path.Combine(Folder, "a"), Path.Combine(Folder, "b")), new(Path.Combine(Folder, "missing"), Path.Combine(Folder, "c"))]));
        Assert.IsNotNull(EpisodeVersionFinder.Rename([new(Path.Combine(Folder, "a"), Path.Combine(Folder, "taken"))]));

        Assert.AreEqual("a", File.ReadAllText(Path.Combine(Folder, "a")));
        Assert.AreEqual("taken", File.ReadAllText(Path.Combine(Folder, "taken")));
    }

    [TestMethod]
    [DataRow("Tide.Tables.S01E03.DVDRip.mkv", 3, 4, "Tide.Tables.S01E03-E04.DVDRip.mkv")]
    [DataRow("Tide Tables - S01E05 - Salt Marsh.mkv", 6, 6, "Tide Tables - S01E06 - Salt Marsh.mkv")]
    [DataRow("tide.tables.s01e05e06.mkv", 6, 7, null)]
    public void Only_the_numbers_in_a_name_change(string name, int first, int last, string? expected)
    {
        var renamed = DoubleEpisodePlanner.WithNumbers(name, first, last);

        Assert.AreEqual((1, first, last), DoubleEpisodePlanner.NumbersIn(renamed));

        if (expected is not null)
        {
            Assert.AreEqual(expected, renamed);
        }
    }

    [TestMethod]
    [DataRow("Season 1/Tide Tables - S01E03-E04 - Title.mkv", 1, 3, 4)]
    [DataRow("Tide.Tables.S01E03E04.720p.mkv", 1, 3, 4)]
    [DataRow("Tide Tables S01E03-04-05.mkv", 1, 3, 5)]
    [DataRow("Tide.Tables.S01E03.S01E04.mkv", 1, 3, 4)]
    [DataRow("Tide Tables S01E03-720p.mkv", 1, 3, 3)]
    [DataRow("Tide Tables S01E03 - 24 Fathoms.mkv", 1, 3, 3)]
    [DataRow("Tide Tables S01E03 Ebb 2.mkv", 1, 3, 3)]
    public void The_numbers_in_a_name_are_read(string name, int season, int first, int last) =>
        Assert.AreEqual((season, first, last), DoubleEpisodePlanner.NumbersIn(name));
}
