using System.Net;
using System.Net.Sockets;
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
        using var sites = new TlsSites();
        sites.Add(Host, TimeSpan.FromDays(fromDays), TimeSpan.FromDays(toDays), name: rightName ? Host : "other.example", trusted: trusted);
        using (var http = new HttpClient(sites.Setup.Strict(true)))
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://{Host}/"));
            Assert.True(expected == CertificateDateError.IsOnlyProblem(error), error.ToString());
        }

        using var service = new GiteeUpdateService(new UpdateOptions { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable }, sites.Setup.Strict(true));
        var result = await service.CheckForUpdateAsync();
        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal(expected ? CertificateDateProblem.Unconfirmed : CertificateDateProblem.None, result.CertificateDate);
        Assert.Empty(sites.Requests);
    }

    [Fact]
    public async Task ValidCertificateConnects()
    {
        using var sites = new TlsSites();
        sites.Add(Host, TimeSpan.FromDays(-30), TimeSpan.FromDays(30));
        using var http = new HttpClient(sites.Setup.Strict(true));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"https://{Host}/")).StatusCode);
    }

    [Fact]
    public void OtherFailuresAreNotDateProblems()
    {
        Assert.False(CertificateDateError.IsOnlyProblem(null));
        Assert.False(CertificateDateError.IsOnlyProblem(new HttpRequestException("offline", new SocketException())));
        Assert.False(CertificateDateError.IsOnlyProblem(new InvalidOperationException("errors in the certificate chain: NotTimeValid")));
    }
}
