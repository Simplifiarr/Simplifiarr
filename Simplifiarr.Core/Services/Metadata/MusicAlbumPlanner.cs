using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Decides what would change on an album's tracks from a MusicBrainz
/// release: for each field the Music tab leaves on, the tracks that lack it
/// (or, when the tab overwrites, that differ). Pure: nothing is read or written.
/// </summary>
public static class MusicAlbumPlanner
{
    public const string SourceName = "MusicBrainz";

    /// <summary>The tags a field writes.</summary>
    public static MusicTagParts Parts(string field) =>
        field switch
        {
            MetadataFields.Title => MusicTagParts.Album,
            MetadataFields.AlbumArtist => MusicTagParts.AlbumArtist,
            MetadataFields.Year => MusicTagParts.Year,
            MetadataFields.Genres => MusicTagParts.Genre,
            MetadataFields.TrackTitles => MusicTagParts.Title,
            MetadataFields.TrackArtists => MusicTagParts.Artist,
            MetadataFields.TrackNumbers => MusicTagParts.Track | MusicTagParts.Disc,
            MetadataFields.Ids => MusicTagParts.Ids,
            _ => MusicTagParts.None
        };

    public static MusicTagParts Parts(IEnumerable<string> fields) =>
        fields.Aggregate(MusicTagParts.None, (parts, field) => parts | Parts(field));

    /// <summary>Copies these tags from one set to another.</summary>
    public static void Take(MusicTags target, MusicTags source, MusicTagParts parts)
    {
        if (parts.HasFlag(MusicTagParts.Title)) target.Title = source.Title;
        if (parts.HasFlag(MusicTagParts.Artist)) target.Artist = source.Artist;
        if (parts.HasFlag(MusicTagParts.AlbumArtist)) target.AlbumArtist = source.AlbumArtist;
        if (parts.HasFlag(MusicTagParts.Album)) target.Album = source.Album;
        if (parts.HasFlag(MusicTagParts.Track)) target.Track = source.Track;
        if (parts.HasFlag(MusicTagParts.Disc)) target.Disc = source.Disc;
        if (parts.HasFlag(MusicTagParts.Year)) target.Year = source.Year;
        if (parts.HasFlag(MusicTagParts.Genre)) target.Genre = source.Genre;

        if (parts.HasFlag(MusicTagParts.Ids))
        {
            foreach (var id in MusicIdTags.All)
            {
                id.Set(target, id.Get(source));
            }
        }
    }

    /// <summary>A track that lacks this field (ids: only where they can be written).</summary>
    public static bool Blank(MusicTrack track, string field) =>
        field switch
        {
            MetadataFields.Title => track.Tags.Album is null,
            MetadataFields.AlbumArtist => track.Tags.AlbumArtist is null,
            MetadataFields.Year => track.Tags.Year is null,
            MetadataFields.Genres => track.Tags.Genre is null,
            MetadataFields.TrackTitles => track.Tags.Title is null,
            MetadataFields.TrackArtists => track.Tags.Artist is null,
            // A disc folder's track tagged another disc (or none) is on the wrong disc.
            MetadataFields.TrackNumbers => track.Tags.Track is null || track.FolderDisc is { } disc && track.Tags.Disc != disc,
            MetadataFields.Ids => MusicIdTags.CanWrite(track.Extension) && track.Tags.MbAlbumId is null,
            _ => false
        };

    /// <summary>
    /// The fields worth looking the album up for: on, and missing on a
    /// track that can be written (any of them, when the tab overwrites).
    /// </summary>
    public static IReadOnlyList<string> Needed(IReadOnlyList<MusicTrack> writable, MetadataKindRules rules) =>
        writable.Count == 0
            ? []
            : MetadataFields.Album
                .Select(field => field.Key)
                .Where(rules.IsOn)
                .Where(field => rules.Overwrite || writable.Any(track => Blank(track, field)))
                .ToList();

    /// <summary>
    /// An album whose discs are each in a folder of their own beside the
    /// others ("Grey Tide Disc 1", "Grey Tide Disc 2"): where each track goes
    /// to put them in one album folder ("Grey Tide\CD 01", "Grey Tide\CD 02").
    /// Empty for an album in one folder.
    /// </summary>
    public static IReadOnlyList<MusicMove> DiscMoves(IReadOnlyList<MusicTrack> tracks, MusicLayout? layoutOrDefault = null)
    {
        var folders = tracks.Select(track => track.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (folders.Count < 2)
        {
            return [];
        }

        var joined = folders.Select(MusicAnalyzer.JoinedFolder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (joined is not [{ } into])
        {
            return [];
        }

        // Each disc in a folder of its own inside the album's, as Lidarr lays them out.
        var layout = layoutOrDefault ?? MusicLayout.Default;

        return tracks
            .OrderBy(track => track.OnDisc)
            .ThenBy(track => track.Path, StringComparer.OrdinalIgnoreCase)
            .Select(track => new MusicMove(track.Path, Path.Combine(into, layout.DiscFolder(track.OnDisc), Path.GetFileName(track.Path))))
            .ToList();
    }

    /// <summary>The album as the review list shows it; its folder is its id.</summary>
    public static MetadataItem Item(string folder, IReadOnlyList<MusicTrack> tracks)
    {
        // A disc's folder is named for the album, not "… Disc 1".
        var (artist, album, year) = MusicAlbumLookup.Guess(tracks, MusicAnalyzer.JoinedFolder(folder) ?? folder);

        List<string> Distinct(Func<MusicTags, string?> pick) =>
            tracks.Select(track => pick(track.Tags)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return new MetadataItem
        {
            Id = folder,
            Kind = MetadataKind.Music,
            Name = artist.Length > 0 ? $"{artist} - {album}" : album,
            Year = int.TryParse(year, out var number) ? number : null,
            Path = folder,
            Current = new Dictionary<string, List<string>>
            {
                [MetadataFields.Title] = Distinct(tags => tags.Album),
                [MetadataFields.AlbumArtist] = Distinct(tags => tags.AlbumArtist),
                [MetadataFields.Year] = Distinct(tags => tags.Year),
                [MetadataFields.Genres] = Distinct(tags => tags.Genre),
                [MetadataFields.Ids] = Distinct(tags => tags.MbAlbumId).Select(id => MetadataIds.Make("release", id)).ToList()
            }
        };
    }

    /// <summary>
    /// What would change on the album. <paramref name="unwritable"/>: tracks
    /// that are seeding (or can't be written), left as they are.
    /// <paramref name="byId"/>: the release was found by an id the tracks
    /// (or someone) gave, not by searching. <paramref name="note"/>: said
    /// first among the review's notes. <paramref name="answers"/>: what
    /// someone said about tracks lined up by their number only.
    /// </summary>
    public static MetadataReview Plan(
        MetadataItem item,
        IReadOnlyList<MusicTrack> tracks,
        IReadOnlySet<string> unwritable,
        MusicMatch? match,
        IReadOnlyList<string> genres,
        MetadataKindRules rules,
        bool byId,
        string? note = null,
        MusicTrackAnswers? answers = null)
    {
        if (match is null)
        {
            return new MetadataReview { Item = item, Match = MetadataMatch.None };
        }

        var release = match.Release;
        var foundAs = FoundAs(release);
        var source = release.Source;
        var fromMusicBrainz = source == MusicAlbumSources.MusicBrainz;

        if (!match.FitsWholeFolder)
        {
            var missing = match.Unmatched.Select(path => Path.GetFileNameWithoutExtension(path)).ToList();
            var named = string.Join(", ", missing.Take(4).Select(name => $"\"{name}\"")) + (missing.Count > 4 ? $" and {missing.Count - 4} more" : string.Empty);

            return new MetadataReview
            {
                Item = item,
                Match = MetadataMatch.Unsure,
                FoundAs = foundAs,
                Link = release.Url,
                MatchSource = source,
                MatchId = release.Id,
                Partial = true,
                Problem =
                    $"{missing.Count} of its {tracks.Count} tracks aren't on this release ({named}), so nothing is changed: " +
                    "half an album with new tags would split in two. If it's fine as it is, choose Leave as is; pick the right release with Not this one; " +
                    (fromMusicBrainz ? "or, if the folder holds tracks of more than one release, use Split into releases." : "or find it on MusicBrainz to split it into releases.")
            };
        }

        var byPath = tracks.ToDictionary(track => track.Path, StringComparer.OrdinalIgnoreCase);
        var genre = genres.Count > 0 ? string.Join("; ", genres) : null;
        var planned = new List<MetadataAlbumTrack>();
        var questions = new List<MetadataTrackQuestion>();
        var notOnIt = 0;

        foreach (var proposal in match.Tracks)
        {
            if (unwritable.Contains(proposal.Path) || !byPath.TryGetValue(proposal.Path, out var track))
            {
                continue;
            }

            if (answers?.NotOnIt.Contains(proposal.Path) == true)
            {
                notOnIt++;

                continue;
            }

            var proposed = proposal.NewTags.Copy();
            proposed.Genre = genre;

            if (!MusicIdTags.CanWrite(track.Extension))
            {
                foreach (var id in MusicIdTags.All)
                {
                    id.Set(proposed, null);
                }
            }

            var fields =
                MetadataFields.Album
                    .Select(field => field.Key)
                    .Where(rules.IsOn)
                    .Where(field => Changes(track, proposed, field, rules.Overwrite))
                    .ToList();

            if (fields.Count > 0)
            {
                planned.Add(new MetadataAlbumTrack(track.Path, track.Tags, proposed, fields));

                // Only asked when something would be written to it.
                if (proposal.By == MusicTrackMatchedBy.Number && proposal.OldTitle is { } yours && answers?.Same.Contains(proposal.Path) != true)
                {
                    questions.Add(new MetadataTrackQuestion(proposal.Path, proposal.NewTags.Disc, proposal.NewTags.Track ?? 0, yours, proposal.NewTags.Title ?? string.Empty));
                }
            }
        }

        // In the album's order, so the list reads like its track list.
        planned = planned.OrderBy(entry => entry.New.Disc ?? 1).ThenBy(entry => entry.New.Track ?? int.MaxValue).ToList();

        var changes = new List<MetadataChange>();

        foreach (var field in MetadataFields.Album.Select(field => field.Key))
        {
            var touched = planned.Where(entry => entry.Fields.Contains(field)).ToList();

            if (touched.Count > 0)
            {
                var (now, proposedValues) = Rows(field, touched, match.Release.Media.Count > 1);
                changes.Add(new MetadataChange(field, now, proposedValues, source));
            }
        }

        var notes = new List<string>();
        var discMoves = DiscMoves(tracks);

        if (discMoves.Count > 0 && unwritable.Count == 0)
        {
            var from = discMoves.Select(move => Path.GetFileName(Path.GetDirectoryName(move.From)!)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var album = MusicAnalyzer.AlbumFolder(Path.GetDirectoryName(discMoves[0].To)!);
            var to = discMoves.Select(move => Path.GetRelativePath(Path.GetDirectoryName(album)!, Path.GetDirectoryName(move.To)!)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            changes.Insert(0, new MetadataChange(MetadataFields.DiscFolders, from, to, "Its folders"));
        }
        else if (discMoves.Count > 0)
        {
            notes.Add("Its discs are in folders of their own, but some of its tracks are seeding, so they can't be put in one folder.");
            discMoves = [];
        }

        if (unwritable.Count > 0)
        {
            notes.Add(unwritable.Count == 1
                ? "One of its tracks is seeding (or can't be written), so it's left as it is."
                : $"{unwritable.Count} of its tracks are seeding (or can't be written), so they're left as they are.");
        }

        if (notOnIt > 0)
        {
            notes.Add(notOnIt == 1
                ? "One track you said isn't on this release is left as it is."
                : $"{notOnIt} tracks you said aren't on this release are left as they are.");
        }

        if (questions.Count > 0)
        {
            notes.Insert(0, questions.Count == 1
                ? "One track's title differs from the release's track at its number. Say whether it's the same track, then it can be applied."
                : $"{questions.Count} tracks' titles differ from the release's tracks at their numbers. Say whether each is the same track, then it can be applied.");
        }

        // Another source's album is never taken as sure: only one site says
        // so. A track lined up by number alone isn't sure until someone says.
        var sure = questions.Count == 0 && (byId || fromMusicBrainz && LooksExact(item, tracks, match));

        // A track question says what to check; "check it's this album" would only blur it.
        if (!sure && questions.Count == 0)
        {
            notes.Insert(0, fromMusicBrainz
                ? "The best of the releases found. Check it's this album and edition."
                : $"Found on {source}, not MusicBrainz. Check it's this album and edition.");
        }

        if (note is not null)
        {
            notes.Insert(0, note);
        }

        return new MetadataReview
        {
            Item = item,
            Match = sure ? MetadataMatch.Exact : MetadataMatch.Unsure,
            FoundAs = foundAs,
            Link = release.Url,
            MatchSource = source,
            Changes = changes,
            Problem = notes.Count > 0 ? string.Join(" ", notes) : null,
            Album = new MetadataAlbum(planned),
            MatchId = release.Id,
            Questions = questions.OrderBy(question => question.Disc ?? 1).ThenBy(question => question.Number).ToList(),
            DiscMoves = discMoves
        };
    }

    /// <summary>
    /// Every track is on the release and found there by its own title, the
    /// release has no more tracks than the folder, and the album's name
    /// (and artist, when known) is the release's.
    /// </summary>
    private static bool LooksExact(MetadataItem item, IReadOnlyList<MusicTrack> tracks, MusicMatch match)
    {
        var (artist, album, _) = MusicAlbumLookup.Guess(tracks, item.Path);
        var plain = MusicAnalyzer.WithoutEdition(album);

        return match.Unmatched.Count == 0 &&
               match.Tracks.All(track => track.By is MusicTrackMatchedBy.Title or MusicTrackMatchedBy.Sound) &&
               match.Release.TrackCount == tracks.Count &&
               tracks.All(track => track.Tags.Title is not null) &&
               (MusicAnalyzer.NameMatches(match.Release.Title, plain) || MusicAnalyzer.NameMatches(plain, match.Release.Title)) &&
               (artist.Length == 0 || MusicAnalyzer.NameMatches(match.Release.Artist, artist) || MusicAnalyzer.NameMatches(artist, match.Release.Artist));
    }

    /// <summary>"Artist - Title (2019, GB, CD)": enough to tell editions apart.</summary>
    public static string FoundAs(MbRelease release)
    {
        var details =
            new[] { release.Year, release.Country, release.Media.FirstOrDefault()?.Format, release.Disambiguation }
                .Where(detail => !string.IsNullOrWhiteSpace(detail))
                .ToList();

        return $"{release.Artist} - {release.Title}" + (details.Count > 0 ? $" ({string.Join(", ", details)})" : string.Empty);
    }

    /// <summary>Whether a field would change on a track.</summary>
    private static bool Changes(MusicTrack track, MusicTags proposed, string field, bool overwrite)
    {
        var now = track.Tags;

        if (field == MetadataFields.Ids)
        {
            var ids = MusicIdTags.For(track.Extension).ToList();

            if (ids.Count == 0 || proposed.MbAlbumId is null)
            {
                return false;
            }

            return now.MbAlbumId is null ||
                   overwrite && ids.Any(id => id.Get(proposed) is { } value && !string.Equals(id.Get(now), value, StringComparison.OrdinalIgnoreCase));
        }

        if (field == MetadataFields.TrackNumbers)
        {
            if (proposed.Track is null)
            {
                return false;
            }

            var missing = now.Track is null || proposed.Disc is not null && now.Disc is null;

            // Its folder says which disc it's on: a tag saying another is wrong, overwriting or not.
            var wrongDisc = track.FolderDisc is not null && proposed.Disc is not null && now.Disc != proposed.Disc;

            return missing || wrongDisc || overwrite && (now.Track != proposed.Track || proposed.Disc is not null && now.Disc != proposed.Disc);
        }

        var (old, value) =
            field switch
            {
                MetadataFields.Title => (now.Album, proposed.Album),
                MetadataFields.AlbumArtist => (now.AlbumArtist, proposed.AlbumArtist),
                MetadataFields.Year => (now.Year, proposed.Year),
                MetadataFields.Genres => (now.Genre, proposed.Genre),
                MetadataFields.TrackTitles => (now.Title, proposed.Title),
                MetadataFields.TrackArtists => (now.Artist, proposed.Artist),
                _ => (null, null)
            };

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (old is null)
        {
            return true;
        }

        // A change of case is a real correction for names, but genres are compared without it.
        var comparison = field == MetadataFields.Genres ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return overwrite && !string.Equals(old.Trim(), value.Trim(), comparison);
    }

    /// <summary>The "Now" and "New" a field shows for the tracks it changes.</summary>
    private static (List<string> Now, List<string> New) Rows(string field, List<MetadataAlbumTrack> tracks, bool multiDisc)
    {
        List<string> Album(Func<MusicTags, string?> pick) =>
            tracks.Select(track => pick(track.Now)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

        List<string> NewAlbum(Func<MusicTags, string?> pick) =>
            tracks.Select(track => pick(track.New)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

        string Number(MusicTags tags) =>
            tags.Track is not { } number
                ? "--"
                : multiDisc && tags.Disc is { } disc ? $"{disc}-{number:00}" : $"{number:00}";

        // Each track's line starts with its new number, so Now and New line up.
        List<string> Lines(Func<MusicTags, string?> pick, string blank) =>
            tracks.Select(track => $"{Number(track.New)} {pick(track.Now) ?? blank}").ToList();

        List<string> NewLines(Func<MusicTags, string?> pick) =>
            tracks.Select(track => $"{Number(track.New)} {pick(track.New)}").ToList();

        return field switch
        {
            MetadataFields.Title => (Album(tags => tags.Album), NewAlbum(tags => tags.Album)),
            MetadataFields.AlbumArtist => (Album(tags => tags.AlbumArtist), NewAlbum(tags => tags.AlbumArtist)),
            MetadataFields.Year => (Album(tags => tags.Year), NewAlbum(tags => tags.Year)),
            MetadataFields.Genres => (Album(tags => tags.Genre), NewAlbum(tags => tags.Genre)),
            MetadataFields.Ids =>
                (Album(tags => tags.MbAlbumId).Select(id => MetadataIds.Make("release", id)).ToList(),
                 NewAlbum(tags => tags.MbAlbumId).Select(id => MetadataIds.Make("release", id)).ToList()),
            MetadataFields.TrackTitles => (Lines(tags => tags.Title, "(no title)"), NewLines(tags => tags.Title)),
            MetadataFields.TrackArtists => (Lines(tags => tags.Artist, "(no artist)"), NewLines(tags => tags.Artist)),
            MetadataFields.TrackNumbers =>
                (tracks.Select(track => $"{Number(track.Now)} {track.New.Title}").ToList(),
                 tracks.Select(track => $"{Number(track.New)} {track.New.Title}").ToList()),
            _ => ([], [])
        };
    }
}
