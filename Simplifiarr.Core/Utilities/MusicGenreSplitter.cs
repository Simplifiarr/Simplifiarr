using System.Buffers.Binary;
using System.Text;

namespace Simplifiarr.Core.Utilities;

/// <summary>
/// Stores several genres as several values, the way Jellyfin reads them:
/// a FLAC file gets a GENRE comment each, an MP3 one TCON frame with the
/// genres apart (a zero between them). ffmpeg can only write one value, so
/// "Emo; Pop Punk" would otherwise reach Jellyfin as a single genre.
/// </summary>
public static class MusicGenreSplitter
{
    /// <summary>The genres in a tag value, one each ("Emo; Pop Punk" is two).</summary>
    public static List<string> Split(string? genre) =>
        (genre ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Rewrites the file's genre as separate values. False when it isn't a
    /// FLAC or MP3 file it can read, which leaves the file as it was.
    /// </summary>
    public static bool TryApply(string path, string extension, IReadOnlyList<string> genres)
    {
        if (genres.Count < 2)
        {
            return false;
        }

        var data = File.ReadAllBytes(path);

        var rewritten =
            extension.Equals(".flac", StringComparison.OrdinalIgnoreCase) ? Flac(data, genres)
            : extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? Mp3(data, genres)
            : null;

        if (rewritten is null)
        {
            return false;
        }

        File.WriteAllBytes(path, rewritten);

        return true;
    }

    /// <summary>The FLAC file with its GENRE comments replaced by one per genre; null when it can't be read.</summary>
    public static byte[]? Flac(byte[] data, IReadOnlyList<string> genres)
    {
        if (data.Length < 8 || Encoding.ASCII.GetString(data, 0, 4) != "fLaC")
        {
            return null;
        }

        using var output = new MemoryStream(data.Length + 256);
        output.Write(data, 0, 4);
        var at = 4;
        var found = false;

        while (true)
        {
            if (at + 4 > data.Length)
            {
                return null;
            }

            var header = data[at];
            var last = (header & 0x80) != 0;
            var type = header & 0x7F;
            var length = (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];

            if (at + 4 + length > data.Length)
            {
                return null;
            }

            var body = data.AsSpan(at + 4, length);

            if (type == 4 && !found)
            {
                if (Comments(body, genres) is not { } replaced)
                {
                    return null;
                }

                body = replaced;
                found = true;
            }

            if (body.Length > 0xFFFFFF)
            {
                return null;
            }

            output.WriteByte(header);
            output.WriteByte((byte)(body.Length >> 16));
            output.WriteByte((byte)(body.Length >> 8));
            output.WriteByte((byte)body.Length);
            output.Write(body);
            at += 4 + length;

            if (last)
            {
                break;
            }
        }

        if (!found)
        {
            return null;
        }

        output.Write(data, at, data.Length - at);

        return output.ToArray();
    }

    private static byte[]? Comments(ReadOnlySpan<byte> body, IReadOnlyList<string> genres)
    {
        if (body.Length < 8)
        {
            return null;
        }

        var vendorLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(body);

        if (vendorLength < 0 || 4 + vendorLength + 4 > body.Length)
        {
            return null;
        }

        var at = 4 + vendorLength;
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[at..]);
        at += 4;
        var kept = new List<byte[]>();

        for (var index = 0; index < count; index++)
        {
            if (at + 4 > body.Length)
            {
                return null;
            }

            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[at..]);

            if (length < 0 || at + 4 + length > body.Length)
            {
                return null;
            }

            var comment = body.Slice(at + 4, length).ToArray();
            at += 4 + length;

            if (!(comment.Length >= 6 && Encoding.ASCII.GetString(comment, 0, 6).Equals("GENRE=", StringComparison.OrdinalIgnoreCase)))
            {
                kept.Add(comment);
            }
        }

        kept.AddRange(genres.Select(genre => Encoding.UTF8.GetBytes($"GENRE={genre}")));

        using var output = new MemoryStream();
        output.Write(body[..(4 + vendorLength)]);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)kept.Count);
        output.Write(number);

        foreach (var comment in kept)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)comment.Length);
            output.Write(number);
            output.Write(comment);
        }

        return output.ToArray();
    }

    /// <summary>The MP3 file with its TCON frame holding the genres apart; null when it can't be read.</summary>
    public static byte[]? Mp3(byte[] data, IReadOnlyList<string> genres)
    {
        if (data.Length < 10 || Encoding.ASCII.GetString(data, 0, 3) != "ID3")
        {
            return null;
        }

        var version = data[3];
        var flags = data[5];

        // Unsynchronised tags and extended headers are left alone.
        if (version is not (3 or 4) || (flags & 0xC0) != 0)
        {
            return null;
        }

        var size = Synchsafe(data, 6);
        var end = 10 + size;

        if (end > data.Length)
        {
            return null;
        }

        using var frames = new MemoryStream(size + 64);
        var at = 10;
        var found = false;

        while (at + 10 <= end && data[at] != 0)
        {
            var id = Encoding.ASCII.GetString(data, at, 4);
            var length = version == 4 ? Synchsafe(data, at + 4) : BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + 4));

            if (length < 0 || at + 10 + length > end)
            {
                return null;
            }

            if (id == "TCON" && !found)
            {
                var body = GenreText(genres, version);
                frames.Write(data, at, 4);
                frames.Write(version == 4 ? ToSynchsafe(body.Length) : BigEndian(body.Length));
                frames.Write(data, at + 8, 2);
                frames.Write(body);
                found = true;
            }
            else
            {
                frames.Write(data, at, 10 + length);
            }

            at += 10 + length;
        }

        if (!found)
        {
            return null;
        }

        // Some padding, so a later edit can grow the tag in place.
        frames.Write(new byte[Math.Max(0, end - at)]);

        var tag = frames.ToArray();

        using var output = new MemoryStream(data.Length + 64);
        output.Write(data, 0, 6);
        output.Write(ToSynchsafe(tag.Length));
        output.Write(tag);
        output.Write(data, end, data.Length - end);

        return output.ToArray();
    }

    // Latin-1 when every genre fits, otherwise UTF-16 with a BOM on each; a zero between them.
    private static byte[] GenreText(IReadOnlyList<string> genres, byte version)
    {
        var latin1 = Encoding.Latin1;

        if (genres.All(genre => latin1.GetString(latin1.GetBytes(genre)) == genre))
        {
            return [0, .. latin1.GetBytes(string.Join('\0', genres))];
        }

        if (version == 4)
        {
            return [3, .. Encoding.UTF8.GetBytes(string.Join('\0', genres))];
        }

        var bytes = new List<byte> { 1 };

        for (var index = 0; index < genres.Count; index++)
        {
            if (index > 0)
            {
                bytes.AddRange([0, 0]);
            }

            bytes.AddRange([0xFF, 0xFE]);
            bytes.AddRange(Encoding.Unicode.GetBytes(genres[index]));
        }

        return [.. bytes];
    }

    private static int Synchsafe(byte[] data, int at) =>
        ((data[at] & 0x7F) << 21) | ((data[at + 1] & 0x7F) << 14) | ((data[at + 2] & 0x7F) << 7) | (data[at + 3] & 0x7F);

    private static byte[] ToSynchsafe(int value) =>
        [(byte)((value >> 21) & 0x7F), (byte)((value >> 14) & 0x7F), (byte)((value >> 7) & 0x7F), (byte)(value & 0x7F)];

    private static byte[] BigEndian(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);

        return bytes;
    }
}
