using System.Net.Http;
using System.Security.Cryptography.X509Certificates;

namespace MagnetometerSystem.Infrastructure.Security;

/// <summary>
/// 创建连接和证书校验规则的方式。产品只用 <see cref="Default"/>；测试换成只连本机、并信任测试用根证书的一份。
/// 这里不提供校验回调，不能用它放宽校验。
/// </summary>
/// <param name="Strict">首次连接：除了是否跟随跳转（参数），与不做任何设置的 HttpClient 相同。</param>
/// <param name="Handler">重试和核对时间的连接：系统代理等设置与首次连接相同。</param>
/// <param name="Policy">系统默认的完整校验；与现有连接一样不联网查吊销（新建的策略默认会查）。</param>
internal sealed record TlsSetup(Func<bool, HttpMessageHandler> Strict, Func<SocketsHttpHandler> Handler, Func<X509ChainPolicy> Policy)
{
    public static TlsSetup Default { get; } = new(
        followRedirects => new HttpClientHandler { AllowAutoRedirect = followRedirects },
        () => new SocketsHttpHandler(),
        () => new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck });
}
