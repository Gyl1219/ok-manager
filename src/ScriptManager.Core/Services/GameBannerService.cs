using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScriptManager.Core.Services;

/// <summary>
/// Current-version banner art and version window for a game, read from the public StarRailAssistant
/// activity feed (<c>https://starrailassistant.top/api/v1/activity/&lt;code&gt;.json</c>).
///
/// The feed returns, per game: the version number, its display name (for example "旧梦凋零的百合"),
/// the version window and a 16:9 key-art URL, plus the activities of that version. It is free, needs
/// no login and changes when the game updates, so it suits a launcher banner better than a poster
/// shipped with the app.
///
/// Known game codes: sr (崩铁), ys (原神), zzz (绝区零), ww (鸣潮), end (终末地), nte (异环),
/// ak (明日方舟), pgr (战双), infinitynikki (无限暖暖), ba-cn / ba-jp / ba-global (碧蓝档案).
///
/// Ported from the author's PySide6 launcher. Optional: nothing calls it yet, so a maintainer can
/// wire it into a banner view or drop it.
/// </summary>
public sealed class GameBannerService : IDisposable
{
    public const string ApiBaseUrl = "https://starrailassistant.top/api/v1/activity";
    private const string ClientUserAgent = "OK-Manager";

    /// <summary>TapTap's web API only answers with the app's own client marker.</summary>
    private const string TapTapClientMarker = "V=1&PN=WebApp&LANG=zh_CN&VN_CODE=102&LOC=CN&PLT=PC&DS=Android";
    private const string TapTapDetailUrl = "https://www.taptap.cn/webapiv2/app/v2/detail-by-id/";

    /// <summary>How long a fetched banner is reused before the feed is asked again.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _cacheDirectory;
    private readonly Func<string, string?>? _taptapIdResolver;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="cacheDirectory">Where fetched banners and their images are kept.</param>
    /// <param name="taptapIdResolver">
    /// Optional: maps a game code to its TapTap app id. When the SRA feed has no banner for a game
    /// (or does not know it at all), that app's store banner is used instead.
    /// </param>
    /// <param name="httpClient">Optional injected client, for tests.</param>
    public GameBannerService(
        string cacheDirectory,
        Func<string, string?>? taptapIdResolver = null,
        HttpClient? httpClient = null)
    {
        _cacheDirectory = Path.GetFullPath(cacheDirectory);
        _taptapIdResolver = taptapIdResolver;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(ClientUserAgent, "1.0"));
            _ownsHttpClient = true;
        }
    }

    /// <summary>Where a game's banner image is cached, e.g. <c>cache/banners/ww.jpg</c>.</summary>
    public string GetBannerImagePath(string gameCode)
        => Path.Combine(_cacheDirectory, "banners", Sanitize(gameCode) + ".jpg");

    /// <summary>
    /// The current banner of <paramref name="gameCode"/>; null when the feed has no entry for it.
    /// Served from cache for <see cref="CacheTtl"/> unless <paramref name="force"/> is set.
    /// </summary>
    public async Task<GameBanner?> GetBannerAsync(
        string gameCode,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var code = (gameCode ?? string.Empty).Trim();
        if (code.Length == 0)
            return null;

        var cache = LoadCache();
        if (!force &&
            cache.TryGetValue(code, out var cached) &&
            DateTimeOffset.UtcNow - cached.FetchedAt < CacheTtl)
        {
            return cached.ToBanner();
        }

        var banner = await FetchAsync(code, cancellationToken).ConfigureAwait(false);
        if (banner is null || string.IsNullOrWhiteSpace(banner.CoverUrl))
        {
            // SRA has no banner for this game (or does not know it): fall back to its TapTap store banner.
            var cover = await FetchTapTapCoverAsync(code, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cover))
            {
                banner = banner is null
                    ? new GameBanner { GameCode = code, CoverUrl = cover }
                    : banner with { CoverUrl = cover };
            }
        }

        if (banner is null)
        {
            // Keep whatever was cached before: a failed refresh must not blank the banner.
            return cache.TryGetValue(code, out var stale) ? stale.ToBanner() : null;
        }

        cache[code] = CachedBanner.From(banner, DateTimeOffset.UtcNow);
        await SaveCacheAsync(cache, cancellationToken).ConfigureAwait(false);
        return banner;
    }

    /// <summary>
    /// Downloads the banner image of <paramref name="gameCode"/> into
    /// <see cref="GetBannerImagePath"/>; returns that path, or null when there is no image.
    /// </summary>
    public async Task<string?> DownloadBannerImageAsync(
        string gameCode,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var path = GetBannerImagePath(gameCode);
        if (!force && File.Exists(path) && new FileInfo(path).Length > 0)
            return path;

        var banner = await GetBannerAsync(gameCode, force, cancellationToken).ConfigureAwait(false);
        if (banner is null || string.IsNullOrWhiteSpace(banner.CoverUrl))
            return null;

        try
        {
            using var response = await _http.GetAsync(banner.CoverUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length < 1024)
                return null;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<GameBanner?> FetchAsync(string gameCode, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http
                .GetAsync($"{ApiBaseUrl}/{Uri.EscapeDataString(gameCode)}.json", cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var dto = await JsonSerializer
                .DeserializeAsync<FeedDto>(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (dto is null || string.IsNullOrWhiteSpace(dto.Version))
                return null;

            return new GameBanner
            {
                GameCode = gameCode,
                Version = dto.Version.Trim(),
                VersionName = (dto.VersionName ?? string.Empty).Trim(),
                StartTime = dto.StartTime,
                EndTime = dto.EndTime,
                CoverUrl = string.IsNullOrWhiteSpace(dto.Cover) ? null : dto.Cover.Trim(),
                Activities = (dto.Activities ?? new List<ActivityDto>())
                    .Where(a => !string.IsNullOrWhiteSpace(a.Name))
                    .Select(a => new GameActivity
                    {
                        Name = a.Name!.Trim(),
                        Kind = a.Kind,
                        Description = a.Description,
                        StartTime = a.StartTime,
                        EndTime = a.EndTime,
                        CoverUrl = a.Cover
                    })
                    .ToList()
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The store banner of the game's TapTap app, used when the SRA feed has no key art for it.
    /// Null when no app id is configured for the code, or the store page cannot be read.
    /// </summary>
    private async Task<string?> FetchTapTapCoverAsync(string gameCode, CancellationToken cancellationToken)
    {
        var appId = _taptapIdResolver?.Invoke(gameCode)?.Trim();
        if (string.IsNullOrWhiteSpace(appId))
            return null;

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                TapTapDetailUrl + Uri.EscapeDataString(appId));
            request.Headers.TryAddWithoutValidation("X-UA", TapTapClientMarker);
            request.Headers.Referrer = new Uri("https://www.taptap.cn/");

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument
                .ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("banner", out var banner) ||
                banner.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var name in new[] { "original_url", "large_url", "url" })
            {
                if (banner.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString()!.Trim();
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private Dictionary<string, CachedBanner> LoadCache()
    {
        try
        {
            var path = Path.Combine(_cacheDirectory, "game-banners.json");
            if (!File.Exists(path))
                return new Dictionary<string, CachedBanner>(StringComparer.OrdinalIgnoreCase);

            var json = File.ReadAllText(path);
            var data = JsonSerializer.Deserialize<Dictionary<string, CachedBanner>>(json);
            return data is null
                ? new Dictionary<string, CachedBanner>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, CachedBanner>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, CachedBanner>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task SaveCacheAsync(Dictionary<string, CachedBanner> cache, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var path = Path.Combine(_cacheDirectory, "game-banners.json");
            var json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(path, json, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A cache write failure must not break the caller.
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Sanitize(string value)
        => new(value.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
        _gate.Dispose();
    }

    private sealed class FeedDto
    {
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("versionName")] public string? VersionName { get; set; }
        [JsonPropertyName("startTime")] public string? StartTime { get; set; }
        [JsonPropertyName("endTime")] public string? EndTime { get; set; }
        [JsonPropertyName("cover")] public string? Cover { get; set; }
        [JsonPropertyName("activities")] public List<ActivityDto>? Activities { get; set; }
    }

    private sealed class ActivityDto
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("kind")] public string? Kind { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("startTime")] public string? StartTime { get; set; }
        [JsonPropertyName("endTime")] public string? EndTime { get; set; }
        [JsonPropertyName("cover")] public string? Cover { get; set; }
    }

    private sealed class CachedBanner
    {
        public string GameCode { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string VersionName { get; set; } = string.Empty;
        public string? StartTime { get; set; }
        public string? EndTime { get; set; }
        public string? CoverUrl { get; set; }
        public List<GameActivity> Activities { get; set; } = new();
        public DateTimeOffset FetchedAt { get; set; }

        public static CachedBanner From(GameBanner banner, DateTimeOffset fetchedAt) => new()
        {
            GameCode = banner.GameCode,
            Version = banner.Version,
            VersionName = banner.VersionName,
            StartTime = banner.StartTime,
            EndTime = banner.EndTime,
            CoverUrl = banner.CoverUrl,
            Activities = banner.Activities,
            FetchedAt = fetchedAt
        };

        public GameBanner ToBanner() => new()
        {
            GameCode = GameCode,
            Version = Version,
            VersionName = VersionName,
            StartTime = StartTime,
            EndTime = EndTime,
            CoverUrl = CoverUrl,
            Activities = Activities
        };
    }
}

/// <summary>One game's current version, as the StarRailAssistant feed describes it.</summary>
public sealed record GameBanner
{
    public string GameCode { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string VersionName { get; init; } = string.Empty;
    public string? StartTime { get; init; }
    public string? EndTime { get; init; }
    public string? CoverUrl { get; init; }
    public List<GameActivity> Activities { get; init; } = new();

    /// <summary>Time left in the version window, or null when the window is unknown or over.</summary>
    public TimeSpan? Remaining
    {
        get
        {
            if (!DateTimeOffset.TryParse(EndTime, out var end))
                return null;
            var left = end - DateTimeOffset.Now;
            return left > TimeSpan.Zero ? left : null;
        }
    }
}

public sealed class GameActivity
{
    public string Name { get; init; } = string.Empty;
    public string? Kind { get; init; }
    public string? Description { get; init; }
    public string? StartTime { get; init; }
    public string? EndTime { get; init; }
    public string? CoverUrl { get; init; }
}
