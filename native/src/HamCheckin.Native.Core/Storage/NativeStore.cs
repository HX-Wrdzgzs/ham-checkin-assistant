using System.Data;
using System.Globalization;
using System.Runtime.ExceptionServices;
using HamCheckin.Native.Core.Lan;
using HamCheckin.Native.Core.Memory;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Training;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Core.Storage;

/// <summary>
/// 原生版热路径存储。SQLite 是现场提交的唯一同步边界；Excel、资料库和
/// 地点包都不持有这里的连接，也不会让它们阻塞一条签到。
/// </summary>
public sealed class NativeStore : IAsyncDisposable
{
    private const int SchemaVersion = 4;
    private const string CheckinSelectColumns =
        "id, session_id, sequence_no, checkin_time, callsign, qth_standard, device_standard, "
        + "antenna_standard, power_standard, signal, source, raw_input, unmatched, updated_at";
    private static readonly Lazy<Task<NativeSchemaContract>> CurrentSchemaContract =
        new(CreateCurrentSchemaContractAsync);

    // training_settings 默认行（契约 §1）：ON CONFLICT DO NOTHING，所以清空训练数据
    // 不会把同意状态重置成「未同意」，也不会覆盖用户已经改过的值。
    // 该表同时保存 usage.* 匿名统计键（analytics.enabled / install_id / last_ping_day）：
    // 清空训练样本不删除这些设置，匿名统计开关与安装 ID 在清空后保持不变。
    private static readonly (string Key, string Value)[] TrainingSettingDefaults =
    [
        ("training.capture.enabled", "false"),
        ("training.contribution.enabled", "false"),
        ("training.contribution.endpoint", ""),
        ("training.contribution.endpoint_touched", ""),
        ("training.contribution.token", ""),
        ("training.contribution.contributor_callsign", ""),
        ("training.contribution.public_callsign", "false"),
        ("training.privacy.consent_version", ""),
        ("training.privacy.consented_at", ""),
        ("training.contribution.stopped_at", ""),
        ("usage.analytics.enabled", "1"),
        ("usage.install_id", ""),
        ("usage.last_ping_day", "")
    ];
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly int _storeDelayMilliseconds;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _initializerGate = new(1, 1);
    private readonly object _lifecycleGate = new();
    private bool _isInitialized;
    private bool _isDisposed;
    private bool _initializationBatchFailed;
    private int _activeReadyLeaseCount;
    private int _inFlightInitializerCount;
    private TaskCompletionSource _lifecycleChanged =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _disposeTask;

    public NativeStore(string? databasePath = null, int? storeDelayMilliseconds = null)
    {
        _databasePath = databasePath ?? AppPaths.NativeDatabasePath;
        _storeDelayMilliseconds = storeDelayMilliseconds ?? RuntimeOptions.StoreDelayMilliseconds;
        if (_storeDelayMilliseconds is < 0 or > 60_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(storeDelayMilliseconds),
                "SQLite 测试延迟必须在 0 到 60000 毫秒之间。");
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    /// <summary>
    /// 仅供隔离测试在 COUNT 之后、首页读取之前插入一次独立连接提交，验证两条
    /// 查询落在同一读快照；生产代码保持 null。
    /// </summary>
    internal Func<Task>? AfterCountBeforePageSelectForTesting { get; set; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleGate)
        {
            ThrowIfDisposedLocked();
            if (_inFlightInitializerCount == 0)
            {
                _initializationBatchFailed = false;
            }

            _inFlightInitializerCount++;
            _isInitialized = false;
            SignalLifecycleChangedLocked();
        }

        var initializerGateAcquired = false;
        var initializedSuccessfully = false;
        Exception? initializationFailure = null;
        try
        {
            await _initializerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            initializerGateAcquired = true;
            await WaitForReadyLeasesToDrainAsync(cancellationToken).ConfigureAwait(false);
            lock (_lifecycleGate)
            {
                ThrowIfDisposedLocked();
            }

            var directory = Path.GetDirectoryName(_databasePath)
                ?? throw new InvalidOperationException("无法确定数据库目录。");
            Directory.CreateDirectory(directory);

            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var contract = await CurrentSchemaContract.Value
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            await ValidateExistingSchemaVersionAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            await ConfigureSchemaConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            try
            {
                await InitializeSchemaAsync(connection, transaction, cancellationToken)
                    .ConfigureAwait(false);
                await ValidateCurrentSchemaAsync(connection, contract, transaction, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                initializedSuccessfully = true;
            }
            catch (Exception exception)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    throw new AggregateException(
                        "Native schema initialization failed and its transaction rollback also failed.",
                        exception,
                        rollbackException);
                }

                throw;
            }
        }
        catch (Exception exception)
        {
            initializationFailure = exception;
        }
        finally
        {
            if (initializerGateAcquired)
            {
                _initializerGate.Release();
            }

            lock (_lifecycleGate)
            {
                if (_isDisposed)
                {
                    initializedSuccessfully = false;
                    initializationFailure = new ObjectDisposedException(nameof(NativeStore));
                }

                if (initializationFailure is not null)
                {
                    _initializationBatchFailed = true;
                }

                _inFlightInitializerCount--;
                _isInitialized = initializedSuccessfully
                    && _inFlightInitializerCount == 0
                    && !_initializationBatchFailed
                    && !_isDisposed;
                SignalLifecycleChangedLocked();
            }
        }

        if (initializationFailure is not null)
        {
            ExceptionDispatchInfo.Capture(initializationFailure).Throw();
        }
    }

    internal async ValueTask<IDisposable> AcquireReadyLeaseAsync(
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task stateChange;
            lock (_lifecycleGate)
            {
                ThrowIfDisposedLocked();
                if (_inFlightInitializerCount != 0)
                {
                    stateChange = _lifecycleChanged.Task;
                }
                else
                {
                    if (!_isInitialized)
                    {
                        throw new InvalidOperationException(
                            "NativeStore 尚未成功初始化，不能执行备份或恢复。");
                    }

                    _activeReadyLeaseCount++;
                    return new ReadinessLease(this);
                }
            }

            await stateChange.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WaitForReadyLeasesToDrainAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task stateChange;
            lock (_lifecycleGate)
            {
                ThrowIfDisposedLocked();
                if (_activeReadyLeaseCount == 0)
                {
                    return;
                }

                stateChange = _lifecycleChanged.Task;
            }

            await stateChange.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WaitForOperationsToDrainAsync()
    {
        while (true)
        {
            Task stateChange;
            lock (_lifecycleGate)
            {
                if (_activeReadyLeaseCount == 0 && _inFlightInitializerCount == 0)
                {
                    return;
                }

                stateChange = _lifecycleChanged.Task;
            }

            await stateChange.ConfigureAwait(false);
        }
    }

    private void ReleaseReadyLease()
    {
        lock (_lifecycleGate)
        {
            _activeReadyLeaseCount--;
            if (_activeReadyLeaseCount == 0)
            {
                SignalLifecycleChangedLocked();
            }
        }
    }

    private void ThrowIfDisposedLocked()
    {
        if (_isDisposed)
        {
            throw new ObjectDisposedException(nameof(NativeStore));
        }
    }

    private void SignalLifecycleChangedLocked()
    {
        var changed = _lifecycleChanged;
        _lifecycleChanged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    private static async Task ConfigureSchemaConnectionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 2500;
            PRAGMA wal_autocheckpoint = 1000;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateExistingSchemaVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1
                FROM sqlite_master
                WHERE type = 'table' AND name = 'native_meta'
            )
            """;
        var hasNativeMeta = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) != 0;
        if (!hasNativeMeta)
        {
            return;
        }

        var existingSchemaVersion = await ReadSchemaVersionAsync(
            connection, null, cancellationToken).ConfigureAwait(false);
        if (existingSchemaVersion > SchemaVersion)
        {
            throw new InvalidDataException(
                $"SQLite Native schema_version={existingSchemaVersion} 不受支持（当前版本 {SchemaVersion}）。");
        }
    }

    private static async Task InitializeSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            CREATE TABLE IF NOT EXISTS native_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sessions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                date TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'active'
                    CHECK(status IN ('active', 'ended')),
                operator_callsign TEXT NOT NULL DEFAULT '',
                repeater_name TEXT NOT NULL DEFAULT '',
                workbook_path TEXT NOT NULL DEFAULT '',
                sheet_name TEXT NOT NULL DEFAULT '',
                started_at TEXT NOT NULL,
                ended_at TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS uq_sessions_date_name
                ON sessions(date, name);

            CREATE TABLE IF NOT EXISTS checkins (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                submission_id TEXT NOT NULL UNIQUE,
                session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE RESTRICT,
                sequence_no INTEGER NOT NULL,
                checkin_time TEXT NOT NULL,
                callsign TEXT NOT NULL,
                qth_raw TEXT NOT NULL DEFAULT '',
                qth_standard TEXT NOT NULL DEFAULT '',
                device_raw TEXT NOT NULL DEFAULT '',
                device_standard TEXT NOT NULL DEFAULT '',
                antenna_raw TEXT NOT NULL DEFAULT '',
                antenna_standard TEXT NOT NULL DEFAULT '',
                power_raw TEXT NOT NULL DEFAULT '',
                power_standard TEXT NOT NULL DEFAULT '',
                signal TEXT NOT NULL DEFAULT '',
                source TEXT NOT NULL DEFAULT 'local',
                raw_input TEXT NOT NULL,
                unmatched TEXT NOT NULL DEFAULT '',
                is_deleted INTEGER NOT NULL DEFAULT 0 CHECK(is_deleted IN (0, 1)),
                excel_sync_status TEXT NOT NULL DEFAULT 'deferred',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS uq_checkins_session_seq
                ON checkins(session_id, sequence_no) WHERE is_deleted = 0;
            CREATE INDEX IF NOT EXISTS idx_checkins_session
                ON checkins(session_id, id DESC);
            CREATE INDEX IF NOT EXISTS idx_checkins_callsign
                ON checkins(callsign, id DESC);

            CREATE TABLE IF NOT EXISTS field_edit_audit (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                checkin_id INTEGER NOT NULL REFERENCES checkins(id) ON DELETE CASCADE,
                field TEXT NOT NULL,
                old_value TEXT NOT NULL,
                new_value TEXT NOT NULL,
                old_unmatched TEXT NOT NULL,
                new_unmatched TEXT NOT NULL,
                consumed_tokens TEXT NOT NULL DEFAULT '',
                source TEXT NOT NULL DEFAULT '人工编辑',
                applied_at TEXT NOT NULL,
                is_undo INTEGER NOT NULL DEFAULT 0
            );

            -- schema v4：训练数据（契约 §1）。纯增量，既有 4 张表零 ALTER。
            -- 训练表故意不对 checkins/sessions 建外键：训练数据是独立证据集，
            -- 删记录/结束场次/清库不得级联删掉它，反之亦然。
            CREATE TABLE IF NOT EXISTS training_samples (
                id                  TEXT PRIMARY KEY,
                session_id          INTEGER NOT NULL DEFAULT 0,
                session_name_hash   TEXT NOT NULL DEFAULT '',
                checkin_id          INTEGER,
                created_at          TEXT NOT NULL,
                origin              TEXT NOT NULL DEFAULT 'rule'
                                    CHECK (origin IN ('rule','manual','new')),
                confirmed           INTEGER NOT NULL DEFAULT 0 CHECK (confirmed IN (0,1)),
                confirmed_at        TEXT NOT NULL DEFAULT '',
                raw_input           TEXT NOT NULL DEFAULT '',
                raw_input_available INTEGER NOT NULL DEFAULT 0 CHECK (raw_input_available IN (0,1)),
                input_channel       TEXT NOT NULL DEFAULT 'keyboard'
                                    CHECK (input_channel IN ('keyboard','speech','import')),
                tokens_json         TEXT NOT NULL DEFAULT '[]',
                unmatched_json      TEXT NOT NULL DEFAULT '[]',
                parser_version      TEXT NOT NULL DEFAULT '',
                note_origin         TEXT NOT NULL DEFAULT 'none'
                                    CHECK (note_origin IN ('none','unmatched','manual')),
                parsed_json         TEXT NOT NULL DEFAULT '{}',
                final_json          TEXT NOT NULL DEFAULT '{}',
                changed_fields      TEXT NOT NULL DEFAULT '',
                edit_count          INTEGER NOT NULL DEFAULT 0,
                content_hash        TEXT NOT NULL DEFAULT '',
                updated_at          TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_training_samples_session
                ON training_samples(session_id, created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_training_samples_created
                ON training_samples(created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_training_samples_confirmed
                ON training_samples(confirmed, created_at DESC);
            CREATE INDEX IF NOT EXISTS idx_training_samples_origin
                ON training_samples(origin, created_at DESC);
            CREATE UNIQUE INDEX IF NOT EXISTS uq_training_samples_checkin
                ON training_samples(checkin_id) WHERE checkin_id IS NOT NULL;

            CREATE TABLE IF NOT EXISTS training_sample_edits (
                id                   INTEGER PRIMARY KEY AUTOINCREMENT,
                sample_id            TEXT NOT NULL REFERENCES training_samples(id) ON DELETE CASCADE,
                field_name           TEXT NOT NULL
                                     CHECK (field_name IN ('callsign','qth','device','antenna','power','signal','note')),
                old_value            TEXT NOT NULL DEFAULT '',
                new_value            TEXT NOT NULL DEFAULT '',
                old_source           TEXT NOT NULL DEFAULT '',
                new_source           TEXT NOT NULL DEFAULT '',
                unmatched_before     TEXT NOT NULL DEFAULT '',
                unmatched_after      TEXT NOT NULL DEFAULT '',
                consumed_tokens_json TEXT NOT NULL DEFAULT '[]',
                edit_origin          TEXT NOT NULL DEFAULT 'manual'
                                     CHECK (edit_origin IN ('manual','profile','history','rule_fix','undo')),
                applied_at           TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_training_edits_sample
                ON training_sample_edits(sample_id, id);

            CREATE TABLE IF NOT EXISTS training_upload_queue (
                sample_id        TEXT PRIMARY KEY REFERENCES training_samples(id) ON DELETE CASCADE,
                state            TEXT NOT NULL DEFAULT 'queued'
                                 CHECK (state IN ('queued','uploading','retry_wait','accepted','duplicate',
                                                  'rejected','blocked','withdrawn','failed')),
                attempts         INTEGER NOT NULL DEFAULT 0,
                next_attempt_at  TEXT NOT NULL DEFAULT '',
                batch_id         TEXT NOT NULL DEFAULT '',
                server_sample_id TEXT NOT NULL DEFAULT '',
                last_error_code  TEXT NOT NULL DEFAULT '',
                last_error       TEXT NOT NULL DEFAULT '',
                last_attempt_at  TEXT NOT NULL DEFAULT '',
                created_at       TEXT NOT NULL,
                updated_at       TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_training_queue_pick
                ON training_upload_queue(state, next_attempt_at);

            CREATE TABLE IF NOT EXISTS training_settings (
                key        TEXT PRIMARY KEY,
                value      TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            );

            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // 从早期 Native Preview 数据库升级时保留既有内容；正式版数据目录
        // 与旧 Python 数据库分开，因此不会触碰用户原有 ham_checkin.db。
        await EnsureColumnAsync(connection, transaction, "sessions", "operator_callsign", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, transaction, "sessions", "repeater_name", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, transaction, "sessions", "workbook_path", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, transaction, "sessions", "sheet_name", "TEXT NOT NULL DEFAULT ''", cancellationToken);

        await EnsureTrainingSettingsAsync(connection, transaction, cancellationToken);

        await using var versionCommand = connection.CreateCommand();
        versionCommand.Transaction = transaction;
        versionCommand.CommandText = $$"""
            INSERT INTO native_meta(key, value) VALUES('schema_version', '{{SchemaVersion}}')
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        await versionCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 训练设置默认行：只在缺行时插入，不清空、不覆盖。
    /// </summary>
    private static async Task EnsureTrainingSettingsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var now = TrainingTimestamps.FormatUtc(RuntimeOptions.Now);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO training_settings(key, value, updated_at) VALUES($key, $value, $now)
            ON CONFLICT(key) DO NOTHING
            """;
        var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
        var valueParameter = command.Parameters.Add("$value", SqliteType.Text);
        command.Parameters.AddWithValue("$now", now);
        foreach (var (key, value) in TrainingSettingDefaults)
        {
            keyParameter.Value = key;
            valueParameter.Value = value;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task<int> ValidateCurrentSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var contract = await CurrentSchemaContract.Value
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        return await ValidateCurrentSchemaAsync(
            connection, contract, null, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ValidateCurrentSchemaAsync(
        SqliteConnection connection,
        NativeSchemaContract contract,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var userVersion = await ReadUserVersionAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        if (userVersion != contract.UserVersion)
        {
            throw new InvalidDataException(
                $"SQLite PRAGMA user_version={userVersion} 不受支持（当前 Native schema 合同要求 {contract.UserVersion}）。");
        }

        var schemaVersion = await ReadSchemaVersionAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        if (schemaVersion != contract.SchemaVersion)
        {
            throw new InvalidDataException(
                $"SQLite Native schema_version={schemaVersion} 不受支持（当前版本 {contract.SchemaVersion}）。");
        }

        foreach (var (tableName, requiredColumns) in contract.TableColumns)
        {
            var actualColumns = await ReadTableColumnsAsync(
                connection, transaction, tableName, cancellationToken).ConfigureAwait(false);
            var missingColumns = requiredColumns
                .Where(column => !actualColumns.Contains(column))
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (missingColumns.Length != 0)
            {
                throw new InvalidDataException(
                    $"SQLite 表 {tableName} 缺少当前 Native schema 必需列：{string.Join(", ", missingColumns)}。");
            }
        }

        return schemaVersion;
    }

    private static async Task<NativeSchemaContract> CreateCurrentSchemaContractAsync()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = ":memory:",
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await ConfigureSchemaConnectionAsync(connection, CancellationToken.None).ConfigureAwait(false);
        await InitializeSchemaAsync(connection, null, CancellationToken.None).ConfigureAwait(false);

        var userVersion = await ReadUserVersionAsync(connection, null, CancellationToken.None)
            .ConfigureAwait(false);
        var schemaVersion = await ReadSchemaVersionAsync(connection, null, CancellationToken.None)
            .ConfigureAwait(false);
        var tableNames = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                tableNames.Add(reader.GetString(0));
            }
        }

        var tableColumns = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var tableName in tableNames)
        {
            tableColumns.Add(
                tableName,
                await ReadTableColumnsAsync(connection, null, tableName, CancellationToken.None)
                    .ConfigureAwait(false));
        }

        return new NativeSchemaContract(userVersion, schemaVersion, tableColumns);
    }

    private static async Task<int> ReadUserVersionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static async Task<int> ReadSchemaVersionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM native_meta WHERE key = 'schema_version'";
        var value = Convert.ToString(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version <= 0)
        {
            throw new InvalidDataException("SQLite 缺少有效 native_meta.schema_version。");
        }

        return version;
    }

    private static async Task<HashSet<string>> ReadTableColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({tableName})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    public async Task<SessionInfo> GetOrCreateFirstSessionAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);

            var active = await ReadSessionAsync(connection, (SqliteTransaction)transaction,
                "WHERE s.status = 'active'", Array.Empty<(string Name, object Value)>(),
                cancellationToken).ConfigureAwait(false);
            if (active is not null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return active;
            }

            var dateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var sessionName = await NextSessionNameAsync(
                connection, (SqliteTransaction)transaction, dateText, cancellationToken).ConfigureAwait(false);
            var now = RuntimeOptions.Now.ToString("O", CultureInfo.InvariantCulture);
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = (SqliteTransaction)transaction;
                insert.CommandText = """
                    INSERT INTO sessions(name, date, status, started_at, created_at, updated_at)
                    VALUES($name, $date, 'active', $now, $now, $now)
                    ON CONFLICT(date, name) DO NOTHING
                    """;
                AddParameter(insert, "$name", sessionName);
                AddParameter(insert, "$date", dateText);
                AddParameter(insert, "$now", now);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var session = await ReadSessionAsync(connection, (SqliteTransaction)transaction,
                "WHERE s.date = $date AND s.name = $name",
                new[] { ("$date", (object)dateText), ("$name", (object)sessionName) },
                cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("创建默认场次失败。");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<SessionInfo?> GetSessionAsync(long sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadSessionAsync(connection, null, "WHERE s.id = $id",
            new[] { ("$id", (object)sessionId) }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> DeleteSessionAsync(
        long sessionId,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            var sqliteTransaction = (SqliteTransaction)transaction;
            try
            {
                await using (var exists = connection.CreateCommand())
                {
                    exists.Transaction = sqliteTransaction;
                    exists.CommandText = "SELECT 1 FROM sessions WHERE id = $id LIMIT 1";
                    AddParameter(exists, "$id", sessionId);
                    if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                    {
                        throw new KeyNotFoundException($"场次 {sessionId} 不存在。");
                    }
                }

                int deletedCheckins;
                await using (var deleteCheckins = connection.CreateCommand())
                {
                    deleteCheckins.Transaction = sqliteTransaction;
                    deleteCheckins.CommandText = "DELETE FROM checkins WHERE session_id = $id";
                    AddParameter(deleteCheckins, "$id", sessionId);
                    deletedCheckins = await deleteCheckins.ExecuteNonQueryAsync(cancellationToken)
                        .ConfigureAwait(false);
                }

                await using (var deleteSession = connection.CreateCommand())
                {
                    deleteSession.Transaction = sqliteTransaction;
                    deleteSession.CommandText = "DELETE FROM sessions WHERE id = $id";
                    AddParameter(deleteSession, "$id", sessionId);
                    if (await deleteSession.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    {
                        throw new KeyNotFoundException($"场次 {sessionId} 不存在。");
                    }
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return deletedCheckins;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.id, s.name, s.date, s.status,
                   COALESCE(MAX(c.sequence_no), 0) + 1,
                   COALESCE(s.operator_callsign, ''), COALESCE(s.repeater_name, ''),
                   COALESCE(s.workbook_path, ''), COALESCE(s.sheet_name, '')
            FROM sessions s LEFT JOIN checkins c
              ON c.session_id = s.id AND c.is_deleted = 0
            GROUP BY s.id, s.name, s.date, s.status,
                     s.operator_callsign, s.repeater_name, s.workbook_path, s.sheet_name
            ORDER BY s.date, s.id
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var sessions = new List<SessionInfo>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(ReadSessionRow(reader));
        }
        return sessions;
    }

    public async Task<SessionInfo> CreateSessionAsync(
        string name,
        string date,
        string operatorCallsign = "",
        string repeaterName = "",
        string workbookPath = "",
        string sheetName = "",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(date))
        {
            throw new ArgumentException("场次名称和日期不能为空。");
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO sessions(
                    name, date, status, operator_callsign, repeater_name,
                    workbook_path, sheet_name, started_at, created_at, updated_at)
                VALUES($name, $date, 'active', $operator, $repeater,
                       $workbook, $sheet, $now, $now, $now);
                SELECT last_insert_rowid();
                """;
            AddParameter(command, "$name", name.Trim());
            AddParameter(command, "$date", date.Trim());
            AddParameter(command, "$operator", operatorCallsign.Trim());
            AddParameter(command, "$repeater", repeaterName.Trim());
            AddParameter(command, "$workbook", workbookPath.Trim());
            AddParameter(command, "$sheet", sheetName.Trim());
            AddParameter(command, "$now", RuntimeOptions.Now.ToString("O", CultureInfo.InvariantCulture));
            var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return await GetSessionAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("创建场次后无法读取。");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<SessionInfo> SetSessionStatusAsync(
        long sessionId,
        string status,
        CancellationToken cancellationToken = default)
    {
        if (status is not ("active" or "ended"))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "场次状态无效。");
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions
                SET status = $status,
                    ended_at = CASE WHEN $status = 'ended' THEN $now ELSE '' END,
                    updated_at = $now
                WHERE id = $id
                """;
            AddParameter(command, "$status", status);
            AddParameter(command, "$now", RuntimeOptions.Now.ToString("O", CultureInfo.InvariantCulture));
            AddParameter(command, "$id", sessionId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                throw new InvalidOperationException("场次不存在。");
            }
            return await GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("场次状态更新后无法读取。");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<SessionInfo> UpdateSessionInfoAsync(
        SessionInfo session,
        string? operatorCallsign = null,
        string? repeaterName = null,
        string? workbookPath = null,
        string? sheetName = null,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE sessions
                SET operator_callsign = $operator,
                    repeater_name = $repeater,
                    workbook_path = $workbook,
                    sheet_name = $sheet,
                    updated_at = $now
                WHERE id = $id
                """;
            AddParameter(command, "$operator", operatorCallsign ?? session.OperatorCallsign);
            AddParameter(command, "$repeater", repeaterName ?? session.RepeaterName);
            AddParameter(command, "$workbook", workbookPath ?? session.WorkbookPath);
            AddParameter(command, "$sheet", sheetName ?? session.SheetName);
            AddParameter(command, "$now", RuntimeOptions.Now.ToString("O", CultureInfo.InvariantCulture));
            AddParameter(command, "$id", session.Id);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return await GetSessionAsync(session.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("场次更新后无法读取。");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<CheckinEntry> AddCheckinAsync(
        SessionInfo session,
        ParseResult result,
        string? submissionId = null,
        string source = LanSources.Local,
        CancellationToken cancellationToken = default)
    {
        if (!result.CanSubmit)
        {
            throw new ArgumentException("必须先识别出有效呼号。", nameof(result));
        }

        submissionId ??= Guid.NewGuid().ToString("N");
        source = string.IsNullOrWhiteSpace(source) ? LanSources.Local : source;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_storeDelayMilliseconds > 0)
            {
                await Task.Delay(_storeDelayMilliseconds, cancellationToken)
                    .ConfigureAwait(false);
            }

            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            var sqliteTransaction = (SqliteTransaction)transaction;
            var sequence = await NextSequenceAsync(connection, sqliteTransaction,
                session.Id, cancellationToken).ConfigureAwait(false);
            var now = RuntimeOptions.Now;
            var checkinTime = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

            await using var command = connection.CreateCommand();
            command.Transaction = sqliteTransaction;
            command.CommandText = """
                INSERT INTO checkins(
                    submission_id, session_id, sequence_no, checkin_time, callsign,
                    qth_raw, qth_standard, device_raw, device_standard,
                    antenna_raw, antenna_standard, power_raw, power_standard,
                    signal, source, raw_input, unmatched, created_at, updated_at)
                VALUES(
                    $submission, $session, $sequence, $time, $callsign,
                    $qthRaw, $qth, $deviceRaw, $device,
                    $antennaRaw, $antenna, $powerRaw, $power,
                    $signal, $source, $raw, $unmatched, $now, $now)
                ON CONFLICT(submission_id) DO NOTHING;
                SELECT id FROM checkins
                WHERE submission_id = $submission AND is_deleted = 0
                LIMIT 1;
                """;
            AddParameter(command, "$submission", submissionId);
            AddParameter(command, "$session", session.Id);
            AddParameter(command, "$sequence", sequence);
            AddParameter(command, "$time", checkinTime);
            AddParameter(command, "$callsign", result.Callsign.Value);
            AddParameter(command, "$qthRaw", result.Qth.Raw);
            AddParameter(command, "$qth", result.Qth.Value);
            AddParameter(command, "$deviceRaw", result.Device.Raw);
            AddParameter(command, "$device", result.Device.Value);
            AddParameter(command, "$antennaRaw", result.Antenna.Raw);
            AddParameter(command, "$antenna", result.Antenna.Value);
            AddParameter(command, "$powerRaw", result.Power.Raw);
            AddParameter(command, "$power", result.Power.Value);
            AddParameter(command, "$signal", result.Signal.Value);
            AddParameter(command, "$source", source);
            AddParameter(command, "$raw", result.RawText);
            AddParameter(command, "$unmatched", result.UnmatchedText);
            AddParameter(command, "$now", now.ToString("O", CultureInfo.InvariantCulture));
            var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (scalar is null or DBNull)
            {
                throw new InvalidOperationException("提交编号已存在，但对应记录不可读。");
            }

            var id = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            var row = await ReadCheckinByIdAsync(connection, sqliteTransaction, id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("写入后无法读取记录。");

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return row;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// 手机提交的幂等读回：按 submission_id 取既存记录，不写入。
    /// </summary>
    public async Task<CheckinEntry?> GetCheckinBySubmissionIdAsync(
        string submissionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(submissionId);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadCheckinBySubmissionIdAsync(connection, null, submissionId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CheckinEntry>> LoadRecentAsync(
        long sessionId,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {CheckinSelectColumns}
            FROM checkins
            WHERE session_id = $session AND is_deleted = 0
            ORDER BY sequence_no DESC LIMIT $limit
            """;
        AddParameter(command, "$session", sessionId);
        AddParameter(command, "$limit", Math.Clamp(limit, 1, 5000));
        return await ReadCheckinsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 场次内未删除记录总数（COUNT，不是下一序号）。
    /// </summary>
    public async Task<int> CountCheckinsAsync(
        long sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM checkins WHERE session_id = $session AND is_deleted = 0";
        AddParameter(command, "$session", sessionId);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 按 sequence_no 倒序的 keyset 分页；beforeSequence 传上一页最后一条的序号，
    /// null 表示第一页。返回顺序与最近列表一致（新→旧）。
    /// </summary>
    public async Task<IReadOnlyList<CheckinEntry>> LoadCheckinsPageAsync(
        long sessionId,
        long? beforeSequence,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "分页大小必须在 1 到 500 之间。");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var beforeFilter = beforeSequence is null ? string.Empty : " AND sequence_no < $before";
        command.CommandText = $"""
            SELECT {CheckinSelectColumns}
            FROM checkins
            WHERE session_id = $session AND is_deleted = 0{beforeFilter}
            ORDER BY sequence_no DESC, id DESC LIMIT $limit
            """;
        AddParameter(command, "$session", sessionId);
        if (beforeSequence is not null)
        {
            AddParameter(command, "$before", beforeSequence.Value);
        }
        AddParameter(command, "$limit", limit);
        return await ReadCheckinsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 在同一个 SQLite 读事务内读取 keyset 页与总数，保证 Items 与 Total 描述
    /// 同一快照；空页也返回该快照下的 Total。
    /// </summary>
    public async Task<CheckinPage> LoadCheckinsPageWithCountAsync(
        long sessionId,
        long? beforeSequence,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "分页大小必须在 1 到 500 之间。");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        // deferred：只读快照，不抢写锁；首次 SELECT 建立快照后 COUNT 与页读取
        // 都停留在该快照，两读之间的提交对二者同样不可见。
        await using var transaction = connection.BeginTransaction(deferred: true);

        await using var count = connection.CreateCommand();
        count.Transaction = transaction;
        count.CommandText = "SELECT COUNT(*) FROM checkins WHERE session_id = $session AND is_deleted = 0";
        AddParameter(count, "$session", sessionId);
        var total = Convert.ToInt32(
            await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);

        if (AfterCountBeforePageSelectForTesting is { } afterCountBeforePageSelect)
        {
            await afterCountBeforePageSelect().ConfigureAwait(false);
        }

        var beforeFilter = beforeSequence is null ? string.Empty : " AND sequence_no < $before";
        await using var page = connection.CreateCommand();
        page.Transaction = transaction;
        page.CommandText = $"""
            SELECT {CheckinSelectColumns}
            FROM checkins
            WHERE session_id = $session AND is_deleted = 0{beforeFilter}
            ORDER BY sequence_no DESC, id DESC LIMIT $limit
            """;
        AddParameter(page, "$session", sessionId);
        if (beforeSequence is not null)
        {
            AddParameter(page, "$before", beforeSequence.Value);
        }
        AddParameter(page, "$limit", limit);
        var items = await ReadCheckinsAsync(page, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return new CheckinPage(items, total);
    }

    /// <summary>
    /// 场次最早的一页记录，按 sequence_no 升序返回（调用方负责反转显示）。
    /// </summary>
    public async Task<IReadOnlyList<CheckinEntry>> LoadOldestCheckinsAsync(
        long sessionId,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "分页大小必须在 1 到 500 之间。");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {CheckinSelectColumns}
            FROM checkins
            WHERE session_id = $session AND is_deleted = 0
            ORDER BY sequence_no ASC, id ASC LIMIT $limit
            """;
        AddParameter(command, "$session", sessionId);
        AddParameter(command, "$limit", limit);
        return await ReadCheckinsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 导出用全量读取：不经过最近列表的 5000 条上限，返回场次内全部未删除记录（新→旧）。
    /// </summary>
    public async Task<IReadOnlyList<CheckinEntry>> LoadAllForExportAsync(
        long sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {CheckinSelectColumns}
            FROM checkins
            WHERE session_id = $session AND is_deleted = 0
            ORDER BY sequence_no DESC, id DESC
            """;
        AddParameter(command, "$session", sessionId);
        return await ReadCheckinsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FieldEditRequest?> CreateFieldEditRequestAsync(
        long checkinId,
        FieldKind field,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, sequence_no, callsign, raw_input, unmatched,
                   updated_at, checkin_time, qth_standard, device_standard,
                   antenna_standard, power_standard, signal
            FROM checkins WHERE id = $id AND is_deleted = 0 LIMIT 1
            """;
        AddParameter(command, "$id", checkinId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var current = field switch
        {
            FieldKind.Time => reader.GetString(7),
            FieldKind.Callsign => reader.GetString(3),
            FieldKind.Qth => reader.GetString(8),
            FieldKind.Device => reader.GetString(9),
            FieldKind.Antenna => reader.GetString(10),
            FieldKind.Power => reader.GetString(11),
            FieldKind.Signal => reader.GetString(12),
            _ => string.Empty
        };
        return new FieldEditRequest(reader.GetInt64(0), field, current,
            reader.GetString(4), reader.GetString(5), reader.GetInt64(1),
            reader.GetInt32(2), reader.GetString(3), reader.GetString(6));
    }

    public async Task<CheckinEntry> ApplyFieldEditAsync(
        FieldEditCommit commit,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            var sqliteTransaction = (SqliteTransaction)transaction;
            var current = await ReadCheckinByIdAsync(connection, sqliteTransaction,
                commit.CheckinId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("记录不存在或已被删除。");
            if (!string.IsNullOrWhiteSpace(commit.ExpectedUpdatedAt)
                && !string.Equals(current.UpdatedAt, commit.ExpectedUpdatedAt, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("这条记录在编辑期间已经发生变化，请重新打开编辑器。");
            }

            var newUnmatched = commit.RemoveConsumedTokens
                ? ConsumeTokens(current.Unmatched, commit.ConsumedTokens, commit.ConsumedTokenIndexes)
                : current.Unmatched;
            var now = RuntimeOptions.Now.ToString("O", CultureInfo.InvariantCulture);
            var (valueColumn, rawColumn) = ColumnsFor(commit.Field);
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = sqliteTransaction;
                update.CommandText = $"""
                    UPDATE checkins
                    SET {valueColumn} = $value,
                        {(rawColumn is null ? "" : rawColumn + " = $raw,")}
                        unmatched = $unmatched,
                        excel_sync_status = 'pending',
                        updated_at = $now
                    WHERE id = $id
                    """;
                AddParameter(update, "$value", commit.NewValue);
                if (rawColumn is not null)
                {
                    AddParameter(update, "$raw", commit.RawEditText);
                }
                AddParameter(update, "$unmatched", newUnmatched);
                AddParameter(update, "$now", now);
                AddParameter(update, "$id", commit.CheckinId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var audit = connection.CreateCommand())
            {
                audit.Transaction = sqliteTransaction;
                audit.CommandText = """
                    INSERT INTO field_edit_audit(
                        checkin_id, field, old_value, new_value, old_unmatched,
                        new_unmatched, consumed_tokens, source, applied_at)
                    VALUES($id, $field, $old, $new, $oldUnmatched, $newUnmatched,
                           $consumed, $source, $at)
                    """;
                AddParameter(audit, "$id", commit.CheckinId);
                AddParameter(audit, "$field", commit.Field.ToString());
                AddParameter(audit, "$old", commit.OldValue);
                AddParameter(audit, "$new", commit.NewValue);
                AddParameter(audit, "$oldUnmatched", current.Unmatched);
                AddParameter(audit, "$newUnmatched", newUnmatched);
                AddParameter(audit, "$consumed", string.Join(" ", commit.ConsumedTokens));
                AddParameter(audit, "$source", commit.Source);
                AddParameter(audit, "$at", now);
                await audit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var updated = await ReadCheckinByIdAsync(connection, sqliteTransaction,
                commit.CheckinId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("字段修改后无法读取记录。");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<string> QuickCheckAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await QuickCheckAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> QuickCheckAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check";
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) ?? "unknown";
    }

    /// <summary>
    /// 呼号记忆的只读查询：按既有 idx_checkins_callsign(callsign, id DESC)
    /// 取最近的字段历史。调用方须传入 TextNormalizer.NormalizeCallsign 归一化后的呼号，
    /// 与 Native 写入路径保持一致。无写入、无 schema 变更。
    /// </summary>
    public async Task<IReadOnlyList<CallsignHistoryRow>> LoadCallsignHistoryAsync(
        string callsign,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callsign))
        {
            return Array.Empty<CallsignHistoryRow>();
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, checkin_time, qth_standard, device_standard,
                   antenna_standard, power_standard
            FROM checkins
            WHERE callsign = $callsign AND is_deleted = 0
            ORDER BY id DESC
            LIMIT $limit
            """;
        AddParameter(command, "$callsign", callsign);
        AddParameter(command, "$limit", Math.Clamp(limit, 1, 200));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<CallsignHistoryRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new CallsignHistoryRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
        }

        return rows;
    }

    private async Task<CheckinEntry?> ReadCheckinByIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long id,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT {CheckinSelectColumns}
            FROM checkins WHERE id = $id AND is_deleted = 0 LIMIT 1
            """;
        AddParameter(command, "$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadCheckin(reader)
            : null;
    }

    private async Task<CheckinEntry?> ReadCheckinBySubmissionIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string submissionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT {CheckinSelectColumns}
            FROM checkins WHERE submission_id = $submission AND is_deleted = 0 LIMIT 1
            """;
        AddParameter(command, "$submission", submissionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadCheckin(reader)
            : null;
    }

    private async Task<SessionInfo?> ReadSessionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string filter,
        IReadOnlyList<(string Name, object Value)> parameters,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT s.id, s.name, s.date, s.status,
                   COALESCE(MAX(c.sequence_no), 0) + 1,
                   COALESCE(s.operator_callsign, ''), COALESCE(s.repeater_name, ''),
                   COALESCE(s.workbook_path, ''), COALESCE(s.sheet_name, '')
            FROM sessions s LEFT JOIN checkins c
              ON c.session_id = s.id AND c.is_deleted = 0
            {filter}
            GROUP BY s.id, s.name, s.date, s.status,
                     s.operator_callsign, s.repeater_name, s.workbook_path, s.sheet_name
            ORDER BY s.date, s.id
            LIMIT 1
            """;
        foreach (var parameter in parameters)
        {
            AddParameter(command, parameter.Name, parameter.Value);
        }
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        return ReadSessionRow(reader);
    }

    private static SessionInfo ReadSessionRow(SqliteDataReader reader) => new(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.GetInt32(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
        reader.GetString(8));

    private static async Task<string> NextSessionNameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string date,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM sessions WHERE date = $date ORDER BY id";
        AddParameter(command, "$date", date);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var used = new HashSet<int>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (name.StartsWith("第", StringComparison.Ordinal)
                && name.EndsWith("场点名", StringComparison.Ordinal)
                && int.TryParse(name[1..^3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            {
                used.Add(number);
            }
        }

        var next = 1;
        while (used.Contains(next))
        {
            next++;
        }
        return $"第{next}场点名";
    }

    private static async Task<int> NextSequenceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(sequence_no), 0) + 1 FROM checkins WHERE session_id = $session AND is_deleted = 0";
        AddParameter(command, "$session", sessionId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static (string ValueColumn, string? RawColumn) ColumnsFor(FieldKind field) => field switch
    {
        FieldKind.Time => ("checkin_time", null),
        FieldKind.Callsign => ("callsign", null),
        FieldKind.Qth => ("qth_standard", "qth_raw"),
        FieldKind.Device => ("device_standard", "device_raw"),
        FieldKind.Antenna => ("antenna_standard", "antenna_raw"),
        FieldKind.Power => ("power_standard", "power_raw"),
        FieldKind.Signal => ("signal", null),
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "不支持的字段")
    };

    private static string ConsumeTokens(
        string unmatched,
        IReadOnlyList<string> consumed,
        IReadOnlyList<int>? consumedIndexes = null)
    {
        var remaining = unmatched.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (consumedIndexes is { Count: > 0 })
        {
            var indexes = consumedIndexes.ToHashSet();
            return string.Join(' ', remaining.Where((_, index) => !indexes.Contains(index)));
        }

        foreach (var token in consumed)
        {
            var index = remaining.FindIndex(value => string.Equals(value, token, StringComparison.Ordinal));
            if (index >= 0)
            {
                remaining.RemoveAt(index);
            }
        }
        return string.Join(' ', remaining);
    }

    private static async Task<IReadOnlyList<CheckinEntry>> ReadCheckinsAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var values = new List<CheckinEntry>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            values.Add(ReadCheckin(reader));
        }
        return values;
    }

    private static CheckinEntry ReadCheckin(SqliteDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetString(3),
        reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
        reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetString(11),
        reader.GetString(12), reader.GetString(13));

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        await using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = $"PRAGMA table_info({table})";
        await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        await reader.DisposeAsync().ConfigureAwait(false);
        await using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 2500;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static void AddParameter(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? string.Empty);

    private sealed record NativeSchemaContract(
        int UserVersion,
        int SchemaVersion,
        IReadOnlyDictionary<string, HashSet<string>> TableColumns);

    private sealed class ReadinessLease(NativeStore store) : IDisposable
    {
        private NativeStore? _store = store;

        public void Dispose() => Interlocked.Exchange(ref _store, null)?.ReleaseReadyLease();
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (_lifecycleGate)
        {
            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            _isDisposed = true;
            _isInitialized = false;
            SignalLifecycleChangedLocked();
            completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
        }

        _ = CompleteDisposeAsync(completion);
        return new ValueTask(completion.Task);
    }

    private async Task CompleteDisposeAsync(TaskCompletionSource completion)
    {
        try
        {
            await WaitForOperationsToDrainAsync().ConfigureAwait(false);
            _initializerGate.Dispose();
            _writeGate.Dispose();
            SqliteConnection.ClearAllPools();
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }
}

/// <summary>
/// 同一 SQLite 读事务快照下的一页记录与该场次未删除记录总数。
/// </summary>
public sealed record CheckinPage(IReadOnlyList<CheckinEntry> Items, int Total);
