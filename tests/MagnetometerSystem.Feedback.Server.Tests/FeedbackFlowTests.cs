using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MagnetometerSystem.Core.Feedback;
using MagnetometerSystem.Infrastructure.Feedback;
using MagnetometerSystem.Feedback.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MagnetometerSystem.Feedback.Server.Tests;

public sealed class FeedbackFlowTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "feedback-test-" + Guid.NewGuid());
    private string Database => Path.Combine(_directory, "feedback.db");
    private WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        { ["Feedback:DatabasePath"] = Database, ["Feedback:GitHubTokenFile"] = Path.Combine(_directory, "not-configured") })));
    private static FeedbackSubmission Request() => new(Guid.NewGuid(), "串口采集后导出", "导出的时间区间不完整", "私有姓名", "private@example.invalid", "0.5.0");

    [Fact]
    public async Task DesktopHttpClientUsesActualServerRouteAndSqlitePersistence()
    {
        using var factory = Factory();
        using var client = new FeedbackClient(factory.CreateClient(new() { BaseAddress = new("https://localhost/") }), new("https://localhost/api/feedback"));
        var request = Request(); var first = await client.SubmitAsync(request); var retry = await client.SubmitAsync(request);
        Assert.Equal(first.FeedbackId, retry.FeedbackId);
        Assert.Equal("pending", retry.State);
        Assert.Equal(request.FeedbackId, (await new FeedbackStore(Database).ReceiptAsync(request.FeedbackId))!.FeedbackId);
    }

    [Fact]
    public async Task AnonymousSubmissionPersistsWithoutExposingPersonalFields()
    {
        using var factory = Factory(); using var client = factory.CreateClient(); var request = Request();
        using var result = await client.PostAsJsonAsync("/api/feedback", request);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        var receipt = await result.Content.ReadFromJsonAsync<FeedbackReceipt>(); Assert.Equal(request.FeedbackId, receipt!.FeedbackId);
        var publicJson = await client.GetStringAsync($"/api/feedback/{request.FeedbackId}");
        Assert.DoesNotContain(request.Name!, publicJson); Assert.DoesNotContain(request.Contact!, publicJson);
        Assert.DoesNotContain(request.Description, publicJson);
        using var connection = new SqliteConnection($"Data Source={Database}"); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT payload FROM feedback";
        var stored = (string)command.ExecuteScalar()!; Assert.Contains(request.Contact!, stored);
        Assert.DoesNotContain(request.Contact!, GitHubFeedbackWorker.IssueBody(request));
        Assert.DoesNotContain(request.Name!, GitHubFeedbackWorker.IssueBody(request));
    }

    [Fact]
    public async Task RetryAfterLostResponseAndServerRestartReturnsSameReceipt()
    {
        var request = Request() with { Name = null, Contact = null };
        using (var factory = Factory()) { using var client = factory.CreateClient(); Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/feedback", request)).StatusCode); }
        using (var factory = Factory())
        {
            using var client = factory.CreateClient(); var receipt = await (await client.PostAsJsonAsync("/api/feedback", request)).Content.ReadFromJsonAsync<FeedbackReceipt>();
            Assert.Equal(request.FeedbackId, receipt!.FeedbackId);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/feedback", request with { Description = "different" })).StatusCode);
        }
        using var connection = new SqliteConnection($"Data Source={Database}"); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM feedback"; Assert.Equal(1L, command.ExecuteScalar());
    }

    [Theory]
    [InlineData("", "内容")]
    [InlineData("场景", " ")]
    public async Task RejectsMissingRequiredContent(string scenario, string description)
    {
        using var factory = Factory(); using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/feedback", Request() with { Scenario = scenario, Description = description })).StatusCode);
    }

    [Fact]
    public async Task RejectsExcessiveTextAndRateLimitsAnonymousSpam()
    {
        using var factory = Factory(); using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/feedback", Request() with { Scenario = new string('a', 5001) })).StatusCode);
        for (var i = 0; i < 9; i++) Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/feedback", Request())).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/feedback", Request())).StatusCode);
    }

    [Fact]
    public async Task MaximumAllowedChineseContentPersistsWithoutTruncation()
    {
        using var factory = Factory(); using var client = factory.CreateClient();
        var request = Request() with { Scenario = new string('场', 5000), Description = new string('述', 20000) };
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/feedback", request)).StatusCode);
        using var connection = new SqliteConnection($"Data Source={Database}"); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT payload FROM feedback";
        var stored = JsonSerializer.Deserialize<FeedbackSubmission>((string)command.ExecuteScalar()!)!;
        Assert.Equal(request.Scenario, stored.Scenario); Assert.Equal(request.Description, stored.Description);
    }

    [Fact]
    public async Task ConcurrentDuplicateSubmissionsReturnOneDurableFeedback()
    {
        using var factory = Factory(); using var client = factory.CreateClient(); var request = Request();
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostAsJsonAsync("/api/feedback", request)));
        foreach (var response in responses) { Assert.Equal(HttpStatusCode.Accepted, response.StatusCode); response.Dispose(); }
        using var connection = new SqliteConnection($"Data Source={Database}"); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM feedback";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public void ConcurrentSubmissionsAndReadsKeepEveryFeedbackWithoutErrors()
    {
        // 直接调用 FeedbackStore：HTTP 入口对同一来源每小时只接受 10 次提交。
        const int threads = 4, rounds = 15;
        var store = new FeedbackStore(Database);
        var submitted = new ConcurrentDictionary<Guid, FeedbackSubmission>(); var errors = new ConcurrentQueue<Exception>();
        using var together = new Barrier(threads);
        var workers = Enumerable.Range(0, threads).Select(thread => new Thread(() =>
        {
            for (var round = 0; round < rounds; round++)
            {
                var request = Request() with { Description = $"线程 {thread} 第 {round} 条" };
                together.SignalAndWait();
                try
                {
                    submitted[request.FeedbackId] = request;
                    Assert.Equal(request.FeedbackId, store.AcceptAsync(request).GetAwaiter().GetResult().FeedbackId);
                    Assert.Equal("pending", store.ReceiptAsync(request.FeedbackId).GetAwaiter().GetResult()?.State);
                    Assert.NotNull(store.NextAsync(default).GetAwaiter().GetResult());
                }
                catch (Exception ex) { errors.Enqueue(ex); }
            }
        }) { IsBackground = true }).ToArray();
        foreach (var worker in workers) worker.Start();
        foreach (var worker in workers) worker.Join();

        Assert.Empty(errors);
        using var connection = new SqliteConnection($"Data Source={Database}"); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT payload FROM feedback";
        using var reader = command.ExecuteReader(); var stored = new List<FeedbackSubmission>();
        while (reader.Read()) stored.Add(JsonSerializer.Deserialize<FeedbackSubmission>(reader.GetString(0))!);
        Assert.Equal(threads * rounds, stored.Count);
        Assert.All(stored, item => Assert.Equal(submitted[item.FeedbackId], item));
    }

    [Fact]
    public void ServerCodeOpensDatabaseOnlyThroughTheLockedEntry()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "build.ps1"))) root = root.Parent ?? throw new FileNotFoundException("找不到 build.ps1");
        var source = Path.Combine(root.FullName, "src", "MagnetometerSystem.Feedback.Server");
        var code = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(source, f).Replace('\\', '/').Split('/').Any(part => part is "obj" or "bin"))
            .Select(File.ReadAllText).Where(text => text.Contains("Sqlite")).ToArray();
        string[] Find(string pattern) => code.SelectMany(text => Regex.Matches(text, pattern).Select(match => match.Value)).ToArray();

        Assert.Single(Find(@"new\s+SqliteConnection\s*\(|SqliteConnection\??\s+\w+\s*=\s*new\s*\("));
        Assert.Equal(["lock (OpenGate) connection.Open("], Find(@"(lock \(OpenGate\) )?\w+\.Open(Async)?\s*\("));
        Assert.Empty(Find(@"SqliteFactory|ClearAllPools|ClearPool\b"));
    }

    // 临时取证：统计修复前后共用底层连接的次数，取得结果后删除。
    [Theory]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(8, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    public void Evidence_ConcurrentOpensShareAHandle(int threads, bool memory)
    {
        var path = memory ? "file:race?mode=memory" : Database;
        var store = new FeedbackStore(path);
        var open = typeof(FeedbackStore).GetMethod("Open", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .CreateDelegate<Func<SqliteConnection>>(store);
        int rounds = 0, shared = 0, failed = 0, started = 0, finished = 0; var stop = false;
        var opened = new SqliteConnection?[threads];
        void OpenOne(int index)
        {
            try { opened[index] = open(); }
            catch (Exception ex) when (ex is SqliteException or ObjectDisposedException) { opened[index] = null; }
            Interlocked.Increment(ref finished);
        }
        var racers = Enumerable.Range(1, threads - 1).Select(index => new Thread(() =>
        {
            for (var seen = 0; ;)
            {
                var wait = new SpinWait(); int next;
                while ((next = Volatile.Read(ref started)) == seen) wait.SpinOnce(-1);
                if (Volatile.Read(ref stop)) return;
                seen = next; OpenOne(index);
            }
        }) { IsBackground = true }).ToArray();
        foreach (var racer in racers) racer.Start();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (; clock.Elapsed < TimeSpan.FromSeconds(8); rounds++)
        {
            Volatile.Write(ref finished, 0); Volatile.Write(ref started, started + 1);
            OpenOne(0);
            var wait = new SpinWait(); while (Volatile.Read(ref finished) != threads) wait.SpinOnce(-1);
            failed += opened.Count(c => c == null);
            var handles = opened.Where(c => c != null).Select(c => (object)c!.Handle!).ToArray();
            shared += handles.Length - handles.Distinct(ReferenceEqualityComparer.Instance).Count();
            foreach (var connection in opened) connection?.Dispose();
            SqliteConnection.ClearAllPools(); // 此时没有线程在打开连接
        }
        Volatile.Write(ref stop, true); Volatile.Write(ref started, started + 1);
        foreach (var racer in racers) racer.Join();
        var result = $"{threads} 线程，{(memory ? "内存库" : "文件库")}：{rounds} 轮，{shared} 次共用底层连接，{failed} 次打开失败";
        output.WriteLine(result);
        Assert.True((shared, failed) == (0, 0), result);
    }

    [Fact]
    public async Task GithubAuthorizationFailureKeepsDurablePendingFeedback()
    {
        var store = new FeedbackStore(Database); var request = Request(); await store.AcceptAsync(request);
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Worker(store, handler).SyncOnceAsync(default);
        Assert.Equal("pending", (await store.ReceiptAsync(request.FeedbackId))!.State);
        Assert.Equal(HttpMethod.Post, Assert.Single(handler.Methods));
    }

    [Fact]
    public async Task UnknownPostOutcomeIsReconciledWithoutAnotherCreate()
    {
        var store = new FeedbackStore(Database); var request = Request(); await store.AcceptAsync(request);
        var failed = new Handler((Func<HttpRequestMessage, HttpResponseMessage>)(_ => throw new HttpRequestException("lost response")));
        await Worker(store, failed).SyncOnceAsync(default);
        Assert.Equal("unknown", (await store.ReceiptAsync(request.FeedbackId))!.State);
        using (var connection = new SqliteConnection($"Data Source={Database}"))
        { connection.Open(); using var command = connection.CreateCommand(); command.CommandText = "UPDATE feedback SET next_utc='2000-01-01'"; command.ExecuteNonQuery(); }
        var reconcile = new Handler(_ => Json(new[] { new { body = GitHubFeedbackWorker.IssueBody(request), html_url = "https://github.com/YIALU/MagnetometerSystem/issues/999" } }));
        await Worker(store, reconcile).SyncOnceAsync(default);
        Assert.Equal("synced", (await store.ReceiptAsync(request.FeedbackId))!.State);
        Assert.Equal(HttpMethod.Get, Assert.Single(reconcile.Methods));
    }

    [Fact]
    public async Task GithubIssueContainsScenarioDescriptionAndVersionButNoPersonalFields()
    {
        var store = new FeedbackStore(Database); var request = Request() with { Description = "```\n@someone\n希望导出更方便" }; await store.AcceptAsync(request);
        var handler = new Handler(async message =>
        {
            var body = await message.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(request.Contact!, body); Assert.DoesNotContain(request.Name!, body);
            using var json = JsonDocument.Parse(body); var text = json.RootElement.GetProperty("body").GetString()!;
            Assert.Contains(request.Description, text); Assert.Contains(request.Version, text); Assert.Contains("````text", text);
            return Json(new { html_url = "https://github.com/YIALU/MagnetometerSystem/issues/999" });
        });
        await Worker(store, handler).SyncOnceAsync(default);
        Assert.Equal("synced", (await store.ReceiptAsync(request.FeedbackId))!.State);
    }

    [Fact]
    public async Task AttachedLogsAreStoredPrivatelyAndOnlyNotedInIssue()
    {
        var random = new Random(7);
        // 不可压缩的最大日志 + 最长中文正文，验证请求体上限足够。
        var noise = new string(Enumerable.Range(0, FeedbackLogPayload.MaxTextBytes - 64).Select(_ => (char)random.Next(33, 127)).ToArray());
        var logText = "[ERR] 保存失败 C:\\Users\\<用户>\n" + noise;
        var request = Request() with { Scenario = new string('场', 5000), Description = new string('述', 20000), Logs = FeedbackLogPayload.Encode(logText) };
        using var factory = Factory(); using var client = factory.CreateClient();
        using var result = await client.PostAsJsonAsync("/api/feedback", request);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);

        using var connection = new SqliteConnection($"Data Source={Database}"); connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT payload FROM feedback";
        var stored = JsonSerializer.Deserialize<FeedbackSubmission>((string)command.ExecuteScalar()!)!;
        Assert.True(FeedbackLogPayload.TryDecode(stored.Logs!, out var decoded)); Assert.Equal(logText, decoded);

        var issue = GitHubFeedbackWorker.IssueBody(request);
        Assert.DoesNotContain(request.Logs!, issue); Assert.DoesNotContain("保存失败", issue);
        Assert.Contains("已附带程序日志", issue); Assert.Contains(request.FeedbackId.ToString(), issue);
        Assert.DoesNotContain("已附带程序日志", GitHubFeedbackWorker.IssueBody(request with { Logs = "" }));
        Assert.DoesNotContain("已附带程序日志", GitHubFeedbackWorker.IssueBody(request with { Logs = null }));
    }

    [Fact]
    public async Task RejectsMalformedOrOversizedLogs()
    {
        using var factory = Factory(); using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/feedback", Request() with { Logs = "not-gzip" })).StatusCode);
        var tooLong = new string('A', FeedbackLogPayload.MaxEncodedLength + 4);
        var status = (await client.PostAsJsonAsync("/api/feedback", Request() with { Logs = tooLong })).StatusCode;
        Assert.True(status is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge, status.ToString());
    }

    private GitHubFeedbackWorker Worker(FeedbackStore store, Handler handler)
    {
        var file = Path.Combine(_directory, "fake-token"); File.WriteAllText(file, "test-only-not-a-credential");
        return new(store, new FactoryClient(handler), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Feedback:GitHubTokenFile"] = file }).Build(), NullLogger<GitHubFeedbackWorker>.Instance);
    }
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private sealed class FactoryClient(Handler handler) : IHttpClientFactory
    { public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new("https://api.github.com/") }; }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        private Func<HttpRequestMessage, Task<HttpResponseMessage>>? _asyncResponse;
        public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> response) : this((Func<HttpRequestMessage, HttpResponseMessage>)(_ => throw new InvalidOperationException())) { _asyncResponse = response; }
        public List<HttpMethod> Methods { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/labels/")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            Methods.Add(request.Method); return _asyncResponse is not null ? _asyncResponse(request) : Task.FromResult(response(request));
        }
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
