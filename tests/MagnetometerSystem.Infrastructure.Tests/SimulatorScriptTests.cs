using System.Diagnostics;
using System.Text;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>电脑上没有 Python 时跳过；GitHub 的 Windows 环境自带。</summary>
public sealed class PythonFactAttribute : FactAttribute
{
    public PythonFactAttribute()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("python", "--version") { RedirectStandardOutput = true, RedirectStandardError = true });
            if (process!.WaitForExit(30_000) && process.ExitCode == 0) return;
        }
        catch (System.ComponentModel.Win32Exception) { }
        Skip = "需要 Python 3（命令 python）。";
    }
}

/// <summary>运行 tools/serial_simulator 自带的 Python 测试（用假串口，不需要 pyserial 和真实端口）。</summary>
[Collection(ExclusiveTests.Name)]
public sealed class SimulatorScriptTests
{
    [PythonFact]
    public async Task HeadlessExitCodes()
    {
        var start = new ProcessStartInfo("python")
        {
            WorkingDirectory = FindRepositoryRoot(), RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-B", "-X", "utf8", "-m", "unittest", "discover", "-s", "tools/serial_simulator" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
        catch (TimeoutException) { process.Kill(entireProcessTree: true); throw; }
        var text = await output + await error;
        Assert.True(process.ExitCode == 0, text);
        Assert.Contains("Ran 6 tests", text);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "MagnetometerSystem.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("找不到仓库根目录。");
    }
}
