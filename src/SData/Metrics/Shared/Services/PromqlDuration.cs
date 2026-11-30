using System.Globalization;

namespace SData.Metrics;

/// <summary>
/// 将 PromQL 表达式和 HTTP 步长使用的十进制时长转换为 TimeSpan.
/// </summary>
internal static class PromqlDuration
{
    internal static long GetUnitTicks(ReadOnlySpan<char> unit) => unit switch
    {
        "ms" => TimeSpan.TicksPerMillisecond,
        "s" => TimeSpan.TicksPerSecond,
        "m" => TimeSpan.TicksPerMinute,
        "h" => TimeSpan.TicksPerHour,
        "d" => TimeSpan.TicksPerDay,
        "w" => 7 * TimeSpan.TicksPerDay,
        "y" => 365 * TimeSpan.TicksPerDay,
        _ => 0,
    };

    internal static bool TryParse(ReadOnlySpan<char> text, long unitTicks, NumberStyles styles, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (unitTicks <= 0
            || !decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out var value)
            || value < 0
            || value >= (decimal)(long.MaxValue / unitTicks) + 1)
        {
            return false;
        }

        // 先用整单位上界排除极大值，乘法保持在 decimal 范围内，再精确核对 tick 边界。
        var ticks = value * unitTicks;
        if (ticks > long.MaxValue)
        {
            return false;
        }

        duration = TimeSpan.FromTicks((long)ticks);
        return true;
    }
}
