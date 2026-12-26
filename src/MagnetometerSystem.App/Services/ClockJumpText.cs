using System.Globalization;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Core.Storage;

namespace MagnetometerSystem.App.Services;

/// <summary>会话详情中对采集途中电脑时间调整的说明；没有调整过时为空。</summary>
internal static class ClockJumpText
{
    private const int MaxShown = 3;

    public static string Describe(SessionInfo? session)
    {
        if (session is not { ClockJumps: { Count: > 0 } jumps }) return "";
        var shown = jumps.Take(MaxShown).Select(jump =>
        {
            var at = jump.AtUtc.ToLocalTime();
            var time = at.ToString(at.Date == session.StartedAt.Date ? "HH:mm:ss" : "MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return $"{time} {(jump.Change < TimeSpan.Zero ? "往回调" : "往前调")} {Amount(jump.Change)}";
        });
        return $"采集途中电脑时间调整过 {jumps.Count} 次：{string.Join("；", shown)}{(jumps.Count > MaxShown ? "……" : "")}，读数时间已保持连续";
    }

    private static string Amount(TimeSpan change)
    {
        var span = TimeSpan.FromSeconds(Math.Round(change.Duration().TotalSeconds));
        return string.Join(" ", new[] { (span.Days, "天"), (span.Hours, "小时"), (span.Minutes, "分"), (span.Seconds, "秒") }
            .Where(part => part.Item1 > 0).Select(part => $"{part.Item1} {part.Item2}"));
    }
}
