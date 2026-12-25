using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.App.ViewModels;

/// <summary>场次下拉项；场次名不来自训练库（契约 §6 只留 session_id 与计数）。</summary>
public sealed record TrainingSessionOption(long? SessionId, string DisplayName);

/// <summary>来源 / 上传状态等下拉项；<see cref="Value"/> 为空表示「全部」。</summary>
public sealed record TrainingListOption(string? Value, string DisplayName);

/// <summary>列表一行：展示字段在构造时定好，DataGrid 不做转换器。</summary>
public sealed record TrainingSampleRow(
    TrainingSample Sample,
    string Time,
    string Callsign,
    string Device,
    string Qth,
    string Origin,
    string ConfirmedLabel,
    string UploadStateKey,
    string UploadStateLabel);
