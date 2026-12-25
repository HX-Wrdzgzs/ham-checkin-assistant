namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 库内文本列与枚举的唯一样式。CHECK 约束写的是英文字面量，读写都过这一处，
/// 避免某处手写 'retry_wait' 而另一处写 'retryWait'。
/// </summary>
internal static class TrainingEnumText
{
    internal static string Format(TrainingOrigin value) => value switch
    {
        TrainingOrigin.Rule => "rule",
        TrainingOrigin.Manual => "manual",
        TrainingOrigin.New => "new",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "未知训练样本来源。")
    };

    internal static TrainingOrigin ParseOrigin(string? value) => value switch
    {
        "rule" => TrainingOrigin.Rule,
        "manual" => TrainingOrigin.Manual,
        "new" => TrainingOrigin.New,
        _ => throw new InvalidDataException($"未知训练样本 origin：{value}。")
    };

    internal static string Format(TrainingInputChannel value) => value switch
    {
        TrainingInputChannel.Keyboard => "keyboard",
        TrainingInputChannel.Speech => "speech",
        TrainingInputChannel.Import => "import",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "未知训练输入通道。")
    };

    internal static TrainingInputChannel ParseInputChannel(string? value) => value switch
    {
        "keyboard" => TrainingInputChannel.Keyboard,
        "speech" => TrainingInputChannel.Speech,
        "import" => TrainingInputChannel.Import,
        _ => throw new InvalidDataException($"未知训练输入通道：{value}。")
    };

    internal static string Format(TrainingNoteOrigin value) => value switch
    {
        TrainingNoteOrigin.None => "none",
        TrainingNoteOrigin.Unmatched => "unmatched",
        TrainingNoteOrigin.Manual => "manual",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "未知备注来源。")
    };

    internal static TrainingNoteOrigin ParseNoteOrigin(string? value) => value switch
    {
        "none" => TrainingNoteOrigin.None,
        "unmatched" => TrainingNoteOrigin.Unmatched,
        "manual" => TrainingNoteOrigin.Manual,
        _ => throw new InvalidDataException($"未知备注来源：{value}。")
    };

    internal static string Format(TrainingEditOrigin value) => value switch
    {
        TrainingEditOrigin.Manual => "manual",
        TrainingEditOrigin.Profile => "profile",
        TrainingEditOrigin.History => "history",
        TrainingEditOrigin.RuleFix => "rule_fix",
        TrainingEditOrigin.Undo => "undo",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "未知字段修正来源。")
    };

    internal static TrainingEditOrigin ParseEditOrigin(string? value) => value switch
    {
        "manual" => TrainingEditOrigin.Manual,
        "profile" => TrainingEditOrigin.Profile,
        "history" => TrainingEditOrigin.History,
        "rule_fix" => TrainingEditOrigin.RuleFix,
        "undo" => TrainingEditOrigin.Undo,
        _ => throw new InvalidDataException($"未知字段修正来源：{value}。")
    };

    internal static string Format(TrainingUploadState value) => value switch
    {
        TrainingUploadState.NotQueued => "not_queued",
        TrainingUploadState.Queued => "queued",
        TrainingUploadState.Uploading => "uploading",
        TrainingUploadState.RetryWait => "retry_wait",
        TrainingUploadState.Accepted => "accepted",
        TrainingUploadState.Duplicate => "duplicate",
        TrainingUploadState.Rejected => "rejected",
        TrainingUploadState.Blocked => "blocked",
        TrainingUploadState.Withdrawn => "withdrawn",
        TrainingUploadState.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "未知上传状态。")
    };

    internal static TrainingUploadState ParseUploadState(string? value) => value switch
    {
        "not_queued" => TrainingUploadState.NotQueued,
        "queued" => TrainingUploadState.Queued,
        "uploading" => TrainingUploadState.Uploading,
        "retry_wait" => TrainingUploadState.RetryWait,
        "accepted" => TrainingUploadState.Accepted,
        "duplicate" => TrainingUploadState.Duplicate,
        "rejected" => TrainingUploadState.Rejected,
        "blocked" => TrainingUploadState.Blocked,
        "withdrawn" => TrainingUploadState.Withdrawn,
        "failed" => TrainingUploadState.Failed,
        _ => throw new InvalidDataException($"未知上传状态：{value}。")
    };
}
