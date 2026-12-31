using System.Text.Json;
using Simplifiarr.Core.Utilities;

namespace Simplifiarr.Core.Services;

public class JellyfinClient : IJellyfinClient
{
    // Item ids travel in the web address, which has a length limit.
    private const int IdsPerRequest = 40;

    private const int PageSize = 2000;

    private const string LibraryItemTypes =
        "Movie,Episode,Audio,AudioBook,Book";

    private readonly HttpClient _httpClient;
    private readonly ISettingsService _settingsService;

    public JellyfinClient(
        HttpClient httpClient,
        ISettingsService settingsService)
    {
        _httpClient = httpClient;
        _settingsService = settingsService;
    }

    public async Task<string?> GetVersionAsync()
    {
        using var info = await SendAsync(HttpMethod.Get, "/System/Info");

        return info.RootElement.TryGetProperty("Version", out var version) ? version.GetString() : null;
    }

    public async Task<bool> TestConnectionAsync()
    {
        var settings =
            await _settingsService.GetSettingsAsync();

        return await TestConnectionAsync(
            settings.JellyfinUrl,
            settings.JellyfinApiKey);
    }

    public async Task<bool> TestConnectionAsync(
        string url,
        string apiKey)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            string.IsNullOrWhiteSpace(apiKey))
        {
            return false;
        }

        if (!Uri.TryCreate(
                url.TrimEnd('/') + "/System/Info",
                UriKind.Absolute,
                out var uri))
        {
            return false;
        }

        try
        {
            using var request =
                new HttpRequestMessage(HttpMethod.Get, uri);

            AddKey(request, apiKey);

            using var response =
                await _httpClient.SendAsync(request);

            return response.IsSuccessStatusCode;
        }
        catch (Exception exception)
        {
            AppLog.Warn("Jellyfin connection test failed.", exception);

            return false;
        }
    }

    public async Task<IReadOnlyList<JellyfinItem>> GetLibraryItemsAsync()
    {
        var items = new List<JellyfinItem>();

        for (var start = 0; ; start += PageSize)
        {
            // CollapseBoxSetItems=false matters: by default Jellyfin leaves
            // out every film that is in a collection and lists the
            // collection instead. Those films then look as if they had left
            // Jellyfin, get taken out of the collection, reappear, and get
            // added back - on alternate sends.
            var page =
                await GetItemsAsync(
                    $"/Items?Recursive=true&IncludeItemTypes={LibraryItemTypes}&CollapseBoxSetItems=false" +
                    $"&Fields=Path&EnableTotalRecordCount=false&StartIndex={start}&Limit={PageSize}");

            items.AddRange(
                page.Where(item => !string.IsNullOrWhiteSpace(item.Path)));

            if (page.Count < PageSize)
            {
                return items;
            }
        }
    }

    public async Task<IReadOnlyList<JellyfinFileItem>> GetFileItemsAsync(string itemType, string? parentId = null)
    {
        var items = new List<JellyfinFileItem>();

        for (var start = 0; ; start += PageSize)
        {
            using var document =
                await SendAsync(
                    HttpMethod.Get,
                    $"/Items?Recursive=true&IncludeItemTypes={Uri.EscapeDataString(itemType)}&CollapseBoxSetItems=false" +
                    $"&Fields=Path,DateCreated,ProviderIds,MediaSources&EnableTotalRecordCount=false&StartIndex={start}&Limit={PageSize}" +
                    (string.IsNullOrWhiteSpace(parentId) ? string.Empty : $"&ParentId={Uri.EscapeDataString(parentId)}"));

            var page =
                document is not null && document.RootElement.TryGetProperty("Items", out var array) && array.ValueKind == JsonValueKind.Array
                    ? array.EnumerateArray().ToList()
                    : [];

            items.AddRange(page.Select(FileItemOf).Where(item => item.Path.Length > 0));

            if (page.Count < PageSize)
            {
                return items;
            }
        }
    }

    private static JellyfinFileItem FileItemOf(JsonElement element)
    {
        var ids = element.TryGetProperty("ProviderIds", out var providers) && providers.ValueKind == JsonValueKind.Object ? providers : (JsonElement?)null;

        return new JellyfinFileItem(
            Text(element, "Id"),
            Text(element, "Name"),
            Text(element, "Path"),
            WholeNumber(element, "ProductionYear"),
            WholeNumber(element, "ParentIndexNumber"),
            WholeNumber(element, "IndexNumber"),
            Date(element, "DateCreated"),
            Date(element, "PremiereDate"),
            ids is { } tmdb ? Text(tmdb, "Tmdb") : string.Empty,
            ids is { } tvdb ? Text(tvdb, "Tvdb") : string.Empty,
            ids is { } imdb ? Text(imdb, "Imdb") : string.Empty)
        {
            Files =
                element.TryGetProperty("MediaSources", out var sources) && sources.ValueKind == JsonValueKind.Array
                    ? sources.EnumerateArray().Select(source => Text(source, "Path")).Where(file => file.Length > 0).ToList()
                    : []
        };
    }

    public async Task<IReadOnlyList<JellyfinItem>> GetCollectionsAsync() =>
        await GetItemsAsync(
            "/Items?Recursive=true&IncludeItemTypes=BoxSet&EnableTotalRecordCount=false");

    public async Task<IReadOnlyList<string>> GetCollectionItemIdsAsync(
        string collectionId)
    {
        // Jellyfin only lists what is directly in a collection when asked
        // on behalf of a user; without one it answers with nothing.
        // (Asking "recursively" instead would also list every episode
        // inside a show that is in the collection.)
        var userId = await GetAdministratorIdAsync();

        var children =
            await GetItemsAsync(
                $"/Items?ParentId={Uri.EscapeDataString(collectionId)}" +
                $"&UserId={Uri.EscapeDataString(userId)}&EnableTotalRecordCount=false");

        return children
            .Select(item => item.Id)
            .ToList();
    }

    public async Task<IReadOnlyList<(string Id, string Name)>> GetUsersAsync()
    {
        using var document = await SendAsync(HttpMethod.Get, "/Users");

        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return document.RootElement.EnumerateArray()
            .Select(user => (Text(user, "Id"), Text(user, "Name")))
            .Where(user => user.Item1.Length > 0)
            .ToList();
    }

    public async Task<IReadOnlyList<JellyfinWatchItem>> GetWatchItemsAsync(string userId)
    {
        using var document =
            await SendAsync(
                HttpMethod.Get,
                $"/Users/{Uri.EscapeDataString(userId)}/Items?Recursive=true&IncludeItemTypes=Movie,Series" +
                "&Fields=Path,DateCreated,RecursiveItemCount&EnableUserData=true");

        if (document is null || !document.RootElement.TryGetProperty("Items", out var items))
        {
            return [];
        }

        var result = new List<JellyfinWatchItem>();

        foreach (var item in items.EnumerateArray())
        {
            var path = Text(item, "Path");

            if (path.Length == 0)
            {
                continue;
            }

            var isSeries = Text(item, "Type") == "Series";
            var data = item.TryGetProperty("UserData", out var userData) ? userData : default;

            var played =
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("Played", out var playedValue) &&
                playedValue.ValueKind == JsonValueKind.True;

            // A show counts as started once any episode has been watched.
            var started = played;

            if (isSeries &&
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("UnplayedItemCount", out var unplayed) && unplayed.ValueKind == JsonValueKind.Number &&
                item.TryGetProperty("RecursiveItemCount", out var count) && count.ValueKind == JsonValueKind.Number)
            {
                started = unplayed.GetInt32() < count.GetInt32();
            }

            result.Add(
                new JellyfinWatchItem(
                    Text(item, "Id"),
                    isSeries,
                    path,
                    Date(item, "DateCreated"),
                    played,
                    started,
                    data.ValueKind == JsonValueKind.Object ? Date(data, "LastPlayedDate") : null,
                    data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("IsFavorite", out var favorite) &&
                    favorite.ValueKind == JsonValueKind.True));
        }

        return result;
    }

    public async Task<IReadOnlyList<string>> GetWatchedEpisodePathsAsync(string userId)
    {
        using var document =
            await SendAsync(
                HttpMethod.Get,
                $"/Users/{Uri.EscapeDataString(userId)}/Items?Recursive=true&IncludeItemTypes=Episode&IsPlayed=true&Fields=Path");

        if (document is null || !document.RootElement.TryGetProperty("Items", out var items))
        {
            return [];
        }

        return items.EnumerateArray()
            .Select(item => Text(item, "Path"))
            .Where(path => path.Length > 0)
            .ToList();
    }

    public async Task<IReadOnlyList<JellyfinFavoriteEpisode>> GetFavoriteEpisodesAsync(string userId)
    {
        using var document =
            await SendAsync(
                HttpMethod.Get,
                $"/Users/{Uri.EscapeDataString(userId)}/Items?Recursive=true&IncludeItemTypes=Episode&IsFavorite=true&Fields=Path");

        // An answer without a list isn't "no favorites": something would be deleted on it.
        if (document is null || !document.RootElement.TryGetProperty("Items", out var items))
        {
            throw new InvalidOperationException("Jellyfin didn't list the favorite episodes.");
        }

        return items.EnumerateArray()
            .Select(item => new JellyfinFavoriteEpisode(Text(item, "Path"), Whole(item, "ParentIndexNumber"), Whole(item, "IndexNumber")))
            .Where(episode => episode.Path.Length > 0)
            .ToList();

        static int Whole(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
    }

    private static DateTime? Date(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        DateTime.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;

    private async Task<string> GetAdministratorIdAsync()
    {
        using var document =
            await SendAsync(HttpMethod.Get, "/Users");

        if (document is not null &&
            document.RootElement.ValueKind == JsonValueKind.Array)
        {
            string? first = null;

            foreach (var user in document.RootElement.EnumerateArray())
            {
                var id = Text(user, "Id");

                if (id.Length == 0)
                {
                    continue;
                }

                first ??= id;

                // An administrator sees everything; another user may have
                // libraries hidden from them.
                if (user.TryGetProperty("Policy", out var policy) &&
                    policy.TryGetProperty("IsAdministrator", out var isAdmin) &&
                    isAdmin.ValueKind == JsonValueKind.True)
                {
                    return id;
                }
            }

            if (first is not null)
            {
                return first;
            }
        }

        throw new InvalidOperationException(
            "Jellyfin didn't list any users, so the collection's contents couldn't be read.");
    }

    public async Task<int> CountCollectionLibrariesAsync()
    {
        using var document =
            await SendAsync(HttpMethod.Get, "/Library/VirtualFolders");

        if (document is null ||
            document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        return document.RootElement
            .EnumerateArray()
            .Count(folder =>
                folder.TryGetProperty("CollectionType", out var type) &&
                string.Equals(
                    type.GetString(),
                    "boxsets",
                    StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string> CreateCollectionAsync(
        string name,
        IReadOnlyCollection<string> itemIds)
    {
        // Created with its first few items in the same call; the rest are
        // added afterwards so the address never gets too long.
        var first = itemIds.Take(IdsPerRequest).ToList();

        using var document =
            await SendAsync(
                HttpMethod.Post,
                $"/Collections?name={Uri.EscapeDataString(name)}&ids={string.Join(',', first)}");

        var id =
            document is not null &&
            document.RootElement.TryGetProperty("Id", out var idProperty)
                ? idProperty.GetString()
                : null;

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new InvalidOperationException(
                "Jellyfin accepted the request but didn't say which collection it made.");
        }

        await AddToCollectionAsync(
            id,
            itemIds.Skip(IdsPerRequest).ToList());

        return id;
    }

    public async Task AddToCollectionAsync(
        string collectionId,
        IReadOnlyCollection<string> itemIds)
    {
        foreach (var batch in itemIds.Chunk(IdsPerRequest))
        {
            using var _ =
                await SendAsync(
                    HttpMethod.Post,
                    $"/Collections/{Uri.EscapeDataString(collectionId)}/Items?ids={string.Join(',', batch)}");
        }
    }

    public async Task RemoveFromCollectionAsync(
        string collectionId,
        IReadOnlyCollection<string> itemIds)
    {
        foreach (var batch in itemIds.Chunk(IdsPerRequest))
        {
            using var _ =
                await SendAsync(
                    HttpMethod.Delete,
                    $"/Collections/{Uri.EscapeDataString(collectionId)}/Items?ids={string.Join(',', batch)}");
        }
    }

    // ------------------------------------------------------------- Posters

    private const string PosterFields =
        "&Fields=ProviderIds,ProductionYear&EnableTotalRecordCount=true";

    public async Task<JellyfinPosterPage> FindPosterItemsAsync(
        string itemType,
        string? search,
        int start,
        int limit,
        Models.PictureSort sort = Models.PictureSort.NameAscending)
    {
        var (sortBy, sortOrder) = Models.PictureSorts.ForJellyfin(sort);

        var query =
            $"/Items?Recursive=true&IncludeItemTypes={Uri.EscapeDataString(itemType)}" +
            $"&CollapseBoxSetItems=false&SortBy={sortBy}&SortOrder={sortOrder}" +
            $"&StartIndex={start}&Limit={limit}{PosterFields}";

        if (!string.IsNullOrWhiteSpace(search))
        {
            query += $"&SearchTerm={Uri.EscapeDataString(search.Trim())}";
        }

        return await GetPosterItemsAsync(query);
    }

    public async Task<JellyfinPosterItem?> GetPosterItemAsync(
        string itemId)
    {
        var page =
            await GetPosterItemsAsync(
                $"/Items?Ids={Uri.EscapeDataString(itemId)}{PosterFields}");

        return page.Items.FirstOrDefault();
    }

    public async Task<IReadOnlyList<JellyfinPosterItem>> GetCollectionPosterItemsAsync(
        string collectionId)
    {
        var userId = await GetAdministratorIdAsync();

        var page =
            await GetPosterItemsAsync(
                $"/Items?ParentId={Uri.EscapeDataString(collectionId)}" +
                $"&UserId={Uri.EscapeDataString(userId)}{PosterFields}");

        return page.Items;
    }

    public async Task<IReadOnlyList<JellyfinPosterItem>> GetSeasonsAsync(
        JellyfinPosterItem series)
    {
        var page =
            await GetPosterItemsAsync(
                $"/Shows/{Uri.EscapeDataString(series.Id)}/Seasons?Fields=ProviderIds,ProductionYear");

        // fanart.tv knows a season by its show's id and the season number.
        return page.Items
            .Select(season =>
                season with
                {
                    SeriesId = series.Id,
                    SeriesTvdbId = series.TvdbId,
                    SeriesTmdbId = series.TmdbId
                })
            .ToList();
    }

    public async Task<IReadOnlyList<JellyfinRemoteImage>> GetRemotePostersAsync(
        string itemId,
        string imageType = "Primary")
    {
        using var document =
            await SendAsync(
                HttpMethod.Get,
                $"/Items/{Uri.EscapeDataString(itemId)}/RemoteImages?type={Uri.EscapeDataString(imageType)}&includeAllLanguages=true");

        var images = new List<JellyfinRemoteImage>();

        if (document is null ||
            !document.RootElement.TryGetProperty("Images", out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return images;
        }

        foreach (var element in array.EnumerateArray())
        {
            var url = Text(element, "Url");

            if (url.Length == 0)
            {
                continue;
            }

            images.Add(
                new JellyfinRemoteImage(
                    url,
                    Text(element, "ThumbnailUrl"),
                    Text(element, "ProviderName"),
                    Text(element, "Language"),
                    Number(element, "Width") is { } width ? (int)width : null,
                    Number(element, "Height") is { } height ? (int)height : null,
                    Number(element, "CommunityRating")));
        }

        return images;
    }

    public async Task<JellyfinImage?> GetPosterAsync(
        string itemId,
        int? maxWidth = null,
        string imageType = "Primary",
        int index = 0)
    {
        var path =
            $"/Items/{Uri.EscapeDataString(itemId)}/Images/{Uri.EscapeDataString(imageType)}" +
            (index > 0 ? $"/{index}" : string.Empty);

        if (maxWidth is { } width)
        {
            path += $"?maxWidth={width}&quality=90";
        }

        using var response =
            await SendRawAsync(HttpMethod.Get, path, null, notFoundIsFine: true);

        if (response is null)
        {
            return null;
        }

        return new JellyfinImage(
            await response.Content.ReadAsByteArrayAsync(),
            response.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
    }

    public async Task<bool?> PosterShowsAsync(
        string itemId,
        string imageType = "Primary",
        CancellationToken cancellation = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();

            try
            {
                // The size the pages show, so Jellyfin has it ready for them.
                var image = await GetPosterAsync(itemId, Models.PictureTypes.Find(imageType).PageWidth, imageType);

                return image is not null && PosterService.IsPicture(image.Bytes);
            }
            catch (InvalidOperationException exception)
                when (exception.InnerException is HttpRequestException { StatusCode: System.Net.HttpStatusCode.InternalServerError })
            {
                // Jellyfin's answer for a picture it can't read. It can also
                // be a passing trouble, so it's asked once more.
                if (attempt > 0)
                {
                    return false;
                }

                await Task.Delay(500, cancellation);
            }
            catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException)
            {
                return null;
            }
        }
    }

    public async Task SetPosterAsync(
        string itemId,
        byte[] image,
        string contentType,
        string imageType = "Primary")
    {
        // Jellyfin takes the picture as base64 text, labelled with the
        // picture's own type.
        var content =
            new StringContent(Convert.ToBase64String(image));

        content.Headers.ContentType =
            new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);

        using var _ =
            await SendRawAsync(
                HttpMethod.Post,
                $"/Items/{Uri.EscapeDataString(itemId)}/Images/{Uri.EscapeDataString(imageType)}",
                content);
    }

    public async Task DeleteImageAsync(
        string itemId,
        string imageType,
        int index = 0)
    {
        using var _ =
            await SendRawAsync(
                HttpMethod.Delete,
                $"/Items/{Uri.EscapeDataString(itemId)}/Images/{Uri.EscapeDataString(imageType)}/{index}",
                null,
                notFoundIsFine: true);
    }

    public async Task<IReadOnlyList<string>> GetPlayingPathsAsync()
    {
        using var document = await SendAsync(HttpMethod.Get, "/Sessions?ActiveWithinSeconds=960");

        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return document.RootElement.EnumerateArray()
            .Where(session => session.TryGetProperty("NowPlayingItem", out var item) && item.ValueKind == JsonValueKind.Object)
            .Select(session => Text(session.GetProperty("NowPlayingItem"), "Path"))
            .Where(path => path.Length > 0)
            .ToList();
    }

    public async Task FoldersChangedAsync(
        IEnumerable<string> folders)
    {
        var body =
            System.Text.Json.JsonSerializer.Serialize(new
            {
                Updates = folders.Select(folder => new { Path = folder, UpdateType = "Modified" }).ToArray()
            });

        using var content =
            new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        using var _ =
            await SendRawAsync(HttpMethod.Post, "/Library/Media/Updated", content);
    }

    public async Task ScanLibrariesAsync()
    {
        using var _ =
            await SendRawAsync(HttpMethod.Post, "/Library/Refresh", null);
    }

    public async Task SwapImagesAsync(
        string itemId,
        string imageType,
        int index,
        int otherIndex)
    {
        using var _ =
            await SendRawAsync(
                HttpMethod.Post,
                $"/Items/{Uri.EscapeDataString(itemId)}/Images/{Uri.EscapeDataString(imageType)}/{index}/Index?newIndex={otherIndex}",
                null);
    }

    // -------------------------------------------------------------- Covers

    public async Task<IReadOnlyList<Models.CoverItem>> GetCoverItemsAsync(
        Models.CoverKind kind)
    {
        var type =
            kind switch
            {
                Models.CoverKind.Album => "MusicAlbum",
                Models.CoverKind.Book => "Book",
                _ => "AudioBook"
            };

        // Artists and authors aren't in a library's folders: Jellyfin lists
        // the ones albums are credited to, and the people books name as
        // authors, on their own.
        var list =
            kind switch
            {
                Models.CoverKind.Artist => "/Artists/AlbumArtists?Fields=Path,ProviderIds",
                Models.CoverKind.Author => "/Persons?personTypes=Author&Fields=ProviderIds",
                _ => $"/Items?Recursive=true&IncludeItemTypes={type}&Fields=Path,ProviderIds,People,ProductionYear,DateCreated"
            };

        var items = new List<Models.CoverItem>();

        for (var start = 0; ; start += PageSize)
        {
            using var document =
                await SendAsync(
                    HttpMethod.Get,
                    $"{list}&SortBy=SortName&SortOrder=Ascending&EnableTotalRecordCount=false&StartIndex={start}&Limit={PageSize}");

            if (document is null ||
                !document.RootElement.TryGetProperty("Items", out var array) ||
                array.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var count = 0;

            foreach (var element in array.EnumerateArray())
            {
                count++;

                if (CoverItemOf(element, kind) is { } item)
                {
                    items.Add(item);
                }
            }

            if (count < PageSize)
            {
                break;
            }
        }

        return items;
    }

    public async Task<Models.CoverItem?> GetArtistAsync(
        string name)
    {
        // Jellyfin doesn't read a "/" in an address back as one: it would
        // make an artist with "%2F" in the name.
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || name.Trim('.', ' ').Length == 0)
        {
            return null;
        }

        using var document =
            await SendAsync(HttpMethod.Get, $"/Artists/{Uri.EscapeDataString(name.Trim())}");

        return document is null || document.RootElement.ValueKind != JsonValueKind.Object
            ? null
            : CoverItemOf(document.RootElement, Models.CoverKind.Artist);
    }

    public async Task<IReadOnlyDictionary<string, string>> CoverTagsAsync(
        IReadOnlyCollection<string> itemIds)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var batch in itemIds.Chunk(IdsPerRequest))
        {
            using var document =
                await SendAsync(
                    HttpMethod.Get,
                    $"/Items?Ids={string.Join(',', batch.Select(Uri.EscapeDataString))}&EnableTotalRecordCount=false");

            if (document is null ||
                !document.RootElement.TryGetProperty("Items", out var array) ||
                array.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var element in array.EnumerateArray())
            {
                if (Text(element, "Id") is { Length: > 0 } id && CoverTagOf(element) is { Length: > 0 } tag)
                {
                    tags[id] = tag;
                }
            }
        }

        return tags;
    }

    private static string CoverTagOf(JsonElement element) =>
        element.TryGetProperty("ImageTags", out var tags) &&
        tags.ValueKind == JsonValueKind.Object &&
        tags.TryGetProperty("Primary", out var tag) &&
        tag.ValueKind == JsonValueKind.String
            ? tag.GetString() ?? string.Empty
            : string.Empty;

    public async Task RefreshItemAsync(
        string itemId)
    {
        using var _ =
            await SendRawAsync(
                HttpMethod.Post,
                $"/Items/{Uri.EscapeDataString(itemId)}/Refresh?Recursive=false&MetadataRefreshMode=Default" +
                "&ImageRefreshMode=Default&ReplaceAllMetadata=false&ReplaceAllImages=false",
                null);
    }

    private const string MetadataFields =
        "Path,Overview,Genres,Studios,People,Taglines,SortName,ForcedSortName,OriginalTitle," +
        "OfficialRating,CommunityRating,ProviderIds,ProductionYear,PremiereDate,LockData,LockedFields";

    public async Task<IReadOnlyList<JsonElement>> GetMetadataItemsAsync(
        string itemType,
        string? parentId = null)
    {
        var items = new List<JsonElement>();

        for (var start = 0; ; start += PageSize)
        {
            using var document =
                await SendAsync(
                    HttpMethod.Get,
                    $"/Items?Recursive=true&IncludeItemTypes={Uri.EscapeDataString(itemType)}&CollapseBoxSetItems=false" +
                    $"&Fields={MetadataFields}&EnableTotalRecordCount=false&StartIndex={start}&Limit={PageSize}" +
                    (string.IsNullOrWhiteSpace(parentId) ? string.Empty : $"&ParentId={Uri.EscapeDataString(parentId)}"));

            var count = 0;

            if (document is not null &&
                document.RootElement.TryGetProperty("Items", out var array) &&
                array.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in array.EnumerateArray())
                {
                    count++;
                    items.Add(element.Clone());
                }
            }

            if (count < PageSize)
            {
                return items;
            }
        }
    }

    public async Task<string?> GetItemJsonAsync(
        string itemId)
    {
        var userId =
            await GetAdministratorIdAsync();

        using var response =
            await SendRawAsync(
                HttpMethod.Get,
                $"/Users/{Uri.EscapeDataString(userId)}/Items/{Uri.EscapeDataString(itemId)}",
                null,
                notFoundIsFine: true);

        return response is null
            ? null
            : await response.Content.ReadAsStringAsync();
    }

    public async Task UpdateItemAsync(
        string itemId,
        string itemJson)
    {
        using var content =
            new StringContent(itemJson, System.Text.Encoding.UTF8, "application/json");

        using var _ =
            await SendRawAsync(
                HttpMethod.Post,
                $"/Items/{Uri.EscapeDataString(itemId)}",
                content);
    }

    public async Task ReportMovedAsync(
        IReadOnlyCollection<(string From, string To)> moves)
    {
        var updates =
            moves.SelectMany(move => new[]
            {
                new Dictionary<string, string> { ["Path"] = move.From, ["UpdateType"] = "Deleted" },
                new Dictionary<string, string> { ["Path"] = move.To, ["UpdateType"] = "Created" }
            });

        using var content =
            new StringContent(
                JsonSerializer.Serialize(new Dictionary<string, object> { ["Updates"] = updates }),
                System.Text.Encoding.UTF8,
                "application/json");

        using var _ =
            await SendRawAsync(HttpMethod.Post, "/Library/Media/Updated", content);
    }

    // ----------------------------------------------------------- Playlists

    public async Task<IReadOnlyList<JellyfinTrack>> GetAudioTracksAsync()
    {
        var tracks = new List<JellyfinTrack>();

        for (var start = 0; ; start += PageSize)
        {
            using var document =
                await SendAsync(
                    HttpMethod.Get,
                    "/Items?Recursive=true&IncludeItemTypes=Audio&Fields=Path,Genres,ProductionYear,DateCreated" +
                    $"&EnableImages=false&EnableTotalRecordCount=false&StartIndex={start}&Limit={PageSize}");

            if (document is null ||
                !document.RootElement.TryGetProperty("Items", out var array) ||
                array.ValueKind != JsonValueKind.Array)
            {
                return tracks;
            }

            var count = 0;

            foreach (var element in array.EnumerateArray())
            {
                count++;
                var id = Text(element, "Id");

                if (id.Length == 0)
                {
                    continue;
                }

                var artists = Strings(element, "Artists");

                tracks.Add(
                    new JellyfinTrack(
                        id,
                        Text(element, "Path"),
                        Text(element, "Name"),
                        artists.Count > 0 ? string.Join(", ", artists) : Text(element, "AlbumArtist"),
                        Text(element, "AlbumArtist"),
                        Text(element, "Album"),
                        Genres(Strings(element, "Genres")),
                        WholeNumber(element, "ProductionYear"),
                        WholeNumber(element, "ParentIndexNumber"),
                        WholeNumber(element, "IndexNumber"),
                        element.TryGetProperty("DateCreated", out var created) && created.ValueKind == JsonValueKind.String &&
                        DateTime.TryParse(created.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var when)
                            ? when.ToUniversalTime()
                            : DateTime.MinValue));
            }

            if (count < PageSize)
            {
                return tracks;
            }
        }
    }

    public async Task<string> CreatePlaylistAsync(string name, string userId, IReadOnlyCollection<string> itemIds)
    {
        // Made with its first few tracks; the rest are added afterwards so no request gets too big.
        var body =
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["Name"] = name,
                ["Ids"] = itemIds.Take(IdsPerRequest).ToArray(),
                ["UserId"] = userId,
                ["MediaType"] = "Audio"
            });

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var response = await SendRawAsync(HttpMethod.Post, "/Playlists", content);
        using var document = JsonDocument.Parse(await response!.Content.ReadAsStringAsync());

        var id = Text(document.RootElement, "Id");

        if (id.Length == 0)
        {
            throw new InvalidOperationException("Jellyfin accepted the request but didn't say which playlist it made.");
        }

        await AddToPlaylistAsync(id, userId, itemIds.Skip(IdsPerRequest).ToList());

        return id;
    }

    public async Task<IReadOnlyList<JellyfinPlaylist>> GetAudioPlaylistsAsync(string userId)
    {
        using var document =
            await SendAsync(
                HttpMethod.Get,
                $"/Items?userId={Uri.EscapeDataString(userId)}&Recursive=true&IncludeItemTypes=Playlist&Fields=ChildCount&EnableImages=false&SortBy=SortName");

        if (document is null ||
            !document.RootElement.TryGetProperty("Items", out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        // Video playlists are left out; a playlist that says nothing is kept.
        return array.EnumerateArray()
            .Where(element => Text(element, "MediaType") is var type && (type.Length == 0 || type.Equals("Audio", StringComparison.OrdinalIgnoreCase)))
            .Select(element => new JellyfinPlaylist(Text(element, "Id"), Text(element, "Name"), WholeNumber(element, "ChildCount") ?? 0))
            .Where(playlist => playlist.Id.Length > 0)
            .ToList();
    }

    public async Task<IReadOnlyList<JellyfinPlaylistEntry>?> GetPlaylistEntriesAsync(string playlistId, string userId)
    {
        using var response =
            await SendRawAsync(
                HttpMethod.Get,
                $"/Playlists/{Uri.EscapeDataString(playlistId)}/Items?userId={Uri.EscapeDataString(userId)}&EnableImages=false",
                null,
                notFoundIsFine: true);

        if (response is null)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync();

        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        using var document = JsonDocument.Parse(body);

        if (!document.RootElement.TryGetProperty("Items", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Select(element => new JellyfinPlaylistEntry(Text(element, "Id"), Text(element, "PlaylistItemId")))
            .Where(entry => entry.ItemId.Length > 0)
            .ToList();
    }

    public async Task AddToPlaylistAsync(string playlistId, string userId, IReadOnlyCollection<string> itemIds)
    {
        foreach (var batch in itemIds.Chunk(IdsPerRequest))
        {
            using var _ =
                await SendRawAsync(
                    HttpMethod.Post,
                    $"/Playlists/{Uri.EscapeDataString(playlistId)}/Items?ids={string.Join(',', batch)}&userId={Uri.EscapeDataString(userId)}",
                    null);
        }
    }

    public async Task RemoveFromPlaylistAsync(string playlistId, IReadOnlyCollection<string> entryIds)
    {
        foreach (var batch in entryIds.Where(entry => entry.Length > 0).Chunk(IdsPerRequest))
        {
            using var _ =
                await SendRawAsync(
                    HttpMethod.Delete,
                    $"/Playlists/{Uri.EscapeDataString(playlistId)}/Items?entryIds={string.Join(',', batch)}",
                    null);
        }
    }

    public async Task RenamePlaylistAsync(string playlistId, string name)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object> { ["Name"] = name });

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var _ = await SendRawAsync(HttpMethod.Post, $"/Playlists/{Uri.EscapeDataString(playlistId)}", content);
    }

    /// <summary>
    /// One genre each: a tag that holds several ("Ambient; Lofi", as the
    /// Metadata Fixer writes them) reaches Jellyfin as one long genre.
    /// </summary>
    public static IReadOnlyList<string> Genres(IEnumerable<string> genres) =>
        genres
            .SelectMany(genre => genre.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static IReadOnlyList<string> Strings(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).Where(text => text.Length > 0).ToList()
            : [];

    private static int? WholeNumber(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    public async Task<IReadOnlyList<string>> GetLibraryFoldersAsync() =>
        (await GetLibrariesAsync()).SelectMany(library => library.Folders).ToList();

    public async Task<IReadOnlyList<JellyfinLibrary>> GetLibrariesAsync()
    {
        using var document =
            await SendAsync(HttpMethod.Get, "/Library/VirtualFolders");

        if (document is null ||
            document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return document.RootElement
            .EnumerateArray()
            .Select(library => new JellyfinLibrary(Text(library, "ItemId"), Text(library, "Name"), Strings(library, "Locations")))
            .ToList();
    }

    public async Task<int?> CountInLibraryAsync(string libraryId)
    {
        if (libraryId.Length == 0)
        {
            return null;
        }

        var userId = await GetAdministratorIdAsync();

        using var document =
            await SendAsync(
                HttpMethod.Get,
                $"/Items?ParentId={Uri.EscapeDataString(libraryId)}&UserId={Uri.EscapeDataString(userId)}" +
                "&Recursive=true&IsFolder=false&CollapseBoxSetItems=false&Limit=0&EnableTotalRecordCount=true");

        return document is null ? null : WholeNumber(document.RootElement, "TotalRecordCount");
    }

    private static Models.CoverItem? CoverItemOf(
        JsonElement element,
        Models.CoverKind kind)
    {
        var id = Text(element, "Id");

        if (id.Length == 0)
        {
            return null;
        }

        var path = Text(element, "Path");
        var name = Text(element, "Name");

        var providerIds =
            element.TryGetProperty("ProviderIds", out var ids) && ids.ValueKind == JsonValueKind.Object
                ? ids
                : default;

        // The artist, or the first author that is fine to search with.
        var people =
            element.TryGetProperty("People", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Where(person => Text(person, "Type") is "Author" or "Writer")
                    .Select(person => Text(person, "Name"))
                    .ToList()
                : [];

        // An artist or author is their own creator, so they sit with their titles.
        var creator =
            new[] { kind is Models.CoverKind.Artist or Models.CoverKind.Author ? name : Text(element, "AlbumArtist") }
                .Concat(people)
                .Select(CoverNames.UsableCreator)
                .FirstOrDefault(candidate => candidate.Length > 0) ?? string.Empty;

        var coverTag = CoverTagOf(element);
        var hasCover = coverTag.Length > 0;

        var isbn = ProviderId(providerIds, "ISBN");

        if (kind == Models.CoverKind.Book && !CoverNames.IsIsbn(isbn))
        {
            isbn = CoverNames.IsbnIn(name + " " + path);
        }

        var asin = ProviderId(providerIds, "Audible");

        if (kind == Models.CoverKind.Audiobook && asin.Length == 0)
        {
            asin = CoverNames.AsinIn(path);
        }

        return new Models.CoverItem(
            id,
            kind,
            name,
            creator,
            kind == Models.CoverKind.Audiobook ? Text(element, "Album") : string.Empty,
            Number(element, "ProductionYear") is { } year and > 1000 ? (int)year : null,
            path,
            hasCover)
        {
            MusicBrainzReleaseGroup = ProviderId(providerIds, "MusicBrainzReleaseGroup"),
            MusicBrainzRelease = ProviderId(providerIds, "MusicBrainzAlbum"),
            Isbn = isbn,
            Asin = kind == Models.CoverKind.Audiobook ? asin : string.Empty,
            CoverTag = coverTag,
            Added = Date(element, "DateCreated")
        };
    }

    private async Task<JellyfinPosterPage> GetPosterItemsAsync(
        string pathAndQuery)
    {
        using var document =
            await SendAsync(HttpMethod.Get, pathAndQuery);

        var items = new List<JellyfinPosterItem>();

        if (document is null ||
            !document.RootElement.TryGetProperty("Items", out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return new JellyfinPosterPage(items, 0);
        }

        foreach (var element in array.EnumerateArray())
        {
            var id = Text(element, "Id");

            if (id.Length == 0)
            {
                continue;
            }

            var pictures = new List<string>();
            var listed = new Dictionary<string, string>();

            if (element.TryGetProperty("ImageTags", out var tags) &&
                tags.ValueKind == JsonValueKind.Object)
            {
                foreach (var tag in tags.EnumerateObject())
                {
                    pictures.Add(tag.Name);
                    listed[tag.Name] = tag.Value.ToString();
                }
            }

            var backdrops =
                element.TryGetProperty("BackdropImageTags", out var backdropTags) &&
                backdropTags.ValueKind == JsonValueKind.Array
                    ? backdropTags.GetArrayLength()
                    : 0;

            if (backdrops > 0)
            {
                pictures.Add("Backdrop");
                listed["Backdrop"] = backdropTags[0].ToString();
            }

            var hasPoster = pictures.Contains("Primary");

            var providerIds =
                element.TryGetProperty("ProviderIds", out var ids) &&
                ids.ValueKind == JsonValueKind.Object
                    ? ids
                    : default;

            items.Add(
                new JellyfinPosterItem(
                    id,
                    Text(element, "Name"),
                    Text(element, "Type"),
                    Number(element, "ProductionYear") is { } year ? (int)year : null,
                    hasPoster,
                    ProviderId(providerIds, "Tmdb"),
                    ProviderId(providerIds, "Tvdb"),
                    ProviderId(providerIds, "Imdb"))
                {
                    Pictures = pictures,
                    Tags = listed,
                    Backdrops = backdrops,
                    SeasonNumber = Number(element, "IndexNumber") is { } number ? (int)number : null
                });
        }

        var total =
            Number(document.RootElement, "TotalRecordCount") is { } count
                ? (int)count
                : items.Count;

        return new JellyfinPosterPage(items, Math.Max(total, items.Count));
    }

    private static string ProviderId(JsonElement providerIds, string name) =>
        providerIds.ValueKind == JsonValueKind.Object
            ? Text(providerIds, name)
            : string.Empty;

    private static double? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;

    private async Task<List<JellyfinItem>> GetItemsAsync(
        string pathAndQuery)
    {
        using var document =
            await SendAsync(HttpMethod.Get, pathAndQuery);

        var items = new List<JellyfinItem>();

        if (document is null ||
            !document.RootElement.TryGetProperty("Items", out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var element in array.EnumerateArray())
        {
            var id = Text(element, "Id");

            if (id.Length == 0)
            {
                continue;
            }

            items.Add(
                new JellyfinItem(
                    id,
                    Text(element, "Name"),
                    Text(element, "Type"),
                    Text(element, "Path"),
                    Text(element, "SeriesId"),
                    Text(element, "SeasonId")));
        }

        return items;
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>
    /// Sends one request to the Jellyfin in Settings. Returns the reply as
    /// JSON, or null when the reply had no body. Throws with a plain
    /// sentence when Jellyfin can't be reached or says no.
    /// </summary>
    private async Task<JsonDocument?> SendAsync(
        HttpMethod method,
        string pathAndQuery)
    {
        using var response =
            await SendRawAsync(method, pathAndQuery, null);

        var body =
            await response!.Content.ReadAsStringAsync();

        return string.IsNullOrWhiteSpace(body)
            ? null
            : JsonDocument.Parse(body);
    }

    /// <summary>
    /// The request itself. The caller reads the reply and disposes it.
    /// Returns null only for a "not found" the caller said was fine.
    /// </summary>
    private async Task<HttpResponseMessage?> SendRawAsync(
        HttpMethod method,
        string pathAndQuery,
        HttpContent? content,
        bool notFoundIsFine = false)
    {
        var settings =
            await _settingsService.GetSettingsAsync();

        if (string.IsNullOrWhiteSpace(settings.JellyfinUrl) ||
            string.IsNullOrWhiteSpace(settings.JellyfinApiKey))
        {
            throw new InvalidOperationException(
                "Jellyfin isn't set up yet. Add its address and API key in Settings, under Connections.");
        }

        if (!Uri.TryCreate(
                settings.JellyfinUrl.TrimEnd('/') + pathAndQuery,
                UriKind.Absolute,
                out var uri))
        {
            throw new InvalidOperationException(
                "The Jellyfin address in Settings isn't a valid web address.");
        }

        using var request =
            new HttpRequestMessage(method, uri) { Content = content };

        AddKey(request, settings.JellyfinApiKey);

        HttpResponseMessage response;

        try
        {
            response = await _httpClient.SendAsync(request);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException(
                $"Couldn't reach Jellyfin at {settings.JellyfinUrl}. Is it running?",
                exception);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = (int)response.StatusCode;
        var reason = response.ReasonPhrase;

        response.Dispose();

        if (status == 404 && notFoundIsFine)
        {
            return null;
        }

        throw new InvalidOperationException(
            status is 401 or 403
                ? "Jellyfin refused the request. Check the API key in Settings."
                : $"Jellyfin answered with an error ({status} {reason}).",
            new HttpRequestException(reason, null, (System.Net.HttpStatusCode)status));
    }

    private static void AddKey(
        HttpRequestMessage request,
        string apiKey) =>
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"MediaBrowser Token=\"{apiKey}\"");
}
