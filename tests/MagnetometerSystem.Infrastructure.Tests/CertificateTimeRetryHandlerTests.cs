using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MagnetometerSystem.Core.Feedback;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Diagnostics;
using MagnetometerSystem.Infrastructure.Feedback;
using MagnetometerSystem.Infrastructure.Security;
using MagnetometerSystem.Infrastructure.Update;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>更新和反馈的连接：什么时候核对时间、什么时候仍然拒绝。都是本机的真实 TLS 连接。</summary>
public sealed class CertificateTimeRetryHandlerTests
{
    private const string Host = "gitee.com", Other = "other.example";
    private static readonly TimeSpan Slow8Hours = TimeSpan.FromHours(8), Day = TimeSpan.FromDays(1);
    /// <summary>刚换的证书：真实时间一小时前生效，本机慢 8 小时，所以看来还没有生效。</summary>
    private static readonly TimeSpan JustIssued = Slow8Hours - TimeSpan.FromHours(1);

    private static HttpMessageHandler Handler(TlsSites sites, bool followRedirects = true) =>
        new CertificateTimeRetryHandler(new TrustedTimeSource(DateTime.UtcNow.AddDays(-1), sites.Setup, TimeProvider.System, TimeSpan.FromSeconds(10)), followRedirects, sites.Setup);

    /// <summary>与产品中的反馈连接相同：不跟随跳转。</summary>
    private static FeedbackClient Client(TlsSites sites) =>
        new(new HttpClient(Handler(sites, followRedirects: false)), new Uri($"https://{Host}/feedback"));

    private static async Task<HttpRequestException> FailsAsync(TlsSites sites, string url = $"https://{Host}/")
    {
        using var http = new HttpClient(Handler(sites));
        return await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync(url));
    }

    [Fact]
    public async Task ValidCertificate_NoTimeServiceIsAsked()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.Zero); sites.Add(Host, -Day, Day);
        using var http = new HttpClient(Handler(sites));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{Host}/")).StatusCode);
        Assert.Equal([Host], sites.Connections.AsEnumerable());
        Assert.Empty(sites.TimeRequests);
    }

    [Fact]
    public async Task SlowClock_ConnectsAfterCheckingTheTime_AndLogsOneLine()
    {
        const string host = "log-line.example";
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours); sites.Add(host, JustIssued, 7 * Day);
        using var log = new TraceLines(); Trace.Listeners.Add(log);
        try
        {
            using var http = new HttpClient(Handler(sites));
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{host}/")).StatusCode);
            Assert.Equal(2, sites.ConnectionsTo(host));
            Assert.DoesNotContain("时间不准", Assert.Single(log.Lines, l => l.Contains(host))); // 只写观察到的事，不下结论

            // 不久后的请求不重新核对时间（时间戳服务已经连不上），但仍先按默认规则校验。
            sites.RemoveTimeServices();
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{host}/")).StatusCode);
            Assert.Equal(4, sites.ConnectionsTo(host));
        }
        finally { Trace.Listeners.Remove(log); }
    }

    [Theory]
    [InlineData(0, -30, -1)]  // 本机时间正确，证书昨天过期
    [InlineData(0, 1, 30)]    // 本机时间正确，证书明天才生效
    [InlineData(-8, -30, -1)] // 本机快 8 小时，证书也确实过期
    public async Task CertificateReallyOutOfDate_IsStillRejectedAfterOneRetry(int offsetHours, int fromDays, int toDays)
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.FromHours(offsetHours));
        sites.Add(Host, fromDays * Day, toDays * Day);
        var error = await FailsAsync(sites);
        Assert.IsType<ConfirmedCertificateDateException>(error);
        Assert.Equal(CertificateDateProblem.Confirmed, CertificateDateError.Classify(error));
        Assert.Equal(2, sites.ConnectionsTo(Host));
        Assert.DoesNotContain(sites.Requests, r => r.Host == Host);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AnyOtherCertificateProblem_NoTimeServiceIsAsked_AndNoRetry(bool wrongName, bool dateToo)
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.Zero);
        sites.Add(Host, -30 * Day, dateToo ? -Day : Day, name: wrongName ? Other : null, trusted: wrongName); // 不受信任的根等同于自签名
        var error = await FailsAsync(sites);
        Assert.Equal(CertificateDateProblem.None, CertificateDateError.Classify(error));
        Assert.Equal([Host], sites.Connections.AsEnumerable());
        Assert.Empty(sites.Requests); Assert.Empty(sites.TimeRequests);
    }

    [Fact]
    public async Task NoTrustedTime_KeepsTheOriginalFailure()
    {
        using var sites = new TlsSites(); sites.AddTimeService("time.certum.pl", Slow8Hours);
        sites.Add(Host, JustIssued, 7 * Day);
        var error = await FailsAsync(sites);
        Assert.Equal(CertificateDateProblem.Unconfirmed, CertificateDateError.Classify(error));
        Assert.Equal(1, sites.ConnectionsTo(Host));
        Assert.DoesNotContain(sites.Requests, r => r.Host == Host);
    }

    [Fact]
    public async Task RedirectTarget_IsCheckedByTheSameRules()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours);
        sites.Add(Host, JustIssued, 7 * Day, _ => TlsSites.Redirect($"https://{Other}/file"));

        sites.Add(Other, JustIssued, 7 * Day);
        using (var http = new HttpClient(Handler(sites)))
        {
            using var response = await http.GetAsync($"https://{Host}/");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal($"https://{Other}/file", response.RequestMessage!.RequestUri!.ToString());
        }
        var served = sites.Requests.Count(r => r.Host == Other);

        sites.Add(Other, -30 * Day, -Day); // 确实过期
        Assert.Equal(CertificateDateProblem.Confirmed, CertificateDateError.Classify(await FailsAsync(sites)));
        sites.Add(Other, JustIssued, 7 * Day, name: "wrong.example");
        Assert.Equal(CertificateDateProblem.None, CertificateDateError.Classify(await FailsAsync(sites)));
        sites.Add(Other, JustIssued, 7 * Day, trusted: false);
        Assert.Equal(CertificateDateProblem.None, CertificateDateError.Classify(await FailsAsync(sites)));
        Assert.Equal(served, sites.Requests.Count(r => r.Host == Other));
    }

    [Fact]
    public async Task OnlyTheRedirectTargetFails_StartsAgainFromTheOriginalAddress()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours);
        sites.Add(Host, -Day, Day, _ => TlsSites.Redirect($"https://{Other}/file"));
        sites.Add(Other, JustIssued, 7 * Day);
        using var http = new HttpClient(Handler(sites));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{Host}/start")).StatusCode);
        Assert.Equal([Host, Host, Other], sites.Requests.Select(r => r.Host));
    }

    [Fact]
    public async Task ConnectionsGoThroughTheProxy()
    {
        using var sites = new TlsSites { ViaProxy = true }; sites.AddTimeServices(Slow8Hours); sites.Add(Host, JustIssued, 7 * Day);
        using var http = new HttpClient(Handler(sites));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{Host}/")).StatusCode);
        Assert.Equal(2, sites.Tunnels.Count(t => t == Host + ":443"));
        Assert.Contains(sites.Tunnels, t => t.StartsWith("http://"));
    }

    [Fact]
    public async Task Offline_FailsAtOnceWithoutAskingTheTime()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.Zero);
        var clock = Stopwatch.StartNew();
        Assert.Equal(CertificateDateProblem.None, CertificateDateError.Classify(await FailsAsync(sites)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
        Assert.Empty(sites.Connections); Assert.Empty(sites.TimeRequests);
    }

    [Fact]
    public async Task CancellingWhileCheckingTheTime_ReturnsAtOnce()
    {
        using var sites = new TlsSites(); sites.Add(Host, JustIssued, 7 * Day);
        using var cancel = new CancellationTokenSource();
        sites.AddTimeService("time.certum.pl", Slow8Hours, _ => { cancel.CancelAfter(100); return null; });
        using var http = new HttpClient(Handler(sites));
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => http.GetAsync($"https://{Host}/", cancel.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), clock.Elapsed.ToString()); // 核对本身的时限是 10 秒
        Assert.Equal(1, sites.ConnectionsTo(Host));
    }

    private static FeedbackSubmission Feedback() => new(Guid.NewGuid(), "scenario", "description");
    private static string Receipt(FeedbackSubmission feedback) => TlsSites.Ok($$"""{"feedbackId":"{{feedback.FeedbackId}}","state":"pending"}""");

    [Fact]
    public async Task Feedback_IsSentOnceWithTheSameNumber_AfterTheCertificatePasses()
    {
        var feedback = Feedback();
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours); sites.Add(Host, JustIssued, 7 * Day, _ => Receipt(feedback));
        using var client = Client(sites);
        Assert.Equal(feedback.FeedbackId, (await client.SubmitAsync(feedback)).FeedbackId);
        Assert.Equal(2, sites.ConnectionsTo(Host)); // 第一次证书没有通过，没有发出请求
        var sent = Assert.Single(sites.Requests, r => r.Host == Host);
        Assert.Contains(feedback.FeedbackId.ToString(), sent.Text);
        Assert.All(sites.TimeRequests, r => Assert.InRange(r.Body.Length, 1, 100)); // 时间戳服务看不到反馈，请求里只有随机数
    }

    [Fact]
    public async Task Feedback_IsNeverSentToAnExpiredSite()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.Zero); sites.Add(Host, -30 * Day, -Day);
        using var client = Client(sites);
        await Assert.ThrowsAsync<ConfirmedCertificateDateException>(() => client.SubmitAsync(Feedback()));
        Assert.DoesNotContain(sites.Requests, r => r.Host == Host);
    }

    [Theory]
    [InlineData(302, false)]
    [InlineData(307, false)]
    [InlineData(308, false)]
    [InlineData(302, true)]
    [InlineData(307, true)]
    [InlineData(308, true)]
    public async Task Feedback_NeverFollowsARedirect(int status, bool afterRetry)
    {
        var feedback = Feedback();
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours);
        sites.Add(Host, afterRetry ? JustIssued : -Day, 7 * Day, _ => TlsSites.Redirect($"https://{Other}/feedback", status));
        sites.Add(Other, -Day, 7 * Day, _ => Receipt(feedback));
        using var client = Client(sites);
        for (var attempt = 1; attempt <= 2; attempt++) // 用户重试时编号不变
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SubmitAsync(feedback));
            Assert.Contains("暂时无法接收", error.Message);
            Assert.Equal(CertificateDateProblem.None, CertificateDateError.Classify(error)); // 不会说成“本次没有提交”
            Assert.Equal(attempt, sites.Requests.Count);
        }
        Assert.All(sites.Requests, r => { Assert.Equal(Host, r.Host); Assert.Contains(feedback.FeedbackId.ToString(), r.Text); });
        Assert.Equal(0, sites.ConnectionsTo(Other));
    }

    [Fact]
    public async Task ABodyAlreadySentBeforeARedirect_IsNotSentAgain()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours);
        sites.Add(Host, -Day, Day, _ => TlsSites.Redirect($"https://{Other}/", 307));
        sites.Add(Other, JustIssued, 7 * Day);
        using var http = new HttpClient(Handler(sites, followRedirects: true));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.PostAsync($"https://{Host}/", new StringContent("body")));
        Assert.Equal([Host], sites.Requests.Select(r => r.Host));
        Assert.Empty(sites.TimeRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdatePackage_IsStillCheckedAgainstItsSha256(bool rightHash)
    {
        const string file = "MagnetometerSystem-v9.0.0-portable-win-x64.zip";
        var package = new string('x', 2_000_000); // 比一次读取大得多：重试用的连接在读完之前不能断开
        var hash = rightHash ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(package))) : new string('a', 64);
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours);
        sites.Add(Host, JustIssued, 7 * Day, request => TlsSites.Ok(request.Contains("SHA256SUMS") ? $"{hash}  {file}\n" : package));
        var directory = Path.Combine(Path.GetTempPath(), "magnetometer-update-" + Guid.NewGuid());
        using var service = new GiteeUpdateService(new UpdateOptions { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable, DownloadDirectory = directory }, Handler(sites));
        var info = new UpdateInfo { Version = "9.0.0", TagName = "v9.0.0", HtmlUrl = $"https://{Host}/release", DownloadUrl = $"https://{Host}/{file}", FileName = file, ChecksumsUrl = $"https://{Host}/SHA256SUMS.txt" };
        try
        {
            if (rightHash) Assert.Equal(package.Length, new FileInfo(await service.DownloadAsync(info, null)).Length);
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(info, null));
                Assert.Empty(Directory.EnumerateFiles(directory));
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(true, CertificateDateProblem.Confirmed)]
    [InlineData(false, CertificateDateProblem.Unconfirmed)]
    public async Task CheckingForUpdates_TellsWhichSideIsWrong(bool timeAvailable, CertificateDateProblem expected)
    {
        using var sites = new TlsSites(); sites.Add(Host, -30 * Day, -Day);
        if (timeAvailable) sites.AddTimeServices(TimeSpan.Zero);
        using var service = new GiteeUpdateService(new UpdateOptions { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable }, Handler(sites));
        var result = await service.CheckForUpdateAsync();
        Assert.Equal((UpdateCheckStatus.Failed, expected), (result.Status, result.CertificateDate));
    }

    /// <summary>
    /// 访问真实的时间戳服务，再连接一个证书按网络时间一小时前才生效的本机网站。电脑慢一小时以上时，这就是证书日期失败后重试的全过程。
    /// </summary>
    [NetworkTimeFact]
    public async Task RealServices_ConfirmTheTimeAndLetANewCertificateThrough()
    {
        var time = new TrustedTimeSource(new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc));
        var now = await time.GetUtcNowAsync();
        Assert.NotNull(now);
        var offset = now.Value - DateTimeOffset.UtcNow;
        using var sites = new TlsSites(); sites.Add(Host, offset - TimeSpan.FromHours(1), offset + Day);
        using var http = new HttpClient(new CertificateTimeRetryHandler(time, true, sites.Setup));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{Host}/")).StatusCode);
        Assert.Equal(offset > TimeSpan.FromHours(1) ? 2 : 1, sites.ConnectionsTo(Host));
    }

    private sealed class TraceLines : TraceListener
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public override void Write(string? message) { }
        public override void WriteLine(string? message) => Lines.Enqueue(message ?? "");
    }
}

/// <summary>只在设置 MAGNETOMETER_TEST_NETWORK_TIME=1 时运行：要访问真实的公共时间戳服务。</summary>
public sealed class NetworkTimeFactAttribute : FactAttribute
{
    internal static readonly string? Reason = Environment.GetEnvironmentVariable("MAGNETOMETER_TEST_NETWORK_TIME") == "1"
        ? null : "真实的时间戳服务：设置 MAGNETOMETER_TEST_NETWORK_TIME=1 后运行。";
    public NetworkTimeFactAttribute() => Skip = Reason;
}

/// <inheritdoc cref="NetworkTimeFactAttribute"/>
public sealed class NetworkTimeTheoryAttribute : TheoryAttribute
{
    public NetworkTimeTheoryAttribute() => Skip = NetworkTimeFactAttribute.Reason;
}
