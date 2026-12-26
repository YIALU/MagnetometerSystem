namespace MagnetometerSystem.Core.Services;

/// <summary>
/// 一次会话内的时间：起点取电脑时间，之后按不受调时钟影响的计时推算。电脑时间与推算值基本一致时直接用电脑时间；
/// 采集期间被调过时钟（例如往回调几小时）时用推算值，会话时长不会因此变成负数或多出几小时。
/// </summary>
public sealed class SessionClock
{
    private readonly TimeProvider _time;
    private readonly long _startTimestamp;

    public SessionClock(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        StartedUtc = _time.GetUtcNow().UtcDateTime;
        _startTimestamp = _time.GetTimestamp();
    }

    public DateTime StartedUtc { get; }

    private TimeSpan Elapsed => _time.GetElapsedTime(_startTimestamp);

    /// <summary>现在（UTC）。自动对时造成的小偏差（2 秒加已过时间的千分之一以内）不算调时钟，仍用电脑时间。</summary>
    public DateTime UtcNow
    {
        get
        {
            var wall = _time.GetUtcNow().UtcDateTime;
            var elapsed = Elapsed;
            var expected = StartedUtc + elapsed;
            return (wall - expected).Duration() <= TimeSpan.FromSeconds(2) + elapsed / 1000 ? wall : expected;
        }
    }

    /// <summary>电脑时间与推算值中较晚的一个；比它还晚的读数时间来自走得更快的设备时钟。</summary>
    public DateTime LatestUtc
    {
        get
        {
            var wall = _time.GetUtcNow().UtcDateTime;
            var expected = StartedUtc + Elapsed;
            return wall > expected ? wall : expected;
        }
    }
}
