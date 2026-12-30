using System.Collections.Concurrent;
using System.Text.Json;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services.Metadata;

/// <summary>
/// Which episode each file really is, before its details are looked up:
/// from Sonarr's list of the show, or TVDB's when Sonarr hasn't got it.
/// </summary>
public partial class MetadataFixerService
{
    /// <summary>The lists read during one check, each asked for once.</summary>
    private sealed class NumberingRun(MetadataFixerService fixer, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        private readonly ConcurrentDictionary<string, Lazy<Task<EpisodeList?>>> _lists = new();
        private readonly Lazy<Task<IReadOnlyList<SonarrListedShow>>> _shows = new(() => fixer.SonarrShowsAsync(cancellationToken));

        public async Task<SonarrListedShow?> InSonarrAsync(MetadataItem show)
        {
            var shows = await _shows.Value;
            var folder = EpisodeNumbers.PathKey(show.Path);

            return shows.FirstOrDefault(other => other.Folder.Length > 0 && EpisodeNumbers.PathKey(other.Folder) == folder)
                   ?? (show.IdFrom("tvdb") is { Length: > 0 } id ? shows.FirstOrDefault(other => other.TvdbId == id) : null);
        }

        public Task<EpisodeList?> ListAsync(MetadataItem show, SonarrListedShow? inSonarr, IReadOnlyList<string> ids) =>
            // Asked for without ids it can only be Sonarr's, which mustn't stand in for TVDB's.
            _lists.GetOrAdd(ids.Count == 0 ? show.Id + "|" : show.Id, _ => new(() => fixer.EpisodeListAsync(inSonarr, ids, settings, cancellationToken))).Value;
    }

    private async Task<IReadOnlyList<SonarrListedShow>> SonarrShowsAsync(CancellationToken cancellationToken)
    {
        if (_sonarrLists is null)
        {
            return [];
        }

        try
        {
            return await _sonarrLists.GetShowsAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
        {
            AppLog.Warn("Sonarr couldn't be asked which episode each file is; TVDB's lists are used instead.", exception);

            return [];
        }
    }

    private async Task<EpisodeList?> EpisodeListAsync(SonarrListedShow? inSonarr, IReadOnlyList<string> ids, SimplifiarrSettings settings, CancellationToken cancellationToken)
    {
        if (inSonarr is not null)
        {
            try
            {
                if (await _sonarrLists!.GetAsync(inSonarr, cancellationToken) is { Episodes.Count: > 0 } list)
                {
                    return list;
                }
            }
            catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
            {
                AppLog.Warn("Sonarr couldn't be asked for a show's episodes; TVDB's list is used instead.", exception);
            }
        }

        try
        {
            return _sources.OfType<TvdbSource>().FirstOrDefault() is { } tvdb
                ? await tvdb.EpisodeListAsync(MetadataIds.Get(ids, "tvdb"), settings, cancellationToken)
                : null;
        }
        catch (InvalidOperationException)
        {
            // Looking its details up says what's wrong with TVDB.
            return null;
        }
    }

    private static bool IsUnreachable(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or JsonException or InvalidOperationException or UriFormatException ||
        exception is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    /// <summary>
    /// The episode this file really is, and the item as that episode. Both
    /// as they were when nothing says otherwise.
    /// </summary>
    private async Task<(MetadataItem Item, NumberedEpisode? Numbered)> NumberAsync(
        MetadataItem episode,
        MetadataItem show,
        NumberingRun run,
        Func<Task<SeriesContext>> context,
        Func<Task<IReadOnlyList<string>>> files)
    {
        // A number typed in by hand stands, and in another order (absolute, DVD) the server's numbers mean something else.
        if (show.DisplayOrder.Length > 0 && !show.DisplayOrder.Equals("aired", StringComparison.OrdinalIgnoreCase) ||
            _decisions.IsTyped(MetadataKind.Tv, episode.Id, MetadataFields.Number, episode.Get(MetadataFields.Number)))
        {
            return (episode, null);
        }

        var inSonarr = await run.InSonarrAsync(show);

        // Several episodes in one file are Sonarr's to number; only another episode's details are put right.
        if (episode.IsMultiEpisode)
        {
            return inSonarr is not null &&
                   await run.ListAsync(show, inSonarr, []) is { } sonarrs &&
                   EpisodeNumbers.SeveralWithOthersDetails(episode, sonarrs) is { Episode: { } first } several
                ? (episode.As(first.Season, first.Number, new ListedNumber(first.TvdbId, first.Aired, first.Absolute, true), episode.EpisodeEnd), several)
                : (episode, null);
        }

        var anime = inSonarr?.IsAnime == true || AniDbSource.IsAnime(show);

        if (!EpisodeNumbers.NeedsLook(episode, anime))
        {
            // TMDB can count a two-parter as one episode where Sonarr counts
            // two. The number is right then, but what the server looked up by it is the next episode's.
            return inSonarr is not null &&
                   await run.ListAsync(show, inSonarr, []) is { } known &&
                   EpisodeNumbers.WithOthersDetails(episode, known) is { Episode: { } own } mixedUp
                ? (episode.As(own.Season, own.Number, new ListedNumber(own.TvdbId, own.Aired, own.Absolute, true)), mixedUp)
                : (episode, null);
        }

        var list = await run.ListAsync(show, inSonarr, (await context()).Ids);
        var folder = Path.GetDirectoryName(episode.Path);
        var beside = anime ? (await files()).Where(path => Path.GetDirectoryName(path) == folder).ToList() : [];

        if (EpisodeNumbers.Resolve(episode, list, anime, beside) is not { } numbered)
        {
            return (episode, null);
        }

        if (numbered.Episode is not { } found)
        {
            return (episode, numbered);
        }

        // Its details are another episode's when its id says so, or when it
        // had another number and hasn't this one's title.
        var id = episode.IdFrom("tvdb");

        var replace =
            id.Length > 0 && found.TvdbId.Length > 0
                ? id != found.TvdbId
                : episode.EpisodeCode.Length > 0 && episode.EpisodeCode != found.Code && !EpisodeNumbers.HasTitleOf(episode, found);

        return (episode.As(found.Season, found.Number, new ListedNumber(found.TvdbId, found.Aired, found.Absolute, replace)), numbered);
    }

    /// <summary>The number as a change, when the server has another or none and the tab may set it.</summary>
    private static MetadataChange? NumberChange(MetadataItem item, NumberedEpisode numbered, MetadataKindRules rules)
    {
        var now = item.Get(MetadataFields.Number);

        return numbered.Episode is { } episode && !item.LockedInServer && rules.IsOn(MetadataFields.Number) && now.FirstOrDefault() != episode.Code
            ? new MetadataChange(MetadataFields.Number, now, [episode.Code], numbered.Source)
            : null;
    }

    /// <summary>Whether there's anything to look up or set on an episode.</summary>
    private static bool IsWanted(MetadataItem episode, NumberedEpisode? numbered, MetadataKindRules rules) =>
        !episode.LockedInServer &&
        (episode.Known?.Replace == true ||
         numbered is not null && NumberChange(episode, numbered, rules) is not null ||
         MetadataPlanner.Needed(episode, rules, MetadataFields.Episode).Count > 0);

    /// <summary>
    /// The review of a file with several episodes, looked up as the first of
    /// them, with one title and description for them all.
    /// </summary>
    private static async Task<MetadataReview> SeveralAsync(
        MetadataReview review,
        NumberedEpisode numbered,
        MetadataKindRules rules,
        IReadOnlyList<IMetadataSource> sources,
        SimplifiarrSettings settings,
        CancellationToken cancellationToken)
    {
        if (review.Problem is not null)
        {
            return review;
        }

        var item = review.Item;
        var reviews = new List<MetadataReview> { review };

        foreach (var episode in numbered.All.Skip(1))
        {
            var part = item.As(episode.Season, episode.Number, new ListedNumber(episode.TvdbId, episode.Aired, episode.Absolute, true));
            part.SeriesIds = item.SeriesIds;
            reviews.Add((await ReviewAsync(part, rules, MetadataFields.Episode, sources, settings, null, cancellationToken)).Review);
        }

        // A site that has the parts as one gives the same for each. Without
        // an air date its number alone can be the next episode's: not used.
        var usable = reviews.Where((other, index) => index == 0 || other.MatchSource == TvdbSource.SourceName || numbered.All[index].Aired.Length > 0).ToList();
        var titles = usable.Select(other => Value(other, MetadataFields.Title)).Where(title => title.Length > 0).ToList();
        var plots = usable.Select(other => Value(other, MetadataFields.Plot)).Where(plot => plot.Length > 0).Distinct().ToList();
        var changes = review.Changes.ToList();

        Set(MetadataFields.Title, EpisodeNumbers.TitleOf(titles.Count > 0 ? titles : numbered.All.Select(episode => episode.Title)));
        Set(MetadataFields.Plot, string.Join(" / ", plots));

        return new MetadataReview
        {
            Item = item,
            Match = review.Match,
            FoundAs = review.FoundAs,
            Link = review.Link,
            MatchSource = review.MatchSource,
            Changes = changes,
            Found = review.Found
        };

        static string Value(MetadataReview from, string field) =>
            from.Found.FirstOrDefault(found => found.Match != MetadataMatch.None && !MetadataPlanner.IsBlank(found.Values.GetValueOrDefault(field)))?.Values[field][0] ?? string.Empty;

        void Set(string key, string value)
        {
            var at = changes.FindIndex(change => change.Field == key);
            var source = at >= 0 ? changes[at].Source : review.MatchSource.Length > 0 ? review.MatchSource : numbered.Source;

            if (at >= 0)
            {
                changes.RemoveAt(at);
            }

            if (value.Length > 0 && rules.IsOn(key) && !item.LockedInServer && !item.LockedFields.Contains(key) && item.Get(key).FirstOrDefault() != value)
            {
                changes.Insert(at >= 0 ? at : 0, new MetadataChange(key, item.Get(key), [value], source));
            }
        }
    }

    /// <summary>A review of an episode whose number was worked out: the number with it, and what needs a look.</summary>
    private static MetadataReview Numbered(MetadataReview review, NumberedEpisode numbered, MetadataKindRules rules)
    {
        var item = review.Item;
        var found = numbered.Episode!;
        var had = item.Get(MetadataFields.Number).FirstOrDefault();
        var changes = review.Changes.Where(change => change.Field != MetadataFields.Number).ToList();

        // The other episode's TVDB id goes too, whichever site gave the details.
        var ids = changes.FindIndex(change => change.Field == MetadataFields.Ids);

        if (item.Known is { Replace: true, TvdbId.Length: > 0 } known && ids >= 0 && MetadataIds.Get(changes[ids].New, "tvdb").Length == 0)
        {
            changes[ids] = changes[ids] with { New = [.. changes[ids].New, MetadataIds.Make("tvdb", known.TvdbId)] };
        }

        if (NumberChange(item, numbered, rules) is { } number)
        {
            changes.Insert(0, number);
        }

        var why =
            had is not null && had != found.Code
                ? $"Jellyfin has it as {had}, but {numbered.Why}." + (item.Known!.Replace ? " The details it has now look like the other episode's, so they're replaced too." : string.Empty)
                : item.Known!.Replace
                    ? $"Its details are another episode's: {numbered.Why}."
                    : numbered.IsCertain ? null : $"Going by the order of its episodes, {numbered.Why}. Check that it's right.";

        // Known, even when no site has details for it.
        var listed = review.Match == MetadataMatch.None && changes.Count > 0;

        return new MetadataReview
        {
            Item = item,
            Match = why is not null && (listed || review.Match != MetadataMatch.None) ? MetadataMatch.Unsure : listed ? MetadataMatch.Exact : review.Match,
            FoundAs = listed ? $"{found.Code} {found.Title}".Trim() : review.FoundAs,
            Link = listed && found.TvdbId.Length > 0 ? $"https://thetvdb.com/dereferrer/episode/{Uri.EscapeDataString(found.TvdbId)}" : review.Link,
            MatchSource = listed ? numbered.Source : review.MatchSource,
            Changes = changes,
            Problem = review.Problem ?? why,
            Found = review.Found
        };
    }
}
