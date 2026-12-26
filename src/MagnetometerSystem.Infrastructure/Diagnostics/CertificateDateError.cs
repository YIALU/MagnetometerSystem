using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Security;

namespace MagnetometerSystem.Infrastructure.Diagnostics;

/// <summary>
/// 识别“网站证书只有日期没有通过检查”的连接失败。只读取异常，不参与证书校验：连接照样被拒绝。
/// </summary>
public static class CertificateDateError
{
    /// <summary>证书的唯一问题是日期时为 true；域名不符、颁发者不受信任等其他问题同时存在，或无法确认时为 false。</summary>
    public static bool IsOnlyProblem(Exception? error) => Classify(error) != CertificateDateProblem.None;

    /// <summary>几次尝试的失败合在一起（<see cref="AggregateException"/>）时，见 <see cref="Combine"/>。</summary>
    public static CertificateDateProblem Classify(Exception? error) => error switch
    {
        null => CertificateDateProblem.None,
        AggregateException several => Combine(several.InnerExceptions.Select(Classify)),
        SiteCertificateDateException => CertificateDateProblem.SiteCertificate,
        // .NET 没有给出结构化的原因：只有证书链有问题、域名等都通过时，消息末尾才列出证书链的全部状态。
        AuthenticationException tls when tls.Message.EndsWith(": " + nameof(X509ChainStatusFlags.NotTimeValid), StringComparison.Ordinal) => CertificateDateProblem.Unconfirmed,
        _ => Classify(error.InnerException)
    };

    /// <summary>几个网站都没有连上：有一个还不能确定原因，就两种可能都要提示。</summary>
    public static CertificateDateProblem Combine(IEnumerable<CertificateDateProblem> problems)
    {
        var all = problems.ToArray();
        return all.Contains(CertificateDateProblem.Unconfirmed) ? CertificateDateProblem.Unconfirmed
            : all.Contains(CertificateDateProblem.SiteCertificate) ? CertificateDateProblem.SiteCertificate
            : CertificateDateProblem.None;
    }
}
