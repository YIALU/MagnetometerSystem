namespace MagnetometerSystem.Tests;

/// <summary>可控的时间源：<see cref="Advance"/> 同时推进电脑时间和计时，<see cref="Jump"/> 只改电脑时间，等价于调时钟。</summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly object _lock = new();
    private DateTimeOffset _wall = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
    private long _timestamp = TimeSpan.TicksPerDay;

    public DateTime UtcNow => GetUtcNow().UtcDateTime;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override DateTimeOffset GetUtcNow() { lock (_lock) return _wall; }
    public override long GetTimestamp() { lock (_lock) return _timestamp; }
    public void Advance(TimeSpan time) { lock (_lock) { _wall += time; _timestamp += time.Ticks; } }
    public void Jump(TimeSpan time) { lock (_lock) _wall += time; }
}

/// <summary>四种调时钟的情况，单位秒：没有跳变、小幅对时、往回调 8 小时、往前调 8 小时。</summary>
internal static class ClockJumps
{
    public const int None = 0, SmallSync = -1, Back = -8 * 3600, Forward = 8 * 3600;
}
