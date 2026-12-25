using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// 在临时仓库中运行真实的 build.ps1，核对发布版本检查。Windows PowerShell 5.1 与 PowerShell 7 都要通过。
/// 仓库里没有应用项目，通过全部检查后会停在 dotnet publish，不会真正打包。
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(ExclusiveTests.Name)]
public sealed class BuildScriptVersionTests : IDisposable
{
    private const string PassedAllChecks = "dotnet publish 失败";
    private const string NoTag = "当前 HEAD 上没有 git tag";
    private readonly string _repository = Path.Combine(Path.GetTempPath(), "build-script-" + Guid.NewGuid().ToString("N"));

    public BuildScriptVersionTests()
    {
        Directory.CreateDirectory(_repository);
        File.Copy(Path.Combine(FindRepositoryRoot(), "build.ps1"), Path.Combine(_repository, "build.ps1"));
        File.WriteAllText(Path.Combine(_repository, "Directory.Build.props"), "<Project><PropertyGroup><Version>9.8.7</Version></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(_repository, ".gitignore"), "artifacts/\n");
        Git("init", "-q");
        Git("add", ".");
        Commit("first");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_repository, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git 对象是只读文件
        Directory.Delete(_repository, recursive: true);
    }

    [PowerShellTheory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task TaggedCleanHead_PassesAllChecks(string shell)
    {
        Tag("v9.8.7");
        var (exitCode, output) = await BuildAsync(shell);
        Assert.Contains("从 git tag 取得版本: v9.8.7", output);
        Assert.Contains("版本一致: 9.8.7", output);
        Assert.Contains(PassedAllChecks, output);
        Assert.NotEqual(0, exitCode);
    }

    [PowerShellTheory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task HeadWithoutItsOwnTag_IsRejected(string shell)
    {
        await AssertRejectedAsync(shell, NoTag);
        Tag("v9.8.7");
        Commit("after tag"); // 标签在上一个提交，不能用于当前 HEAD
        await AssertRejectedAsync(shell, NoTag);
    }

    [PowerShellTheory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    public async Task MismatchedMalformedOrDirtyVersion_IsRejected(string shell)
    {
        Tag("v9.8.6");
        await AssertRejectedAsync(shell, "不一致");
        Git("tag", "-d", "v9.8.6");
        Tag("v9.8.7-rc1");
        await AssertRejectedAsync(shell, "版本号格式非法");
        Git("tag", "-d", "v9.8.7-rc1");
        Tag("v9.8.7");
        File.WriteAllText(Path.Combine(_repository, "untracked.txt"), "x");
        await AssertRejectedAsync(shell, "工作区不干净");
    }

    private async Task AssertRejectedAsync(string shell, string reason)
    {
        var (exitCode, output) = await BuildAsync(shell);
        Assert.Equal(1, exitCode);
        Assert.Contains(reason, output);
        Assert.DoesNotContain(PassedAllChecks, output);
    }

    private async Task<(int ExitCode, string Output)> BuildAsync(string shell)
    {
        var start = new ProcessStartInfo(shell)
        {
            WorkingDirectory = _repository, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                "[Console]::OutputEncoding=[Text.Encoding]::UTF8; & .\\build.ps1 -Mode Portable; exit $LASTEXITCODE" }
        };
        // 测试由 pwsh 启动时会继承 PowerShell 7 的模块路径，5.1 需要自己的默认值。
        start.Environment.Remove("PSModulePath");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await error);
    }

    private void Tag(string name) => Git("-c", "user.name=test", "-c", "user.email=test@example.invalid", "tag", "-a", name, "-m", name);

    private void Commit(string message) => Git("-c", "user.name=test", "-c", "user.email=test@example.invalid",
        "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", message);

    private void Git(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("git", ["-c", "core.autocrlf=false", .. arguments])
        {
            WorkingDirectory = _repository, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        })!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "build.ps1"))) return directory.FullName;
        throw new FileNotFoundException("找不到 build.ps1");
    }
}

/// <summary>需要 Windows，并且两种 PowerShell 都已安装（GitHub 的 Windows 环境自带）。</summary>
public sealed class PowerShellTheoryAttribute : TheoryAttribute
{
    public PowerShellTheoryAttribute()
    {
        var installed = OperatingSystem.IsWindows() && (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Any(p => File.Exists(Path.Combine(p, "pwsh.exe")));
        if (!installed) Skip = "Requires Windows with PowerShell 7 (pwsh) installed.";
    }
}
