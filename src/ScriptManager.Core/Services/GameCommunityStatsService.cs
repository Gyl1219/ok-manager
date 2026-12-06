using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScriptManager.Core.Services;

/// <summary>
/// Community size and recent activity of the GitHub repositories behind the supported projects:
/// the star count and the number of commits in the last 30 days. Feeds a "community" ranking view.
///
/// Requests are unauthenticated (60 calls an hour per IP) unless a token is supplied; with a token
/// the limit is 5,000 an hour, enough to refresh every supported repository in one pass. A rate
/// limited or failed repository keeps its previous value.
///
/// Ported from the author's PySide6 launcher. Optional: nothing calls it yet.
/// </summary>
public sealed class GameCommunityStatsService : IDisposable
{
    private const string ClientUserAgent = "OK-Manager";
    private static readonly Regex LastPageRegex = new(@"[?&]page=(\d+)>;\s*rel=""last""", RegexOptions.Compiled);

    /// <summary>How long fetched statistics are reused.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _cacheDirectory;
    private readonly Func<string?> _tokenProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _tokenRejected;

    public GameCommunityStatsService(
        string cacheDirectory,
        Func<string?>? tokenProvider = null,
        HttpClient? httpClient = null)
    {
        _cacheDirectory = Path.GetFullPath(cacheDirectory);
        _tokenProvider = tokenProvider ?? ResolveTokenFromEnvironment;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(ClientUserAgent, "1.0"));
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            _ownsHttpClient = true;
        }
    }

    private static string? ResolveTokenFromEnvironment()
    {
        foreach (var name in new[] { "GITHUB_TOKEN", "GH_TOKEN" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    /// <summary>
    /// Statistics for every repository in <paramref name="repositories"/> ("owner/name"), newest data
    /// for entries past <see cref="CacheTtl"/>. Repositories that fail keep their cached values.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, GameCommunityStats>> GetStatsAsync(
        IEnumerable<string> repositories,
        bool force = false,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var cache = LoadCache();
        var requested = (repositories ?? Enumerable.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r) && r.Contains('/'))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fetched = false;
        foreach (var repo in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!force &&
                cache.TryGetValue(repo, out var cached) &&
                DateTimeOffset.UtcNow - cached.FetchedAt < CacheTtl)
            {
                continue;
            }

            var stats = await FetchOneAsync(repo, cancellationToken).ConfigureAwait(false);
            if (stats is null)
            {
                progress?.Report(repo);
                continue;
            }

            cache[repo] = new CachedStats
            {
                Repo = repo,
                Stars = stats.Stars,
                Commits30d = stats.Commits30d,
                FetchedAt = DateTimeOffset.UtcNow
            };
            fetched = true;
            progress?.Report(repo);
        }

        if (fetched)
            await SaveCacheAsync(cache, cancellationToken).ConfigureAwait(false);

        return requested
            .Where(cache.ContainsKey)
            .ToDictionary(
                repo => repo,
                repo => cache[repo].ToStats(),
                StringComparer.OrdinalIgnoreCase);
    }

    private async Task<GameCommunityStats?> FetchOneAsync(string repo, CancellationToken cancellationToken)
    {
        var stars = await FetchStarsAsync(repo, cancellationToken).ConfigureAwait(false);
        var commits = await FetchCommitsAsync(repo, cancellationToken).ConfigureAwait(false);
        var downloads = await FetchDownloadsAsync(repo, cancellationToken).ConfigureAwait(false);
        if (stars is null && commits is null && downloads is null)
            return null;

        return new GameCommunityStats
        {
            Repo = repo,
            Stars = stars,
            Commits30d = commits,
            Downloads = downloads
        };
    }

    /// <summary>Total download count of the repository's release assets, over its first page of releases.</summary>
    private async Task<long?> FetchDownloadsAsync(string repo, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(
                    $"https://api.github.com/repos/{repo}/releases?per_page=100",
                    cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            long total = 0;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (!release.TryGetProperty("assets", out var assets) ||
                    assets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.TryGetProperty("download_count", out var count) && count.TryGetInt64(out var n))
                        total += n;
                }
            }

            return total;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<int?> FetchStarsAsync(string repo, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync($"https://api.github.com/repos/{repo}", cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return document.RootElement.TryGetProperty("stargazers_count", out var value) &&
                   value.TryGetInt32(out var count)
                ? count
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<int?> FetchCommitsAsync(string repo, CancellationToken cancellationToken)
    {
        try
        {
            var since = DateTimeOffset.UtcNow.AddDays(-30).ToString("yyyy-MM-ddTHH:mm:ssZ");
            var url = $"https://api.github.com/repos/{repo}/commits?since={since}&per_page=1";
            using var response = await SendAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            // The Link header's "last" page number is the total when one commit is requested per page.
            if (response.Headers.TryGetValues("Link", out var links))
            {
                var header = string.Join(",", links);
                var match = LastPageRegex.Match(header);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var total))
                    return total;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.GetArrayLength()
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken cancellationToken)
    {
        var token = _tokenRejected ? null : _tokenProvider()?.Trim();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (token is null || response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
            return response;

        // A rejected token falls back to anonymous requests for the rest of the session.
        response.Dispose();
        _tokenRejected = true;
        using var anonymous = new HttpRequestMessage(HttpMethod.Get, url);
        return await _http.SendAsync(anonymous, cancellationToken).ConfigureAwait(false);
    }

    private Dictionary<string, CachedStats> LoadCache()
    {
        try
        {
            var path = Path.Combine(_cacheDirectory, "game-community.json");
            if (!File.Exists(path))
                return new Dictionary<string, CachedStats>(StringComparer.OrdinalIgnoreCase);

            var data = JsonSerializer.Deserialize<Dictionary<string, CachedStats>>(File.ReadAllText(path));
            return data is null
                ? new Dictionary<string, CachedStats>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, CachedStats>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, CachedStats>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task SaveCacheAsync(Dictionary<string, CachedStats> cache, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(Path.Combine(_cacheDirectory, "game-community.json"), json, cancellationToken)
                .ConfigureAwait(false);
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

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
        _gate.Dispose();
    }

    private sealed class CachedStats
    {
        public string Repo { get; set; } = string.Empty;
        public int? Stars { get; set; }
        public int? Commits30d { get; set; }
        public long? Downloads { get; set; }
        public DateTimeOffset FetchedAt { get; set; }

        public GameCommunityStats ToStats() => new()
        {
            Repo = Repo,
            Stars = Stars,
            Commits30d = Commits30d,
            Downloads = Downloads
        };
    }
}

/// <summary>Community size (stars), recent activity (commits in the last 30 days) and downloads of one repository.</summary>
public sealed class GameCommunityStats
{
    public string Repo { get; init; } = string.Empty;
    public int? Stars { get; init; }
    public int? Commits30d { get; init; }
    public long? Downloads { get; init; }
}
