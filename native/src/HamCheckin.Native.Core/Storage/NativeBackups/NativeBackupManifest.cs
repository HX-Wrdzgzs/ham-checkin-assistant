using System.Text.Json.Serialization;

namespace HamCheckin.Native.Core.Storage.NativeBackups;

public sealed record NativeBackupManifest
{
    public int FormatVersion { get; init; }
    public string BackupId { get; init; } = string.Empty;
    public long Sequence { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public int SchemaVersion { get; init; }
    public string SqliteRuntimeVersion { get; init; } = string.Empty;
    public Dictionary<string, long> TableCounts { get; init; } = new(StringComparer.Ordinal);
    public string Sha256 { get; init; } = string.Empty;
    public string QuickCheck { get; init; } = string.Empty;
    public int ForeignKeyViolations { get; init; }
    public string? Checkpoint { get; init; }

    [JsonIgnore]
    public string State { get; init; } = "已验证";

    [JsonIgnore]
    public string Details { get; init; } = string.Empty;

    [JsonIgnore]
    public string DisplayName => State == "已验证"
        ? $"#{Sequence} · {CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
        : $"{State} · {BackupId}";
}
