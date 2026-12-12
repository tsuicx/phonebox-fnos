using PhoneBox.Agent;
using Xunit;

/// <summary>
/// How the agent finds a tool it runs by name (#fnos): the fnOS package starts it from a shell script that exports no
/// PATH, so Process.Start("nvidia-smi") threw "No such file or directory" while the same command worked from a login
/// shell, and the GPU readings stayed empty with nothing in the log.
/// </summary>
public sealed class ToolPathTests
{
    [Fact]
    public void AToolInTheUsualFoldersIsFoundByItsFullPath()
    {
        if (OperatingSystem.IsWindows()) return; // /bin/sh is not there; the helper is a no-op on Windows anyway
        var sh = AppPaths.ResolveTool("sh");
        Assert.True(Path.IsPathRooted(sh), $"expected an absolute path, got '{sh}'");
        Assert.True(File.Exists(sh), $"'{sh}' does not exist");
    }

    [Fact]
    public void ANameNothingMatchesComesBackUnchanged()
    {
        var missing = "pb-no-such-tool-" + Guid.NewGuid().ToString("N");
        Assert.Equal(missing, AppPaths.ResolveTool(missing));
    }

    [Fact]
    public void TheSearchPathItselfStillWins()
    {
        // what a healthy install relies on: an explicit PATH first, the fallback folders only after it
        var dir = Directory.CreateTempSubdirectory("pb-tool-");
        try
        {
            if (OperatingSystem.IsWindows()) return;
            var tool = Path.Combine(dir.FullName, "pb-stub-tool");
            File.WriteAllText(tool, "#!/bin/sh\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var before = Environment.GetEnvironmentVariable("PATH");
            try
            {
                Environment.SetEnvironmentVariable("PATH", dir.FullName);
                Assert.Equal(tool, AppPaths.ResolveTool("pb-stub-tool"));
            }
            finally { Environment.SetEnvironmentVariable("PATH", before); }
        }
        finally { dir.Delete(true); }
    }
}
