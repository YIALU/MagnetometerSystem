using System.Diagnostics;
using MagnetometerSystem.Core.Services;
using Serilog;

namespace MagnetometerSystem.App.Services;

/// <summary>网站证书的日期没有通过检查时的说明，以及打开 Windows 的“日期和时间”设置（只打开，不修改）。</summary>
internal static class TimeSettings
{
    public const string Uri = "ms-settings:dateandtime";

    /// <summary>两种原因从本机无法区分，都写明。</summary>
    public const string CertificateDateHint =
        "网站证书的日期没有通过检查：可能是电脑的日期、时间或时区不对，也可能是网站证书已过期。请先核对电脑时间；时间正确时请稍后重试。";

    /// <summary>已核对过网络时间，不让用户去改电脑时间；证书来自网站还是代理分不清，都写明。</summary>
    public const string ConfirmedHint = "已用网络时间核对过，收到的证书仍不在有效期内：可能是网站的问题，也可能是网络代理的问题。请稍后重试。";

    public static string Hint(CertificateDateProblem problem) =>
        problem == CertificateDateProblem.Confirmed ? ConfirmedHint : CertificateDateHint;

    /// <summary>测试可替换，避免真的打开系统设置。</summary>
    internal static Action<string> Launch { get; set; } = uri => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });

    /// <param name="failed">打不开时显示说明。</param>
    public static void Open(Action<string> failed)
    {
        try { Launch(Uri); }
        catch (Exception ex)
        {
            Log.Warning(ex, "打开时间设置失败");
            failed("无法打开时间设置，请在 Windows 设置中核对日期、时间和时区。");
        }
    }
}
