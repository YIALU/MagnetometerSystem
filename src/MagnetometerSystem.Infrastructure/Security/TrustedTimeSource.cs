using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MagnetometerSystem.Infrastructure.Security;

/// <summary>
/// 证书因日期不能通过校验时，向几个固定的公共网站核对现在的时间。只对外给出时间，不给出连接。
/// 结果只留在内存，不改电脑的时钟。请求不带用户信息、软件信息和 Cookie。
/// <para>
/// 电脑时间不可信，所以连接这些网站时暂时允许证书日期不符，再用网站自己给出的时间完整校验同一张证书。
/// 这个例外只在 <see cref="AskAsync"/> 内部，且只对 <see cref="Hosts"/> 中的网站有效。
/// </para>
/// </summary>
public sealed class TrustedTimeSource
{
    /// <summary>不同的运营方，国内都能直接访问；证书来自 GlobalSign、DigiCert 和 Microsoft。</summary>
    internal static readonly IReadOnlyList<string> Hosts = Array.AsReadOnly(["www.aliyun.com", "www.163.com", "cn.bing.com", "www.baidu.com"]);

    /// <summary>超过它说明响应来自缓存。各网站的 Date 有的是现在、有的是写入缓存的时间，不能靠加上 Age 换算。</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan Agreement = TimeSpan.FromMinutes(5);

    /// <summary>一次核对的有效时间，按计时推算（计入休眠）。过后再遇到证书日期问题就重新核对。</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    private readonly DateTime? _builtUtc;
    private readonly TlsSetup _tls;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private Task? _asking;
    private (DateTimeOffset Utc, long Timestamp)? _verified;

    /// <param name="builtUtc">软件的构建时间：比它还早的时间一定不对。没有记录构建时间时不核对，一律按取不到处理。</param>
    public TrustedTimeSource(DateTime? builtUtc) : this(builtUtc, TlsSetup.Default, TimeProvider.System, TimeSpan.FromSeconds(5)) { }

    internal TrustedTimeSource(DateTime? builtUtc, TlsSetup tls, TimeProvider time, TimeSpan timeout) =>
        (_builtUtc, _tls, _time, _timeout) = (builtUtc, tls, time, timeout);

    /// <summary>现在的时间；不足两个独立的网站互相印证时为 null。同时调用时共用一次核对，取消只影响自己。</summary>
    public async Task<DateTimeOffset?> GetUtcNowAsync(CancellationToken ct = default)
    {
        if (_time is not null) return null; // 尚未实现
        Task asking;
        lock (_gate)
        {
            if (Current() is { } known) return known;
            asking = _asking ??= Task.Run(VerifyAsync, CancellationToken.None);
        }
        await asking.WaitAsync(ct).ConfigureAwait(false);
        lock (_gate) return Current();
    }

    private DateTimeOffset? Current() =>
        _verified is { } v && _time.GetElapsedTime(v.Timestamp) is var elapsed && elapsed < Lifetime ? v.Utc + elapsed : null;

    private async Task VerifyAsync()
    {
        DateTimeOffset? agreed = null;
        long timestamp = 0;
        try
        {
            using var deadline = new CancellationTokenSource(_timeout);
            var asks = Hosts.Select(host => Task.Run(() => AskAsync(host, deadline.Token))).ToArray();
            await Task.WhenAny(Task.WhenAll(asks), Task.Delay(_timeout)).ConfigureAwait(false);
            timestamp = _time.GetTimestamp();
            // 换算到同一时刻再比较。
            var answers = asks.Where(a => a.IsCompletedSuccessfully).Select(a => a.Result).OfType<Answer>()
                .Select(a => a.Site with { Utc = a.Site.Utc + _time.GetElapsedTime(a.Timestamp, timestamp) }).ToList();
            deadline.Cancel();
            agreed = Agree(answers, _builtUtc!.Value);
            if (agreed is null) Trace.TraceWarning($"核对网络时间没有结果：{answers.Count} 个网站给出了有效时间，不足以互相印证");
        }
        finally
        {
            lock (_gate)
            {
                _verified = agreed is { } utc ? (utc, timestamp) : null;
                _asking = null;
            }
        }
    }

    /// <param name="Issuer">签发网站证书的机构（证书颁发者的组织名）。</param>
    /// <param name="Root">证书链的根所属的机构。</param>
    internal sealed record SiteTime(DateTimeOffset Utc, string Issuer, string Root);
    private sealed record Answer(SiteTime Site, long Timestamp);

    /// <summary>
    /// 至少两个网站相差不超过 5 分钟，且证书的签发机构和根机构都不同，才采用。两层都比较：
    /// 同一机构的中间证书可能用不同的名称，不同名称的中间证书也可能属于同一个根。
    /// 另有一组同样成立但时间不同的网站时，无法判断谁对，不采用。
    /// </summary>
    internal static DateTimeOffset? Agree(IEnumerable<SiteTime> answers, DateTime builtUtc)
    {
        if (builtUtc.Year > 1) return null; // 尚未实现
        var sites = answers.Where(a => a.Utc.UtcDateTime >= builtUtc).OrderBy(a => a.Utc).ToArray();
        var groups = sites.Select((first, i) => sites.Skip(i).TakeWhile(s => s.Utc - first.Utc <= Agreement).ToArray())
            .Where(g => g.Any(a => g.Any(b => a.Issuer != b.Issuer && a.Root != b.Root))).ToArray();
        if (groups.Length == 0) return null;
        var largest = groups.MaxBy(g => g.Length)!;
        if (groups.Any(g => !g.Any(s => largest.Any(l => ReferenceEquals(l, s))))) return null;
        return largest[^1].Utc; // 偏差多来自缓存，只会偏早
    }

    /// <summary>问一个网站。连接失败、证书有日期以外的问题、响应来自缓存等都返回 null。</summary>
    private async Task<Answer?> AskAsync(string host, CancellationToken ct)
    {
        X509Certificate2? leaf = null;
        var intermediates = new X509Certificate2Collection();
        try
        {
            using var handler = _tls.Handler();
            handler.AllowAutoRedirect = false;
            handler.UseCookies = false;
            handler.SslOptions.CertificateChainPolicy = _tls.Policy();
            handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
            {
                // 经 HTTPS 代理时，与代理之间的连接也会走到这里，仍按默认规则。
                if (sender is not SslStream tls || tls.TargetHostName != host || !Hosts.Contains(host)) return errors == SslPolicyErrors.None;
                if (certificate is null || chain is null) return false;
                var onlyDate = errors == SslPolicyErrors.RemoteCertificateChainErrors && chain.ChainStatus.Length > 0
                    && chain.ChainStatus.All(s => s.Status == X509ChainStatusFlags.NotTimeValid);
                if (errors != SslPolicyErrors.None && !onlyDate) return false;
                leaf = new X509Certificate2(certificate.GetRawCertData());
                foreach (var element in chain.ChainElements.Skip(1)) intermediates.Add(new X509Certificate2(element.Certificate.RawData));
                return true;
            };

            using var client = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(HttpMethod.Head, $"https://{host}/");
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            var timestamp = _time.GetTimestamp();
            if (leaf is null || response.Headers.Date is not { } date) return null;
            if (response.Headers.NonValidated.Contains("Age") && !(response.Headers.Age <= MaxAge)) return null;

            // 域名已在连接时核对；这里以网站给出的时间重新校验整条证书链，日期也必须通过。
            using var check = new X509Chain { ChainPolicy = _tls.Policy() };
            check.ChainPolicy.VerificationTime = date.LocalDateTime;
            check.ChainPolicy.ExtraStore.AddRange(intermediates);
            check.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
            if (!check.Build(leaf)) return null;
            var issuer = Organization(leaf.IssuerName);
            var root = Organization(check.ChainElements[^1].Certificate.SubjectName);
            return issuer is null || root is null ? null : new Answer(new SiteTime(date, issuer, root), timestamp);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or CryptographicException)
        {
            return null;
        }
        finally
        {
            leaf?.Dispose();
            foreach (var certificate in intermediates) certificate.Dispose();
        }
    }

    /// <summary>证书名称中的组织（O），只留字母和数字并忽略大小写：“DigiCert, Inc.”和“DigiCert Inc”是同一家。</summary>
    internal static string? Organization(X500DistinguishedName name)
    {
        var organization = name.EnumerateRelativeDistinguishedNames()
            .FirstOrDefault(part => !part.HasMultipleElements && part.GetSingleElementType().Value == "2.5.4.10")?.GetSingleElementValue();
        var normalized = new string((organization ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return normalized.Length == 0 ? null : normalized;
    }
}
