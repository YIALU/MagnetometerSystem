namespace MagnetometerSystem.Tests;

/// <summary>
/// 可控的时间源：<see cref="Advance"/> 同时推进电脑时间和计时（也等价于休眠），<see cref="Jump"/> 只改电脑时间，等价于调时钟，
/// <see cref="Suspend"/> 模拟线程在读取电脑时间前后被挂起。
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly object _lock = new();
    private readonly Queue<(TimeSpan Before, TimeSpan After)> _suspensions = new();
    private DateTimeOffset _wall = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
    private long _timestamp = TimeSpan.TicksPerDay;

    /// <summary>现在的电脑时间；测试自己读取，不触发 <see cref="Suspend"/>。</summary>
    public DateTime UtcNow { get { lock (_lock) return _wall.UtcDateTime; } }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_lock) return _timestamp; }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            var (before, after) = _suspensions.TryDequeue(out var next) ? next : default;
            Advance(before);
            var read = _wall;
            Advance(after);
            return read;
        }
    }

    public void Advance(TimeSpan time) { lock (_lock) { _wall += time; _timestamp += time.Ticks; } }
    public void Jump(TimeSpan time) { lock (_lock) _wall += time; }

    /// <summary>接下来的 <paramref name="times"/> 次读取电脑时间，每次在读取之前或之后挂起这么久。</summary>
    public void Suspend(TimeSpan before, TimeSpan after, int times = 1)
    {
        lock (_lock) for (int i = 0; i < times; i++) _suspensions.Enqueue((before, after));
    }
}

/// <summary>四种调时钟的情况，单位秒：没有跳变、小幅对时、往回调 8 小时、往前调 8 小时。</summary>
internal static class ClockJumps
{
    public const int None = 0, SmallSync = -1, Back = -8 * 3600, Forward = 8 * 3600;
}
