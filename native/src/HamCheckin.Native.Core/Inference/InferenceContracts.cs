namespace HamCheckin.Native.Core.Inference;

public enum InferenceMode
{
    FullParse,
    FieldCorrection,
    CallsignOnly
}

/// <summary>一次推理请求。语音通道用 <c>InputChannel = "speech"</c>，RawText 为 ASR 文本。</summary>
public sealed record InferenceRequest(
    string RawText,
    InferenceMode Mode = InferenceMode.FullParse,
    IReadOnlyList<string>? Fields = null,
    string InputChannel = "keyboard",
    string Locale = "zh-CN",
    int TimeoutMilliseconds = 1500);

public sealed record InferenceField(
    string Field,
    string Value,
    double Confidence,
    string Source,
    string Raw,
    IReadOnlyList<string> Candidates,
    bool NeedsReview)
{
    /// <summary>字段级人工复核阈值；单一常量化，别在实现里散落 0.7。</summary>
    public const double ReviewConfidenceThreshold = 0.7;

    /// <summary>字段级复核判定：置信度低于阈值，或有多个候选需要人挑。</summary>
    public static bool RequiresReview(double confidence, IReadOnlyList<string>? candidates) =>
        confidence < ReviewConfidenceThreshold || (candidates?.Count ?? 0) > 1;
}

/// <summary>
/// 推理结果。<see cref="IsUnknownCallsign"/> 为 true 时必须强制人工确认，
/// 禁止自动写入 checkins（契约 §7）。
/// </summary>
public sealed record InferenceResult(
    string Schema,
    string ModelVersion,
    IReadOnlyDictionary<string, InferenceField> Fields,
    IReadOnlyList<string> Unmatched,
    bool IsUnknownCallsign,
    double OverallConfidence,
    bool NeedsHumanReview,
    long ElapsedMilliseconds,
    string? ErrorCode = null)
{
    public const string ResultSchema = "hamcheckin.inference.result/1";

    public const string UnavailableErrorCode = "INFERENCE_UNAVAILABLE";

    public bool IsSuccess => ErrorCode is null;
}
