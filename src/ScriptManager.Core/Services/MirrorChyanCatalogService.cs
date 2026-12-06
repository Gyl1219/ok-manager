using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScriptManager.Core.Services;

/// <summary>
/// Reads the public project list of MirrorChyan (https://mirrorchyan.com/zh/projects) so the
/// supported-script catalogue can be compared against it: which projects already have a
/// <c>scripts/*.json</c>, and which are listed there but missing here.
///
/// The page ships its data as a React flight payload with escaped quotes, so the projects are
/// recovered by unescaping it and walking brace-balanced <c>{"type_id"…}</c> objects.
///
/// Ported from the author's PySide6 launcher, where it kept the "wanted" list current. Optional:
/// nothing calls it yet; a maintainer can use it to find gaps by hand or in a scheduled job.
/// </summary>
public sealed class MirrorChyanCatalogService : IDisposable
{
    public const string ProjectsUrl = "https://mirrorchyan.com/zh/projects?channel=stable";
    private const string ClientUserAgent = "OK-Manager";
    private static readonly Regex ProjectStartRegex = new(@"\{\""type_id\""", RegexOptions.Compiled);

    /// <summary>Dependency components of other projects, not standalone apps.</summary>
    private static readonly HashSet<string> DependencyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "dotnet10", "MaaFramework", "MaaCommonAssets", "MFAAvalonia", "MFAWPF",
        "MFW" + "-PyQt6", "MXU"
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public MirrorChyanCatalogService(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(ClientUserAgent, "1.0"));
            _ownsHttpClient = true;
        }
    }

    /// <summary>
    /// Every game tool listed on MirrorChyan, newest page content. Empty when the page cannot be read
    /// or its payload changes shape.
    /// </summary>
    public async Task<IReadOnlyList<CatalogProject>> FetchProjectsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await _http.GetAsync(ProjectsUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Array.Empty<CatalogProject>();

            var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseProjects(html);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Array.Empty<CatalogProject>();
        }
    }

    /// <summary>
    /// Projects listed on MirrorChyan that have no entry in <paramref name="existingIds"/> yet,
    /// i.e. candidates for a new <c>scripts/*.json</c>.
    /// </summary>
    public async Task<IReadOnlyList<CatalogProject>> FindMissingAsync(
        IEnumerable<string> existingIds,
        CancellationToken cancellationToken = default)
    {
        var known = new HashSet<string>(
            (existingIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var projects = await FetchProjectsAsync(cancellationToken).ConfigureAwait(false);
        return projects
            .Where(p => !known.Contains(p.ResourceId) &&
                        !known.Contains(p.ResourceId + ".json") &&
                        !DependencyKeys.Contains(p.ResourceId))
            .ToList();
    }

    /// <summary>Recovers the project objects from the page's escaped React flight payload.</summary>
    public static IReadOnlyList<CatalogProject> ParseProjects(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return Array.Empty<CatalogProject>();

        var unescaped = html.Replace("\\\"", "\"").Replace("\\\\", "\\");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projects = new List<CatalogProject>();

        foreach (Match match in ProjectStartRegex.Matches(unescaped))
        {
            var json = ExtractBalancedObject(unescaped, match.Index);
            if (json is null)
                continue;

            CatalogProjectDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<CatalogProjectDto>(json);
            }
            catch (JsonException)
            {
                continue;
            }

            if (dto is null ||
                !string.Equals(dto.TypeId, "GameTools", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(dto.Resource) ||
                !seen.Add(dto.Resource.Trim()))
            {
                continue;
            }

            projects.Add(new CatalogProject
            {
                ResourceId = dto.Resource.Trim(),
                Name = string.IsNullOrWhiteSpace(dto.Name) ? dto.Resource.Trim() : dto.Name.Trim(),
                Description = dto.Desc?.Trim() ?? string.Empty,
                HomepageUrl = dto.Url?.Trim() ?? string.Empty,
                ImageUrl = dto.Image?.Trim() ?? string.Empty
            });
        }

        return projects;
    }

    /// <summary>The complete JSON object starting at <paramref name="start"/>, by brace matching.</summary>
    private static string? ExtractBalancedObject(string text, int start)
    {
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return text.Substring(start, i - start + 1);
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    private sealed class CatalogProjectDto
    {
        [System.Text.Json.Serialization.JsonPropertyName("type_id")]
        public string? TypeId { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("resource")]
        public string? Resource { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("desc")]
        public string? Desc { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("url")]
        public string? Url { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("image")]
        public string? Image { get; set; }
    }
}

/// <summary>One project as MirrorChyan lists it.</summary>
public sealed class CatalogProject
{
    /// <summary>The MirrorChyan resource id, which is also the download source's <c>resourceId</c>.</summary>
    public string ResourceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string HomepageUrl { get; init; } = string.Empty;
    public string ImageUrl { get; init; } = string.Empty;
}
