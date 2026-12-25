namespace HamCheckin.Native.Core.Inference;

/// <summary>
/// 本版本没有推理模型：明确报不可用，不伪装成功。UI 据此隐藏推理入口，
/// 录入热路径继续走规则引擎。
/// </summary>
public sealed class NullInferenceService : IInferenceService
{
    public string ModelVersion => "none";

    public bool IsAvailable => false;

    public Task<InferenceResult> ParseAsync(
        InferenceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(new InferenceResult(
            InferenceResult.ResultSchema,
            ModelVersion,
            new Dictionary<string, InferenceField>(StringComparer.Ordinal),
            Array.Empty<string>(),
            IsUnknownCallsign: false,
            OverallConfidence: 0,
            NeedsHumanReview: true,
            ElapsedMilliseconds: 0,
            ErrorCode: InferenceResult.UnavailableErrorCode));
    }
}
