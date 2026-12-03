using System.Diagnostics;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicEditorTests : TempFolderTest
{
    [TestMethod]
    public void A_release_id_typed_in_replaces_the_old_releases_own_ids()
    {
        const string Release = "1d0e5b0e-3c6f-4b1a-9d2e-5f6a7b8c9d0e";

        Assert.AreEqual(Release, MusicEditorService.ReleaseId($"https://musicbrainz.org/release/{Release.ToUpperInvariant()}/discids"));
        Assert.IsNull(MusicEditorService.ReleaseId("acquiesce"));

        var now = new MusicTags { Title = "One", MbAlbumId = "old", MbReleaseGroupId = "old-group", MbReleaseTrackId = "old-track", MbRecordingId = "recording" };
        var wanted = now.Copy();

        MusicEditorService.SetRelease(wanted, Release);

        Assert.AreEqual(Release, wanted.MbAlbumId);
        Assert.IsNull(wanted.MbReleaseGroupId);
        Assert.IsNull(wanted.MbReleaseTrackId);
        Assert.AreEqual("recording", wanted.MbRecordingId, "A recording is the same song on any release.");
        Assert.AreEqual(MusicTagParts.Ids, MusicEditorService.Differs(now, wanted));
        Assert.AreEqual(MusicTagParts.None, MusicEditorService.Differs(now, now.Copy()));
    }

    private async Task<string> MakeTrack(string folder, string name, string title, int track)
    {
        if (FfprobeLocator.FindFfmpeg() is not { } ffmpeg)
        {
            Assert.Inconclusive("ffmpeg isn't installed here.");

            return string.Empty;
        }

        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);

        using var make = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg,
            ArgumentList =
            {
                "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
                "-metadata", $"title={title}", "-metadata", "artist=Low Tide", "-metadata", "album=Harbour Lights",
                "-metadata", $"track={track}", path
            },
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        await make.WaitForExitAsync();

        return path;
    }

    [TestMethod]
    public void Only_the_parts_that_differ_are_written_and_blank_is_the_same_as_missing()
    {
        var now = new MusicTags { Title = "Pier", Artist = "Low Tide", Track = 1, Genre = null };
        var wanted = new MusicTags { Title = "Pier ", Artist = "Low Tide", Track = 2, Genre = "" };

        Assert.AreEqual(MusicTagParts.Track, MusicEditorService.Differs(now, wanted));
    }

    [TestMethod]
    public async Task An_album_is_found_by_name_edited_saved_and_put_back()
    {
        var library = Path.Combine(Folder, "music");
        var album = Path.Combine(library, "Low Tide", "Harbour Lights");
        var pier = await MakeTrack(album, "01 Pier.flac", "Pier", 1);
        await MakeTrack(album, "02 Gulls.flac", "Gulls", 2);

        var settings = new JellyfinSettings();
        settings.Settings.DriveProfiles = [new DriveProfile { Name = "M", Enabled = true, MusicLibraryPath = library }];

        var editor = new MusicEditorService(settings, dataFolder: Path.Combine(Folder, "data"));

        var found = await editor.SearchAsync("harbour low");
        Assert.AreEqual(album, found.Single().Folder, "Every word, in the album's name or its artist's.");
        Assert.IsEmpty(await editor.SearchAsync("night pier"));

        var tracks = await editor.ReadAsync(album);
        CollectionAssert.AreEqual(new[] { "Pier", "Gulls" }, tracks.Select(track => track.Tags.Title).ToList(), "In album order.");

        var edited = tracks[0].Tags.Copy();
        edited.Title = "Pier (Night Version)";
        edited.Year = "2019";

        var problems = await editor.SaveAsync(album, [(tracks[0].Path, edited), (tracks[1].Path, tracks[1].Tags.Copy())]);

        Assert.IsEmpty(problems, string.Join(" ", problems));
        Assert.AreEqual("Pier (Night Version)", MusicTagReader.Read(pier).Title);
        Assert.AreEqual("2019", MusicTagReader.Read(pier).Year);
        Assert.HasCount(1, editor.Undos.Single().Tracks, "The unchanged track wasn't rewritten.");

        Assert.IsEmpty(await editor.UndoAsync(editor.Undos.Single().Id));
        Assert.AreEqual("Pier", MusicTagReader.Read(pier).Title);
        Assert.IsNull(MusicTagReader.Read(pier).Year);
        Assert.IsEmpty(editor.Undos);
    }
}
