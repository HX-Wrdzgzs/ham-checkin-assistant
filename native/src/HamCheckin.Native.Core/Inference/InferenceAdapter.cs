using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.Core.Inference;

/// <summary>
/// 推理结果 → 规则引擎契约 <see cref="ParseResult"/> 的纯映射。规则引擎不依赖推理服务，
/// 只有这一处单向适配，好让 UI 预览能在「规则结果 / 模型结果」之间切换。
/// </summary>
public static class InferenceAdapter
{
    public static ParseResult ToParseResult(InferenceResult result, string rawText)
    {
        ArgumentNullException.ThrowIfNull(result);

        return new ParseResult(
            rawText ?? string.Empty,
            Array.Empty<string>(),
            ToField(result, TrainingFieldNames.Callsign),
            ToField(result, TrainingFieldNames.Qth),
            ToField(result, TrainingFieldNames.Device),
            ToField(result, TrainingFieldNames.Antenna),
            ToField(result, TrainingFieldNames.Power),
            ToField(result, TrainingFieldNames.Signal),
            result.Unmatched);
    }

    private static ParseField ToField(InferenceResult result, string name) =>
        result.Fields.TryGetValue(name, out var field)
            ? new ParseField(field.Value, field.Source, field.Confidence, field.Raw, field.Candidates)
            : ParseField.Empty;
}
