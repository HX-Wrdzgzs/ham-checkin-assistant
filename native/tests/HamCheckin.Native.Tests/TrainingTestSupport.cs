using System.Globalization;
using System.Text;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Training;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Tests;

/// <summary>
/// 每次测试独占一个临时数据目录，经 <see cref="NativeStore.InitializeAsync"/> 升到 schema v4，
/// 训练库指向同一个文件。产品代码不改，测试只通过公开 API 与只读 SQL 观察。
/// </summary>
internal sealed class TrainingTestDatabase : IAsyncDisposable
{
    private TrainingTestDatabase(string root, NativeStore store)
    {
        Root = root;
        Store = store;
        DatabasePath = store.DatabasePath;
        Training = new TrainingDataStore(DatabasePath);
    }

    internal string Root { get; }

    internal string DatabasePath { get; }

    internal NativeStore Store { get; }

    internal TrainingDataStore Training { get; }

    internal static async Task<TrainingTestDatabase> CreateAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "ham-training-tests", Guid.NewGuid().ToString("N"));
        var store = new NativeStore(Path.Combine(root, "data", "ham_checkin_native.db"));
        await store.InitializeAsync();
        return new TrainingTestDatabase(root, store);
    }

    internal async Task<SessionInfo> CreateSessionAsync()
    {
        var session = await Store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 1));
        return session;
    }

    /// <summary>写入真实的 checkins 行（不经过训练库），用来证明训练数据与点名互不影响。</summary>
    internal async Task<IReadOnlyList<CheckinEntry>> AddCheckinsAsync(SessionInfo session, int count)
    {
        var parser = new InputParser(CatalogLoader.CreateBuiltIn());
        var parsed = parser.Parse("BA4AAA NJXW PD780 5W");
        var rows = new List<CheckinEntry>(count);
        for (var index = 0; index < count; index++)
        {
            rows.Add(await Store.AddCheckinAsync(session, parsed, $"training-seed-{index:D3}"));
        }

        return rows;
    }

    /// <summary>只读 SQL：单值查询。</summary>
    internal async Task<string> ScalarAsync(string sql)
    {
        await using var connection = OpenReadOnly();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? string.Empty
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    internal async Task<long> CountAsync(string table)
    {
        var value = await ScalarAsync($"SELECT COUNT(*) FROM {table}");
        return long.Parse(value, CultureInfo.InvariantCulture);
    }

    /// <summary>checkins 的内容指纹：行数 + 全列拼接后的 SHA-256（用于验证「前后一致」）。</summary>
    internal async Task<string> CheckinFingerprintAsync()
    {
        const string fingerprintSql = """
            SELECT group_concat(
                id || '|' || submission_id || '|' || session_id || '|' || sequence_no || '|' ||
                callsign || '|' || qth_standard || '|' || device_standard || '|' ||
                antenna_standard || '|' || power_standard || '|' || signal || '|' ||
                raw_input || '|' || unmatched || '|' || is_deleted, ';')
            FROM (SELECT * FROM checkins ORDER BY id)
            """;
        var fingerprint = await ScalarAsync(fingerprintSql);
        var count = await CountAsync("checkins");
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)));
        return string.Create(CultureInfo.InvariantCulture, $"{count}:{hash.ToLowerInvariant()}");
    }

    /// <summary>改库（模拟旧 schema / 手工造数据）；新建独立非池化连接，调用方负责语义。</summary>
    internal async Task ExecuteAsync(string sql)
    {
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    internal SqliteConnection OpenReadOnly() => new(new SqliteConnectionStringBuilder
    {
        DataSource = DatabasePath,
        Mode = SqliteOpenMode.ReadOnly,
        Cache = SqliteCacheMode.Private,
        Pooling = false
    }.ToString());

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>构造训练样本的默认值集中在一处，避免每个用例重复七字段骨架。</summary>
internal static class TrainingSamples
{
    internal const string ParserVersion = "test-parser-1";
    internal const string DefaultCreatedAt = "2026-12-01T08:00:00Z";

    internal static TrainingSample Create(
        string sampleId,
        long sessionId = 1,
        long? checkinId = null,
        string createdAt = DefaultCreatedAt,
        TrainingOrigin origin = TrainingOrigin.Rule,
        bool confirmed = true,
        bool rawInputAvailable = true,
        string rawInput = "BA4AAA NJXW PD780 5W",
        TrainingInputChannel inputChannel = TrainingInputChannel.Keyboard,
        IReadOnlyList<string>? tokens = null,
        IReadOnlyList<string>? unmatched = null,
        TrainingNoteOrigin noteOrigin = TrainingNoteOrigin.None,
        IReadOnlyDictionary<string, ParseField>? parsed = null,
        IReadOnlyDictionary<string, string>? final = null,
        string confirmedAt = DefaultCreatedAt,
        IReadOnlyList<TrainingFieldEdit>? edits = null) =>
        new(
            sampleId,
            sessionId,
            checkinId,
            createdAt,
            origin,
            confirmed,
            rawInputAvailable,
            rawInput,
            inputChannel,
            tokens ?? ["BA4AAA", "NJXW", "PD780", "5W"],
            unmatched ?? Array.Empty<string>(),
            ParserVersion,
            noteOrigin,
            parsed ?? Parsed("BA4AAA"),
            final ?? Final("BA4AAA"),
            confirmedAt,
            edits);

    internal static IReadOnlyDictionary<string, ParseField> Parsed(string callsign) =>
        new Dictionary<string, ParseField>(StringComparer.Ordinal)
        {
            [TrainingFieldNames.Callsign] = new(callsign, "输入", 1.0, callsign),
            [TrainingFieldNames.Qth] = ParseField.Empty,
            [TrainingFieldNames.Device] = ParseField.Empty,
            [TrainingFieldNames.Antenna] = ParseField.Empty,
            [TrainingFieldNames.Power] = ParseField.Empty,
            [TrainingFieldNames.Signal] = ParseField.Empty,
            [TrainingFieldNames.Note] = ParseField.Empty
        };

    internal static IReadOnlyDictionary<string, string> Final(string callsign) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TrainingFieldNames.Callsign] = callsign,
            [TrainingFieldNames.Qth] = string.Empty,
            [TrainingFieldNames.Device] = string.Empty,
            [TrainingFieldNames.Antenna] = string.Empty,
            [TrainingFieldNames.Power] = string.Empty,
            [TrainingFieldNames.Signal] = string.Empty,
            [TrainingFieldNames.Note] = string.Empty
        };
}
