using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Core.Training;

/// <summary>管理页与导出共用的筛选条件。</summary>
public sealed record TrainingSampleFilter
{
    public long? SessionId { get; init; }

    public TrainingOrigin? Origin { get; init; }

    /// <summary>默认 false：只取已确认样本（未确认样本不得当正确标签，契约 §2/§3）。</summary>
    public bool IncludeUnconfirmed { get; init; }

    public int? Limit { get; init; }
}

public sealed record TrainingStatistics(
    int TotalSamples,
    int ConfirmedSamples,
    int CorrectedSamples,
    int TotalEdits,
    IReadOnlyDictionary<TrainingOrigin, int> ByOrigin,
    IReadOnlyDictionary<TrainingInputChannel, int> ByInputChannel,
    IReadOnlyDictionary<TrainingUploadState, int> ByUploadState);

/// <summary>按场次统计；场次名不出这个类型（只留整数 id 与计数，契约 §6）。</summary>
public sealed record TrainingSessionSummary(
    long SessionId,
    int SampleCount,
    int ConfirmedCount,
    string LastCreatedAt);

/// <summary>
/// 训练样本与上传队列的读写入口（契约 §1/§4/§5）。
/// 每次操作开自己的短连接与短事务，绝不参与 checkins 的提交事务：训练写失败
/// 不会回滚点名，点名失败也不会留下半个训练样本（契约 §5 硬约束 1/3）。
/// 前置条件：库已由 <c>NativeStore.InitializeAsync</c> 升级到 schema v4。
/// </summary>
public sealed partial class TrainingDataStore
{
    private const string SampleColumns =
        "id, session_id, checkin_id, created_at, origin, confirmed, confirmed_at, raw_input, "
        + "raw_input_available, input_channel, tokens_json, unmatched_json, parser_version, "
        + "note_origin, parsed_json, final_json";

    private readonly string _connectionString;

    public TrainingDataStore(string? databasePath = null)
    {
        DatabasePath = databasePath ?? AppPaths.NativeDatabasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public string DatabasePath { get; }

    /// <summary>
    /// 写入（或按 id 覆盖）一条样本及其修正明细。同一 sampleId 重复调用必须安全——
    /// 采集失败后的重试复用同一 id，修正明细整体替换而不是累加。
    /// </summary>
    public async Task AddSampleAsync(
        TrainingSample sample,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sample);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var sessionNameHash = await ReadSessionNameHashAsync(
                connection, transaction, sample.SessionId, cancellationToken).ConfigureAwait(false);

            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO training_samples(
                        id, session_id, session_name_hash, checkin_id, created_at, origin, confirmed,
                        confirmed_at, raw_input, raw_input_available, input_channel, tokens_json,
                        unmatched_json, parser_version, note_origin, parsed_json, final_json,
                        changed_fields, edit_count, content_hash, updated_at)
                    VALUES(
                        $id, $sessionId, $sessionNameHash, $checkinId, $createdAt, $origin, $confirmed,
                        $confirmedAt, $rawInput, $rawInputAvailable, $inputChannel, $tokens,
                        $unmatched, $parserVersion, $noteOrigin, $parsed, $final,
                        $changedFields, $editCount, $contentHash, $updatedAt)
                    ON CONFLICT(id) DO UPDATE SET
                        session_id = excluded.session_id,
                        session_name_hash = excluded.session_name_hash,
                        checkin_id = excluded.checkin_id,
                        created_at = excluded.created_at,
                        origin = excluded.origin,
                        confirmed = excluded.confirmed,
                        confirmed_at = excluded.confirmed_at,
                        raw_input = excluded.raw_input,
                        raw_input_available = excluded.raw_input_available,
                        input_channel = excluded.input_channel,
                        tokens_json = excluded.tokens_json,
                        unmatched_json = excluded.unmatched_json,
                        parser_version = excluded.parser_version,
                        note_origin = excluded.note_origin,
                        parsed_json = excluded.parsed_json,
                        final_json = excluded.final_json,
                        changed_fields = excluded.changed_fields,
                        edit_count = excluded.edit_count,
                        content_hash = excluded.content_hash,
                        updated_at = excluded.updated_at
                    """;
                insert.Parameters.AddWithValue("$id", sample.SampleId);
                insert.Parameters.AddWithValue("$sessionId", sample.SessionId);
                insert.Parameters.AddWithValue("$sessionNameHash", sessionNameHash);
                insert.Parameters.AddWithValue(
                    "$checkinId",
                    sample.CheckinId.HasValue ? sample.CheckinId.Value : DBNull.Value);
                insert.Parameters.AddWithValue("$createdAt", sample.CreatedAt);
                insert.Parameters.AddWithValue("$origin", TrainingEnumText.Format(sample.Origin));
                insert.Parameters.AddWithValue("$confirmed", sample.Confirmed ? 1 : 0);
                insert.Parameters.AddWithValue("$confirmedAt", sample.ConfirmedAt);
                insert.Parameters.AddWithValue("$rawInput", sample.RawInput);
                insert.Parameters.AddWithValue("$rawInputAvailable", sample.RawInputAvailable ? 1 : 0);
                insert.Parameters.AddWithValue(
                    "$inputChannel", TrainingEnumText.Format(sample.InputChannel));
                insert.Parameters.AddWithValue("$tokens", TrainingSampleJson.SerializeStrings(sample.Tokens));
                insert.Parameters.AddWithValue("$unmatched", TrainingSampleJson.SerializeStrings(sample.Unmatched));
                insert.Parameters.AddWithValue("$parserVersion", sample.ParserVersion);
                insert.Parameters.AddWithValue(
                    "$noteOrigin", TrainingEnumText.Format(sample.NoteOrigin));
                insert.Parameters.AddWithValue("$parsed", TrainingSampleJson.SerializeParsed(sample.Parsed));
                insert.Parameters.AddWithValue("$final", TrainingSampleJson.SerializeFinal(sample.Final));
                insert.Parameters.AddWithValue("$changedFields", sample.ChangedFields);
                insert.Parameters.AddWithValue("$editCount", sample.EditCount);
                insert.Parameters.AddWithValue("$contentHash", sample.ContentHash);
                insert.Parameters.AddWithValue("$updatedAt", sample.CreatedAt);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await DeleteSampleDetailsAsync(connection, transaction, sample.SampleId, "training_sample_edits",
                cancellationToken).ConfigureAwait(false);
            foreach (var edit in sample.Edits)
            {
                await using var insertEdit = connection.CreateCommand();
                insertEdit.Transaction = transaction;
                insertEdit.CommandText = """
                    INSERT INTO training_sample_edits(
                        sample_id, field_name, old_value, new_value, old_source, new_source,
                        edit_origin, applied_at)
                    VALUES($sampleId, $field, $oldValue, $newValue, $oldSource, $newSource, $origin, $appliedAt)
                    """;
                insertEdit.Parameters.AddWithValue("$sampleId", sample.SampleId);
                insertEdit.Parameters.AddWithValue("$field", edit.Field);
                insertEdit.Parameters.AddWithValue("$oldValue", edit.OldValue);
                insertEdit.Parameters.AddWithValue("$newValue", edit.NewValue);
                insertEdit.Parameters.AddWithValue("$oldSource", edit.OldSource);
                insertEdit.Parameters.AddWithValue("$newSource", edit.NewSource);
                insertEdit.Parameters.AddWithValue("$origin", TrainingEnumText.Format(edit.EditOrigin));
                insertEdit.Parameters.AddWithValue("$appliedAt", edit.AppliedAt);
                await insertEdit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<TrainingSample?> GetSampleAsync(
        string sampleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var samples = await ReadSamplesAsync(
                connection,
                " WHERE id = $id",
                command => command.Parameters.AddWithValue("$id", sampleId),
                " ORDER BY created_at ASC, id ASC",
                null,
                cancellationToken)
            .ConfigureAwait(false);
        return samples.Count == 0 ? null : samples[0];
    }

    /// <summary>
    /// 按 checkin_id 取样本（走 uq_training_samples_checkin 等值索引，不扫表）；没有则 null。
    /// 字段纠错/撤回需要按记录反查样本时用它，别再用升序分页扫描——场次过 500 条会漏最新的。
    /// </summary>
    public async Task<TrainingSample?> GetSampleByCheckinAsync(
        long checkinId,
        CancellationToken cancellationToken = default)
    {
        if (checkinId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(checkinId), checkinId, "checkinId 必须为正整数。");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var samples = await ReadSamplesAsync(
                connection,
                " WHERE checkin_id = $checkinId",
                command => command.Parameters.AddWithValue("$checkinId", checkinId),
                string.Empty,
                null,
                cancellationToken)
            .ConfigureAwait(false);
        return samples.Count == 0 ? null : samples[0];
    }

    /// <summary>按筛选条件取样本，排序固定 created_at ASC, id ASC（契约 §3 稳定排序）。</summary>
    public async Task<IReadOnlyList<TrainingSample>> QuerySamplesAsync(
        TrainingSampleFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        filter ??= new TrainingSampleFilter();
        if (filter.Limit is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(filter), filter.Limit, "Limit 必须为正整数或留空。");
        }

        var conditions = new List<string>();
        if (filter.SessionId.HasValue)
        {
            conditions.Add("session_id = $sessionId");
        }

        if (filter.Origin.HasValue)
        {
            conditions.Add("origin = $origin");
        }

        if (!filter.IncludeUnconfirmed)
        {
            conditions.Add("confirmed = 1");
        }

        var whereSql = conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
        var orderSql = filter.Limit.HasValue
            ? " ORDER BY created_at ASC, id ASC LIMIT $limit"
            : " ORDER BY created_at ASC, id ASC";

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadSamplesAsync(
                connection,
                whereSql,
                command =>
                {
                    if (filter.SessionId.HasValue)
                    {
                        command.Parameters.AddWithValue("$sessionId", filter.SessionId.Value);
                    }

                    if (filter.Origin.HasValue)
                    {
                        command.Parameters.AddWithValue(
                            "$origin", TrainingEnumText.Format(filter.Origin.Value));
                    }

                    if (filter.Limit.HasValue)
                    {
                        command.Parameters.AddWithValue("$limit", filter.Limit.Value);
                    }
                },
                orderSql,
                null,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<TrainingStatistics> GetStatisticsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return new TrainingStatistics(
            await ReadCountAsync(connection, "SELECT COUNT(*) FROM training_samples", cancellationToken)
                .ConfigureAwait(false),
            await ReadCountAsync(
                    connection, "SELECT COUNT(*) FROM training_samples WHERE confirmed = 1", cancellationToken)
                .ConfigureAwait(false),
            await ReadCountAsync(
                    connection, "SELECT COUNT(*) FROM training_samples WHERE edit_count > 0", cancellationToken)
                .ConfigureAwait(false),
            await ReadCountAsync(connection, "SELECT COUNT(*) FROM training_sample_edits", cancellationToken)
                .ConfigureAwait(false),
            await ReadOriginsAsync(connection, cancellationToken).ConfigureAwait(false),
            await ReadInputChannelsAsync(connection, cancellationToken).ConfigureAwait(false),
            await ReadUploadStatesAsync(connection, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>按场次分组的计数，给管理页的场次下拉与「按场次导出」用。</summary>
    public async Task<IReadOnlyList<TrainingSessionSummary>> GetSessionSummariesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT session_id, COUNT(*), COALESCE(SUM(confirmed), 0), COALESCE(MAX(created_at), '')
            FROM training_samples
            GROUP BY session_id
            ORDER BY COALESCE(MAX(created_at), '') DESC, session_id DESC
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var summaries = new List<TrainingSessionSummary>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            summaries.Add(new TrainingSessionSummary(
                reader.GetInt64(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetString(3)));
        }

        return summaries;
    }

    /// <summary>删除一条样本（连带修正明细与队列行）。返回是否真的删到了。</summary>
    public async Task<bool> DeleteSampleAsync(
        string sampleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sampleId);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await DeleteSampleDetailsAsync(connection, transaction, sampleId, "training_sample_edits",
                cancellationToken).ConfigureAwait(false);
            await DeleteSampleDetailsAsync(connection, transaction, sampleId, "training_upload_queue",
                cancellationToken).ConfigureAwait(false);

            int deleted;
            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM training_samples WHERE id = $id";
                delete.Parameters.AddWithValue("$id", sampleId);
                deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return deleted > 0;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>清空全部训练数据，保留 training_settings（同意状态不因清空被重置）。</summary>
    public async Task<int> ClearSamplesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            int deleted;
            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = """
                    DELETE FROM training_sample_edits;
                    DELETE FROM training_upload_queue;
                    DELETE FROM training_samples;
                    """;
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var count = connection.CreateCommand())
            {
                count.Transaction = transaction;
                count.CommandText = "SELECT changes()";
                deleted = Convert.ToInt32(
                    await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
            }

            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return deleted;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>读一条训练设置；键不存在返回 null（默认行由 NativeStore 建表时写入）。</summary>
    public async Task<string?> GetSettingAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM training_settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull
            ? null
            : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    /// <summary>写一条训练设置（键不存在则插入，存在则覆盖）。value 一律字符串，不在这里解释语义。</summary>
    public async Task SetSettingAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO training_settings(key, value, updated_at) VALUES($key, $value, $now)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$now", TrainingTimestamps.FormatUtc(DateTimeOffset.UtcNow));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // 训练表与业务表之间有 ON DELETE CASCADE（契约 §1 外键策略 1），所以必须开外键；
        // busy_timeout 取 5000：采集与上传并发写时宁可等也不要丢样本。WAL 由 NativeStore 初始化时设过。
        command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<string> ReadSessionNameHashAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM sessions WHERE id = $id";
        command.Parameters.AddWithValue("$id", sessionId);
        var name = Convert.ToString(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant();
    }

    private static async Task DeleteSampleDetailsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sampleId,
        string table,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"DELETE FROM {table} WHERE sample_id = $id";
        command.Parameters.AddWithValue("$id", sampleId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<TrainingSample>> ReadSamplesAsync(
        SqliteConnection connection,
        string whereSql,
        Action<SqliteCommand> bind,
        string orderSql,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var samples = new List<TrainingSample>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                $"SELECT {SampleColumns} FROM training_samples{whereSql}{orderSql}";
            bind(command);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                samples.Add(new TrainingSample(
                    reader.GetString(0),
                    reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.GetString(3),
                    TrainingEnumText.ParseOrigin(reader.GetString(4)),
                    reader.GetInt32(5) != 0,
                    reader.GetInt32(8) != 0,
                    reader.GetString(7),
                    TrainingEnumText.ParseInputChannel(reader.GetString(9)),
                    TrainingSampleJson.DeserializeStrings(reader.GetString(10)),
                    TrainingSampleJson.DeserializeStrings(reader.GetString(11)),
                    reader.GetString(12),
                    TrainingEnumText.ParseNoteOrigin(reader.GetString(13)),
                    TrainingSampleJson.DeserializeParsed(reader.GetString(14)),
                    TrainingSampleJson.DeserializeFinal(reader.GetString(15)),
                    reader.GetString(6),
                    null));
            }
        }

        if (samples.Count == 0)
        {
            return samples;
        }

        await using (var editsCommand = connection.CreateCommand())
        {
            editsCommand.Transaction = transaction;
            var parameterNames = new string[samples.Count];
            for (var index = 0; index < samples.Count; index++)
            {
                parameterNames[index] = $"$id{index}";
                editsCommand.Parameters.AddWithValue(parameterNames[index], samples[index].SampleId);
            }

            editsCommand.CommandText =
                "SELECT sample_id, field_name, old_value, new_value, old_source, new_source, "
                + "edit_origin, applied_at FROM training_sample_edits "
                + $"WHERE sample_id IN ({string.Join(", ", parameterNames)}) ORDER BY id ASC";
            var editsBySample = new Dictionary<string, List<TrainingFieldEdit>>(StringComparer.Ordinal);
            await using var reader = await editsCommand.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!editsBySample.TryGetValue(reader.GetString(0), out var list))
                {
                    list = [];
                    editsBySample.Add(reader.GetString(0), list);
                }

                list.Add(new TrainingFieldEdit(
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    TrainingEnumText.ParseEditOrigin(reader.GetString(6)),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(7)));
            }

            for (var index = 0; index < samples.Count; index++)
            {
                if (editsBySample.TryGetValue(samples[index].SampleId, out var edits))
                {
                    samples[index] = samples[index] with { Edits = edits };
                }
            }
        }

        return samples;
    }

    private static async Task<int> ReadCountAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static async Task<IReadOnlyDictionary<TrainingOrigin, int>> ReadOriginsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<TrainingOrigin, int>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT origin, COUNT(*) FROM training_samples GROUP BY origin";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[TrainingEnumText.ParseOrigin(reader.GetString(0))] = reader.GetInt32(1);
        }

        return counts;
    }

    private static async Task<IReadOnlyDictionary<TrainingInputChannel, int>> ReadInputChannelsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<TrainingInputChannel, int>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT input_channel, COUNT(*) FROM training_samples GROUP BY input_channel";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[TrainingEnumText.ParseInputChannel(reader.GetString(0))] = reader.GetInt32(1);
        }

        return counts;
    }

    private static async Task<IReadOnlyDictionary<TrainingUploadState, int>> ReadUploadStatesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<TrainingUploadState, int>
        {
            [TrainingUploadState.NotQueued] = 0
        };
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(q.state, 'not_queued'), COUNT(*)
            FROM training_samples s
            LEFT JOIN training_upload_queue q ON q.sample_id = s.id
            GROUP BY 1
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[TrainingEnumText.ParseUploadState(reader.GetString(0))] = reader.GetInt32(1);
        }

        return counts;
    }
}
