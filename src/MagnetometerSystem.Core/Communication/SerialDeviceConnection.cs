using System.IO.Ports;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Core.Communication;

/// <summary>串口接收、写出及关闭共享 I/O 锁，避免关闭后访问端口或帧交错。</summary>
public sealed class SerialDeviceConnection : IDeviceConnection
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _ioGate = new();
    private readonly object _receiveGate = new();
    private Func<byte[]?>? _deferredRead;
    private SerialPort? _serialPort;
    private bool _disposed;
    public event EventHandler<byte[]>? DataReceived;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler<bool>? ConnectionStateChanged;
    public event EventHandler<bool>? ReceiveSegmentChanged;
    public bool IsConnected { get { lock (_ioGate) return _serialPort?.IsOpen == true; } }
    public ConnectionConfig Config { get; }
    public SerialDeviceConnection(ConnectionConfig config) => Config = config ?? throw new ArgumentNullException(nameof(config));

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsConnected) return;
            if (_serialPort != null) await CloseAsync().ConfigureAwait(false);
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var port = new SerialPort
                {
                    PortName = Config.PortName, BaudRate = Config.BaudRate, DataBits = Config.DataBits,
                    StopBits = Config.StopBits switch { 1 => System.IO.Ports.StopBits.One, 1.5 => System.IO.Ports.StopBits.OnePointFive, 2 => System.IO.Ports.StopBits.Two, _ => throw new ArgumentException("停止位无效") },
                    Parity = Enum.TryParse<Parity>(Config.Parity, true, out var parity) ? parity : throw new ArgumentException("串口校验位无效"),
                    ReadBufferSize = 65536, ReceivedBytesThreshold = 1,
                    ReadTimeout = 1000, WriteTimeout = Config.SendTimeoutMs,
                };
                OpenAndStartReceiving(port, port.Open);
            }, ct).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    internal void OpenAndStartReceiving(SerialPort port, Action open)
    {
        try
        {
            lock (_receiveGate)
            {
                _deferredRead = null;
                lock (_ioGate)
                {
                    port.DataReceived += OnSerialDataReceived;
                    port.ErrorReceived += OnSerialErrorReceived;
                    open();
                    _serialPort = port;
                }
                Raise(ReceiveSegmentChanged, true);
                Raise(ConnectionStateChanged, true);
                // Open 时设备可能已经送来首块，主动检查一次，不等下一个串口事件。
                DrainReads(() => ReadAvailable(port));
            }
        }
        catch
        {
            lock (_ioGate) _serialPort = null;
            port.DataReceived -= OnSerialDataReceived;
            port.ErrorReceived -= OnSerialErrorReceived;
            port.Dispose();
            throw;
        }
    }

    private void OnSerialDataReceived(object sender, SerialDataReceivedEventArgs args) =>
        ReadAndPublishData(() => ReadAvailable(sender));

    private byte[]? ReadAvailable(object sender)
    {
        var port = _serialPort;
        if (!ReferenceEquals(sender, port) || port?.IsOpen != true) return null;
        int count = port.BytesToRead;
        if (count == 0) return null;
        var data = new byte[count];
        int read = port.Read(data, 0, data.Length);
        return read > 0 ? (read == data.Length ? data : data[..read]) : null;
    }

    // 串行化的是读取到通知返回的整个过程。上层按通知顺序编号和取时；
    // 若只锁读取，两次回调可以读完后倒序通知。I/O 锁仍只保护端口操作。
    private void ReadAndPublishData(Func<byte[]?> readAvailable)
    {
        if (Monitor.IsEntered(_receiveGate))
        {
            // 同线程重入只合并可读通知，尚未读取任何字节。每次按 BytesToRead 读取当前积压。
            _deferredRead = readAvailable;
            return;
        }
        lock (_receiveGate) DrainReads(readAvailable);
    }

    private void DrainReads(Func<byte[]?> readAvailable)
    {
        while (true)
        {
            try
            {
                byte[]? data;
                lock (_ioGate) data = readAvailable();
                if (data is { Length: > 0 }) Raise(DataReceived, data);
            }
            catch (Exception ex)
            {
                // 读错没有关闭端口。后续收到的字节仍在本段内。
                Raise(ErrorOccurred, $"串口读取失败: {ex.Message}");
                Raise(ConnectionStateChanged, false);
            }
            if (_deferredRead is not { } next) return;
            _deferredRead = null;
            readAvailable = next;
        }
    }

    private void OnSerialErrorReceived(object sender, SerialErrorReceivedEventArgs args) => Raise(ErrorOccurred, $"串口硬件错误: {args.EventType}");

    public Task SendAsync(byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        SerialPort? requestedPort;
        lock (_ioGate) requestedPort = _serialPort;
        return Task.Run(() =>
        {
            lock (_ioGate)
            {
                ct.ThrowIfCancellationRequested();
                if (requestedPort is null || !ReferenceEquals(requestedPort, _serialPort) || !requestedPort.IsOpen)
                    throw new InvalidOperationException("串口未连接或连接已改变");
                requestedPort.Write(data, 0, data.Length);
            }
        }, ct);
    }

    public async Task DisconnectAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await CloseAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task CloseAsync()
    {
        SerialPort? port;
        lock (_ioGate)
        {
            port = _serialPort;
            _serialPort = null;
            if (port != null)
            {
                port.DataReceived -= OnSerialDataReceived;
                port.ErrorReceived -= OnSerialErrorReceived;
            }
        }
        // SerialPort.Close 等待内部事件完成，不能持有事件也需要的 I/O 锁。
        if (port != null)
        {
            await Task.Run(() =>
            {
                try { port.Dispose(); }
                finally
                {
                    // 先脱离端口再等已经读到的最后一次通知返回，不依赖驱动等待托管回调。
                    lock (_receiveGate) Raise(ReceiveSegmentChanged, false);
                }
            }).ConfigureAwait(false);
        }
        Raise(ConnectionStateChanged, false);
    }

    private void Raise<T>(EventHandler<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
            try { handler(this, value); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError($"串口事件处理失败: {ex}"); }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await CloseAsync().ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
        GC.SuppressFinalize(this);
    }
    public static string[] GetAvailablePorts() => SerialPort.GetPortNames();
}
