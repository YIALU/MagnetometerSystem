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
/// 也提供普通 HTTP 上的时间戳服务。
/// </summary>
internal sealed class TlsSites : IDisposable
{
    public sealed record Request(string Host, string Text);
    public sealed record TimeRequest(string Host, string Headers, byte[] Body);
    private sealed record TimeService(X509Certificate2 Certificate, Func<TestTimestamp, byte[]?> Answer, Task? After);
    private sealed record Site(X509Certificate2 Certificate, Func<string, string?> Respond);

    // 不能做成静态共用：Windows 上的 RSA 到第一次使用才生成密钥，而且不加锁。
    // 几个测试类同时第一次使用时会各生成一把，后一把替换并释放前一把，证书就与私钥对不上。
    private readonly RSA _rootKey = RSA.Create(2048), _siteKey = RSA.Create(2048);
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0), _http = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, TimeService> _timeServices = new();
    private readonly ConcurrentDictionary<string, Site> _sites = new();
    private readonly ConcurrentDictionary<bool, X509Certificate2> _roots = new();
    private readonly X509Certificate2Collection _trusted = [];

    /// <summary>每次连接要访问的域名，包括证书被拒绝的。</summary>
    public ConcurrentQueue<string> Connections { get; } = new();
    /// <summary>客户端接受证书之后发来的请求。</summary>
    public ConcurrentQueue<Request> Requests { get; } = new();
    /// <summary>发给时间戳服务的请求。</summary>
    public ConcurrentQueue<TimeRequest> TimeRequests { get; } = new();
    /// <summary>设为 true 时，连接经过一个 HTTP 代理；记录每次 CONNECT 的目标和转发的 HTTP 地址。</summary>
    public bool ViaProxy { get; init; }
    public ConcurrentQueue<string> Tunnels { get; } = new();

    public TlsSetup Setup { get; }

    public TlsSites()
    {
        Setup = new TlsSetup(follow =>
        {
            var handler = Handler();
            handler.AllowAutoRedirect = follow; handler.SslOptions.CertificateChainPolicy = Policy();
            return handler;
        }, Handler, Policy);
        _listener.Start(); _http.Start();
        _ = AcceptAsync(_listener, ServeAsync);
        _ = AcceptAsync(_http, async client => { using (client) await ServeTimeAsync(client.GetStream(), await ReadHeadersAsync(client.GetStream())); });
    }

    public int ConnectionsTo(string host) => Connections.Count(h => h == host);

    /// <param name="from">证书开始有效的时间，相对本机时间。</param>
    /// <param name="to">证书到期的时间，相对本机时间。</param>
    /// <param name="respond">参数是请求全文；返回 null 表示一直不响应。</param>
    public void Add(string host, TimeSpan from, TimeSpan to, Func<string, string?>? respond = null, string? name = null, bool trusted = true)
    {
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName(name ?? host);
        _sites[host] = new Site(Issue("CN=" + (name ?? host), "1.3.6.1.5.5.7.3.1", from, to, trusted, names.Build()), respond ?? (_ => Ok()));
    }

    /// <summary>添加四家时间戳服务中的一家。</summary>
    /// <param name="offset">真实时间与本机时间的差：8 小时表示本机慢了 8 小时。</param>
    /// <param name="answer">给出答复，返回 null 表示一直不响应；默认是正确的答复。</param>
    /// <param name="after">等它完成后才答复。</param>
    public void AddTimeService(string host, TimeSpan offset, Func<TestTimestamp, byte[]?>? answer = null, Task? after = null,
        string? signer = null, string purpose = "1.3.6.1.5.5.7.3.8", TimeSpan? validTo = null, bool trusted = true)
    {
        signer ??= TrustedTimeSource.Services.Single(s => new Uri(s.Address).Host == host).Signer;
        var certificate = Issue($"CN=Test TSA, O=\"{signer}\"", purpose, TimeSpan.FromDays(-30), validTo ?? TimeSpan.FromDays(30), trusted);
        _timeServices[host] = new TimeService(certificate, t => (answer ?? (x => x.Encode()))(t with { Time = DateTimeOffset.UtcNow + offset }), after);
    }

    public void AddTimeServices(TimeSpan offset)
    {
        foreach (var service in TrustedTimeSource.Services) AddTimeService(new Uri(service.Address).Host, offset);
    }

    public void RemoveTimeServices() => _timeServices.Clear();

    private X509Certificate2 Issue(string subject, string purpose, TimeSpan from, TimeSpan to, bool trusted, X509Extension? names = null)
    {
        var now = DateTimeOffset.UtcNow;
        var root = _roots.GetOrAdd(trusted, _ =>
        {
            var self = new CertificateRequest(trusted ? "CN=clock test root" : "CN=untrusted test root", _rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            self.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var created = self.CreateSelfSigned(now.AddYears(-1), now.AddYears(1));
            if (trusted) lock (_trusted) _trusted.Add(created);
            return created;
        });
        var request = new CertificateRequest(subject, _siteKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (names is not null) request.CertificateExtensions.Add(names);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(purpose)], critical: purpose != "1.3.6.1.5.5.7.3.1" || names is null));
        using var signed = request.Create(root, now + from, now + to, RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(_siteKey);
        return new X509Certificate2(withKey.Export(X509ContentType.Pfx)); // Windows 的 TLS 不接受只在内存中的私钥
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
                var plain = context.DnsEndPoint.Port == 80;
                if (!(plain ? _timeServices.ContainsKey(context.DnsEndPoint.Host) : _sites.ContainsKey(context.DnsEndPoint.Host))) throw new SocketException((int)SocketError.HostNotFound);
                var client = new TcpClient();
                await client.ConnectAsync((IPEndPoint)(plain ? _http : _listener).LocalEndpoint, ct);
                return client.GetStream();
            }
        };

    private static async Task AcceptAsync(TcpListener listener, Func<TcpClient, Task> serve)
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
            _ = serve(client);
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
                    var first = await ReadHeadersAsync(stream);
                    if (first.Length == 0) return;
                    Tunnels.Enqueue(first.Split(' ')[1]);
                    if (!first.StartsWith("CONNECT ", StringComparison.Ordinal)) { await ServeTimeAsync(stream, first); return; }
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
                text += Encoding.UTF8.GetString(await ReadBodyAsync(tls, text));
                Requests.Enqueue(new Request(host, text));
                if (site!.Respond(text) is { } response) await tls.WriteAsync(Encoding.UTF8.GetBytes(response));
                else await tls.ReadAsync(new byte[1]); // 等客户端放弃
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or KeyNotFoundException or ObjectDisposedException) { } // 客户端拒绝了证书或已断开
        }
    }

    private async Task ServeTimeAsync(Stream stream, string headers)
    {
        try
        {
            if (headers.Length == 0) return;
            var host = headers.Split("\r\n").Single(l => l.StartsWith("Host: ", StringComparison.Ordinal))[6..];
            var body = await ReadBodyAsync(stream, headers);
            TimeRequests.Enqueue(new TimeRequest(host, headers, body));
            var service = _timeServices[host];
            if (service.After is not null) await service.After;
            if (service.Answer(new TestTimestamp(body, service.Certificate, default)) is not { } answer) { await stream.ReadAsync(new byte[1]); return; }
            // 不是时间戳而是整个 HTTP 响应时，原样发出。
            if (!answer.AsSpan().StartsWith("HTTP/"u8))
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/timestamp-reply\r\nContent-Length: {answer.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(answer);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // 客户端已断开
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

    private static async Task<byte[]> ReadBodyAsync(Stream stream, string headers)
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
        return body.ToArray();
    }

    public void Dispose()
    {
        _listener.Stop(); _http.Stop();
        foreach (var site in _sites.Values) site.Certificate.Dispose();
        foreach (var service in _timeServices.Values) service.Certificate.Dispose();
        foreach (var root in _roots.Values) root.Dispose();
        _rootKey.Dispose(); _siteKey.Dispose();
    }
}
