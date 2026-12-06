using System.Text.Json.Nodes;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Core.Services.RunAdapters;

namespace ScriptManager.Tests;

public sealed class BaahTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;
    private readonly string _installDir;

    public BaahTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ScriptManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
        _installDir = Path.Combine(_tempRoot, "baah");
        Directory.CreateDirectory(Path.Combine(_installDir, BaahRunAdapter.ConfigFolder));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private ScriptManifest LoadBaah()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "scripts"), "*.json"))
            File.Copy(file, Path.Combine(_paths.ScriptsDirectory, Path.GetFileName(file)), overwrite: true);

        var result = new ManifestService(_paths).LoadAll();
        Assert.Empty(result.Errors);
        return result.Manifests.Single(m => m.Id == "baah");
    }

    private string WriteConfig(string name, bool closeOnFinish, DateTime writtenUtc)
    {
        var path = Path.Combine(_installDir, BaahRunAdapter.ConfigFolder, name);
        File.WriteAllText(path, $$"""
            {
                "TARGET_PORT": 16384,
                "CLOSE_BAAH_FINISH": {{(closeOnFinish ? "true" : "false")}},
                "CLOSE_BAAH_ERROR": true
            }
            """);
        File.SetLastWriteTimeUtc(path, writtenUtc);
        return path;
    }

    private static JsonObject Read(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;

    [Fact]
    public void Baah_DownloadsFullPackage_AndRunsUtf8ThroughTheBaahAdapter()
    {
        var baah = LoadBaah();

        var sources = baah.GetDownloadSources();
        Assert.Equal(new[] { DownloadSourceType.MirrorChyan, DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal("BAAH", sources[0].ResourceId);

        // Each release has the full package and an update-only one without the runtime.
        var assets = new List<GitHubReleaseService.GitHubAssetDto>
        {
            new() { Name = "BAAH2.5.16_update.zip" },
            new() { Name = "BAAH2.5.16.zip" }
        };
        Assert.Equal("BAAH2.5.16.zip", GitHubReleaseService.SelectBestAsset(assets, sources[1].AssetPattern)!.Name);
        foreach (var version in new[] { "2.5.6", "2.10.3", "2.10.16" })
        {
            var pair = new List<GitHubReleaseService.GitHubAssetDto>
            {
                new() { Name = $"BAAH{version}_update.zip" },
                new() { Name = $"BAAH{version}.zip" }
            };
            Assert.Equal($"BAAH{version}.zip", GitHubReleaseService.SelectBestAsset(pair, sources[1].AssetPattern)!.Name);
        }

        Assert.Equal("BAAH.exe", baah.Executable);
        Assert.Equal(ScriptAppAdapter.Baah, baah.AppAdapter);
        Assert.False(baah.SupportsChildSession);

        // BAAH prints Chinese; without this Python would write the system code page to the pipe.
        baah.InstallDirectory = _installDir;
        var launch = _paths.ResolveLaunch(baah);
        Assert.Equal("utf-8", launch.EnvironmentVariables!["PYTHONIOENCODING"]);
        Assert.Equal("utf-8", baah.OutputEncoding);
    }

    [Fact]
    public async Task QueueRun_UsesLatestUserConfig_ClosesBaahOnFinish_AndRestoresTheConfig()
    {
        var now = DateTime.UtcNow;
        WriteConfig(BaahRunAdapter.ExampleConfig, closeOnFinish: false, now);
        WriteConfig("global.json", closeOnFinish: false, now.AddHours(-2));
        var jp = WriteConfig("jp.json", closeOnFinish: false, now.AddHours(-1));

        var adapter = new BaahRunAdapter();
        var manifest = new ScriptManifest { Id = "baah", Executable = "BAAH.exe", AppAdapter = ScriptAppAdapter.Baah };
        using (var prepared = await adapter.PrepareAsync(manifest, _installDir, ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop), null, isQueueRun: true))
        {
            Assert.Equal("\"jp.json\"", prepared.ArgumentsOverride);
            var during = Read(jp);
            Assert.True(during["CLOSE_BAAH_FINISH"]!.GetValue<bool>());
            Assert.False(during["CLOSE_BAAH_ERROR"]!.GetValue<bool>());

            // BAAH may save other settings while it runs; those stay.
            during["TARGET_PORT"] = 5555;
            File.WriteAllText(jp, during.ToJsonString());
        }

        var after = Read(jp);
        Assert.False(after["CLOSE_BAAH_FINISH"]!.GetValue<bool>());
        Assert.True(after["CLOSE_BAAH_ERROR"]!.GetValue<bool>());
        Assert.Equal(5555, after["TARGET_PORT"]!.GetValue<int>());
    }

    [Fact]
    public async Task QueueRun_WithoutUserConfig_FailsWithAHint_AndStartOpensTheGui()
    {
        WriteConfig(BaahRunAdapter.ExampleConfig, closeOnFinish: false, DateTime.UtcNow);
        var adapter = new BaahRunAdapter();
        var manifest = new ScriptManifest { Id = "baah", Executable = "BAAH.exe", AppAdapter = ScriptAppAdapter.Baah };
        var desktop = ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => adapter.PrepareAsync(manifest, _installDir, desktop, null, isQueueRun: true));
        Assert.Contains(BaahRunAdapter.ConfigFolder, ex.Message);

        using var start = await adapter.PrepareAsync(manifest, _installDir, desktop, null, isQueueRun: false);
        Assert.Null(start.ArgumentsOverride);
    }
}
