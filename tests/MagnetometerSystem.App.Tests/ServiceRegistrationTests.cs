using System.IO;
using System.Net.Http;
using System.Reflection;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Feedback;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Processing;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MagnetometerSystem.App.Tests;

/// <summary>
/// 用产品的服务注册（<see cref="App.ConfigureServices"/>）检查：手动传入替身的测试发现不了“产品里没有注册，参数一直是 null”。
/// </summary>
public class ServiceRegistrationTests
{
    /// <summary>产品有意不注册的可选参数：构造函数自己创建 <see cref="WpfDialogService"/>，不会是 null。</summary>
    private static readonly Type[] CreatedByTheConstructor = [typeof(IDialogService)];

    [Fact]
    public void OptionalConstructorServices_AreAllRegisteredInTheProduct()
    {
        var services = new ServiceCollection();
        App.ConfigureServices(services, () => false);
        using var provider = services.BuildServiceProvider();
        var registered = provider.GetRequiredService<IServiceProviderIsService>();

        var optional = services.Select(d => d.ImplementationType).OfType<Type>().Where(IsOurs).Distinct()
            .SelectMany(type => type.GetConstructors().SelectMany(c => c.GetParameters())
                .Where(p => p.HasDefaultValue && !p.ParameterType.IsValueType && IsOurs(p.ParameterType))
                .Select(p => (Owner: type.Name, Service: p.ParameterType)))
            .ToList();

        Assert.Contains(optional, p => p.Owner == nameof(RealtimeChartViewModel)); // 确认检查到了可选参数
        Assert.Empty(optional.Where(p => !CreatedByTheConstructor.Contains(p.Service) && !registered.IsService(p.Service))
            .Select(p => $"{p.Owner}: {p.Service.FullName}"));
    }

    [Fact]
    public void UpdatesAndFeedback_ShareOneCheckOfTheRealTime()
    {
        var services = new ServiceCollection();
        App.ConfigureServices(services, () => false);
        using var provider = services.BuildServiceProvider();
        var time = provider.GetRequiredService<TrustedTimeSource>();
        // 三个连接：Gitee、GitHub 和反馈。
        var handlers = Reachable(provider.GetRequiredService<IUpdateService>()).Concat(Reachable(provider.GetRequiredService<IFeedbackClient>()))
            .OfType<CertificateTimeRetryHandler>().ToArray();
        Assert.Equal(3, handlers.Length);
        Assert.All(handlers, h => Assert.Contains(time, Reachable(h)));
        // 更新附件要跟随跳转，反馈不跟随。
        Assert.All(Reachable(provider.GetRequiredService<IUpdateService>()).OfType<HttpClientHandler>(), h => Assert.True(h.AllowAutoRedirect));
        Assert.False(Assert.Single(Reachable(provider.GetRequiredService<IFeedbackClient>()).OfType<HttpClientHandler>()).AllowAutoRedirect);
    }

    /// <summary>对象的私有字段里能找到的本项目对象和 HTTP 连接。</summary>
    private static HashSet<object> Reachable(object start)
    {
        var found = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>([start]);
        while (pending.TryPop(out var item))
        {
            if (!found.Add(item)) continue;
            for (var type = item.GetType(); type != null; type = type.BaseType)
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (field.GetValue(item) is { } value && (IsOurs(value.GetType()) || value is HttpMessageInvoker or HttpMessageHandler)) pending.Push(value);
        }
        return found;
    }

    private static bool IsOurs(Type type) => type.Namespace?.StartsWith("MagnetometerSystem", StringComparison.Ordinal) == true;

    [Fact]
    public Task DraggedChannelOrder_IsKeptAfterTheProgramIsRestarted() => WpfTestHost.RunAsync(async () =>
    {
        string path = Path.Combine(Path.GetTempPath(), $"chart-order-{Guid.NewGuid():N}.db");
        try
        {
            await RunProgramAsync(path, async (provider, _, chart) =>
            {
                chart.ReorderChannels(2, 0);
                var preferences = provider.GetRequiredService<MagnetometerSystem.Infrastructure.Services.IUserPreferencesService>();
                int[]? saved = null;
                for (var until = DateTime.UtcNow.AddSeconds(5); saved == null && DateTime.UtcNow < until; await Task.Delay(20))
                    saved = await preferences.GetPreferenceAsync<int[]>("ChartOrder");
                Assert.Equal([2, 0, 1], saved);
            });

            await RunProgramAsync(path, async (_, bus, chart) =>
            {
                for (var until = DateTime.UtcNow.AddSeconds(5); chart.ChannelConfigs[0].ChannelIndex != 2 && DateTime.UtcNow < until;)
                    await Task.Delay(20);
                Assert.Equal([2, 0, 1], chart.ChannelConfigs.Select(c => c.ChannelIndex));

                // 顺序只决定排列：每张图的名称、数值、颜色和统计仍对应自己的通道。
                chart.StopRenderTimer();
                var start = new DateTime(2020, 1, 1);
                for (int i = 0; i < 2; i++)
                    bus.PublishProcessedReading(new MagnetometerReading { Timestamp = start.AddSeconds(i), ChannelValues = [10 + i, 20 + i, 30 + i] });
                ChartFrame? frame = null;
                chart.FrameReady += f => frame = f;
                chart.IsMultiPlotMode = true;
                chart.RefreshPlot();
                Assert.Equal(["C (nT)", "A (nT)", "B (nT)"], frame!.Panels.Select(p => p.AxisLabel));
                Assert.Equal([31d, 11, 21], frame.Panels.Select(p => p.Curve!.Ys[^1]));
                var colors = ChannelDisplayConfig.CreateDefaults(3).Select(c => c.ParseColor()).ToArray();
                Assert.Equal([colors[2], colors[0], colors[1]], frame.Panels.Select(p => p.Curve!.Color!.Value));
                chart.IsMultiPlotMode = false;
                chart.RefreshPlot();
                Assert.Equal([("A (nT)", 11d), ("B (nT)", 21d), ("C (nT)", 31d)], frame.Curves.Select(c => (c.Legend!, c.Ys[^1])));
                Assert.Equal([("A", 10d), ("B", 20d), ("C", 30d)], chart.StatisticsRows.Select(r => (r.Name, r.Stats.Min)));
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    });

    /// <summary>相当于打开一次程序并开始采集：每次都是新的容器和视图模型，只有数据库文件是同一个。</summary>
    private static async Task RunProgramAsync(string path, Func<IServiceProvider, DataBus, RealtimeChartViewModel, Task> use)
    {
        var services = new ServiceCollection();
        App.ConfigureServices(services, () => false);
        services.AddSingleton(new DatabaseInitializer(path)); // 后注册的生效：不碰用户的数据库
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<DatabaseInitializer>().InitializeAsync();
        var bus = provider.GetRequiredService<DataBus>();
        var chart = provider.GetRequiredService<RealtimeChartViewModel>();
        bus.PublishAcquisitionStarted(new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 3,
            ChannelNamesOverride = ["A", "B", "C"], ChannelUnitsOverride = ["nT", "nT", "nT"],
        });
        await WpfTestHost.PumpAsync();
        try { await use(provider, bus, chart); }
        finally { bus.PublishAcquisitionStopped(); await WpfTestHost.PumpAsync(); }
    }
}
