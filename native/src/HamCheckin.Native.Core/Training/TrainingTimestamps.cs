using System.Globalization;

namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 训练层的统一时间形态：ISO-8601 UTC、秒精度、固定宽度。
/// 固定宽度让 next_attempt_at / last_attempt_at 可以直接按字符串比较，
/// 不必为每次队列判定再解析回 DateTime。
/// </summary>
internal static class TrainingTimestamps
{
    private const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    internal static string FormatUtc(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(UtcFormat, CultureInfo.InvariantCulture);
}
