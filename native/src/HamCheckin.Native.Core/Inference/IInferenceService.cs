namespace HamCheckin.Native.Core.Inference;

/// <summary>
/// 推理服务的唯一入口。规则引擎与 checkins 提交路径都不依赖它（单向依赖），
/// 调用方必须先查 <see cref="IsAvailable"/>，false 时不得展示任何「AI 已识别」文案。
/// </summary>
public interface IInferenceService
{
    string ModelVersion { get; }

    bool IsAvailable { get; }

    Task<InferenceResult> ParseAsync(
        InferenceRequest request,
        CancellationToken cancellationToken = default);
}
