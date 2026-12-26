using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace MagnetometerSystem.Infrastructure.Diagnostics;

/// <summary>
/// 识别“网站证书只有日期没有通过检查”的连接失败。只读取异常，不参与证书校验：连接照样被拒绝。
/// </summary>
public static class CertificateDateError
{
    /// <summary>
    /// 证书的唯一问题是日期时为 true；域名不符、颁发者不受信任等其他问题同时存在，或无法确认时为 false。
    /// 几次尝试的失败合在一起（<see cref="AggregateException"/>）时，有一次是这种失败即为 true。
    /// </summary>
    public static bool IsOnlyProblem(Exception? error) => error switch
    {
        null => false,
        AggregateException several => several.InnerExceptions.Any(IsOnlyProblem),
        // .NET 没有给出结构化的原因：只有证书链有问题、域名等都通过时，消息末尾才列出证书链的全部状态。
        AuthenticationException tls when tls.Message.EndsWith(": " + nameof(X509ChainStatusFlags.NotTimeValid), StringComparison.Ordinal) => false,
        _ => IsOnlyProblem(error.InnerException)
    };
}
