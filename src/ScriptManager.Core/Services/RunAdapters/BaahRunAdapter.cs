using System.Text.Json.Nodes;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services.RunAdapters;

/// <summary>
/// Run adapter for BAAH (Blue Archive Auto Helper). <c>BAAH.exe</c> opens its web GUI without arguments
/// and runs the tasks of one config without the GUI when given its file name, e.g. <c>BAAH.exe ceshi.json</c>.
/// On queue runs this adapter passes the user's config from <c>BAAH_CONFIGS</c> (the most recently saved
/// one when there are several) and, for the run only, turns on BAAH's own "close BAAH when finished"
/// and off "close BAAH on error". BAAH otherwise waits for Enter at the end, which on the closed console
/// input fails, so a successful run exits with 0 and a failed one with an error code.
/// </summary>
public sealed class BaahRunAdapter : IScriptRunAdapter
{
    private const string LogSource = "BAAH 适配";
    public const string ConfigFolder = "BAAH_CONFIGS";

    /// <summary>The sample config BAAH ships; never a user's own.</summary>
    public const string ExampleConfig = "example.json";

    public ScriptAppAdapter AdapterKind => ScriptAppAdapter.Baah;

    public Task<PreparedScriptRun> PrepareAsync(
        ScriptManifest manifest,
        string installDirectory,
        ExecutionTarget target,
        string? argumentsOverride,
        bool isQueueRun,
        LogHubService? logs = null,
        CancellationToken cancellationToken = default)
    {
        if (!isQueueRun)
            return Task.FromResult(new PreparedScriptRun(manifest, argumentsOverride));

        var configName = FindUserConfig(installDirectory)
            ?? throw new InvalidOperationException(
                $"BAAH 还没有配置文件：请先点击启动打开 BAAH 图形界面，新建并保存一个配置（{ConfigFolder} 文件夹中 {ExampleConfig} 以外的 .json）。");

        var configPath = Path.Combine(installDirectory, ConfigFolder, configName);
        var session = JsonKeyPatchSession.Apply(
            configPath,
            (_, set) =>
            {
                set(["CLOSE_BAAH_FINISH"], JsonValue.Create(true));
                set(["CLOSE_BAAH_ERROR"], JsonValue.Create(false));
            });

        var baseArgs = argumentsOverride ?? manifest.Arguments;
        var args = $"\"{configName}\" {baseArgs}".Trim();
        logs?.LogInfo(manifest.Id, $"使用 BAAH 配置文件 {configName} 运行。", LogSource);

        return Task.FromResult(new PreparedScriptRun(
            manifest,
            args,
            cleanup: () => session?.Dispose()));
    }

    /// <summary>
    /// The file name of the user's config in <c>BAAH_CONFIGS</c>: the most recently written .json other
    /// than <c>example.json</c>, or null when there is none.
    /// </summary>
    public static string? FindUserConfig(string installDirectory)
    {
        var folder = Path.Combine(installDirectory, ConfigFolder);
        if (!Directory.Exists(folder))
            return null;

        return new DirectoryInfo(folder)
            .EnumerateFiles("*.json")
            .Where(f => !string.Equals(f.Name, ExampleConfig, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => f.Name)
            .FirstOrDefault();
    }
}
