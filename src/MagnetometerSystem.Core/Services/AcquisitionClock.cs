namespace MagnetometerSystem.Core.Services;

/// <summary>采集途中发现电脑时钟被调过。</summary>
/// <param name="AtUtc">发现的时刻，按读数时间（UTC）。</param>
/// <param name="Change">调整量：往前调为正，往回调为负。</param>
public readonly record struct ClockJump(DateTime AtUtc, TimeSpan Change);

/// <summary>一个进行中的会话。会话结束或没有建成时释放；重复释放无害。</summary>
public sealed class ClockSession : IDisposable
{
    private readonly AcquisitionClock _clock;

    internal ClockSession(AcquisitionClock clock, DateTime startedUtc, long startedTimestamp) =>
        (_clock, StartedUtc, StartedTimestamp) = (clock, startedUtc, startedTimestamp);

    /// <summary>会话开始时间（UTC）。</summary>
    public DateTime StartedUtc { get; }
    internal long StartedTimestamp { get; }
    internal List<ClockJump> Found { get; } = [];

    /// <summary>
    /// 会话期间发现的跳变，按先后排列，释放之后仍可读取。从时钟取到时间之前，它依据的跳变已经在这里。
    /// </summary>
    public IReadOnlyList<ClockJump> Jumps => _clock.JumpsOf(this);

    public void Dispose() => _clock.End(this);
}

/// <summary>
/// 采集用的时间：给读数打时间，以及任何要与读数时间比较的“现在”，都从这里取。
/// 会话进行中等于系统时间减去已累计的跳变量，电脑时钟被调过时读数时间保持连续；没有跳变，或没有会话时，就是系统时间。
/// 只比较 UTC，改时区和夏令时切换不算跳变。可以跨线程使用。
/// </summary>
public sealed class AcquisitionClock(TimeProvider? time = null)
{
    /// <summary>读系统时间前后两次计时最多相差多少；超过说明线程中途被挂起，重读。</summary>
    private static readonly TimeSpan MaxReadGap = TimeSpan.FromMilliseconds(20);
    private const int MaxReads = 5;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly List<ClockSession> _sessions = [];
    private DateTime _lastSystemUtc;
    private long _lastTimestamp;
    private TimeSpan _lastGap;
    private TimeSpan _shift;

    /// <summary>
    /// 会话进行中发现一次跳变。在取时间的线程上触发（可能是接收线程），订阅者不能阻塞；异常只记录，不影响取时间。
    /// </summary>
    public event Action<ClockJump>? Jumped;

    /// <summary>现在（UTC）。</summary>
    public DateTime UtcNow
    {
        get
        {
            ClockJump? jump;
            DateTime now;
            lock (_gate) now = Read(out jump);
            Notify(jump);
            return now;
        }
    }

    /// <summary>现在（本地时间）。没有跳变时与 <see cref="DateTime.Now"/> 相同，包括夏令时重叠一小时的标志。</summary>
    public DateTime Now => UtcNow.ToLocalTime();

    /// <summary>不减去跳变量的系统时间（UTC）。用于与采集无关、不能受进行中的会话影响的地方。</summary>
    public DateTime SystemUtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>检查一次跳变。读数很久才来一条时由定时器调用：间隔短，容差就小，发生时间也记得准。</summary>
    public void Check() => _ = UtcNow;

    /// <summary>
    /// 开始一个会话，释放返回值表示结束（保存完成）。没有其他会话在进行时，之前累计的跳变量归零，新会话从现在的系统时间开始；自动重连不经过这里，跳变量保留。
    /// </summary>
    public ClockSession BeginSession()
    {
        ClockJump? jump = null;
        ClockSession session;
        lock (_gate)
        {
            if (_sessions.Count == 0)
            {
                _shift = TimeSpan.Zero;
                (_lastSystemUtc, _lastTimestamp, _lastGap) = Sample();
                session = new ClockSession(this, _lastSystemUtc, _lastTimestamp);
            }
            else
            {
                var now = Read(out jump);
                session = new ClockSession(this, now, _time.GetTimestamp());
            }
            _sessions.Add(session);
        }
        Notify(jump);
        return session;
    }

    /// <summary>最后一个会话结束后恢复为系统时间。</summary>
    internal void End(ClockSession session) { lock (_gate) _sessions.Remove(session); }

    internal IReadOnlyList<ClockJump> JumpsOf(ClockSession session) { lock (_gate) return session.Found.Count == 0 ? [] : session.Found.ToArray(); }

    /// <summary>
    /// 现在，与会话开始加上已过时间，取较晚的一个。小幅对时往回一两秒时，之前的读数仍不晚于它；
    /// 比它还晚的读数时间来自走得更快的设备时钟。
    /// </summary>
    public DateTime LatestUtc(ClockSession session)
    {
        var now = UtcNow;
        var expected = session.StartedUtc + _time.GetElapsedTime(session.StartedTimestamp);
        return now > expected ? now : expected;
    }

    /// <summary>调用方持有锁。</summary>
    private DateTime Read(out ClockJump? jump)
    {
        jump = null;
        if (_sessions.Count == 0) return _time.GetUtcNow().UtcDateTime;
        var (system, timestamp, gap) = Sample();
        // 每次重读都被打断，系统时间和计时对不上：不判断，从上一次检查推算，下一次可靠时再判断。
        if (gap > MaxReadGap) return _lastSystemUtc + _time.GetElapsedTime(_lastTimestamp) - _shift;
        // 与上一次检查比，不与会话开始比：容差不会随采集时间越放越大。容差以内是自动对时或计时误差，照常跟随系统时间。
        // 计时包含电脑休眠的时间，休眠后两者仍一致。
        var elapsed = _time.GetElapsedTime(_lastTimestamp, timestamp);
        var change = system - _lastSystemUtc - elapsed;
        if (change.Duration() > TimeSpan.FromSeconds(2) + elapsed / 1000 + _lastGap + gap)
        {
            _shift += change;
            jump = new ClockJump(system - _shift, change);
            foreach (var session in _sessions) session.Found.Add(jump.Value);
        }
        (_lastSystemUtc, _lastTimestamp, _lastGap) = (system, timestamp, gap);
        return system - _shift;
    }

    /// <summary>读一次系统时间和对应的计时；重读几次仍被打断时，取间隔最短的一次；会话开始时只能用它，间隔计入下一次比较的容差。</summary>
    private (DateTime SystemUtc, long Timestamp, TimeSpan Gap) Sample()
    {
        (DateTime SystemUtc, long Timestamp, TimeSpan Gap) best = default;
        for (int i = 0; i < MaxReads; i++)
        {
            var before = _time.GetTimestamp();
            var system = _time.GetUtcNow().UtcDateTime;
            var gap = _time.GetElapsedTime(before);
            if (i == 0 || gap < best.Gap) best = (system, before, gap);
            if (gap <= MaxReadGap) break;
        }
        return best;
    }

    private void Notify(ClockJump? jump)
    {
        if (jump is not { } found || Jumped is not { } handlers) return;
        foreach (Action<ClockJump> handler in handlers.GetInvocationList())
        {
            try { handler(found); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError($"时钟跳变订阅者异常: {ex}"); }
        }
    }
}
