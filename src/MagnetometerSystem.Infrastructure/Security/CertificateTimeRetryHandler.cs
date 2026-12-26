using System.Diagnostics;
using System.Net.Http;
using MagnetometerSystem.Infrastructure.Diagnostics;

namespace MagnetometerSystem.Infrastructure.Security;

/// <summary>
/// 更新和反馈共用的连接。先按系统默认方式连接；只有证书的唯一问题是日期时，才核对网络时间，
/// 再以连接前取的这一时刻对证书做一次完整的严格校验并重试一次。取不到可信时间，或重试仍不通过，都拒绝连接。
/// </summary>
public sealed class CertificateTimeRetryHandler : DelegatingHandler
{
    private readonly TrustedTimeSource _time;
    private readonly bool _followRedirects;
    private readonly TlsSetup _tls;

    /// <param name="followRedirects">首次连接和重试是否跟随跳转。不跟随时，日期失败一定发生在发出请求之前。</param>
    public CertificateTimeRetryHandler(TrustedTimeSource time, bool followRedirects) : this(time, followRedirects, TlsSetup.Default) { }

    internal CertificateTimeRetryHandler(TrustedTimeSource time, bool followRedirects, TlsSetup tls) : base(tls.Strict(followRedirects)) =>
        (_time, _followRedirects, _tls) = (time, followRedirects, tls);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var (uri, method, content) = (request.RequestUri, request.Method, request.Content);
        try { return await base.SendAsync(request, ct).ConfigureAwait(false); }
        // 跟随跳转时，失败的可能是跳转后的网站，正文已经发给了前一个，不能再发一遍。
        catch (HttpRequestException ex) when (CertificateDateError.IsOnlyProblem(ex) && (content is null || !_followRedirects))
        {
            if (await _time.GetUtcNowAsync(ct).ConfigureAwait(false) is not { } now) throw;
            // 跳转会改写请求。从最初的地址重新开始，跳转到的每个网站都按同一规则校验。
            (request.RequestUri, request.Method, request.Content) = (uri, method, content);
            return await RetryAsync(request, now, ct).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> RetryAsync(HttpRequestMessage request, DateTimeOffset now, CancellationToken ct)
    {
        var host = request.RequestUri?.Host;
        var policy = _tls.Policy();
        policy.VerificationTime = now.UtcDateTime;
        // 用完即释放：不再接受新连接，正在读取的响应不受影响。之后的连接仍先走默认校验。
        using var handler = _tls.Handler();
        handler.AllowAutoRedirect = _followRedirects;
        handler.SslOptions.CertificateChainPolicy = policy;
        using var retry = new HttpMessageInvoker(handler, disposeHandler: false);
        try
        {
            var response = await retry.SendAsync(request, ct).ConfigureAwait(false);
            Trace.TraceInformation($"连接 {host} 时，证书日期按本机时间没有通过检查，按网络时间 {now.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC 校验通过（本机时间 {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC）");
            return response;
        }
        catch (HttpRequestException ex) when (CertificateDateError.IsOnlyProblem(ex))
        {
            throw new ConfirmedCertificateDateException(host ?? "", ex);
        }
    }
}
