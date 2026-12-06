using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class GitCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "GitCliTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void IsOnPath_FindsGitExeOrCmd()
    {
        var withExe = Path.Combine(_root, "exe");
        var withCmd = Path.Combine(_root, "cmd");
        var empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(withExe);
        Directory.CreateDirectory(withCmd);
        Directory.CreateDirectory(empty);
        File.WriteAllText(Path.Combine(withExe, "git.exe"), "");
        File.WriteAllText(Path.Combine(withCmd, "git.cmd"), "");

        Assert.True(GitCli.IsOnPath($"{empty};{withExe}"));
        Assert.True(GitCli.IsOnPath($"\"{withCmd}\""));
        Assert.False(GitCli.IsOnPath(empty));
        Assert.False(GitCli.IsOnPath(null));
        Assert.False(GitCli.IsOnPath($"{empty};;<>|"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
