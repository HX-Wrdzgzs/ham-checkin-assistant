namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 上传状态集合（契约 §5）。<see cref="NotQueued"/> 不是库里的一行——缺行即未排队。
/// </summary>
public enum TrainingUploadState
{
    NotQueued,
    Queued,
    Uploading,
    RetryWait,
    Accepted,
    Duplicate,
    Rejected,
    Blocked,
    Withdrawn,
    Failed
}

/// <summary>
/// 队列行快照。撤回必须优先用 <see cref="ServerSampleId"/>：样本上传后再被编辑会让
/// 打码 contentHash 变化，旧 hash 在服务端已不存在，按 hash 撤回会静默失败。
/// 读不到队列行时返回 null，等价于 <see cref="TrainingUploadState.NotQueued"/>，本类型不会承载该值。
/// </summary>
public sealed record TrainingUploadRecord(
    string SampleId,
    TrainingUploadState State,
    string ServerSampleId,
    int Attempts,
    string LastError,
    string NextAttemptAt);

/// <summary>worker 取到的一批里的一条：样本本体 + 这一轮的尝试次数。</summary>
public sealed record TrainingUploadClaim(TrainingSample Sample, int Attempts);

/// <summary>
/// 服务端对单条样本的处理结论。<see cref="Status"/> 只接受
/// <see cref="TrainingUploadState.Accepted"/> / <see cref="TrainingUploadState.Duplicate"/> /
/// <see cref="TrainingUploadState.Rejected"/> / <see cref="TrainingUploadState.Blocked"/> /
/// <see cref="TrainingUploadState.RetryWait"/>（网络错误、408、429、5xx）。
/// </summary>
public sealed record TrainingUploadOutcome(
    string SampleId,
    TrainingUploadState Status,
    string ServerSampleId = "",
    string ErrorCode = "",
    string Error = "");

/// <summary>
/// 状态机的唯一判定处：合法迁移以白名单校验，非法迁移抛
/// <see cref="InvalidOperationException"/>，不做静默纠正。
/// </summary>
internal static class TrainingUploadPolicy
{
    /// <summary>最多 8 次尝试，用尽转 failed，之后只能手动「重试全部」。</summary>
    internal const int MaxAttempts = 8;

    /// <summary>uploading 超过该时长视为崩溃残留，启动时回退到 retry_wait。</summary>
    internal static readonly TimeSpan StaleUploadTimeout = TimeSpan.FromSeconds(120);

    private static readonly HashSet<(TrainingUploadState From, TrainingUploadState To)> Allowed =
    [
        (TrainingUploadState.NotQueued, TrainingUploadState.Queued),
        (TrainingUploadState.Queued, TrainingUploadState.Uploading),
        (TrainingUploadState.Queued, TrainingUploadState.Withdrawn),
        (TrainingUploadState.Queued, TrainingUploadState.NotQueued),
        (TrainingUploadState.Uploading, TrainingUploadState.Accepted),
        (TrainingUploadState.Uploading, TrainingUploadState.Duplicate),
        (TrainingUploadState.Uploading, TrainingUploadState.RetryWait),
        (TrainingUploadState.Uploading, TrainingUploadState.Rejected),
        (TrainingUploadState.Uploading, TrainingUploadState.Blocked),
        (TrainingUploadState.Uploading, TrainingUploadState.NotQueued),
        (TrainingUploadState.RetryWait, TrainingUploadState.Queued),
        (TrainingUploadState.RetryWait, TrainingUploadState.Failed),
        (TrainingUploadState.RetryWait, TrainingUploadState.Withdrawn),
        (TrainingUploadState.RetryWait, TrainingUploadState.NotQueued),
        (TrainingUploadState.Accepted, TrainingUploadState.Withdrawn),
        (TrainingUploadState.Accepted, TrainingUploadState.Rejected),
        (TrainingUploadState.Duplicate, TrainingUploadState.Withdrawn),
        (TrainingUploadState.Duplicate, TrainingUploadState.Rejected),
        (TrainingUploadState.Rejected, TrainingUploadState.Withdrawn),
        (TrainingUploadState.Failed, TrainingUploadState.Withdrawn),
        (TrainingUploadState.Failed, TrainingUploadState.Queued)
    ];

    /// <summary>关闭贡献时清掉的行：pending 态直接消失，不调服务端。</summary>
    internal static readonly TrainingUploadState[] PendingStates =
    [
        TrainingUploadState.Queued,
        TrainingUploadState.Uploading,
        TrainingUploadState.RetryWait
    ];

    internal static void Ensure(TrainingUploadState from, TrainingUploadState to)
    {
        if (!Allowed.Contains((from, to)))
        {
            throw new InvalidOperationException(
                $"训练上传状态非法迁移：{TrainingEnumText.Format(from)} → {TrainingEnumText.Format(to)}。");
        }
    }
}

/// <summary>
/// 指数退避（契约 §4）：delay = min(2^n × 2s, 300s) × 抖动(0.8~1.2)，n 从 0 起。
/// attempts 是「已经在途/已完成的尝试次数」，减 1 得到 n，于是第一次重试等约 2 秒。
/// </summary>
internal static class TrainingUploadBackoff
{
    internal static TimeSpan NextDelay(int attempts, double jitter)
    {
        var exponent = Math.Max(0, attempts - 1);
        var seconds = Math.Min(Math.Pow(2, exponent) * 2, 300);
        return TimeSpan.FromSeconds(seconds * jitter);
    }

    /// <summary>0.8~1.2 之间的抖动，避免多台客户端同一秒重试撞限流。</summary>
    internal static double NextJitter() => 0.8 + (Random.Shared.NextDouble() * 0.4);
}
