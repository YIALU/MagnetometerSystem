using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Diagnostics;
using MagnetometerSystem.Infrastructure.Update;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// 用本机的真实 TLS 连接核对 .NET 实际抛出的异常：只有证书日期一个问题时才识别为日期问题，并且连接总是被拒绝。
/// </summary>
public sealed class CertificateDateErrorTests
{
    private const string Host = "gitee.com"; // 更新服务访问的地址；连接被转到本机，不访问真实网站

    [Theory]
    [InlineData(-30, -1, true, true, true)]    // 证书已过期，或电脑时间偏晚
    [InlineData(1, 30, true, true, true)]      // 证书尚未生效，或电脑时间偏早
    [InlineData(-30, -1, false, true, false)]  // 域名也不符
    [InlineData(-30, -1, true, false, false)]  // 颁发者也不受信任
    [InlineData(-30, 30, false, true, false)]  // 日期正常，域名不符
    [InlineData(-30, 30, true, false, false)]  // 日期正常，颁发者不受信任
    public async Task OnlyADateProblemIsRecognized_AndTheConnectionIsAlwaysRejected(int fromDays, int toDays, bool rightName, bool trusted, bool expected)
    {
        using var server = new TlsServer(DateTimeOffset.UtcNow.AddDays(fromDays), DateTimeOffset.UtcNow.AddDays(toDays), rightName ? Host : "other.example");
        using (var http = new HttpClient(server.Handler(trusted)))
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://{Host}/"));
            Assert.True(expected == CertificateDateError.IsOnlyProblem(error), error.ToString());
        }

        using var service = new GiteeUpdateService(new UpdateOptions { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable }, server.Handler(trusted));
        var result = await service.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal(expected, result.IsCertificateDateError);
        Assert.Equal(0, server.Accepted);
    }

    [Fact]
    public async Task ValidCertificateConnects()
    {
        using var server = new TlsServer(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(30), Host);
        using var http = new HttpClient(server.Handler(trusted: true));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{Host}/")).StatusCode);
    }

    [Fact]
    public void OtherFailuresAreNotDateProblems()
    {
        Assert.False(CertificateDateError.IsOnlyProblem(null));
        Assert.False(CertificateDateError.IsOnlyProblem(new HttpRequestException("offline", new SocketException())));
        Assert.False(CertificateDateError.IsOnlyProblem(new InvalidOperationException("errors in the certificate chain: NotTimeValid")));
    }

    private sealed class TlsServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _root, _certificate;
        private int _accepted;

        /// <summary>客户端接受了证书并发来请求的次数。</summary>
        public int Accepted => Volatile.Read(ref _accepted);

        public TlsServer(DateTimeOffset notBefore, DateTimeOffset notAfter, string name)
        {
            using var rootKey = RSA.Create(2048);
            var rootRequest = new CertificateRequest("CN=clock test root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            _root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(1));

            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(name);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            using var signed = request.Create(_root, notBefore, notAfter, RandomNumberGenerator.GetBytes(8));
            using var withKey = signed.CopyWithPrivateKey(key);
            _certificate = new X509Certificate2(withKey.Export(X509ContentType.Pfx)); // Windows 的 TLS 不接受只在内存中的私钥

            _listener.Start();
            _ = AcceptAsync();
        }

        /// <summary>按默认规则校验证书，只是把测试用的根证书算作受信任。</summary>
        public SocketsHttpHandler Handler(bool trusted)
        {
            var policy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, TrustMode = X509ChainTrustMode.CustomRootTrust };
            if (trusted) policy.CustomTrustStore.Add(_root);
            return new SocketsHttpHandler
            {
                UseProxy = false,
                SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy },
                ConnectCallback = async (_, ct) =>
                {
                    var client = new TcpClient();
                    await client.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, ct);
                    return client.GetStream();
                }
            };
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
                _ = ServeAsync(client);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate });
                    if (await tls.ReadAsync(new byte[4096]) == 0) return;
                    Interlocked.Increment(ref _accepted);
                    await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                }
                catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { } // 客户端拒绝了证书
            }
        }

        public void Dispose() { _listener.Stop(); _certificate.Dispose(); _root.Dispose(); }
    }
}
