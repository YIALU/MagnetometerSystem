using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using MagnetometerSystem.Infrastructure.Security;
using MagnetometerSystem.Tests;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>证书日期失败时核对网络时间：谁的时间可以采用，以及什么时候算取不到。都是本机的真实 TLS 连接。</summary>
public sealed class TrustedTimeSourceTests
{
    private const string Aliyun = "www.aliyun.com", NetEase = "www.163.com", Bing = "cn.bing.com", Baidu = "www.baidu.com";
    private static readonly TimeSpan Slow8Hours = TimeSpan.FromHours(8);

    private static TrustedTimeSource Source(TlsSites sites, TimeProvider? time = null, TimeSpan? timeout = null, DateTime? built = null) =>
        new(built ?? DateTime.UtcNow.AddDays(-1), sites.Setup, time ?? TimeProvider.System, timeout ?? TimeSpan.FromSeconds(10));

    private static void AssertNow(TimeSpan offset, DateTimeOffset? actual)
    {
        Assert.NotNull(actual);
        Assert.InRange((actual.Value - (DateTimeOffset.UtcNow + offset)).TotalSeconds, -15, 5);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(-8)]
    public async Task IndependentSitesGiveTheRealTime_WhateverThisComputerSays(int hours)
    {
        using var sites = new TlsSites(); sites.AddTimeSites(TimeSpan.FromHours(hours));
        AssertNow(TimeSpan.FromHours(hours), await Source(sites).GetUtcNowAsync());
        Assert.Equal(TrustedTimeSource.Hosts.Order(), sites.Connections.Order());
    }

    [Fact]
    public void OnlyTheFourFixedSitesAreEverAsked()
    {
        Assert.Equal([Aliyun, NetEase, Bing, Baidu], TrustedTimeSource.Hosts.AsEnumerable());
        Assert.Throws<NotSupportedException>(() => { ((IList<string>)TrustedTimeSource.Hosts)[0] = "other.example"; });
    }

    [Fact]
    public async Task RequestsCarryNoUserOrSoftwareInformation_AndRedirectsAreNotFollowed()
    {
        using var sites = new TlsSites(); sites.AddTimeSites(Slow8Hours);
        sites.Add(NetEase, TimeSpan.FromDays(-1), TimeSpan.FromDays(1), _ => TlsSites.Redirect("https://elsewhere.example/"), "DigiCert Inc");
        sites.Add("elsewhere.example", TimeSpan.FromDays(-1), TimeSpan.FromDays(1));
        Assert.NotNull(await Source(sites).GetUtcNowAsync());
        Assert.Equal(4, sites.Requests.Count);
        Assert.All(sites.Requests, r => Assert.Equal($"HEAD / HTTP/1.1\r\nHost: {r.Host}\r\n\r\n", r.Text));
        Assert.Equal(0, sites.ConnectionsTo("elsewhere.example"));
    }

    [Fact]
    public async Task OneSiteIsNotEnough()
    {
        using var sites = new TlsSites(); sites.AddTimeSite(Aliyun, "GlobalSign", Slow8Hours);
        Assert.Null(await Source(sites).GetUtcNowAsync());
    }

    [Fact]
    public async Task TwoSitesFromTheSameIssuerAreNotEnough()
    {
        using var sites = new TlsSites();
        sites.AddTimeSite(Aliyun, "GlobalSign", Slow8Hours); sites.AddTimeSite(Baidu, "GlobalSign", Slow8Hours);
        Assert.Null(await Source(sites).GetUtcNowAsync());
        sites.AddTimeSite(Bing, "Microsoft Corporation", Slow8Hours); // 换成不同的机构就够了
        AssertNow(Slow8Hours, await Source(sites).GetUtcNowAsync());
    }

    [Theory]
    [InlineData("Age: 202641\r\n", 0)]   // 时间是现在，却带着两天多的 Age：不能相加，也不采用
    [InlineData("Age: 420\r\n", -420)]   // 时间是写入缓存时的
    [InlineData("Age: 6\r\n", 0)]
    [InlineData("Age: unknown\r\n", 0)]
    public async Task CachedResponsesAreDiscarded(string age, int dateSeconds)
    {
        using var sites = new TlsSites();
        sites.AddTimeSite(Aliyun, "GlobalSign", TimeSpan.Zero);
        sites.AddTimeSite(NetEase, "DigiCert Inc", TimeSpan.FromSeconds(dateSeconds), age);
        Assert.Null(await Source(sites).GetUtcNowAsync()); // 只剩一个可用
        sites.AddTimeSite(Bing, "Microsoft Corporation", TimeSpan.Zero);
        AssertNow(TimeSpan.Zero, await Source(sites).GetUtcNowAsync()); // 其余网站不受它影响
    }

    [Fact]
    public async Task ASmallAgeIsAcceptedButNeverAdded()
    {
        using var sites = new TlsSites();
        sites.AddTimeSite(Aliyun, "GlobalSign", TimeSpan.Zero, "Age: 0\r\n");
        sites.AddTimeSite(NetEase, "DigiCert Inc", TimeSpan.Zero, "Age: 5\r\n");
        AssertNow(TimeSpan.Zero, await Source(sites).GetUtcNowAsync());
    }

    [Fact]
    public async Task ADateSevenMinutesBehindIsOutvoted_AndNeverConfirmsAnother()
    {
        using var sites = new TlsSites();
        sites.AddTimeSite(Aliyun, "GlobalSign", TimeSpan.Zero);
        sites.AddTimeSite(NetEase, "DigiCert Inc", TimeSpan.FromMinutes(-7));
        Assert.Null(await Source(sites).GetUtcNowAsync());
        sites.AddTimeSite(Bing, "Microsoft Corporation", TimeSpan.Zero);
        AssertNow(TimeSpan.Zero, await Source(sites).GetUtcNowAsync());
    }

    [Fact]
    public async Task AResponseWithoutADateIsNotUsed()
    {
        using var sites = new TlsSites();
        sites.AddTimeSite(Aliyun, "GlobalSign", TimeSpan.Zero);
        sites.Add(NetEase, TimeSpan.FromDays(-1), TimeSpan.FromDays(1), organization: "DigiCert Inc");
        Assert.Null(await Source(sites).GetUtcNowAsync());
    }

    [Theory]
    [InlineData("name")]
    [InlineData("untrusted")]
    [InlineData("name+date")]
    [InlineData("untrusted+date")]
    [InlineData("expired")]        // 按网站自己给出的时间也已过期
    [InlineData("not yet valid")]  // 按网站自己给出的时间也还没有生效
    public async Task ASiteWithAnyRealCertificateProblemIsIgnored(string problem)
    {
        using var sites = new TlsSites();
        sites.AddTimeSite(Aliyun, "GlobalSign", TimeSpan.Zero);
        TimeSpan? from = problem == "not yet valid" ? TimeSpan.FromDays(1) : null;
        TimeSpan? to = problem.EndsWith("date") || problem == "expired" ? TimeSpan.FromDays(-1) : null;
        sites.AddTimeSite(NetEase, "DigiCert Inc", TimeSpan.Zero, validFrom: from, validTo: to,
            name: problem.StartsWith("name") ? "other.example" : null, trusted: !problem.StartsWith("untrusted"));
        Assert.Null(await Source(sites).GetUtcNowAsync());
        if (problem is not ("expired" or "not yet valid")) Assert.DoesNotContain(sites.Requests, r => r.Host == NetEase); // 连请求都不发
    }

    [Fact]
    public async Task ATimeEarlierThanTheBuildIsNotTrusted()
    {
        using var sites = new TlsSites(); sites.AddTimeSites(TimeSpan.Zero);
        Assert.Null(await Source(sites, built: DateTime.UtcNow.AddHours(1)).GetUtcNowAsync());
        Assert.NotNull(await Source(sites, built: DateTime.UtcNow.AddHours(-1)).GetUtcNowAsync());
    }

    [Fact]
    public async Task WithoutABuildTimeNoSiteIsAsked()
    {
        using var sites = new TlsSites(); sites.AddTimeSites(TimeSpan.Zero);
        Assert.Null(await new TrustedTimeSource(null, sites.Setup, TimeProvider.System, TimeSpan.FromSeconds(10)).GetUtcNowAsync());
        Assert.Empty(sites.Connections);
    }

    [Fact]
    public async Task TheResultAdvancesWithElapsedTime_IgnoresClockChanges_AndIsAskedAgainAfterItExpires()
    {
        // 计时计入休眠：电脑休眠或长时间运行后回来，等同于这里的 Advance。
        using var sites = new TlsSites(); sites.AddTimeSites(Slow8Hours);
        var clock = new ManualClock(); var source = Source(sites, clock);
        var first = await source.GetUtcNowAsync();
        Assert.NotNull(first);

        clock.Jump(TimeSpan.FromHours(-20)); // 用户改电脑时间
        clock.Advance(TrustedTimeSource.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(first + TrustedTimeSource.Lifetime - TimeSpan.FromSeconds(1), await source.GetUtcNowAsync());
        Assert.Equal(4, sites.TimeConnections);

        clock.Advance(TimeSpan.FromHours(9)); // 休眠一夜
        AssertNow(Slow8Hours, await source.GetUtcNowAsync()); // 重新核对的结果，不是推算的
        Assert.Equal(8, sites.TimeConnections);
    }

    [Fact]
    public async Task AFailureIsNotRemembered()
    {
        using var sites = new TlsSites(); var source = Source(sites);
        Assert.Null(await source.GetUtcNowAsync()); // 断网
        sites.AddTimeSites(TimeSpan.Zero);
        Assert.NotNull(await source.GetUtcNowAsync());
    }

    [Fact]
    public async Task SitesThatNeverAnswerEndAtTheTimeLimit_AndDoNotBlockTheOthers()
    {
        using var sites = new TlsSites(); sites.AddTimeSites(TimeSpan.Zero);
        foreach (var host in new[] { Bing, Baidu }) sites.Add(host, TimeSpan.FromDays(-1), TimeSpan.FromDays(1), _ => null);
        var clock = Stopwatch.StartNew();
        AssertNow(TimeSpan.Zero, await Source(sites, timeout: TimeSpan.FromSeconds(3)).GetUtcNowAsync());

        foreach (var host in TrustedTimeSource.Hosts) sites.Add(host, TimeSpan.FromDays(-1), TimeSpan.FromDays(1), _ => null);
        Assert.Null(await Source(sites, timeout: TimeSpan.FromSeconds(1)).GetUtcNowAsync());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task SimultaneousCallersShareOneCheck_AndCancellingOneDoesNotAffectTheOther()
    {
        using var sites = new TlsSites(); sites.AddTimeSites(TimeSpan.Zero);
        using var release = new ManualResetEventSlim();
        sites.Add(Bing, TimeSpan.FromDays(-1), TimeSpan.FromDays(1), _ => { release.Wait(TimeSpan.FromSeconds(8)); return null; });
        var source = Source(sites, timeout: TimeSpan.FromSeconds(4));
        using var cancel = new CancellationTokenSource();
        var cancelled = source.GetUtcNowAsync(cancel.Token);
        var other = source.GetUtcNowAsync();
        var clock = Stopwatch.StartNew();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
        Assert.False(other.IsCompleted);
        AssertNow(TimeSpan.Zero, await other);
        Assert.Equal(4, sites.TimeConnections);
        release.Set();
    }

    [Fact]
    public async Task ConnectionsGoThroughTheProxy()
    {
        using var sites = new TlsSites { ViaProxy = true }; sites.AddTimeSites(Slow8Hours);
        AssertNow(Slow8Hours, await Source(sites).GetUtcNowAsync());
        Assert.Equal(TrustedTimeSource.Hosts.Select(h => h + ":443").Order(), sites.Tunnels.Order());
    }

    [Fact]
    public void ProductConnectionsUseTheSystemProxyAndTheDefaultCertificateRules()
    {
        using var strict = Assert.IsType<HttpClientHandler>(TlsSetup.Default.Strict());
        using var other = TlsSetup.Default.Handler();
        Assert.True(strict.UseProxy); Assert.Null(strict.Proxy); Assert.Null(strict.ServerCertificateCustomValidationCallback);
        Assert.True(other.UseProxy); Assert.Null(other.Proxy); Assert.Null(other.SslOptions.RemoteCertificateValidationCallback);
        var policy = TlsSetup.Default.Policy();
        Assert.Equal(X509VerificationFlags.NoFlag, policy.VerificationFlags);
        Assert.Equal(X509ChainTrustMode.System, policy.TrustMode);
    }

    // 每个字母是一家机构；数字是相对秒数。期望为空表示不采用。
    [Theory]
    [InlineData("A0 B300", 300)]
    [InlineData("A0 B301", null)]
    [InlineData("A0 A1 A2", null)]
    [InlineData("A0 B0 C9000", 0)]           // 少数不同的不影响
    [InlineData("A0 B0 C9000 D9000", null)]  // 两组各有依据，无法判断谁对
    [InlineData("A0 B0 A9000 A9001", 0)]     // 另一组只有一家机构，不成立
    [InlineData("", null)]
    public void AgreementNeedsTwoIndependentIssuersWithinFiveMinutes(string answers, int? expected)
    {
        var start = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        var sites = answers.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(a => new TrustedTimeSource.SiteTime(start.AddSeconds(int.Parse(a[1..])), a[..1], a[..1] + " root"));
        Assert.Equal(expected is { } s ? start.AddSeconds(s) : (DateTimeOffset?)null, TrustedTimeSource.Agree(sites, start.UtcDateTime.AddDays(-1)));
    }

    [Theory]
    [InlineData("X", "R", "Y", "R")] // 不同的中间机构，同一个根
    [InlineData("X", "R", "X", "S")] // 同一个签发机构，不同的根
    public void SitesAreIndependentOnlyWhenBothTheIssuerAndTheRootDiffer(string issuer1, string root1, string issuer2, string root2)
    {
        var now = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        Assert.Null(TrustedTimeSource.Agree([new(now, issuer1, root1), new(now, issuer2, root2)], now.UtcDateTime.AddDays(-1)));
    }

    [Theory]
    [InlineData("CN=GeoTrust G2 TLS CN RSA4096 SHA256 2022 CA1, O=\"DigiCert, Inc.\", C=US", "DIGICERTINC")]
    [InlineData("CN=DigiCert Global Root G2, OU=www.digicert.com, O=DigiCert Inc, C=US", "DIGICERTINC")]
    [InlineData("CN=No organization", null)]
    public void OrganizationIgnoresPunctuationAndCase(string name, string? expected) =>
        Assert.Equal(expected, TrustedTimeSource.Organization(new X500DistinguishedName(name)));
}
