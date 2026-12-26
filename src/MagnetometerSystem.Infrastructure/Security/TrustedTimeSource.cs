using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace MagnetometerSystem.Infrastructure.Security;

/// <summary>
/// 证书因日期不能通过校验时，向几家公共时间戳服务（RFC 3161）核对现在的时间。结果只留在内存，不改电脑的时钟。
/// <para>
/// 每次发出一个新的随机数，对方把它和当前时间一起签名，所以重放旧答复无效。可信与否只看签名，不依赖连接本身，
/// 因此走普通 HTTP。请求里只有随机数，不含用户、软件和设备信息。
/// </para>
/// </summary>
public sealed class TrustedTimeSource
{
    /// <param name="Signer">签名证书主题中应有的组织名，不同的不算。相同只说明匹配预期的名称；两家答复匹配两个名称，不等于证明两个机构互相独立。</param>
    internal sealed record Service(string Address, string Signer);

    internal static readonly IReadOnlyList<Service> Services = Array.AsReadOnly(new Service[]
    {
        new("http://timestamp.digicert.com/", "DigiCert, Inc."),
        new("http://timestamp.globalsign.com/tsa/r6advanced1", "GlobalSign nv-sa"),
        new("http://timestamp.sectigo.com/", "Sectigo Limited"),
        new("http://time.certum.pl/", "Asseco Data Systems S.A.")
    });

    internal static readonly TimeSpan Agreement = TimeSpan.FromMinutes(1);

    /// <summary>一次核对的有效时间，按计时推算（计入休眠）。过后再遇到证书日期问题就重新核对。</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>没有核对出结果后，这段时间内不再联网核对。</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>实际答复约 6–8 KB。普通 HTTP 上谁都可以塞内容，超过就放弃。</summary>
    internal const int MaxAnswerBytes = 64 * 1024;

    /// <summary>时间戳常常只精确到秒，小数部分被舍去。补上一秒，估计的时间才不会偏早。</summary>
    private static readonly TimeSpan Precision = TimeSpan.FromSeconds(1);

    private const string TimeStamping = "1.3.6.1.5.5.7.3.8";

    private readonly DateTime? _builtUtc;
    private readonly TlsSetup _tls;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly object _gate = new();
    private Task? _asking;
    /// <summary>上一次核对的结果；<c>Utc</c> 为 null 表示没有核对出来。</summary>
    private (DateTimeOffset? Utc, long Timestamp)? _last;

    /// <param name="builtUtc">软件的构建时间：比它还早的时间一定不对。没有记录构建时间时不核对，一律按取不到处理。</param>
    public TrustedTimeSource(DateTime? builtUtc) : this(builtUtc, TlsSetup.Default, TimeProvider.System, TimeSpan.FromSeconds(7)) { }

    /// <param name="timeout">整个核对的时限，也是单次往返的上限。更新的请求总共只有 15 秒，还要留给首次连接和重试。</param>
    internal TrustedTimeSource(DateTime? builtUtc, TlsSetup tls, TimeProvider time, TimeSpan timeout) =>
        (_builtUtc, _tls, _time, _timeout) = (builtUtc, tls, time, timeout);

    /// <summary>现在的时间；没有两家互相印证时为 null。同时调用时共用一次核对，取消只影响自己。</summary>
    public async Task<DateTimeOffset?> GetUtcNowAsync(CancellationToken ct = default)
    {
        if (_builtUtc is null) return null;
        Task asking;
        lock (_gate)
        {
            if (Known(out var known)) return known;
            asking = _asking ??= Task.Run(VerifyAsync, CancellationToken.None);
        }
        await asking.WaitAsync(ct).ConfigureAwait(false);
        lock (_gate) return Known(out var now) ? now : null;
    }

    /// <summary>上一次核对是否仍然有效；有效的结果也可能是“没有核对出来”。</summary>
    private bool Known(out DateTimeOffset? now)
    {
        now = null;
        if (_last is not { } last) return false;
        var elapsed = _time.GetElapsedTime(last.Timestamp);
        now = last.Utc + elapsed;
        if (elapsed < (last.Utc is null ? RetryDelay : Lifetime)) return true;
        now = null;
        return false;
    }

    private async Task VerifyAsync()
    {
        DateTimeOffset? agreed = null;
        var timestamp = _time.GetTimestamp();
        try
        {
            using var deadline = new CancellationTokenSource(_timeout);
            var limit = Task.Delay(_timeout);
            var token = deadline.Token; // 排队的任务可能在 deadline 释放之后才开始，不能到那时再取
            var pending = Services.Select(service => Task.Run(() => AskAsync(service, token))).ToList();
            var answers = new List<Answer>();
            var decided = false;
            while (!decided && pending.Count > 0 && await Task.WhenAny(pending.Append<Task>(limit)).ConfigureAwait(false) != limit)
            {
                foreach (var done in pending.Where(p => p.IsCompleted).ToArray())
                {
                    pending.Remove(done);
                    answers.Add(await done.ConfigureAwait(false));
                }
                // 换算到同一时刻再比较。
                timestamp = _time.GetTimestamp();
                decided = Agree(answers.Where(a => a.Utc is not null)
                    .Select(a => a.Utc!.Value + _time.GetElapsedTime(a.Sent, timestamp)).ToArray(), out agreed);
            }
            deadline.Cancel();
            if (agreed is null)
                Trace.TraceWarning($"没有核对出网络时间，{RetryDelay.TotalMinutes:0} 分钟内不再重试："
                    + (decided ? "各家的时间互相矛盾" : string.Join("；", answers.Where(a => a.Problem is not null).Select(a => $"{a.Service.Address} {a.Problem}").Append($"{pending.Count} 家没有及时答复"))));
        }
        finally
        {
            lock (_gate)
            {
                _last = (agreed, agreed is null ? _time.GetTimestamp() : timestamp);
                _asking = null;
            }
        }
    }

    /// <summary>
    /// 已收到的时间能否得出结论：有两家相差不超过一分钟就采用，不等其余的；只要有矛盾就不采用。
    /// 每个时间都从发出请求前推算，只会偏晚；取最晚的，尽量不让刚过期的证书通过。
    /// 重试用的是连接前取的一次快照，在那之后才过期的证书仍可能通过。
    /// </summary>
    internal static bool Agree(IReadOnlyCollection<DateTimeOffset> times, out DateTimeOffset? agreed)
    {
        agreed = null;
        if (times.Count < 2) return false;
        if (times.Max() - times.Min() <= Agreement) agreed = times.Max();
        return true;
    }

    /// <param name="Utc">对方签名的时间；没有可用的答复时为 null，原因见 <paramref name="Problem"/>。</param>
    /// <param name="Sent">发出请求前的计时。从这时起算，误差最多是一次往返，而且只会偏晚。</param>
    internal sealed record Answer(Service Service, DateTimeOffset? Utc, long Sent, string? Problem);

    internal async Task<Answer> AskAsync(Service service, CancellationToken ct)
    {
        long sent = 0;
        try
        {
            using var handler = _tls.Handler();
            handler.AllowAutoRedirect = false;
            handler.UseCookies = false;
            handler.ActivityHeadersPropagator = null;
            using var http = new HttpClient(handler, disposeHandler: false)
            { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxAnswerBytes };

            var request = Rfc3161TimestampRequest.CreateFromHash(SHA256.HashData(RandomNumberGenerator.GetBytes(32)), HashAlgorithmName.SHA256,
                nonce: RandomNumberGenerator.GetBytes(8), requestSignerCertificates: true);
            using var content = new ByteArrayContent(request.Encode());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");
            sent = _time.GetTimestamp();
            using var response = await http.PostAsync(service.Address, content, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return Failed($"返回 {(int)response.StatusCode}");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            // 时限的计时器不计入休眠，这里的计时计入。
            if (_time.GetElapsedTime(sent) > _timeout) return Failed("往返过久");

            var utc = Verify(request, bytes, service.Signer, _tls.Policy()) + Precision;
            return utc.UtcDateTime < _builtUtc ? Failed("时间早于软件的构建时间") : new Answer(service, utc, sent, null);
        }
        // 答复来自普通 HTTP，内容可以是任何东西：无论怎样失败，都当作没有答复。
        // 原因会写进日志，日志可能随反馈提交：只写固定的文字，不写异常消息，其中可能有对方给出的内容。
        catch (Exception ex)
        {
            return Failed(ex switch
            {
                RejectedAnswerException => ex.Message,
                OperationCanceledException => "没有及时答复",
                HttpRequestException http => $"连接失败（{http.HttpRequestError}）",
                _ => $"答复无法识别（{ex.GetType().Name}）"
            });
        }

        Answer Failed(string problem) => new(service, null, sent, problem);
    }

    /// <summary>答复没有通过核对。消息是固定的文字，不含答复里的内容。</summary>
    private sealed class RejectedAnswerException(string reason) : CryptographicException(reason);

    /// <summary>核对答复与请求对应、签名有效，且签名证书由系统信任、用途是时间戳、属于预期的机构；否则抛出异常。</summary>
    /// <param name="policy">完整校验的规则；这里只补上时间、用途和答复里带的中间证书。</param>
    internal static DateTimeOffset Verify(Rfc3161TimestampRequest request, byte[] answer, string signer, X509ChainPolicy policy)
    {
        var token = request.ProcessResponse(answer, out var read); // 核对随机数和摘要
        if (read != answer.Length) throw new RejectedAnswerException("答复尾部有多余内容");
        if (!token.VerifySignatureForHash(request.GetMessageHash().Span, HashAlgorithmName.SHA256, out var certificate))
            throw new RejectedAnswerException("签名无效");
        if (Organization(certificate.SubjectName) is not { } organization || organization != Normalize(signer))
            throw new RejectedAnswerException("签名机构与预期不符");

        var time = token.TokenInfo.Timestamp;
        using var chain = new X509Chain { ChainPolicy = policy };
        policy.VerificationTime = time.UtcDateTime;
        policy.ApplicationPolicy.Add(new Oid(TimeStamping));
        policy.ExtraStore.AddRange(token.AsSignedCms().Certificates);
        if (!chain.Build(certificate))
            throw new RejectedAnswerException("签名证书没有通过校验：" + string.Join("、", chain.ChainStatus.Select(s => s.Status)));
        return time;
    }

    private static string? Organization(X500DistinguishedName name) =>
        name.EnumerateRelativeDistinguishedNames()
            .FirstOrDefault(part => !part.HasMultipleElements && part.GetSingleElementType().Value == "2.5.4.10")?.GetSingleElementValue() is { } value
            ? Normalize(value) : null;

    /// <summary>只留字母和数字并忽略大小写：“DigiCert, Inc.”和“DigiCert Inc”是同一家。</summary>
    private static string Normalize(string organization) =>
        new(organization.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}
