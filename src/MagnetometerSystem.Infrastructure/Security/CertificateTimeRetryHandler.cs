using System.Diagnostics;
using System.Net.Http;
using MagnetometerSystem.Infrastructure.Diagnostics;

namespace MagnetometerSystem.Infrastructure.Security;

/// <summary>
/// 更新和反馈共用的连接。先按系统默认方式连接；只有证书的唯一问题是日期时，才核对网络时间，
/// 再以该时间对证书做一次完整的严格校验并重试一次。取不到可信时间，或重试仍不通过，都拒绝连接。
/// </summary>
public sealed class CertificateTimeRetryHandler : DelegatingHandler
{
    private readonly TrustedTimeSource _time;
    private readonly TlsSetup _tls;

    public CertificateTimeRetryHandler(TrustedTimeSource time) : this(time, TlsSetup.Default) { }

    internal CertificateTimeRetryHandler(TrustedTimeSource time, TlsSetup tls) : base(tls.Strict())
    {
        _time = time;
        _tls = tls;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_time is not null) return await base.SendAsync(request, ct).ConfigureAwait(false); // 尚未实现
        var (uri, method, content) = (request.RequestUri, request.Method, request.Content);
        try { return await base.SendAsync(request, ct).ConfigureAwait(false); }
        // 跳转会换掉请求地址。带正文的请求跳转过，说明正文已经发给了前一个网站，不能再发一遍。
        catch (HttpRequestException ex) when (CertificateDateError.IsOnlyProblem(ex)
                                              && (content is null || ReferenceEquals(request.RequestUri, uri)))
        {
            if (await _time.GetUtcNowAsync(ct).ConfigureAwait(false) is not { } now) throw;
            // 从最初的地址重新开始，跳转到的每个网站都按同一规则校验。
            (request.RequestUri, request.Method, request.Content) = (uri, method, content);
            return await RetryAsync(request, now, ct).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> RetryAsync(HttpRequestMessage request, DateTimeOffset now, CancellationToken ct)
    {
        var host = request.RequestUri?.Host;
        var policy = _tls.Policy();
        policy.VerificationTime = now.LocalDateTime;
        // 用完即释放：不再接受新连接，正在读取的响应不受影响。之后的连接仍先走默认校验。
        using var handler = _tls.Handler();
        handler.SslOptions.CertificateChainPolicy = policy;
        using var retry = new HttpMessageInvoker(handler, disposeHandler: false);
        try
        {
            var response = await retry.SendAsync(request, ct).ConfigureAwait(false);
            Trace.TraceInformation($"电脑时间不准，已按网络时间校验证书并连接 {host}（网络时间 {now.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC）");
            return response;
        }
        catch (HttpRequestException ex) when (CertificateDateError.IsOnlyProblem(ex))
        {
            throw new SiteCertificateDateException(host ?? "", ex);
        }
    }
}
