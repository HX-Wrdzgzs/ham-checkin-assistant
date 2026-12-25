namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 样本来源三态（契约 §2）：规则解析被采纳、无原文人工输入、有原文但规则全空后人工新建。
/// </summary>
public enum TrainingOrigin
{
    Rule,
    Manual,
    New
}

public enum TrainingInputChannel
{
    Keyboard,
    Speech,
    Import
}

/// <summary>备注值的来源；产品当前没有备注输入框，所以只可能是未识别 token 转正或人工补填。</summary>
public enum TrainingNoteOrigin
{
    None,
    Unmatched,
    Manual
}

public enum TrainingEditOrigin
{
    Manual,
    Profile,
    History,
    RuleFix,
    Undo
}

/// <summary>
/// 七字段固定序。JSONL、parsed/final 比对、打码与上传白名单都按这一份顺序，
/// 不再在别处各自排一遍，避免客户端与服务端字段序漂移。
/// </summary>
public static class TrainingFieldNames
{
    public const string Callsign = "callsign";
    public const string Qth = "qth";
    public const string Device = "device";
    public const string Antenna = "antenna";
    public const string Power = "power";
    public const string Signal = "signal";
    public const string Note = "note";

    public static IReadOnlyList<string> Ordered { get; } =
        [Callsign, Qth, Device, Antenna, Power, Signal, Note];

    public static bool IsKnown(string? field) =>
        field is not null && Ordered.Contains(field, StringComparer.Ordinal);
}

/// <summary>一次字段修正。只保留上传白名单允许的列，未识别前后的差异列留在库内不外传。</summary>
public sealed record TrainingFieldEdit
{
    public TrainingFieldEdit(
        string field,
        string oldValue,
        string newValue,
        TrainingEditOrigin editOrigin,
        string oldSource = "",
        string newSource = "",
        string appliedAt = "")
    {
        if (!TrainingFieldNames.IsKnown(field))
        {
            throw new ArgumentException($"未知训练字段：{field}。", nameof(field));
        }

        Field = field;
        OldValue = oldValue ?? string.Empty;
        NewValue = newValue ?? string.Empty;
        EditOrigin = editOrigin;
        OldSource = oldSource ?? string.Empty;
        NewSource = newSource ?? string.Empty;
        AppliedAt = appliedAt ?? string.Empty;
    }

    public string Field { get; init; }

    public string OldValue { get; init; }

    public string NewValue { get; init; }

    public TrainingEditOrigin EditOrigin { get; init; }

    public string OldSource { get; init; }

    public string NewSource { get; init; }

    public string AppliedAt { get; init; }
}

/// <summary>
/// 一条训练样本（契约 §2 canonical 形态）。<see cref="ChangedFields"/> 与
/// <see cref="ContentHash"/> 由其它字段推导，不单独存储以免两份真相互相打脸。
/// </summary>
public sealed record TrainingSample
{
    public TrainingSample(
        string sampleId,
        long sessionId,
        long? checkinId,
        string createdAt,
        TrainingOrigin origin,
        bool confirmed,
        bool rawInputAvailable,
        string rawInput,
        TrainingInputChannel inputChannel,
        IReadOnlyList<string> tokens,
        IReadOnlyList<string> unmatched,
        string parserVersion,
        TrainingNoteOrigin noteOrigin,
        IReadOnlyDictionary<string, ParseField> parsed,
        IReadOnlyDictionary<string, string> final,
        string confirmedAt = "",
        IReadOnlyList<TrainingFieldEdit>? edits = null)
    {
        if (string.IsNullOrWhiteSpace(sampleId))
        {
            throw new ArgumentException("训练样本必须带 sampleId。", nameof(sampleId));
        }

        if (!rawInputAvailable && !string.IsNullOrEmpty(rawInput))
        {
            throw new ArgumentException(
                "rawInputAvailable=false 时 rawInput 必须为空串：禁止用最终记录反填原始输入（契约 §2）。",
                nameof(rawInput));
        }

        SampleId = sampleId;
        SessionId = sessionId;
        CheckinId = checkinId;
        CreatedAt = createdAt ?? string.Empty;
        Origin = origin;
        Confirmed = confirmed;
        ConfirmedAt = confirmedAt ?? string.Empty;
        RawInputAvailable = rawInputAvailable;
        RawInput = rawInput ?? string.Empty;
        InputChannel = inputChannel;
        Tokens = tokens ?? Array.Empty<string>();
        Unmatched = unmatched ?? Array.Empty<string>();
        ParserVersion = parserVersion ?? string.Empty;
        NoteOrigin = noteOrigin;
        Parsed = parsed ?? new Dictionary<string, ParseField>(StringComparer.Ordinal);
        Final = final ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Edits = edits ?? Array.Empty<TrainingFieldEdit>();
    }

    public string SampleId { get; init; }

    public long SessionId { get; init; }

    /// <summary>本地专属键；checkins 行删除后允许悬空（契约 §1 外键策略 2）。</summary>
    public long? CheckinId { get; init; }

    public string CreatedAt { get; init; }

    public TrainingOrigin Origin { get; init; }

    public bool Confirmed { get; init; }

    public string ConfirmedAt { get; init; }

    /// <summary>false 时 <see cref="RawInput"/> 必为空串，表示「不存在原始输入」。</summary>
    public bool RawInputAvailable { get; init; }

    public string RawInput { get; init; }

    public TrainingInputChannel InputChannel { get; init; }

    public IReadOnlyList<string> Tokens { get; init; }

    public IReadOnlyList<string> Unmatched { get; init; }

    public string ParserVersion { get; init; }

    public TrainingNoteOrigin NoteOrigin { get; init; }

    public IReadOnlyDictionary<string, ParseField> Parsed { get; init; }

    public IReadOnlyDictionary<string, string> Final { get; init; }

    public IReadOnlyList<TrainingFieldEdit> Edits { get; init; }

    public int EditCount => Edits.Count;

    /// <summary>final 与 parsed 的差异字段，固定字段序、逗号分隔、空串表示无修改（契约 §2）。</summary>
    public string ChangedFields
    {
        get
        {
            List<string>? changed = null;
            foreach (var fieldName in TrainingFieldNames.Ordered)
            {
                var parsedValue = Parsed.TryGetValue(fieldName, out var parsedField)
                    ? parsedField.Value ?? string.Empty
                    : string.Empty;
                var finalValue = Final.TryGetValue(fieldName, out var value) ? value ?? string.Empty : string.Empty;
                if (!string.Equals(parsedValue, finalValue, StringComparison.Ordinal))
                {
                    (changed ??= []).Add(fieldName);
                }
            }

            return changed is null ? string.Empty : string.Join(',', changed);
        }
    }

    /// <summary>
    /// 去重幂等键（契约 §4）：只吃字符串字段，不吃 confidence 浮点与 JSON 键序，
    /// 服务端按同一串重算，不等即 422 CONTENT_HASH_MISMATCH。
    /// </summary>
    public string ContentHash => TrainingContentHash.Compute(this);
}
