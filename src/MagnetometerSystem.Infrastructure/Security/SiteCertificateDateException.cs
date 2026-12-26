using System.Net.Http;

namespace MagnetometerSystem.Infrastructure.Security;

/// <summary>已用网络时间核对过：网站的证书确实不在有效期内，与电脑时间无关。连接已被拒绝。</summary>
public sealed class SiteCertificateDateException(string host, Exception inner)
    : HttpRequestException($"按网络时间核对，{host} 或其跳转网站的证书不在有效期内。", inner);
