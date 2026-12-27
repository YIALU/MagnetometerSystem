using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Communication;

/// <summary>
/// 设备连接抽象接口
/// </summary>
public interface IDeviceConnection : IAsyncDisposable
{
    /// <summary>收到原始数据时触发</summary>
    event EventHandler<byte[]> DataReceived;

    /// <summary>发生通信错误时触发</summary>
    event EventHandler<string> ErrorOccurred;

    /// <summary>连接状态变化时触发</summary>
    event EventHandler<bool> ConnectionStateChanged;

    /// <summary>
    /// 按读取顺序界定连续字节流，首块之前为 true，最后一次 DataReceived 返回后为 false。
    /// 自动重连开始新段。连接状态通知可早于尾块，不能拿来划分段。旧连接实现默认不提供段界。
    /// </summary>
    event EventHandler<bool>? ReceiveSegmentChanged { add { } remove { } }

    /// <summary>当前是否已连接</summary>
    bool IsConnected { get; }

    /// <summary>连接配置</summary>
    ConnectionConfig Config { get; }

    /// <summary>异步连接设备</summary>
    Task ConnectAsync(CancellationToken ct = default);

    /// <summary>异步断开设备</summary>
    Task DisconnectAsync();

    /// <summary>异步发送数据（用于发送命令到设备）</summary>
    Task SendAsync(byte[] data, CancellationToken ct = default);
}
