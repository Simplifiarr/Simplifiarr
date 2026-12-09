using System.Text;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Tests;

[TestClass]
public class MusicGenreSplitterTests : TempFolderTest
{
    private static readonly byte[] Audio = [0xFF, 0xFB, 0x90, 0x64, .. Enumerable.Range(0, 64 * 1024).Select(index => (byte)index)];

    private static byte[] Block(int type, bool last, byte[] body) =>
        [(byte)((last ? 0x80 : 0) | type), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];

    private static byte[] Le(int value) => BitConverter.GetBytes(value);

    private static byte[] Vorbis(params string[] comments)
    {
        var vendor = "Lavf"u8.ToArray();
        var body = new List<byte>([.. Le(vendor.Length), .. vendor, .. Le(comments.Length)]);

        foreach (var comment in comments.Select(Encoding.UTF8.GetBytes))
        {
            body.AddRange([.. Le(comment.Length), .. comment]);
        }

        return [.. body];
    }

    private static byte[] Frame(string id, byte[] body) =>
        [.. Encoding.ASCII.GetBytes(id), (byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, 0, 0, .. body];

    private static byte[] Id3v23(params byte[][] frames)
    {
        byte[] tag = [.. frames.SelectMany(frame => frame), .. new byte[20]];

        return [.. "ID3"u8, 3, 0, 0, (byte)((tag.Length >> 21) & 0x7F), (byte)((tag.Length >> 14) & 0x7F), (byte)((tag.Length >> 7) & 0x7F), (byte)(tag.Length & 0x7F), .. tag];
    }

    [TestMethod]
    public void A_flac_file_gets_a_genre_comment_each_and_keeps_the_rest()
    {
        var path = Path.Combine(Folder, "01 Pier.flac");
        File.WriteAllBytes(path, [.. "fLaC"u8, .. Block(0, false, new byte[34]), .. Block(4, true, Vorbis("TITLE=Pier", "genre=Emo; Pop Punk")), .. Audio]);

        Assert.IsTrue(MusicGenreSplitter.TryApply(path, ".flac", MusicGenreSplitter.Split("Emo; Pop Punk")));

        var data = File.ReadAllBytes(path);
        var text = Encoding.UTF8.GetString(data);

        Assert.Contains("GENRE=Emo", text);
        Assert.Contains("GENRE=Pop Punk", text);
        Assert.DoesNotContain("Emo; Pop Punk", text);
        CollectionAssert.AreEqual(Audio, data[^Audio.Length..]);

        var tags = MusicTagReader.Read(path);
        Assert.AreEqual("Pier", tags.Title);
        Assert.AreEqual("Emo; Pop Punk", tags.Genre);
    }

    [TestMethod]
    public void An_mp3_file_keeps_its_genres_apart_in_one_frame()
    {
        var path = Path.Combine(Folder, "01 Pier.mp3");
        File.WriteAllBytes(path, [.. Id3v23(Frame("TIT2", [0, .. "Pier"u8]), Frame("TCON", [0, .. "Emo; Pop Punk"u8])), .. Audio]);

        Assert.IsTrue(MusicGenreSplitter.TryApply(path, ".mp3", ["Emo", "Pop Punk", "Shoegaze"]));

        var data = File.ReadAllBytes(path);

        Assert.Contains("Emo\0Pop Punk\0Shoegaze", Encoding.Latin1.GetString(data));
        CollectionAssert.AreEqual(Audio, data[^Audio.Length..]);

        var tags = MusicTagReader.Read(path);
        Assert.AreEqual("Pier", tags.Title);
        Assert.AreEqual("Emo; Pop Punk; Shoegaze", tags.Genre);
    }

    [TestMethod]
    public void Genres_that_need_unicode_are_written_as_utf16_each()
    {
        var path = Path.Combine(Folder, "02 Gulls.mp3");
        File.WriteAllBytes(path, [.. Id3v23(Frame("TCON", [0, .. "Rock"u8])), .. Audio]);

        Assert.IsTrue(MusicGenreSplitter.TryApply(path, ".mp3", ["Rock", "J-Pop ポップ"]));

        Assert.AreEqual("Rock; J-Pop ポップ", MusicTagReader.Read(path).Genre);
    }

    [TestMethod]
    public void One_genre_or_another_kind_of_file_is_left_alone()
    {
        var path = Path.Combine(Folder, "03 Night Pier.m4a");
        File.WriteAllBytes(path, Audio);

        Assert.IsFalse(MusicGenreSplitter.TryApply(path, ".mp3", ["Emo"]));
        Assert.IsFalse(MusicGenreSplitter.TryApply(path, ".m4a", ["Emo", "Pop Punk"]));
        CollectionAssert.AreEqual(Audio, File.ReadAllBytes(path));
    }
}
