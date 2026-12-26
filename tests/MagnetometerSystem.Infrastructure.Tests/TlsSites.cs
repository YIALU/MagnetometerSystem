using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MagnetometerSystem.Infrastructure.Security;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// 本机上的一组真实 TLS 网站，按域名给出各自的证书和响应。<see cref="Setup"/> 把所有连接转到这里，
/// 只信任这里的根证书，其余按默认规则校验；没有添加的域名连不上。不访问真实网站。
/// </summary>
internal sealed class TlsSites : IDisposable
{
    public sealed record Request(string Host, string Text);
    private sealed record Site(X509Certificate2 Certificate, Func<string, string?> Respond);

    private static readonly RSA RootKey = RSA.Create(2048), SiteKey = RSA.Create(2048);
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, Site> _sites = new();
    private readonly ConcurrentDictionary<string, X509Certificate2> _roots = new();
    private readonly X509Certificate2Collection _trusted = [];

    /// <summary>每次连接要访问的域名，包括证书被拒绝的。</summary>
    public ConcurrentQueue<string> Connections { get; } = new();
    /// <summary>客户端接受证书之后发来的请求。</summary>
    public ConcurrentQueue<Request> Requests { get; } = new();
    /// <summary>设为 true 时，连接经过一个 HTTP 代理；记录每次 CONNECT 的目标。</summary>
    public bool ViaProxy { get; init; }
    public ConcurrentQueue<string> Tunnels { get; } = new();

    public TlsSetup Setup { get; }

    public TlsSites()
    {
        Setup = new TlsSetup(() => { var h = Handler(); h.SslOptions.CertificateChainPolicy = Policy(); return h; }, Handler, Policy);
        _listener.Start();
        _ = AcceptAsync();
    }

    public int ConnectionsTo(string host) => Connections.Count(h => h == host);
    public int TimeConnections => Connections.Count(TrustedTimeSource.Hosts.Contains);

    /// <param name="from">证书开始有效的时间，相对本机时间。</param>
    /// <param name="to">证书到期的时间，相对本机时间。</param>
    /// <param name="respond">参数是请求全文；返回 null 表示一直不响应。</param>
    public void Add(string host, TimeSpan from, TimeSpan to, Func<string, string?>? respond = null,
        string organization = "Test CA", string? name = null, bool trusted = true)
    {
        var now = DateTimeOffset.UtcNow;
        var root = _roots.GetOrAdd(organization + (trusted ? "" : " (untrusted)"), title =>
        {
            var self = new CertificateRequest($"CN={title} Root, O={organization}", RootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            self.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var created = self.CreateSelfSigned(now.AddYears(-1), now.AddYears(1));
            if (trusted) lock (_trusted) _trusted.Add(created);
            return created;
        });

        var request = new CertificateRequest("CN=" + (name ?? host), SiteKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(name ?? host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var signed = request.Create(root, now + from, now + to, RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(SiteKey);
        var certificate = new X509Certificate2(withKey.Export(X509ContentType.Pfx)); // Windows 的 TLS 不接受只在内存中的私钥
        _sites[host] = new Site(certificate, respond ?? (_ => Ok()));
    }

    /// <summary>
    /// 添加四个时间网站中的一个。<paramref name="offset"/> 是真实时间与本机时间的差：8 小时表示本机慢了 8 小时。
    /// </summary>
    public void AddTimeSite(string host, string organization, TimeSpan offset, string headers = "", TimeSpan? validFrom = null, TimeSpan? validTo = null,
        string? name = null, bool trusted = true) =>
        Add(host, validFrom ?? TimeSpan.FromDays(-30), validTo ?? TimeSpan.FromDays(30),
            _ => $"HTTP/1.1 403 Forbidden\r\nDate: {DateTimeOffset.UtcNow + offset:R}\r\n{headers}Content-Length: 0\r\nConnection: close\r\n\r\n",
            organization, name, trusted);

    /// <summary>四个时间网站，证书颁发机构与实际的相同；其中一个刚换过证书，本机慢了时它也还没有生效。</summary>
    public void AddTimeSites(TimeSpan offset)
    {
        AddTimeSite("www.aliyun.com", "GlobalSign", offset);
        AddTimeSite("www.163.com", "DigiCert Inc", offset, validFrom: offset - TimeSpan.FromHours(1));
        AddTimeSite("cn.bing.com", "Microsoft Corporation", offset);
        AddTimeSite("www.baidu.com", "GlobalSign", offset);
    }

    public static string Ok(string body = "") =>
        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
    public static string Redirect(string url, int status = 302) =>
        $"HTTP/1.1 {status} Redirect\r\nLocation: {url}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

    private X509ChainPolicy Policy()
    {
        var policy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, TrustMode = X509ChainTrustMode.CustomRootTrust };
        lock (_trusted) policy.CustomTrustStore.AddRange(_trusted);
        return policy;
    }

    private SocketsHttpHandler Handler() => ViaProxy
        ? new SocketsHttpHandler { Proxy = new WebProxy($"http://{_listener.LocalEndpoint}") }
        : new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, ct) =>
            {
                if (!_sites.ContainsKey(context.DnsEndPoint.Host)) throw new SocketException((int)SocketError.HostNotFound);
                var client = new TcpClient();
                await client.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, ct);
                return client.GetStream();
            }
        };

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
                var stream = client.GetStream();
                if (ViaProxy)
                {
                    Tunnels.Enqueue((await ReadHeadersAsync(stream)).Split(' ')[1]);
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
                }
                Site? site = null; var host = "";
                await using var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateSelectionCallback = (_, name) =>
                    {
                        host = name ?? ""; Connections.Enqueue(host);
                        return (site = _sites[host]).Certificate;
                    }
                });
                var text = await ReadHeadersAsync(tls);
                if (text.Length == 0) return; // 客户端拒绝了证书
                text += await ReadBodyAsync(tls, text);
                Requests.Enqueue(new Request(host, text));
                if (site!.Respond(text) is { } response) await tls.WriteAsync(Encoding.UTF8.GetBytes(response));
                else await tls.ReadAsync(new byte[1]); // 等客户端放弃
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or KeyNotFoundException or ObjectDisposedException) { } // 客户端拒绝了证书或已断开
        }
    }

    private static async Task<string> ReadHeadersAsync(Stream stream)
    {
        var text = new StringBuilder(); var one = new byte[1];
        while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one) == 0) return "";
            text.Append((char)one[0]);
        }
        return text.ToString();
    }

    private static async Task<string> ReadBodyAsync(Stream stream, string headers)
    {
        var chunked = headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase);
        var length = headers.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } line
            ? int.Parse(line.Split(':')[1]) : 0;
        var body = new MemoryStream(); var buffer = new byte[4096];
        while (chunked ? !Encoding.UTF8.GetString(body.ToArray()).EndsWith("0\r\n\r\n", StringComparison.Ordinal) : body.Length < length)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            body.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(body.ToArray());
    }

    public void Dispose()
    {
        _listener.Stop();
        foreach (var site in _sites.Values) site.Certificate.Dispose();
        foreach (var root in _roots.Values) root.Dispose();
    }
}
