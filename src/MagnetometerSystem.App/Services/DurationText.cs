namespace MagnetometerSystem.App.Services;

/// <summary>会话时长的显示：不足一小时为“分:秒”，否则为“时:分:秒”；结束早于开始的旧会话带负号。</summary>
internal static class DurationText
{
    public static string Format(TimeSpan span)
    {
        var sign = span <= TimeSpan.FromSeconds(-1) ? "-" : "";
        span = span.Duration();
        return sign + (span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span:mm\\:ss}" : span.ToString(@"mm\:ss"));
    }
}
