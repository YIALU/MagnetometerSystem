using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MagnetometerSystem.Infrastructure.Security;
using MagnetometerSystem.Tests;
using Xunit.Abstractions;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>证书日期失败时向时间戳服务核对时间：哪些答复可以采用，以及什么时候算取不到。答复由测试签发者真实签名。</summary>
public sealed class TrustedTimeSourceTests(ITestOutputHelper output)
{
    private const string DigiCert = "timestamp.digicert.com", GlobalSign = "timestamp.globalsign.com", Sectigo = "timestamp.sectigo.com", Certum = "time.certum.pl";
    private static readonly TimeSpan Slow8Hours = TimeSpan.FromHours(8);

    private static TrustedTimeSource Source(TlsSites sites, TimeProvider? time = null, TimeSpan? timeout = null, DateTime? built = null) =>
        new(built ?? DateTime.UtcNow.AddDays(-1), sites.Setup, time ?? TimeProvider.System, timeout ?? TimeSpan.FromSeconds(10));

    private static void AssertNow(TimeSpan offset, DateTimeOffset? actual)
    {
        Assert.NotNull(actual);
        Assert.InRange((actual.Value - (DateTimeOffset.UtcNow + offset)).TotalSeconds, -5, 15);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(-8)]
    public async Task TwoServicesGiveTheRealTime_WhateverThisComputerSays_AndNeverEarly(int hours)
    {
        var offset = TimeSpan.FromHours(hours);
        using var sites = new TlsSites(); sites.AddTimeServices(offset);
        var before = DateTimeOffset.UtcNow + offset;
        var time = await Source(sites).GetUtcNowAsync();
        AssertNow(offset, time);
        Assert.True(time >= before, $"{time:O} < {before:O}"); // 时间戳舍去了秒的小数部分，估计仍不偏早
    }

    [Fact]
    public void OnlyTheFourFixedServicesAreEverAsked()
    {
        Assert.Equal([DigiCert, GlobalSign, Sectigo, Certum], TrustedTimeSource.Services.Select(s => new Uri(s.Address).Host));
        Assert.Equal(4, TrustedTimeSource.Services.Select(s => s.Signer).Distinct().Count());
    }

    [Fact]
    public async Task ARequestCarriesOnlyRandomNumbers_EvenInsideATracedOperation()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours);
        using var activity = new Activity("test").AddBaggage("user", "someone").Start();
        Assert.NotNull(await Source(sites).GetUtcNowAsync());
        Assert.NotNull(await Source(sites).GetUtcNowAsync());
        activity.Stop();

        Assert.All(sites.TimeRequests, r => Assert.Equal(["Content-Length", "Content-Type", "Host"],
            r.Headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.Split(':')[0]).Order(StringComparer.Ordinal)));
        var requests = sites.TimeRequests.Select(r =>
        {
            Assert.True(Rfc3161TimestampRequest.TryDecode(r.Body, out var request, out _));
            Assert.True(request.RequestSignerCertificate); Assert.False(request.HasExtensions); Assert.Null(request.RequestedPolicyId);
            return Convert.ToHexString(request.GetNonce()!.Value.Span) + Convert.ToHexString(request.GetMessageHash().Span);
        }).ToArray();
        Assert.Equal(requests.Length, requests.Distinct().Count()); // 每次都是新的
    }

    [Theory]
    [InlineData("nonce")]
    [InlineData("no nonce")]
    [InlineData("hash")]
    [InlineData("signature")]
    [InlineData("time changed")]
    [InlineData("replayed")]
    [InlineData("other signer")]
    [InlineData("purpose")]
    [InlineData("untrusted")]
    [InlineData("signer expired")]
    [InlineData("rejected")]
    [InlineData("too large")]
    [InlineData("garbage")]
    [InlineData("empty")]
    [InlineData("error page")]
    [InlineData("redirect")]
    [InlineData("trailing")]
    [InlineData("status line")]
    public async Task ABadAnswerIsNotCounted(string problem)
    {
        using var sites = new TlsSites(); sites.AddTimeService(DigiCert, TimeSpan.Zero);
        byte[]? replay = null;
        Func<TestTimestamp, byte[]?> answer = problem switch
        {
            "nonce" => t => (t with { Nonce = [1, 2, 3, 4, 5, 6, 7, 8] }).Encode(),
            "no nonce" => t => (t with { OmitNonce = true }).Encode(),
            "hash" => t => (t with { Hash = new byte[32] }).Encode(),
            "signature" => t => { var bytes = t.Encode(); bytes[^1] ^= 1; return bytes; },
            "time changed" => t => ChangeTime(t.Encode()),
            "replayed" => t => replay ??= t.Encode(),
            "rejected" => _ => TestTimestamp.Rejected(),
            "too large" => t => [.. t.Encode(), .. new byte[TrustedTimeSource.MaxAnswerBytes]],
            "trailing" => t => [.. t.Encode(), 0],
            "status line" => _ => "HTTP/1.1 FORGED LOG LINE\r\n\r\n"u8.ToArray(),
            "garbage" => _ => RandomNumberGenerator.GetBytes(5000),
            "empty" => _ => [],
            "error page" => t => [.. "HTTP/1.1 503 Unavailable\r\nConnection: close\r\n\r\n"u8, .. t.Encode()],
            "redirect" => _ => Encoding.ASCII.GetBytes($"HTTP/1.1 307 Redirect\r\nLocation: http://{Certum}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),
            _ => t => t.Encode()
        };
        sites.AddTimeService(Sectigo, TimeSpan.Zero, answer, signer: problem == "other signer" ? "FORGED LOG LINE" : null,
            purpose: problem == "purpose" ? "1.3.6.1.5.5.7.3.3" : "1.3.6.1.5.5.7.3.8",
            validTo: problem == "signer expired" ? TimeSpan.FromDays(-1) : null, trusted: problem != "untrusted");

        var source = Source(sites);
        var service = TrustedTimeSource.Services.Single(s => s.Address.Contains(Sectigo));
        if (problem == "replayed") Assert.NotNull((await source.AskAsync(service, default)).Utc); // 第一次有效，之后原样重放
        var asked = await source.AskAsync(service, default);
        Assert.Null(asked.Utc); Assert.NotNull(asked.Problem);
        output.WriteLine(asked.Problem);
        Assert.DoesNotContain("FORGED", asked.Problem); // 原因会写进日志，不能带上对方给出的文字
        if (problem == "trailing") Assert.Contains("多余内容", asked.Problem);
        Assert.Null(await source.GetUtcNowAsync()); // 只剩一家
        Assert.DoesNotContain(sites.TimeRequests, r => r.Host == Certum);

        sites.AddTimeService(GlobalSign, TimeSpan.Zero); // 再有一家可用就够了，坏的答复不影响
        AssertNow(TimeSpan.Zero, await Source(sites).GetUtcNowAsync());
    }

    /// <summary>只改签名内容里的时间（秒的个位），签名不变。</summary>
    private static byte[] ChangeTime(byte[] answer)
    {
        var at = answer.AsSpan().IndexOf(Encoding.ASCII.GetBytes(DateTime.UtcNow.ToString("yyyyMM")));
        Assert.True(at > 0);
        answer[at + 13] ^= 1; // yyyyMMddHHmmss 的最后一位
        return answer;
    }

    [Fact]
    public async Task OneServiceIsNotEnough()
    {
        using var sites = new TlsSites(); sites.AddTimeService(DigiCert, Slow8Hours);
        Assert.Null(await Source(sites).GetUtcNowAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServicesThatContradictEachOtherAreNotTrusted_EvenWithAMajority(bool majority)
    {
        using var sites = new TlsSites();
        var first = new TaskCompletionSource();
        sites.AddTimeService(DigiCert, Slow8Hours, t => { first.TrySetResult(); return t.Encode(); });
        var later = first.Task.ContinueWith(_ => Task.Delay(300)).Unwrap();
        sites.AddTimeService(Sectigo, TimeSpan.Zero, after: later);
        if (majority) sites.AddTimeService(Certum, TimeSpan.Zero, after: later);
        Assert.Null(await Source(sites).GetUtcNowAsync());
    }

    [Fact]
    public async Task ARoundTripThatTookTooLongIsNotUsed_IncludingTimeAsleep()
    {
        // 等待答复时电脑休眠：计时器不计入休眠，单调计时计入。
        using var sites = new TlsSites(); var clock = new ManualClock();
        foreach (var host in new[] { DigiCert, Sectigo })
            sites.AddTimeService(host, TimeSpan.Zero, t => { clock.Advance(TimeSpan.FromSeconds(11)); return t.Encode(); });
        Assert.Null(await Source(sites, clock).GetUtcNowAsync());
    }

    [Fact]
    public async Task TheRoundTripIsAddedToTheTime()
    {
        using var sites = new TlsSites(); var clock = new ManualClock();
        sites.AddTimeService(DigiCert, TimeSpan.Zero, t => { clock.Advance(TimeSpan.FromSeconds(8)); return t.Encode(); });
        var answer = await Source(sites, clock).AskAsync(TrustedTimeSource.Services[0], default);
        Assert.Equal(TimeSpan.FromSeconds(8), clock.GetElapsedTime(answer.Sent)); // 从发出请求前起算
        AssertNow(TimeSpan.Zero, answer.Utc);
    }

    [Fact]
    public async Task ATimeEarlierThanTheBuildIsNotTrusted()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.Zero);
        Assert.Null(await Source(sites, built: DateTime.UtcNow.AddHours(1)).GetUtcNowAsync());
        Assert.NotNull(await Source(sites, built: DateTime.UtcNow.AddHours(-1)).GetUtcNowAsync());
    }

    [Fact]
    public async Task WithoutABuildTimeNoServiceIsAsked()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.Zero);
        Assert.Null(await new TrustedTimeSource(null, sites.Setup, TimeProvider.System, TimeSpan.FromSeconds(10)).GetUtcNowAsync());
        Assert.Empty(sites.TimeRequests);
    }

    [Fact]
    public async Task TheResultAdvancesWithElapsedTime_IgnoresClockChanges_AndIsAskedAgainAfterItExpires()
    {
        // 计时计入休眠：电脑休眠或长时间运行后回来，等同于这里的 Advance。
        using var sites = new TlsSites(); sites.AddTimeServices(Slow8Hours);
        var clock = new ManualClock(); var source = Source(sites, clock);
        var first = await source.GetUtcNowAsync();
        Assert.NotNull(first);
        sites.AddTimeServices(TimeSpan.Zero); // 之后重新核对会得到不同的时间

        clock.Jump(TimeSpan.FromHours(-20)); // 用户改电脑时间
        clock.Advance(TrustedTimeSource.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(first + TrustedTimeSource.Lifetime - TimeSpan.FromSeconds(1), await source.GetUtcNowAsync());

        clock.Advance(TimeSpan.FromHours(9)); // 休眠一夜
        AssertNow(TimeSpan.Zero, await source.GetUtcNowAsync()); // 重新核对的结果，不是推算的
    }

    [Fact]
    public async Task AfterAFailureNoServiceIsAskedForAMinute()
    {
        using var sites = new TlsSites(); var clock = new ManualClock(); var source = Source(sites, clock);
        sites.AddTimeService(DigiCert, TimeSpan.Zero);
        Assert.Null(await source.GetUtcNowAsync());
        Assert.Single(sites.TimeRequests);

        sites.AddTimeServices(TimeSpan.Zero);
        clock.Advance(TrustedTimeSource.RetryDelay - TimeSpan.FromSeconds(1));
        Assert.Null(await source.GetUtcNowAsync());
        Assert.Single(sites.TimeRequests);

        clock.Advance(TimeSpan.FromSeconds(1));
        AssertNow(TimeSpan.Zero, await source.GetUtcNowAsync());
    }

    [Fact]
    public async Task TwoAgreeingAnswersDoNotWaitForTheOthers_AndSilenceEndsAtTheTimeLimit()
    {
        using var sites = new TlsSites(); sites.AddTimeServices(TimeSpan.Zero);
        foreach (var host in new[] { GlobalSign, Certum }) sites.AddTimeService(host, TimeSpan.Zero, _ => null);
        var clock = Stopwatch.StartNew();
        AssertNow(TimeSpan.Zero, await Source(sites, timeout: TimeSpan.FromSeconds(30)).GetUtcNowAsync());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());

        foreach (var host in new[] { DigiCert, Sectigo }) sites.AddTimeService(host, TimeSpan.Zero, _ => null);
        clock.Restart();
        Assert.Null(await Source(sites, timeout: TimeSpan.FromSeconds(1)).GetUtcNowAsync());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task SimultaneousCallersShareOneCheck_AndCancellingOneDoesNotAffectTheOther()
    {
        using var sites = new TlsSites(); var release = new TaskCompletionSource();
        foreach (var service in TrustedTimeSource.Services) sites.AddTimeService(new Uri(service.Address).Host, TimeSpan.Zero, after: release.Task);
        var source = Source(sites);
        using var cancel = new CancellationTokenSource();
        var cancelled = source.GetUtcNowAsync(cancel.Token);
        var other = source.GetUtcNowAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(other.IsCompleted);
        release.SetResult();
        AssertNow(TimeSpan.Zero, await other);
        var hosts = sites.TimeRequests.Select(r => r.Host).ToArray(); // 只取一次：两家答复后就有结果，其余的请求可能还在到达
        Assert.Equal(hosts.Length, hosts.Distinct().Count()); // 每家最多问一次
    }

    [Fact]
    public async Task RequestsGoThroughTheProxy()
    {
        using var sites = new TlsSites { ViaProxy = true }; sites.AddTimeServices(Slow8Hours);
        AssertNow(Slow8Hours, await Source(sites).GetUtcNowAsync());
        Assert.True(sites.Tunnels.Count >= 2);
        Assert.All(sites.Tunnels, t => Assert.Contains(t, TrustedTimeSource.Services.Select(s => s.Address)));
    }

    [Fact]
    public void ProductConnectionsUseTheSystemProxyAndTheDefaultCertificateRules()
    {
        using var strict = Assert.IsType<HttpClientHandler>(TlsSetup.Default.Strict(true));
        using var other = TlsSetup.Default.Handler();
        Assert.True(strict.UseProxy); Assert.Null(strict.Proxy); Assert.Null(strict.ServerCertificateCustomValidationCallback);
        Assert.True(other.UseProxy); Assert.Null(other.Proxy); Assert.Null(other.SslOptions.RemoteCertificateValidationCallback);
        var policy = TlsSetup.Default.Policy();
        Assert.Equal(X509VerificationFlags.NoFlag, policy.VerificationFlags);
        Assert.Equal(X509ChainTrustMode.System, policy.TrustMode);
    }

    // 数字是相对秒数。decided 为 false 表示还要等其他答复；expected 为空表示不采用。
    [Theory]
    [InlineData("", false, null)]
    [InlineData("0", false, null)]
    [InlineData("0 60", true, 60)]
    [InlineData("60 0", true, 60)]
    [InlineData("0 61", true, null)]
    [InlineData("0 0 61", true, null)]
    [InlineData("0 40 80", true, null)] // 相邻的都在一分钟内，首尾不在
    public void TwoTimesWithinAMinuteAreEnough_AnyContradictionIsNot(string times, bool decided, int? expected)
    {
        var start = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        var answers = times.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => start.AddSeconds(int.Parse(t))).ToArray();
        Assert.Equal(decided, TrustedTimeSource.Agree(answers, out var agreed));
        Assert.Equal(expected is { } s ? start.AddSeconds(s) : (DateTimeOffset?)null, agreed);
    }

    /// <summary>四家对同一个请求的真实答复，按产品的规则（系统信任库、时间戳用途、预期的机构）离线核对。</summary>
    [Theory]
    [InlineData("digicert", 0, 40)]
    [InlineData("globalsign", 1, 42)]
    [InlineData("sectigo", 2, 40)]
    [InlineData("certum", 3, 41)]
    public void RealAnswersPassTheProductRules(string file, int index, int second)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Timestamps");
        Assert.True(Rfc3161TimestampRequest.TryDecode(File.ReadAllBytes(Path.Combine(directory, "q.tsq")), out var request, out _));
        var answer = File.ReadAllBytes(Path.Combine(directory, file + ".tsr"));
        var time = TrustedTimeSource.Verify(request, answer, TrustedTimeSource.Services[index].Signer, TlsSetup.Default.Policy());
        Assert.ThrowsAny<CryptographicException>(() =>
            TrustedTimeSource.Verify(request, [.. answer, 0], TrustedTimeSource.Services[index].Signer, TlsSetup.Default.Policy()));
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 17, 53, second, TimeSpan.Zero), time);

        // 换成另一家的名义就不接受。
        Assert.ThrowsAny<CryptographicException>(() =>
            TrustedTimeSource.Verify(request, answer, TrustedTimeSource.Services[(index + 1) % 4].Signer, TlsSetup.Default.Policy()));
        // 系统信任库不能换成只信任别的根。
        Assert.ThrowsAny<CryptographicException>(() => TrustedTimeSource.Verify(request, answer, TrustedTimeSource.Services[index].Signer,
            new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, TrustMode = X509ChainTrustMode.CustomRootTrust }));
    }

    [NetworkTimeTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RealServices_EachAnswers(int index)
    {
        var clock = Stopwatch.StartNew();
        var source = new TrustedTimeSource(new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var answer = await source.AskAsync(TrustedTimeSource.Services[index], limit.Token);
        output.WriteLine($"PROBE {answer.Service.Address} {answer.Utc:O} local={DateTimeOffset.UtcNow:O} {clock.ElapsedMilliseconds} ms {answer.Problem}");
        Assert.NotNull(answer.Utc);
    }
}
