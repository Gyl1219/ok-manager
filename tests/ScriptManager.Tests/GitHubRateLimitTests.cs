using System.Net;
using System.Text;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class GitHubRateLimitTests
{
    private const string Digest = "sha256:3ddc4719566e359f00096609dbdb4b2b9c882d382017734f61975b919d1e0e2f";

    private static readonly string ExpandedAssets = $"""
        <a href="/owner/repo/releases/download/v1.2.3/App-v1.2.3-win.zip" rel="nofollow" class="wb-break-all">
          <span class="text-bold">App-v1.2.3-win.zip</span></a>
        <span class="Truncate-text">{Digest}</span>
        <span class="color-fg-muted text-sm-left flex-auto ml-md-3 nowrap">214 MB</span>
        <a href="/owner/repo/releases/download/v1.2.3/App-v1.2.3-linux.tar.gz" rel="nofollow">
          <span class="text-bold">App-v1.2.3-linux.tar.gz</span></a>
        <span class="color-fg-muted">512 Bytes</span>
        <a href="/owner/repo/archive/refs/tags/v1.2.3.zip" rel="nofollow">Source code (zip)</a>
        """;

    [Fact]
    public async Task FallsBackToGitHubWebWhenApiIsRateLimited()
    {
        var apiCalls = 0;
        using var http = new HttpClient(new FuncHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (req.RequestUri.Host == "api.github.com")
            {
                apiCalls++;
                var resp = new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""{"message":"API rate limit exceeded for 1.2.3.4."}""", Encoding.UTF8, "application/json")
                };
                resp.Headers.Add("X-RateLimit-Remaining", "0");
                return resp;
            }
            if (url == "https://github.com/owner/repo/releases/latest")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://github.com/owner/repo/releases/tag/v1.2.3");
                return redirect;
            }
            if (url == "https://github.com/owner/repo/releases/expanded_assets/v1.2.3")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ExpandedAssets) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var service = new GitHubReleaseService(http);
        var release = await service.FetchLatestReleaseAsync("owner/repo");

        Assert.Equal("v1.2.3", release.TagName);
        Assert.Equal(2, release.Assets.Count);
        Assert.Equal("App-v1.2.3-win.zip", release.Assets[0].Name);
        Assert.Equal("https://github.com/owner/repo/releases/download/v1.2.3/App-v1.2.3-win.zip", release.Assets[0].BrowserDownloadUrl);
        Assert.Equal(Digest, release.Assets[0].Digest);
        Assert.Equal(214L * 1024 * 1024, release.Assets[0].Size);
        Assert.Null(release.Assets[1].Digest);
        Assert.Equal(512, release.Assets[1].Size);

        // A second check within the cache window does not hit GitHub again.
        var again = await service.FetchLatestReleaseAsync("owner/repo");
        Assert.Same(release, again);
        Assert.Equal(1, apiCalls);
    }

    [Fact]
    public async Task NonRateLimitErrorsAreNotMaskedByFallback()
    {
        using var http = new HttpClient(new FuncHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") }));
        using var service = new GitHubReleaseService(http);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => service.FetchLatestReleaseAsync("owner/repo"));
        Assert.Contains("500", ex.Message);
    }

    private sealed class FuncHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = handler(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }
}
