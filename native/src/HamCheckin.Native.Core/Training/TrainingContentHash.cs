using System.Security.Cryptography;
using System.Text;

namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 去重幂等哈希（契约 §4）：SHA-256(UTF-8(parts.join("\u001F")))，小写十六进制。
/// parts 只含字符串字段，绝不含 confidence 之类浮点与 JSON 键序，否则 .NET 与 Worker
/// 各自规范化后必然对不上。服务端按同一串重算，不等即 422 CONTENT_HASH_MISMATCH。
/// </summary>
internal static class TrainingContentHash
{
    private const char PartSeparator = '\u001F';

    internal static string Compute(TrainingSample sample)
    {
        var fields = TrainingFieldNames.Ordered;
        var parts = new string[7 + fields.Count];
        parts[0] = TrainingSampleJson.SampleSchema;
        parts[1] = sample.CreatedAt;
        parts[2] = TrainingEnumText.Format(sample.Origin);
        parts[3] = sample.Confirmed ? "1" : "0";
        parts[4] = sample.ParserVersion;
        parts[5] = sample.RawInputAvailable ? "1" : "0";
        parts[6] = sample.RawInput;
        for (var index = 0; index < fields.Count; index++)
        {
            parts[7 + index] = sample.Final.TryGetValue(fields[index], out var value)
                ? value ?? string.Empty
                : string.Empty;
        }

        var payload = string.Join(PartSeparator, parts);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
    }
}
