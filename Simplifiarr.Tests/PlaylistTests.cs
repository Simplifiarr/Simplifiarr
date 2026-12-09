using System.Reflection;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class PlaylistTests : TempFolderTest
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static JellyfinTrack Track(string id, string title, string artist = "Low Tide", string album = "Harbour Lights", string[]? genres = null, int? year = 2020, int? number = 1, int daysOld = 100) =>
        new(id, $@"M:\Music\{artist}\{album}\{number:00} {title}.flac", title, artist, artist, album, genres ?? ["Ambient"], year, 1, number, Now.AddDays(-daysOld));

    private static readonly IReadOnlyList<JellyfinTrack> Library =
    [
        Track("1", "Pier", genres: ["Ambient", "Lofi"], number: 1),
        Track("2", "Night Pier (Live)", genres: ["Ambient"], number: 2),
        Track("3", "Gulls", artist: "Gulls", album: "Shoreline", genres: ["Rock"], year: 1999, number: 1),
        Track("4", "Rain Chill", artist: "Gulls", album: "Shoreline", genres: ["Lofi"], year: 2001, number: 2, daysOld: 3)
    ];

    private static MusicPlaylist Rules(Action<PlaylistRules> set)
    {
        var playlist = new MusicPlaylist { Name = "Calm", UseRules = true };
        set(playlist.Rules);

        return playlist;
    }

    private static List<string> Ids(MusicPlaylist playlist) =>
        PlaylistService.Pick(playlist, Library, Now).Select(track => track.Id).ToList();

    [TestMethod]
    public void Any_value_of_a_rule_will_do_but_every_rule_must_hold()
    {
        // In artist and album order: Gulls before Low Tide.
        CollectionAssert.AreEqual(new[] { "4", "1", "2" }, Ids(Rules(rules => rules.Genres.AddRange(["lofi", "Ambient"]))));

        // Lofi, and by Gulls.
        CollectionAssert.AreEqual(new[] { "4" }, Ids(Rules(rules => { rules.Genres.Add("Lofi"); rules.Artists.Add("gulls"); })));
    }

    [TestMethod]
    public void Words_are_looked_for_everywhere_and_left_out_words_keep_tracks_out()
    {
        // "chill" is only in a title; "lofi" only in genres.
        CollectionAssert.AreEqual(new[] { "4", "1" }, Ids(Rules(rules => rules.Words.AddRange(["chill", "lofi"]))));
        CollectionAssert.AreEqual(new[] { "1" }, Ids(Rules(rules => { rules.Artists.Add("Low Tide"); rules.NotWords.Add("live"); })));
    }

    [TestMethod]
    public void Years_newly_added_and_the_most_tracks()
    {
        CollectionAssert.AreEqual(new[] { "3", "4" }, Ids(Rules(rules => { rules.YearFrom = 1990; rules.YearTo = 2010; })));
        CollectionAssert.AreEqual(new[] { "4" }, Ids(Rules(rules => rules.AddedWithinDays = 7)));
        Assert.HasCount(2, Ids(Rules(rules => { rules.Genres.AddRange(["Ambient", "Lofi", "Rock"]); rules.MaxTracks = 2; })));
    }

    [TestMethod]
    public void Rules_with_nothing_filled_in_pick_nothing()
    {
        Assert.HasCount(0, Ids(Rules(_ => { })));
    }

    [TestMethod]
    public void Tracks_taken_out_stay_out_and_tracks_added_by_hand_come_after()
    {
        var playlist = Rules(rules => rules.Artists.Add("Low Tide"));
        playlist.Removed.Add(PlaylistService.RefOf(Library[1]));
        playlist.Added.Add(PlaylistService.RefOf(Library[2]));
        playlist.Added.Add(PlaylistService.RefOf(Library[0])); // already picked by the rules: not twice

        CollectionAssert.AreEqual(new[] { "1", "3" }, Ids(playlist));
    }

    [TestMethod]
    public void A_track_added_by_hand_is_found_again_after_its_file_moved()
    {
        var entry = new PlaylistTrackRef(@"M:\Music\Old Place\Gulls.flac", "Gulls", "Gulls");

        Assert.AreEqual("3", PlaylistService.Find(entry, Library)?.Id);

        // Two tracks it could be: neither is taken.
        IReadOnlyList<JellyfinTrack> twice = [.. Library, Track("5", "Gulls", artist: "Gulls", album: "Live")];
        Assert.IsNull(PlaylistService.Find(entry, twice));
    }

    [TestMethod]
    public async Task Sending_makes_the_playlist_then_only_changes_what_changed()
    {
        var jellyfin = FakeJellyfin.Create();
        var fake = (FakeJellyfin)(object)jellyfin;
        var service = new PlaylistService(jellyfin, Path.Combine(Folder, "playlists.json"));
        service.SetUser("user-1", "Someone");

        var playlist = service.Create("Calm");
        playlist.UseRules = true;
        playlist.Rules.Genres.Add("Lofi");
        service.Save(playlist);

        StringAssert.Contains(await service.SendAsync(playlist.Id), "made in Jellyfin with 2 track(s)");
        CollectionAssert.AreEqual(new[] { "4", "1" }, fake.Entries.Select(entry => entry.ItemId).ToList());

        // Track 4 is taken out and Gulls added by hand: one out, one in.
        playlist.Removed.Add(PlaylistService.RefOf(Library[3]));
        playlist.Added.Add(PlaylistService.RefOf(Library[2]));
        service.Save(playlist);

        StringAssert.Contains(await service.SendAsync(playlist.Id), "added 1, took out 1");
        CollectionAssert.AreEqual(new[] { "1", "3" }, fake.Entries.Select(entry => entry.ItemId).ToList());
        Assert.AreEqual(1, fake.Created);

        // Kept on disk.
        var again = new PlaylistService(jellyfin, Path.Combine(Folder, "playlists.json"));
        Assert.AreEqual("user-1", again.Store.UserId);
        Assert.AreEqual(2, again.Store.Playlists[0].LastSentCount);
    }

    [TestMethod]
    public async Task Only_rules_playlists_kept_up_to_date_and_already_sent_are_sent_after_a_scan()
    {
        var jellyfin = FakeJellyfin.Create();
        var fake = (FakeJellyfin)(object)jellyfin;
        var service = new PlaylistService(jellyfin, Path.Combine(Folder, "playlists.json"));
        service.SetUser("user-1", "Someone");

        var never = service.Create("Never sent");
        never.UseRules = true;
        never.Rules.Genres.Add("Lofi");

        var off = service.Create("Left as it is");
        off.UseRules = true;
        off.KeepUpdated = false;
        off.Rules.Genres.Add("Lofi");
        off.JellyfinPlaylistId = "other";

        await service.RefreshAllAsync();

        Assert.AreEqual(0, fake.Created);
        Assert.AreEqual(0, fake.Added);
    }

    /// <summary>A Jellyfin with the made-up library above and one playlist.</summary>
    public class FakeJellyfin : DispatchProxy
    {
        public List<JellyfinPlaylistEntry> Entries { get; } = [];

        public int Created { get; private set; }

        public int Added { get; private set; }

        private int _next;

        public static IJellyfinClient Create() => Create<IJellyfinClient, FakeJellyfin>();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case nameof(IJellyfinClient.GetAudioTracksAsync):
                    return Task.FromResult(Library);
                case nameof(IJellyfinClient.CreatePlaylistAsync):
                    Created++;
                    Append((IReadOnlyCollection<string>)args![2]!);
                    return Task.FromResult("playlist-1");
                case nameof(IJellyfinClient.GetPlaylistEntriesAsync):
                    return Task.FromResult<IReadOnlyList<JellyfinPlaylistEntry>?>(args![0] as string == "playlist-1" ? Entries.ToList() : null);
                case nameof(IJellyfinClient.AddToPlaylistAsync):
                    Append((IReadOnlyCollection<string>)args![2]!);
                    return Task.CompletedTask;
                case nameof(IJellyfinClient.RemoveFromPlaylistAsync):
                    var gone = ((IReadOnlyCollection<string>)args![1]!).ToHashSet();
                    Entries.RemoveAll(entry => gone.Contains(entry.EntryId));
                    return Task.CompletedTask;
                default:
                    return Task.CompletedTask;
            }
        }

        private void Append(IReadOnlyCollection<string> ids)
        {
            foreach (var id in ids)
            {
                Added++;
                Entries.Add(new JellyfinPlaylistEntry(id, $"entry-{++_next}"));
            }
        }
    }
}
