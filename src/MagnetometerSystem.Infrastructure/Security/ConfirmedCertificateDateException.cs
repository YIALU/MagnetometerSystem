using System.Net.Http;

namespace MagnetometerSystem.Infrastructure.Security;

/// <summary>
/// 已用网络时间核对过，连接时收到的证书仍不在有效期内，连接已被拒绝。
/// 证书可能来自要访问的网站、它跳转到的网站或中间的代理，从异常里分不清是哪一个。
/// </summary>
public sealed class ConfirmedCertificateDateException(string host, Exception inner)
    : HttpRequestException($"按网络时间核对，连接 {host} 时收到的证书仍不在有效期内（可能来自该网站、它跳转到的网站或中间的代理）。", inner);
