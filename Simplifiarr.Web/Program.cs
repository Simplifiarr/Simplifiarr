using Simplifiarr.Core.Services.Metadata;
using Simplifiarr.Core.Models;
using Simplifiarr.Core.Services;
using Simplifiarr.Core.Utilities;
using Simplifiarr.Web.Components;
using Simplifiarr.Web.Support;
using Microsoft.Extensions.Hosting.WindowsServices;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService();

// Where settings, history, caches and logs live. Blank means the default
// (%ProgramData%\Simplifiarr); a second install sets Simplifiarr:DataPath
// so the two never share files. Must run before any service is created.
AppPaths.Configure(builder.Configuration["Simplifiarr:DataPath"]);

builder.Logging.AddProvider(new FileLoggerProvider());

// Give in-flight work 20 seconds to finish when the service is stopped.
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(20));

// One line per call to Radarr, Sonarr, qBittorrent and the rest while
// detailed logging is on, and always when a call fails.
builder.Services.AddTransient<HttpLogHandler>();
builder.Services.ConfigureHttpClientDefaults(http => http.AddHttpMessageHandler<HttpLogHandler>());

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// The client keeps its own login cookie, so the handler mustn't.
builder.Services.AddHttpClient<ITorrentClient, QbittorrentClient>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false });

builder.Services.AddHttpClient<IRadarrClient, RadarrClient>();
builder.Services.AddHttpClient<ISonarrClient, SonarrClient>();
// Redirects are followed by hand: some lead to magnet links, which the
// automatic redirect handling can't cope with.
builder.Services.AddHttpClient<IProwlarrClient, ProwlarrClient>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<IJellyfinClient, JellyfinClient>();
builder.Services.AddSingleton<IPictureChanges>(_ => new PictureChanges());
builder.Services.AddSingleton<IPictureCheck, PictureCheck>();
builder.Services.AddHttpClient<IPosterService, PosterService>();

builder.Services.AddSingleton<IFileScannerService, FileScannerService>();
builder.Services.AddSingleton<IHardlinkService, HardlinkService>();
builder.Services.AddSingleton<IDashboardSummaryService, DashboardSummaryService>();
builder.Services.AddSingleton<IHardlinkConversionPlanner, HardlinkConversionPlanner>();
builder.Services.AddSingleton<IHardlinkRemediationService, HardlinkRemediationService>();
builder.Services.AddSingleton<IQuarantineService, QuarantineService>();
builder.Services.AddSingleton<IQuarantineInventoryService, QuarantineInventoryService>();
builder.Services.AddSingleton<IQuarantineManagementService, QuarantineManagementService>();
builder.Services.AddSingleton<IHistoryService, HistoryService>();
builder.Services.AddSingleton<ISettingsService, SettingsService>();
builder.Services.AddSingleton<IMediaCatalogService, MediaCatalogService>();
builder.Services.AddSingleton<IMediaCatalogPopulationService, MediaCatalogPopulationService>();
builder.Services.AddSingleton<ITorrentCatalogPopulationService, TorrentCatalogPopulationService>();
builder.Services.AddSingleton<IAssetTorrentMatcher, AssetTorrentMatcher>();
builder.Services.AddSingleton<IReleaseParser, ReleaseParser>();
builder.Services.AddSingleton<IAssetMatchAnalysisService, AssetMatchAnalysisService>();
builder.Services.AddSingleton<IMediaActionAnalysisService, MediaActionAnalysisService>();
builder.Services.AddSingleton<IAssetIdentityService, AssetIdentityService>();
builder.Services.AddSingleton<IPromotionPlanService, PromotionPlanService>();
builder.Services.AddSingleton<IPromotionPreviewService, PromotionPreviewService>();
builder.Services.AddSingleton<IPromotionExecuteService, PromotionExecuteService>();
builder.Services.AddSingleton<IMoviePromotionCandidateService, MoviePromotionCandidateService>();
builder.Services.AddSingleton<IPromotionCandidateCacheService, PromotionCandidateCacheService>();
builder.Services.AddSingleton<IMediaMetadataExtractor, FfprobeMediaMetadataExtractor>();
builder.Services.AddSingleton<ITorrentClassificationService, TorrentClassificationService>();
builder.Services.AddSingleton<ILibraryTargetResolver, LibraryTargetResolver>();
builder.Services.AddSingleton<IMediaPromotionService, MediaPromotionService>();
// Simplifiarr only runs on Windows; this one says so out loud.
#pragma warning disable CA1416
builder.Services.AddSingleton<IPlaybackErrorService, PlaybackErrorService>();
#pragma warning restore CA1416
builder.Services.AddSingleton<ISizeReductionCandidateCacheService, SizeReductionCandidateCacheService>();
builder.Services.AddSingleton<ISizeReductionCandidateService, SizeReductionCandidateService>();
builder.Services.AddSingleton<IFileInventoryService, FileInventoryCacheService>();
builder.Services.AddSingleton<IIgnoredItemsService, IgnoredItemsService>();
builder.Services.AddSingleton<IDuplicateAssetAnalysisService, DuplicateAssetAnalysisService>();
builder.Services.AddSingleton<IArrEnrichmentService, ArrEnrichmentService>();
builder.Services.AddSingleton<ICollectionService, CollectionService>();
builder.Services.AddSingleton<ICollectionBuilderService, CollectionBuilderService>();
builder.Services.AddSingleton<IPlaylistService>(services => new PlaylistService(services.GetRequiredService<IJellyfinClient>()));
builder.Services.AddHttpClient<ITrackerSiteClient, TrackerSiteClient>();
builder.Services.AddSingleton<ISeedCheckService>(services => new SeedCheckService(services.GetRequiredService<ITorrentClient>(), services.GetRequiredService<ITrackerSiteClient>()));
builder.Services.AddSingleton<IJunkFileScannerService, JunkFileScannerService>();
builder.Services.AddSingleton<IDownloadCleanupService, DownloadCleanupService>();
builder.Services.AddHttpClient<IStackSetupService, StackSetupService>();
builder.Services.AddSingleton<IDownloadsDriveCheck, DownloadsDriveCheck>();
builder.Services.AddSingleton<ICopiesService>(services =>
    new CopiesService(
        services.GetRequiredService<ISettingsService>(),
        services.GetRequiredService<IFileInventoryService>(),
        services.GetRequiredService<ITorrentClient>(),
        services.GetRequiredService<IReleaseParser>(),
        services.GetRequiredService<IDownloadCleanupService>(),
        services.GetRequiredService<IHistoryService>(),
        services.GetRequiredService<IHardlinkConversionPlanner>(),
        services.GetRequiredService<IHardlinkRemediationService>(),
        services.GetRequiredService<IQuarantineService>(),
        services.GetRequiredService<IMediaCatalogService>(),
        services.GetRequiredService<IDuplicateAssetAnalysisService>(),
        services.GetRequiredService<IIgnoredItemsService>()));
builder.Services.AddSingleton<ISeedMoveService, SeedMoveService>();
builder.Services.AddSingleton<IStorageService>(services => new StorageService(
    services.GetRequiredService<ISettingsService>(),
    services.GetRequiredService<IFileInventoryService>(),
    services.GetRequiredService<ITorrentClient>(),
    services.GetRequiredService<IArrPathService>()));
builder.Services.AddHttpClient<IArrPathService, ArrPathService>();
builder.Services.AddSingleton<ILostTitlesService, LostTitlesService>();
builder.Services.AddHttpClient<ISonarrMatchClient, SonarrMatchClient>();
builder.Services.AddHttpClient<ISonarrEpisodeLists, SonarrEpisodeLists>();
builder.Services.AddSingleton<IDoubleEpisodeService, DoubleEpisodeService>();
builder.Services.AddSingleton<IEpisodeVersionService, EpisodeVersionService>();
builder.Services.AddTransient<ISeasonCleanupService, SeasonCleanupService>();
builder.Services.AddHttpClient<ISeerrClient, SeerrClient>();
builder.Services.AddSingleton<IWatchHistoryService, WatchHistoryService>();
builder.Services.AddSingleton<ISizeReductionDownloadService, SizeReductionDownloadService>();
builder.Services.AddHttpClient<ISonarrShowClient, SonarrShowClient>();
builder.Services.AddSingleton<IJellyfinOnlyService, JellyfinOnlyService>();
builder.Services.AddSingleton<IRollingShowService, RollingShowService>();
builder.Services.AddHttpClient<IRadarrMovieClient, RadarrMovieClient>();
builder.Services.AddSingleton<IRollingMovieService, RollingMovieService>();
builder.Services.AddSingleton<IStorageMoveService>(services => new StorageMoveService(
    services.GetRequiredService<IArrPathService>(),
    services.GetRequiredService<IStorageService>(),
    services.GetRequiredService<IHistoryService>(),
    services.GetRequiredService<IScanCoordinator>(),
    services.GetRequiredService<ISeerrClient>(),
    services.GetRequiredService<IJellyfinClient>(),
    services.GetRequiredService<ISettingsService>(),
    services.GetRequiredService<ITorrentClient>(),
    services.GetRequiredService<IStackSetupService>(),
    services.GetRequiredService<IQuarantineService>()));
builder.Services.AddSingleton<IArrNamingService, ArrNamingService>();
builder.Services.AddSingleton<ITorrentPieceVerificationService, TorrentPieceVerificationService>();
builder.Services.AddSingleton<ITorrentReconstructionService, TorrentReconstructionService>();
builder.Services.AddSingleton<IWholeTorrentCandidateService, WholeTorrentCandidateService>();
builder.Services.AddSingleton<ICrossSeedScanService>(services =>
    ActivatorUtilities.CreateInstance<CrossSeedScanService>(services, AppPaths.DataDirectory));
builder.Services.AddSingleton<IScanStepProvider,DefaultScanStepProvider>();
builder.Services.AddSingleton<IScanCoordinator, ScanCoordinator>();
builder.Services.AddHostedService<Simplifiarr.Web.AutoScanService>();
#pragma warning disable CA1416
builder.Services.AddSingleton<IUpdateLauncher, UpdateLauncher>();
#pragma warning restore CA1416
builder.Services.AddSingleton<IUpdateService>(services =>
    new UpdateService(new HttpClient(), services.GetRequiredService<IUpdateLauncher>()));
builder.Services.AddHostedService<Simplifiarr.Web.UpdateCheckService>();
builder.Services.AddHostedService<Simplifiarr.Web.MetadataNightlyService>();
builder.Services.AddHostedService<Simplifiarr.Web.PlaylistNightlyService>();
builder.Services.AddSingleton<ISupportBundleService, SupportBundleService>();
builder.Services.AddSingleton<IMusicCleanupService, MusicCleanupService>();
builder.Services.AddSingleton<IMusicConvertService, MusicConvertService>();
builder.Services.AddHttpClient<IMusicBrainzClient, MusicBrainzClient>();
builder.Services.AddHttpClient<IAcoustIdClient, AcoustIdClient>();
builder.Services.AddSingleton(services => new MusicListener(services.GetRequiredService<IAcoustIdClient>(), services.GetRequiredService<ISettingsService>()));
builder.Services.AddHttpClient<AppleMusicClient>();
builder.Services.AddHttpClient<DeezerMusicClient>();
builder.Services.AddHttpClient(nameof(CoverService));
builder.Services.AddSingleton<ICoverService>(services =>
    new CoverService(
        services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(CoverService)),
        services.GetRequiredService<IJellyfinClient>(),
        services.GetRequiredService<IHistoryService>(),
        $"Simplifiarr/{services.GetRequiredService<IUpdateService>().CurrentVersion} ( https://github.com/{UpdateService.Repository} )",
        async () => (await services.GetRequiredService<ISettingsService>().GetSettingsAsync()).HardcoverApiToken,
        services.GetRequiredService<IPictureChanges>(),
        services.GetRequiredService<IPictureCheck>()));

builder.Services.AddSingleton<IMusicEditorService>(services =>
    new MusicEditorService(
        services.GetRequiredService<ISettingsService>(),
        services.GetRequiredService<IJellyfinClient>(),
        services.GetRequiredService<ITorrentClient>(),
        musicBrainz: services.GetRequiredService<IMusicBrainzClient>(),
        backups: [services.GetRequiredService<DeezerMusicClient>(), services.GetRequiredService<AppleMusicClient>()],
        listener: services.GetRequiredService<MusicListener>()));
builder.Services.AddHttpClient(nameof(MetadataFixerService));
builder.Services.AddSingleton<IMetadataFixerService>(services =>
{
    var http = services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MetadataFixerService));
    var tmdb = new TmdbClient(http);

    // Within a tab, matchers are asked in this order: TVDB before TMDB for TV.
    return new MetadataFixerService(
        services.GetRequiredService<IJellyfinClient>(),
        services.GetRequiredService<ISettingsService>(),
        services.GetRequiredService<IHistoryService>(),
        http,
        [
            new TmdbMovieSource(tmdb),
            new FanartMovieSource(http),
            new TvdbSource(http),
            new TmdbTvSource(tmdb),
            new FanartTvSource(http),
            new AniDbSource(http),

            // IMDb's details through OMDb: asked last, only when the rest found nothing.
            new OmdbSource(http, MetadataKind.Movies),
            new OmdbSource(http, MetadataKind.Tv),
            new MusicBrainzSource(),

            // Books: Hardcover's series first (with a token), then Google Books' blurbs and editions, then Open Library.
            new HardcoverSource(http),
            new GoogleBooksSource(http),
            new OpenLibrarySource(http)
        ],
        torrents: services.GetRequiredService<ITorrentClient>(),
        musicBrainz: services.GetRequiredService<IMusicBrainzClient>(),
        // Deezer first: it allows far more requests than Apple.
        musicBackups: [services.GetRequiredService<DeezerMusicClient>(), services.GetRequiredService<AppleMusicClient>()],
        listener: services.GetRequiredService<MusicListener>(),
        sonarrLists: services.GetRequiredService<ISonarrEpisodeLists>());
});

var app = builder.Build();

// Route the Core project's log messages into the real logger (and so into
// the log file).
var coreLogger = app.Services
    .GetRequiredService<ILoggerFactory>()
    .CreateLogger("Simplifiarr");

AppLog.Sink = (level, message, exception) =>
    coreLogger.Log(
        level switch
        {
            AppLogLevel.Debug => LogLevel.Debug,
            AppLogLevel.Error => LogLevel.Error,
            AppLogLevel.Warning => LogLevel.Warning,
            _ => LogLevel.Information
        },
        exception,
        "{Message}",
        message);

coreLogger.LogInformation(
    "Simplifiarr starting. Data folder: {DataRoot}",
    AppPaths.DataRoot);

using (var scope = app.Services.CreateScope())
{
    var settingsService =
        scope.ServiceProvider.GetRequiredService<ISettingsService>();

    await settingsService.GetSettingsAsync();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();

// An item's current poster, fetched from Jellyfin by Simplifiarr. The
// browser can't be sent to Jellyfin for it: the address in Settings is
// often "localhost", which means something else on a phone.
app.MapGet(
    "/poster-image/{itemId}",
    async (string itemId, string? type, int? index, IJellyfinClient jellyfin) =>
    {
        if (!Guid.TryParse(itemId, out _))
        {
            return Results.NotFound();
        }

        // Only the picture types Simplifiarr knows; anything else is the poster.
        var picture =
            Simplifiarr.Core.Models.PictureTypes.Find(type ?? Simplifiarr.Core.Models.PictureTypes.Poster);

        try
        {
            var image =
                await jellyfin.GetPosterAsync(
                    itemId,
                    maxWidth: picture.PageWidth,
                    imageType: picture.Type,
                    index: Math.Clamp(index ?? 0, 0, 99));

            return image is null
                ? Results.NotFound()
                : Results.File(image.Bytes, image.ContentType);
        }
        catch (InvalidOperationException)
        {
            return Results.NotFound();
        }
    });

// A poster from OMDb's Poster API, fetched by Simplifiarr so its key
// never reaches the browser.
app.MapGet(
    "/omdb-poster/{imdb}",
    async (string imdb, int? h, HttpContext context, ISettingsService settings, IHttpClientFactory clients) =>
    {
        var key = (await settings.GetSettingsAsync()).OmdbApiKey;

        if (Simplifiarr.Core.Services.Metadata.OmdbSource.Imdb(imdb) is not { } id || string.IsNullOrWhiteSpace(key))
        {
            return Results.NotFound();
        }

        var height = Math.Clamp(h ?? 600, 100, Simplifiarr.Core.Services.Metadata.OmdbSource.PosterHeight);
        var url = Simplifiarr.Core.Services.Metadata.OmdbSource.WithKey(Simplifiarr.Core.Services.Metadata.OmdbSource.PosterApi(id, height), key);

        try
        {
            using var response = await clients.CreateClient().GetAsync(url, context.RequestAborted);

            if (!response.IsSuccessStatusCode)
            {
                return Results.NotFound();
            }

            var bytes = await PosterService.ReadLimitedAsync(await response.Content.ReadAsStreamAsync(context.RequestAborted));

            if (PosterService.ImageType(bytes) is not { } type)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "private, max-age=86400";

            return Results.File(bytes, type);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return Results.NotFound();
        }
    });

// Sonarr calls this when it imports an episode ("On Import" in its
// Connect settings), so Rolling Shows can act straight away. The key in
// the address keeps anything else from triggering it.
app.MapPost(
    "/api/hooks/sonarr/{key}",
    (string key, System.Text.Json.JsonElement body, IRollingShowService rolling) =>
    {
        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(key),
                System.Text.Encoding.UTF8.GetBytes(rolling.WebhookKey)))
        {
            return Results.NotFound();
        }

        var eventType =
            body.TryGetProperty("eventType", out var type) ? type.GetString() : null;

        int? seriesId =
            body.TryGetProperty("series", out var series) &&
            series.TryGetProperty("id", out var id) &&
            id.ValueKind == System.Text.Json.JsonValueKind.Number
                ? id.GetInt32()
                : null;

        // Sonarr's "Test" button sends eventType "Test": answer and do nothing.
        if (eventType == "Download" && seriesId is not null &&
            rolling.Rules.Any(rule => rule.IsOn && rule.SeriesId == seriesId))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await rolling.RunAsync(seriesId);
                }
                catch (Exception exception)
                {
                    Simplifiarr.Core.Utilities.AppLog.Warn("Rolling Shows failed after a Sonarr import.", exception);
                }
            });
        }

        return Results.Ok();
    })
    .DisableAntiforgery();

// The zip people attach when they report a problem.
app.MapGet(
    "/support/logs.zip",
    async (bool? hideNames, ISupportBundleService bundles) =>
    {
        var zip = await bundles.CreateAsync(hideNames ?? true);

        return Results.File(zip, "application/zip", $"simplifiarr-logs-{DateTime.Now:yyyy-MM-dd-HHmm}.zip");
    });

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

try
{
    app.Run();
}
catch (OperationCanceledException)
{
    // If stopping takes longer than the shutdown timeout, WindowsServiceLifetime
    // throws this from StopAsync. Left unhandled it crashes the process, which
    // then lingers in Windows Error Reporting with the install folder locked and
    // makes the updater hang. Exit cleanly instead.
}
