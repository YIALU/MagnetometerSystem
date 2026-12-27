using System.Diagnostics;
using System.IO;

namespace MagnetometerSystem.App.Services;

internal static class RawFolders
{
    public static string Size(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:N2} GiB",
        >= 1048576 => $"{bytes / 1048576d:N2} MiB",
        >= 1024 => $"{bytes / 1024d:N1} KiB",
        _ => $"{bytes:N0} 字节"
    };

    public static async Task OpenAsync(string? path, IDialogService dialogs)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
                !await Task.Run(() => Directory.Exists(path)).WaitAsync(TimeSpan.FromSeconds(10)))
                throw new DirectoryNotFoundException("目录不存在或当前无法访问。");
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer) { ArgumentList = { path } })?.Dispose();
        }
        catch (Exception ex) { dialogs.Notify($"无法打开原始报文目录。{ex.Message}\n{path}", "原始报文"); }
    }
}
