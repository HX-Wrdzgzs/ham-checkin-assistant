using System.Text.RegularExpressions;

namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 上传前打码（契约 §6）：纯函数、不依赖 WPF、可单测。
/// 只处理自由文本（原始输入、未识别原文、备注）；结构化字段由白名单负责。
/// </summary>
public static partial class TrainingPrivacyFilter
{
    public const string RedactionMarker = "<redacted>";

    /// <summary>自由文本长度上限，打码之后再截断（先遮再切，避免把号码切成半截残留）。</summary>
    public const int MaxFreeTextLength = 120;

    /// <summary>给单段自由文本打码；整段都是敏感信息时返回空串。</summary>
    public static string RedactText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var redacted = IdCardPattern().Replace(value, RedactionMarker);
        redacted = MobilePattern().Replace(redacted, RedactionMarker);
        redacted = InstantMessagePattern().Replace(redacted, RedactionMarker);
        redacted = EmailPattern().Replace(redacted, RedactionMarker);
        if (redacted.Length > MaxFreeTextLength)
        {
            redacted = Truncate(redacted, MaxFreeTextLength);
        }

        // 整段被替换：只剩占位符（可能带空白），按契约置空而不是留一个 <redacted>。
        return string.Equals(redacted.Trim(), RedactionMarker, StringComparison.Ordinal)
            ? string.Empty
            : redacted;
    }

    /// <summary>
    /// 生成可上传形态的样本：原始输入、tokens、未识别原文、备注、修正明细的
    /// 旧/新值、解析原文与候选全部走同一个打码器，并给出 noteRedacted 标记。
    /// <see cref="TrainingSample.RawInputAvailable"/> 为 false 时仍然保持空串，绝不补写。
    /// 只产出上传副本，数据库里的本地行不动。返回样本的
    /// <see cref="TrainingSample.ContentHash"/> 就是上传体该用的幂等键
    /// （本地列存的是未打码形态，两者不可混用）。
    /// </summary>
    public static (TrainingSample Sample, bool NoteRedacted) RedactForUpload(TrainingSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        var originalNote = sample.Final.TryGetValue(TrainingFieldNames.Note, out var noteValue)
            ? noteValue ?? string.Empty
            : string.Empty;
        var redactedNote = RedactText(originalNote);
        var noteRedacted = originalNote.Trim().Length > 0 && redactedNote.Length == 0;

        var final = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in TrainingFieldNames.Ordered)
        {
            final[field] = string.Equals(field, TrainingFieldNames.Note, StringComparison.Ordinal)
                ? redactedNote
                : sample.Final.TryGetValue(field, out var value) ? value ?? string.Empty : string.Empty;
        }

        var unmatched = new List<string>(sample.Unmatched.Count);
        foreach (var token in sample.Unmatched)
        {
            var redacted = RedactText(token);
            if (redacted.Length > 0)
            {
                unmatched.Add(redacted);
            }
        }

        // tokens 与 rawInput 同源，打码必须同步；整段被替换时保留占位符而不删除，
        // 让 tokens 长度与原文对齐（再次打码时占位符仍是占位符，保证幂等）。
        var tokens = new List<string>(sample.Tokens.Count);
        foreach (var token in sample.Tokens)
        {
            tokens.Add(RedactKeepingMarker(token));
        }

        // 修正明细与解析原文同样是自由文本：用户在编辑框里打过的号码会留在
        // OldValue/NewValue 里，规则解析的 Raw/Candidates 也是原始输入切片，
        // 漏掉任何一处都等于绕过打码承诺。Value/Source 是规范化字段值与来源标签，保留。
        var edits = new List<TrainingFieldEdit>(sample.Edits.Count);
        foreach (var edit in sample.Edits)
        {
            edits.Add(new TrainingFieldEdit(
                edit.Field,
                RedactText(edit.OldValue),
                RedactText(edit.NewValue),
                edit.EditOrigin,
                edit.OldSource,
                edit.NewSource,
                edit.AppliedAt));
        }

        var parsed = new Dictionary<string, ParseField>(StringComparer.Ordinal);
        foreach (var fieldName in TrainingFieldNames.Ordered)
        {
            if (!sample.Parsed.TryGetValue(fieldName, out var parsedField))
            {
                continue;
            }

            var candidates = new List<string>(parsedField.Candidates?.Count ?? 0);
            foreach (var candidate in parsedField.Candidates ?? Array.Empty<string>())
            {
                candidates.Add(RedactKeepingMarker(candidate));
            }

            parsed[fieldName] = new ParseField(
                parsedField.Value ?? string.Empty,
                parsedField.Source ?? string.Empty,
                parsedField.Confidence,
                RedactText(parsedField.Raw),
                candidates);
        }

        var redactedSample = sample with
        {
            RawInput = sample.RawInputAvailable ? RedactText(sample.RawInput) : string.Empty,
            Tokens = tokens,
            Unmatched = unmatched,
            Final = final,
            Edits = edits,
            Parsed = parsed
        };
        return (redactedSample, noteRedacted);
    }

    /// <summary>
    /// 数组元素用的打码：整段敏感时保留占位符而不是变成空串，
    /// 这样数组长度与原文对齐，且「占位符再打码仍是占位符」保证幂等。
    /// </summary>
    private static string RedactKeepingMarker(string? value)
    {
        var redacted = RedactText(value);
        return redacted.Length == 0 && !string.IsNullOrEmpty(value) ? RedactionMarker : redacted;
    }

    [GeneratedRegex(@"\d{17}[\dXx]", RegexOptions.CultureInvariant)]
    private static partial Regex IdCardPattern();

    [GeneratedRegex(@"(?<!\d)1[3-9]\d{9}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex MobilePattern();

    [GeneratedRegex(
        @"(qq|微信|vx|wx)[:：]?\s*[A-Za-z0-9_-]{5,20}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex InstantMessagePattern();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    private static string Truncate(string value, int maxLength)
    {
        var length = maxLength;
        // 不把代理对切成半个字符，否则导出的 JSON 里会出现替换符。
        if (length > 0 && char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        return value[..length];
    }
}
