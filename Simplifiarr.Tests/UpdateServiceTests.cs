using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;

namespace Simplifiarr.Tests;

[TestClass]
public class UpdateServiceTests
{
    [TestMethod]
    public void A_local_build_sits_between_its_nightly_and_the_next()
    {
        Assert.IsFalse(UpdateService.Offers("1.4.0-nightly.30", "1.4.0-nightly.30.local", UpdateChannels.Nightly), "The nightly it was built on isn't offered.");
        Assert.IsTrue(UpdateService.Offers("1.4.0-nightly.31", "1.4.0-nightly.30.local", UpdateChannels.Nightly));
        Assert.IsTrue(UpdateService.IsPreRelease("1.4.0-nightly.30.local"));
    }

    [TestMethod]
    public void Versions_compare_by_number_not_text()
    {
        Assert.IsTrue(UpdateService.IsNewer("v1.10.0", "1.9.3"));
        Assert.IsTrue(UpdateService.IsNewer("1.0.1", "1.0.0"));
        Assert.IsTrue(UpdateService.IsNewer("v2", "1.9.9"));
        Assert.IsFalse(UpdateService.IsNewer("1.0.0", "1.0.0"));
        Assert.IsFalse(UpdateService.IsNewer("v1.0.0", "1.2.0"));
        Assert.IsFalse(UpdateService.IsNewer("nonsense", "1.0.0"));
    }

    [TestMethod]
    public void A_full_release_is_newer_than_its_own_beta()
    {
        Assert.IsTrue(UpdateService.IsNewer("1.2.0", "1.2.0-beta.1"));
        Assert.IsFalse(UpdateService.IsNewer("1.2.0-beta.1", "1.2.0"));
        Assert.AreEqual("1.2.0-beta.1", UpdateService.NormalizeVersion("v1.2-beta.1"));
    }

    [TestMethod]
    public void Nightly_builds_are_ordered_by_their_build_number_and_come_before_their_release()
    {
        Assert.IsTrue(UpdateService.IsNewer("1.4.0-nightly.42", "1.4.0-nightly.41"));
        Assert.IsTrue(UpdateService.IsNewer("1.4.0-nightly.100", "1.4.0-nightly.99"), "Numbers, not text.");
        Assert.IsFalse(UpdateService.IsNewer("1.4.0-nightly.41", "1.4.0-nightly.41"));
        Assert.IsTrue(UpdateService.IsNewer("1.4.0-nightly.41", "1.3.1"), "The next minor version: newer than the release it came after.");
        Assert.IsTrue(UpdateService.IsNewer("1.4.0", "1.4.0-nightly.41"), "Its own release is newer still.");
        Assert.IsTrue(UpdateService.IsPreRelease("1.4.0-nightly.41"));
        Assert.IsFalse(UpdateService.IsPreRelease("v1.3.1"));
    }

    [TestMethod]
    public void Back_on_Stable_a_nightly_install_is_offered_the_release_even_though_it_is_older()
    {
        Assert.IsTrue(UpdateService.Offers("1.3.1", "1.4.0-nightly.41", UpdateChannels.Stable));
        Assert.IsFalse(UpdateService.Offers("1.3.1", "1.4.0-nightly.41", UpdateChannels.Nightly), "On Nightly it waits for a newer build.");
        Assert.IsTrue(UpdateService.Offers("1.4.0-nightly.42", "1.4.0-nightly.41", UpdateChannels.Nightly));
        Assert.IsFalse(UpdateService.Offers("1.3.0", "1.3.1", UpdateChannels.Stable), "A release is never swapped for an older one.");
        Assert.IsFalse(UpdateService.Offers("1.3.1", "1.3.1", UpdateChannels.Stable));
    }

    [TestMethod]
    public void The_nightly_release_takes_its_version_from_its_title()
    {
        using var json = JsonDocument.Parse("""
            {"tag_name":"nightly","name":"Simplifiarr 1.4.0-nightly.41","body":"A nightly build.","prerelease":true,
             "assets":[{"name":"Simplifiarr-Setup-1.4.0-nightly.41.exe","browser_download_url":"https://example.test/setup.exe","size":10},
                       {"name":"SHA256SUMS.txt","browser_download_url":"https://example.test/sums.txt"}]}
            """);

        var release = UpdateService.ParseRelease(json.RootElement);

        Assert.AreEqual("1.4.0-nightly.41", release.Version);
        Assert.AreEqual("Simplifiarr-Setup-1.4.0-nightly.41.exe", release.SetupName);
    }

    [TestMethod]
    public void A_GitHub_release_is_read_with_its_installer_and_checksums()
    {
        const string json = """
            {
              "tag_name": "v1.2.0",
              "name": "Simplifiarr 1.2.0",
              "body": "  Rolling Movies\n- Faster scans  ",
              "html_url": "https://github.com/Simplifiarr/Simplifiarr/releases/tag/v1.2.0",
              "published_at": "2026-11-20T10:00:00Z",
              "assets": [
                { "name": "Simplifiarr-1.2.0-win-x64.zip", "size": 1, "browser_download_url": "https://example.test/zip" },
                { "name": "Simplifiarr-Setup-1.2.0.exe", "size": 74000000, "browser_download_url": "https://example.test/setup" },
                { "name": "SHA256SUMS.txt", "size": 2, "browser_download_url": "https://example.test/sums" }
              ]
            }
            """;

        using var document = JsonDocument.Parse(json);
        var release = UpdateService.ParseRelease(document.RootElement);

        Assert.AreEqual("1.2.0", release.Version);
        Assert.AreEqual("Simplifiarr 1.2.0", release.Name);
        Assert.AreEqual("Rolling Movies\n- Faster scans", release.Notes);
        Assert.AreEqual("https://example.test/setup", release.SetupUrl);
        Assert.AreEqual("Simplifiarr-Setup-1.2.0.exe", release.SetupName);
        Assert.AreEqual(74000000, release.SetupBytes);
        Assert.AreEqual("https://example.test/sums", release.ChecksumsUrl);
        Assert.AreEqual(new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc), release.PublishedUtc);
    }

    [TestMethod]
    public void The_update_log_lists_published_releases_newest_first_without_drafts_or_betas()
    {
        const string json = """
            [
              { "tag_name": "v1.9.0", "body": "Older" },
              { "tag_name": "v1.10.0", "body": "Newest" },
              { "tag_name": "v1.11.0", "draft": true },
              { "tag_name": "v1.11.0-beta.1", "prerelease": true },
              { "tag_name": "v1.9.1", "body": "Middle" }
            ]
            """;

        using var document = JsonDocument.Parse(json);
        var log = UpdateService.ParseReleases(document.RootElement);

        CollectionAssert.AreEqual(new[] { "1.10.0", "1.9.1", "1.9.0" }, log.Select(release => release.Version).ToList());
        Assert.AreEqual("Newest", log[0].Notes);
        Assert.IsEmpty(UpdateService.ParseReleases(JsonDocument.Parse("{}").RootElement));
    }

    [TestMethod]
    public void Notes_wrapped_by_a_tag_message_read_as_paragraphs_and_lists()
    {
        const string notes = "Simplifiarr 1.4.0\n\nFixed: pages listed every\ndrive twice.\n\n- One item\n  wrapped\n- Two\n\n\nLast.";

        Assert.AreEqual(
            "Fixed: pages listed every drive twice.\n\n- One item wrapped\n- Two\n\nLast.",
            UpdateService.ReadableNotes(notes, "1.4.0"));
    }

    [TestMethod]
    public void A_release_without_an_installer_has_nothing_to_install()
    {
        using var document = JsonDocument.Parse("""{ "tag_name": "v1.3.0", "assets": [] }""");
        var release = UpdateService.ParseRelease(document.RootElement);

        Assert.AreEqual("v1.3.0", release.Name);
        Assert.IsNull(release.SetupUrl);
        Assert.IsNull(release.ChecksumsUrl);
    }

    [TestMethod]
    public void The_checksum_is_found_for_the_right_file_only()
    {
        var hashA = new string('a', 64);
        var hashB = new string('b', 64);
        var sums = $"{hashA}  Simplifiarr-1.2.0-win-x64.zip\r\n{hashB} *Simplifiarr-Setup-1.2.0.exe\n";

        Assert.AreEqual(hashB, UpdateService.ChecksumFor(sums, "Simplifiarr-Setup-1.2.0.exe"));
        Assert.AreEqual(hashA, UpdateService.ChecksumFor(sums, "simplifiarr-1.2.0-win-x64.zip"));
        Assert.IsNull(UpdateService.ChecksumFor(sums, "Simplifiarr-Setup-9.9.9.exe"));
        Assert.IsNull(UpdateService.ChecksumFor("short  Simplifiarr-Setup-1.2.0.exe", "Simplifiarr-Setup-1.2.0.exe"));
    }

    [TestMethod]
    public void The_program_is_read_from_a_service_command_line()
    {
        Assert.AreEqual(@"C:\Program Files\Simplifiarr\Simplifiarr.Web.exe",
            UpdateService.ProgramOf("\"C:\\Program Files\\Simplifiarr\\Simplifiarr.Web.exe\" --Kestrel:Endpoints:Http:Url=http://0.0.0.0:6481"));

        Assert.AreEqual(@"C:\Services\Simplifiarr\Simplifiarr.Web.exe",
            UpdateService.ProgramOf(@"C:\Services\Simplifiarr\Simplifiarr.Web.exe --Simplifiarr:DataPath=D:\Data"));
    }
}
