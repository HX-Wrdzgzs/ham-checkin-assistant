using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace HamCheckin.Native.Core.Storage;

public sealed record LegacyImportResult(
    bool FoundLegacyDatabase,
    bool Imported,
    int ImportedSessions,
    int ImportedCheckins,
    int SkippedCheckins,
    string BackupPath,
    string Message,
    bool Blocked = false);

public sealed record LegacyMigrationFieldRead(string Status, string Reason)
{
    public static LegacyMigrationFieldRead NotRead(string reason) => new("NotRead", reason);

    public override string ToString() => $"{Status}({Reason})";
}

public sealed class LegacyMigrationPreflight
{
    internal LegacyMigrationPreflight(
        string selectedSourcePath,
        string nativeDatabasePath,
        bool canImport,
        string blockReason,
        string snapshotSha256 = "",
        string schemaFingerprint = "",
        int userVersion = 0,
        int sessionCount = 0,
        int checkinCount = 0,
        IReadOnlyList<string>? conflicts = null,
        LegacyFileIdentity? sourceIdentity = null,
        LegacyFileIdentity? targetIdentity = null,
        string migrationState = "BlockedUnsupportedPlatform",
        string sourcePresence = "NotChecked",
        LegacyMigrationFieldRead? schemaRead = null,
        LegacyMigrationFieldRead? migrationVersionRead = null,
        LegacyMigrationFieldRead? fingerprintRead = null,
        LegacyMigrationFieldRead? hashRead = null,
        LegacyMigrationFieldRead? rowCountRead = null)
    {
        SelectedSourcePath = selectedSourcePath;
        NativeDatabasePath = nativeDatabasePath;
        CanImport = canImport;
        BlockReason = blockReason;
        SnapshotSha256 = snapshotSha256;
        SchemaFingerprint = schemaFingerprint;
        UserVersion = userVersion;
        SessionCount = sessionCount;
        CheckinCount = checkinCount;
        Conflicts = conflicts ?? Array.Empty<string>();
        SourceIdentity = sourceIdentity;
        TargetIdentity = targetIdentity;
        MigrationState = migrationState;
        SourcePresence = sourcePresence;
        SchemaRead = schemaRead ?? LegacyMigrationFieldRead.NotRead("未执行字段读取。");
        MigrationVersionRead = migrationVersionRead
            ?? LegacyMigrationFieldRead.NotRead("未执行字段读取。");
        FingerprintRead = fingerprintRead ?? LegacyMigrationFieldRead.NotRead("未执行字段读取。");
        HashRead = hashRead ?? LegacyMigrationFieldRead.NotRead("未执行字段读取。");
        RowCountRead = rowCountRead ?? LegacyMigrationFieldRead.NotRead("未执行字段读取。");
    }

    public string SelectedSourcePath { get; }
    internal string NativeDatabasePath { get; }
    public bool CanImport { get; }
    public string BlockReason { get; }
    public string MigrationState { get; }
    public string SourcePresence { get; }
    public LegacyMigrationFieldRead SchemaRead { get; }
    public LegacyMigrationFieldRead MigrationVersionRead { get; }
    public LegacyMigrationFieldRead FingerprintRead { get; }
    public LegacyMigrationFieldRead HashRead { get; }
    public LegacyMigrationFieldRead RowCountRead { get; }
    public string SnapshotSha256 { get; }
    public string SchemaFingerprint { get; }
    public int UserVersion { get; }
    public int SessionCount { get; }
    public int CheckinCount { get; }
    public IReadOnlyList<string> Conflicts { get; }
    internal LegacyFileIdentity? SourceIdentity { get; }
    internal LegacyFileIdentity? TargetIdentity { get; }
}

internal sealed class LegacyMigrationExecutionProbe
{
    internal int BeginTransactionCount { get; private set; }
    internal int RollbackCount { get; private set; }
    internal int CommitCount { get; private set; }
    internal int BackupCreateNewCount { get; private set; }
    internal string? BackupTargetOverride { get; set; }
    internal Exception? RollbackFailure { get; set; }
    internal Action<string>? SnapshotCaptured { get; set; }
    internal Action<string>? BackupDirectoryAnchored { get; set; }
    internal Action<SafeFileHandle, string>? BackupFileCreated { get; set; }

    internal void RecordBeginTransaction() => BeginTransactionCount++;
    internal void RecordRollback() => RollbackCount++;
    internal void RecordCommit() => CommitCount++;
    internal void RecordBackupCreateNew() => BackupCreateNewCount++;
    internal void ThrowIfRollbackFails()
    {
        if (RollbackFailure is { } exception)
        {
            throw exception;
        }
    }
}
public static class LegacyPythonMigration
{
    private static readonly string[] AllowedPlatformCombinations = Array.Empty<string>();

    private const string MigrationKey = "legacy_python_import";
    private const string SessionMappingKeyPrefix = "legacy_python_session_map:";
    private const int MappingVersion = 1;

    /// <summary>
    /// 从用户显式选择的旧库生成预检回执；当前迁移平台 allowlist 为空，因此所有平台均 fail closed。
    /// </summary>
    public static Task<LegacyMigrationPreflight> PreflightAsync(
        string selectedSourcePath,
        string nativeDatabasePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasExplicitSource = !string.IsNullOrWhiteSpace(selectedSourcePath);
        var selectedPath = hasExplicitSource ? Path.GetFullPath(selectedSourcePath) : string.Empty;
        var targetPath = Path.GetFullPath(nativeDatabasePath);
        var allowlistEmpty = AllowedPlatformCombinations.Length == 0;
        var reason = allowlistEmpty
            ? "旧库迁移平台安全门已关闭：allowlist 为空。本次迁移预检未访问源路径、未打开源 SQLite、未读取指纹/哈希/行数；未创建迁移备份或迁移写事务；启动初始化的 Native 数据库和已有记录不受影响。"
            : "当前 OS/build/卷组合不在已验证的迁移 allowlist 中；迁移已拒绝。";
        var fieldReason = allowlistEmpty
            ? "allowlist 为空：未访问源路径/未打开源 SQLite"
            : "当前平台不在已验证的迁移 allowlist 中：未执行字段读取";
        if (!hasExplicitSource)
        {
            reason += " 未选择显式旧源路径；未访问任何源库。";
            fieldReason += "；未选择显式旧源路径；未访问任何源库";
        }

        var notRead = LegacyMigrationFieldRead.NotRead(fieldReason);
        return Task.FromResult(new LegacyMigrationPreflight(
            selectedPath, targetPath, false, reason,
            migrationState: "BlockedUnsupportedPlatform",
            sourcePresence: "NotChecked",
            schemaRead: notRead,
            migrationVersionRead: notRead,
            fingerprintRead: notRead,
            hashRead: notRead,
            rowCountRead: notRead));
    }
    public static Task<LegacyImportResult> TryImportAsync(
        string selectedSourcePath,
        string nativeDatabasePath,
        LegacyMigrationPreflight accepted,
        string backupRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupRoot);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(selectedSourcePath))
        {
            return Task.FromResult(new LegacyImportResult(
                false, false, 0, 0, 0, "", "未选择显式旧源路径；迁移已拒绝。", true));
        }
        var selectedPath = Path.GetFullPath(selectedSourcePath);
        var targetPath = Path.GetFullPath(nativeDatabasePath);
        _ = Path.GetFullPath(backupRoot);
        if (!string.Equals(targetPath, accepted.NativeDatabasePath, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new LegacyImportResult(
                false, false, 0, 0, 0, "", "Native 目标路径与预检回执不一致；迁移已拒绝。", true));
        }
        if (!string.Equals(selectedPath, accepted.SelectedSourcePath, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new LegacyImportResult(
                false, false, 0, 0, 0, "", "所选旧库路径与预检回执不一致；迁移已拒绝。", true));
        }
        if (!accepted.CanImport || AllowedPlatformCombinations.Length == 0
            || accepted.SourceIdentity is null || accepted.TargetIdentity is null)
        {
            var reason = string.IsNullOrWhiteSpace(accepted.BlockReason)
                ? "旧库迁移平台安全门已关闭；迁移已拒绝。"
                : accepted.BlockReason;
            return Task.FromResult(new LegacyImportResult(false, false, 0, 0, 0, "", reason, true));
        }
        return Task.FromResult(new LegacyImportResult(
            false, false, 0, 0, 0, "", "当前平台不在已验证的迁移 allowlist 中；迁移已拒绝。", true));
    }
    internal static async Task<LegacyImportResult> TryImportSyntheticAsync(
        string nativeDatabasePath,
        string legacyDatabasePath,
        string backupRoot,
        CancellationToken cancellationToken = default,
        LegacyMigrationExecutionProbe? probe = null)
    {
        var nativePath = Path.GetFullPath(nativeDatabasePath);
        var legacyPath = Path.GetFullPath(legacyDatabasePath);
        var normalizedBackupRoot = Path.GetFullPath(backupRoot);
        var nativeDataDirectory = Path.GetDirectoryName(nativePath)
            ?? throw new InvalidOperationException("无法确定合成 Native 数据库目录。" );
        var syntheticRoot = Path.GetDirectoryName(nativeDataDirectory)
            ?? throw new InvalidOperationException("无法确定合成迁移临时根。" );
        var expectedTemporaryParent = Path.Combine(
            Path.GetFullPath(Path.GetTempPath()), "ham-native-migration");
        if (!Directory.Exists(syntheticRoot)
            || !string.Equals(
                Path.GetFullPath(Path.GetDirectoryName(syntheticRoot) ?? string.Empty),
                expectedTemporaryParent,
                StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(Path.GetFileName(syntheticRoot), "N", out _)
            || !IsPathUnderRoot(syntheticRoot, nativePath)
            || !IsPathUnderRoot(syntheticRoot, legacyPath)
            || !IsPathUnderRoot(syntheticRoot, normalizedBackupRoot))
        {
            throw new InvalidOperationException(
                "合成迁移入口仅允许使用 OS 临时目录下 GUID 隔离根中的数据。" );
        }

        LegacyMigrationSnapshot.EnsureNoReparsePath(nativePath);
        LegacyMigrationSnapshot.EnsureNoReparsePath(legacyPath);
        LegacyMigrationSnapshot.EnsureNoReparsePath(normalizedBackupRoot);
        var rootIdentityPath = Path.Combine(syntheticRoot, $".migration-scope-{Guid.NewGuid():N}");
        using var rootIdentityMarker = new FileStream(
            rootIdentityPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1,
            FileOptions.DeleteOnClose);
        var syntheticRootIdentity = LegacyMigrationSnapshot.GetIdentity(
            rootIdentityMarker.SafeFileHandle, "读取合成迁移临时根身份失败");
        VerifySyntheticRootIdentity(syntheticRoot, rootIdentityPath, syntheticRootIdentity);

        var hasLegacyDatabase = File.Exists(legacyPath);
        if (!File.Exists(nativePath))
        {
            return new(hasLegacyDatabase, false, 0, 0, 0, "", "所选旧库或已初始化的 Native 数据库不存在；未开始迁移。", true);
        }
        if (!hasLegacyDatabase)
        {
            await using var existingNative = await OpenAsync(
                nativePath, SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false);
            if (await TableExistsAsync(existingNative, "native_meta", cancellationToken).ConfigureAwait(false))
            {
                var markerResultWithoutLegacy = await ReadMigrationMarkerResultAsync(existingNative, cancellationToken)
                    .ConfigureAwait(false);
                if (markerResultWithoutLegacy is not null)
                {
                    return markerResultWithoutLegacy;
                }
            }

            return new(false, false, 0, 0, 0, "", "没有发现旧版 Python 数据库。" );
        }

        await using var snapshot = await LegacyMigrationSnapshot.CaptureAsync(
            legacyPath, nativePath, cancellationToken).ConfigureAwait(false);
        probe?.SnapshotCaptured?.Invoke(snapshot.SnapshotPath);
        snapshot.ReserveTarget(nativePath, snapshot.TargetIdentity, cancellationToken);
        snapshot.VerifyTargetPathIdentity(nativePath);
        await using var native = await OpenAsync(nativePath, SqliteOpenMode.ReadWrite, cancellationToken)
            .ConfigureAwait(false);
        snapshot.VerifyTargetPathIdentity(nativePath);
        var hasNativeMeta = await TableExistsAsync(native, "native_meta", cancellationToken).ConfigureAwait(false);
        if (!hasNativeMeta)
        {
            return new(true, false, 0, 0, 0, "", "原生数据库尚未初始化，未导入旧版数据。");
        }

        var markerResult = await ReadMigrationMarkerResultAsync(native, cancellationToken).ConfigureAwait(false);
        if (markerResult is not null)
        {
            return markerResult;
        }

        if (!await TableExistsAsync(native, "sessions", cancellationToken).ConfigureAwait(false)
            || !await TableExistsAsync(native, "checkins", cancellationToken).ConfigureAwait(false))
        {
            return new(true, false, 0, 0, 0, "", "原生数据库尚未初始化，未导入旧版数据。");
        }

        var source = snapshot.SourcePath;
        var legacy = await ReadLegacyAsync(snapshot.SnapshotPath, cancellationToken).ConfigureAwait(false);
        var validationError = ValidateLegacy(legacy);
        if (validationError is not null)
        {
            return new(true, false, 0, 0, 0, "", validationError);
        }

        snapshot.VerifyTargetPathIdentity(nativePath);
        probe?.RecordBeginTransaction();
        await using var transaction = await native.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        var sqliteTransaction = (SqliteTransaction)transaction;
        var transactionCompleted = false;
        try
        {
        var sessionPlans = new List<LegacySessionPlan>(legacy.Sessions.Count);
        foreach (var oldSession in legacy.Sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var date = string.IsNullOrWhiteSpace(oldSession.Date) ? "1970-01-01" : oldSession.Date;
            var name = string.IsNullOrWhiteSpace(oldSession.Name) ? "旧版场次" : oldSession.Name;
            var mapping = await ReadSessionMappingAsync(
                native, sqliteTransaction, source, oldSession.Id, cancellationToken).ConfigureAwait(false);
            if (mapping is not null && !MatchesMapping(mapping, source, oldSession, date, name))
            {
                throw new LegacyMigrationRejectedException("旧场次映射与源记录不一致，已拒绝整批导入。");
            }

            var existing = await FindSessionAsync(native, sqliteTransaction, date, name, cancellationToken)
                .ConfigureAwait(false);
            if (existing.HasValue)
            {
                if (mapping is null || mapping.NativeSessionId != existing.Value)
                {
                    throw new LegacyMigrationRejectedException("原生数据库存在同日同名场次，但没有精确且已持久化的旧场次映射；已拒绝整批导入。");
                }

                sessionPlans.Add(new(oldSession, date, name, existing));
                continue;
            }

            if (mapping is not null)
            {
                if (!await SessionMatchesAsync(native, sqliteTransaction, mapping.NativeSessionId,
                        date, name, cancellationToken).ConfigureAwait(false))
                {
                    throw new LegacyMigrationRejectedException("已持久化旧场次映射的原生目标不存在或不匹配；已拒绝整批导入。");
                }

                sessionPlans.Add(new(oldSession, date, name, mapping.NativeSessionId));
                continue;
            }

            sessionPlans.Add(new(oldSession, date, name, null));
        }

        snapshot.VerifyTargetPathIdentity(nativePath);
        var backupPath = await CreateBackupAsync(
                snapshot.SnapshotPath, normalizedBackupRoot, syntheticRoot, rootIdentityPath,
                syntheticRootIdentity, snapshot.SnapshotSha256, cancellationToken, probe).ConfigureAwait(false);
        var sessionMap = new Dictionary<long, long>();
        var importedSessions = 0;
        var importedCheckins = 0;
        var skippedCheckins = 0;
        foreach (var plan in sessionPlans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long nativeSessionId;
            string decision;
            string reason;
            if (plan.NativeSessionId.HasValue)
            {
                nativeSessionId = plan.NativeSessionId.Value;
                decision = "reused-exact-map";
                reason = "exact-persisted-old-to-native-session-mapping";
            }
            else
            {
                var oldSession = plan.Session;
                await using var insert = native.CreateCommand();
                insert.Transaction = sqliteTransaction;
                insert.CommandText = """
                    INSERT INTO sessions(
                        name, date, status, operator_callsign, repeater_name,
                        workbook_path, sheet_name, started_at, ended_at, created_at, updated_at)
                    VALUES($name, $date, $status, $operator, $repeater,
                           $workbook, $sheet, $started, $ended, $created, $updated)
                    """;
                Add(insert, "$name", plan.Name);
                Add(insert, "$date", plan.Date);
                Add(insert, "$status", NormalizeStatus(oldSession.Status));
                Add(insert, "$operator", oldSession.OperatorCallsign);
                Add(insert, "$repeater", oldSession.RepeaterName);
                Add(insert, "$workbook", oldSession.ExcelPath);
                Add(insert, "$sheet", oldSession.ExcelSheetName);
                Add(insert, "$started", FallbackNow(oldSession.StartedAt));
                Add(insert, "$ended", oldSession.EndedAt);
                Add(insert, "$created", FallbackNow(oldSession.CreatedAt));
                Add(insert, "$updated", FallbackNow(oldSession.UpdatedAt));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                nativeSessionId = await FindSessionAsync(native, sqliteTransaction, plan.Date, plan.Name,
                    cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("已插入的原生场次无法重新读取。");
                importedSessions++;
                decision = "created";
                reason = GetIdentityType(oldSession) == "none"
                    ? "new-native-session-without-external-identity"
                    : "new-native-session-with-external-identity";
            }

            sessionMap[plan.Session.Id] = nativeSessionId;
            await WriteSessionMappingAsync(native, sqliteTransaction, new LegacySessionMapping(
                source, backupPath, plan.Session.Id, nativeSessionId, plan.Date, plan.Name,
                GetIdentityType(plan.Session), plan.Session.ExternalSource, plan.Session.ExternalUid,
                plan.Session.ExternalKey, decision, reason), cancellationToken).ConfigureAwait(false);
        }

        foreach (var oldCheckin in legacy.Checkins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (oldCheckin.IsDeleted != 0 || !sessionMap.TryGetValue(oldCheckin.SessionId, out var sessionId))
            {
                skippedCheckins++;
                continue;
            }

            var submissionId = $"legacy-python:{oldCheckin.Id}";
            if (await ExistsAsync(native, sqliteTransaction,
                    "SELECT 1 FROM checkins WHERE submission_id = $submission LIMIT 1",
                    new[] { ("$submission", (object)submissionId) }, cancellationToken)
                .ConfigureAwait(false))
            {
                skippedCheckins++;
                continue;
            }

            var sequence = oldCheckin.SequenceNo > 0 ? oldCheckin.SequenceNo : 1;
            while (await ExistsAsync(native, sqliteTransaction,
                       "SELECT 1 FROM checkins WHERE session_id = $session AND sequence_no = $sequence AND is_deleted = 0 LIMIT 1",
                       new[] { ("$session", (object)sessionId), ("$sequence", (object)sequence) },
                       cancellationToken).ConfigureAwait(false))
            {
                sequence++;
            }

            await using var insertCheckin = native.CreateCommand();
            insertCheckin.Transaction = sqliteTransaction;
            insertCheckin.CommandText = """
                INSERT INTO checkins(
                    submission_id, session_id, sequence_no, checkin_time, callsign,
                    qth_raw, qth_standard, device_raw, device_standard,
                    antenna_raw, antenna_standard, power_raw, power_standard,
                    signal, source, raw_input, unmatched, is_deleted,
                    excel_sync_status, created_at, updated_at)
                VALUES($submission, $session, $sequence, $time, $callsign,
                       $qthRaw, $qth, $deviceRaw, $device,
                       $antennaRaw, $antenna, $powerRaw, $power,
                       $signal, $source, $raw, $unmatched, 0,
                       'deferred', $created, $updated)
                """;
            Add(insertCheckin, "$submission", submissionId);
            Add(insertCheckin, "$session", sessionId);
            Add(insertCheckin, "$sequence", sequence);
            Add(insertCheckin, "$time", oldCheckin.CheckinTime);
            Add(insertCheckin, "$callsign", oldCheckin.Callsign);
            Add(insertCheckin, "$qthRaw", oldCheckin.QthRaw);
            Add(insertCheckin, "$qth", oldCheckin.QthStandard);
            Add(insertCheckin, "$deviceRaw", oldCheckin.DeviceRaw);
            Add(insertCheckin, "$device", oldCheckin.DeviceStandard);
            Add(insertCheckin, "$antennaRaw", oldCheckin.AntennaRaw);
            Add(insertCheckin, "$antenna", oldCheckin.AntennaStandard);
            Add(insertCheckin, "$powerRaw", oldCheckin.PowerRaw);
            Add(insertCheckin, "$power", oldCheckin.PowerStandard);
            Add(insertCheckin, "$signal", oldCheckin.Signal);
            Add(insertCheckin, "$source", string.IsNullOrWhiteSpace(oldCheckin.Source)
                ? "legacy-python" : oldCheckin.Source);
            Add(insertCheckin, "$raw", oldCheckin.RawInput);
            Add(insertCheckin, "$unmatched", oldCheckin.Unmatched);
            Add(insertCheckin, "$created", FallbackNow(oldCheckin.CreatedAt));
            Add(insertCheckin, "$updated", FallbackNow(oldCheckin.UpdatedAt));
            await insertCheckin.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            importedCheckins++;
        }

        await WriteMarkerAsync(native, new
        {
            status = "completed",
            mappingVersion = MappingVersion,
            mappedSessions = legacy.Sessions.Count,
            source,
            backup = backupPath,
            sessions = importedSessions,
            checkins = importedCheckins,
            skipped = skippedCheckins,
            at = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        }, cancellationToken, sqliteTransaction).ConfigureAwait(false);
        snapshot.VerifyTargetPathIdentity(nativePath);
        probe?.RecordCommit();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        transactionCompleted = true;

        return new(true, true, importedSessions, importedCheckins, skippedCheckins, backupPath,
            $"已从旧版数据库导入 {importedSessions} 个场次、{importedCheckins} 条签到；旧库已备份。");
        }
        catch (Exception exception)
        {
            if (!transactionCompleted)
            {
                try
                {
                    probe?.ThrowIfRollbackFails();
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    throw new AggregateException(
                        "迁移失败，且事务回滚失败。", exception, rollbackException);
                }
                probe?.RecordRollback();
                transactionCompleted = true;
            }

            if (exception is LegacyMigrationRejectedException rejected)
            {
                return new(true, false, 0, 0, 0, "", rejected.Message);
            }
            throw;
        }
    }


    private static async Task<LegacySnapshot> ReadLegacyAsync(
        string path, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(path, SqliteOpenMode.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
        var userVersion = await ScalarIntAsync(connection, "PRAGMA user_version", cancellationToken)
            .ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "sessions", cancellationToken).ConfigureAwait(false)
            || !await TableExistsAsync(connection, "checkins", cancellationToken).ConfigureAwait(false))
        {
            return new(false, userVersion, 0, Array.Empty<LegacySession>(), Array.Empty<LegacyCheckin>());
        }

        var sessionColumns = await ColumnsAsync(connection, "sessions", cancellationToken).ConfigureAwait(false);
        var identityColumnCount = new[] { "external_source", "external_uid", "external_key" }
            .Count(sessionColumns.Contains);
        var checkinColumns = await ColumnsAsync(connection, "checkins", cancellationToken).ConfigureAwait(false);
        var sessions = await ReadSessionsAsync(connection, sessionColumns, cancellationToken).ConfigureAwait(false);
        var checkins = await ReadCheckinsAsync(connection, checkinColumns, cancellationToken).ConfigureAwait(false);
        return new(true, userVersion, identityColumnCount, sessions, checkins);
    }

    private static async Task<IReadOnlyList<LegacySession>> ReadSessionsAsync(
        SqliteConnection connection, IReadOnlySet<string> columns, CancellationToken cancellationToken)
    {
        var orderBy = columns.Contains("id") ? " ORDER BY id" : string.Empty;
        var sql = $"""
            SELECT {Expr(columns, "id", "0")} AS id,
                   {Expr(columns, "name")} AS name,
                   {Expr(columns, "date")} AS date,
                   {Expr(columns, "operator_callsign")} AS operator_callsign,
                   {Expr(columns, "repeater_name")} AS repeater_name,
                   {Expr(columns, "started_at")} AS started_at,
                   {Expr(columns, "ended_at")} AS ended_at,
                   {Expr(columns, "excel_path")} AS excel_path,
                   {Expr(columns, "status", "'active'")} AS status,
                   {Expr(columns, "created_at")} AS created_at,
                   {Expr(columns, "updated_at")} AS updated_at,
                   {Expr(columns, "excel_sheet_name")} AS excel_sheet_name,
                   {Expr(columns, "external_source")} AS external_source,
                   {Expr(columns, "external_uid")} AS external_uid,
                   {Expr(columns, "external_key")} AS external_key
            FROM sessions{orderBy}
            """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<LegacySession>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new(
                GetLong(reader, 0), GetText(reader, 1), GetText(reader, 2), GetText(reader, 3),
                GetText(reader, 4), GetText(reader, 5), GetText(reader, 6), GetText(reader, 7),
                GetText(reader, 8), GetText(reader, 9), GetText(reader, 10), GetText(reader, 11),
                GetText(reader, 12), GetText(reader, 13), GetText(reader, 14)));
        }
        return rows;
    }

    private static async Task<IReadOnlyList<LegacyCheckin>> ReadCheckinsAsync(
        SqliteConnection connection, IReadOnlySet<string> columns, CancellationToken cancellationToken)
    {
        var orderByColumns = new List<string>();
        if (columns.Contains("session_id"))
        {
            orderByColumns.Add("session_id");
        }
        if (columns.Contains("sequence_no"))
        {
            orderByColumns.Add("sequence_no");
        }
        if (columns.Contains("id"))
        {
            orderByColumns.Add("id");
        }
        var orderBy = orderByColumns.Count == 0
            ? string.Empty
            : $" ORDER BY {string.Join(", ", orderByColumns)}";
        var sql = $"""
            SELECT {Expr(columns, "id", "0")} AS id,
                   {Expr(columns, "session_id", "0")} AS session_id,
                   {Expr(columns, "sequence_no", "0")} AS sequence_no,
                   {Expr(columns, "checkin_time")} AS checkin_time,
                   {Expr(columns, "callsign")} AS callsign,
                   {Expr(columns, "qth_raw")} AS qth_raw,
                   {Expr(columns, "qth_standard")} AS qth_standard,
                   {Expr(columns, "device_raw")} AS device_raw,
                   {Expr(columns, "device_standard")} AS device_standard,
                   {Expr(columns, "antenna_raw")} AS antenna_raw,
                   {Expr(columns, "antenna_standard")} AS antenna_standard,
                   {Expr(columns, "power_raw")} AS power_raw,
                   {Expr(columns, "power_standard")} AS power_standard,
                   {Expr(columns, "signal")} AS signal,
                   {Expr(columns, "source")} AS source,
                   {Expr(columns, "raw_input")} AS raw_input,
                   {Expr(columns, "unmatched")} AS unmatched,
                   {Expr(columns, "is_deleted", "0")} AS is_deleted,
                   {Expr(columns, "created_at")} AS created_at,
                   {Expr(columns, "updated_at")} AS updated_at
            FROM checkins{orderBy}
            """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<LegacyCheckin>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new(
                GetLong(reader, 0), GetLong(reader, 1), GetInt(reader, 2), GetText(reader, 3),
                GetText(reader, 4), GetText(reader, 5), GetText(reader, 6), GetText(reader, 7),
                GetText(reader, 8), GetText(reader, 9), GetText(reader, 10), GetText(reader, 11),
                GetText(reader, 12), GetText(reader, 13), GetText(reader, 14), GetText(reader, 15),
                GetText(reader, 16), GetInt(reader, 17), GetText(reader, 18), GetText(reader, 19)));
        }
        return rows;
    }

    private static string Expr(IReadOnlySet<string> columns, string column, string fallback = "''") =>
        columns.Contains(column) ? $"COALESCE(\"{column}\", {fallback})" : fallback;

    private sealed class LegacyMigrationRejectedException(string message) : Exception(message);


    private static bool IsPathUnderRoot(string root, string path) =>
        WindowsAnchoredFileSystem.IsPathUnderRoot(root, path);

    private static void VerifySyntheticRootIdentity(
        string syntheticRoot,
        string identityPath,
        LegacyFileIdentity expectedIdentity)
    {
        if (!Directory.Exists(syntheticRoot) || !IsPathUnderRoot(syntheticRoot, identityPath))
        {
            throw new IOException("合成迁移临时根路径已变化。" );
        }
        LegacyMigrationSnapshot.EnsureNoReparsePath(syntheticRoot);
        if (LegacyMigrationSnapshot.GetPathIdentity(identityPath, "复核合成迁移临时根身份失败")
            != expectedIdentity)
        {
            throw new IOException("合成迁移临时根身份发生变化。" );
        }
    }

    private static async Task<string> CreateBackupAsync(
        string normalizedSnapshotPath,
        string backupRoot,
        string syntheticRoot,
        string rootIdentityPath,
        LegacyFileIdentity syntheticRootIdentity,
        string expectedSha256,
        CancellationToken cancellationToken,
        LegacyMigrationExecutionProbe? probe)
    {
        LegacyMigrationSnapshot.EnsureNoReparsePath(backupRoot);
        VerifySyntheticRootIdentity(syntheticRoot, rootIdentityPath, syntheticRootIdentity);
        using var backupRootHandle = WindowsAnchoredFileSystem.OpenDirectoryAnchored(backupRoot);
        probe?.BackupDirectoryAnchored?.Invoke(backupRoot);
        var targetName = probe?.BackupTargetOverride is { } targetOverride
            ? ResolveBackupTargetName(backupRoot, targetOverride)
            : $"legacy-python-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db";
        VerifySyntheticRootIdentity(syntheticRoot, rootIdentityPath, syntheticRootIdentity);

        SafeFileHandle? targetHandle = null;
        try
        {
            probe?.RecordBackupCreateNew();
            targetHandle = WindowsAnchoredFileSystem.CreateFileAnchored(backupRootHandle, targetName);
            var targetPath = WindowsAnchoredFileSystem.GetFinalPathUnderRoot(
                targetHandle, syntheticRoot, "创建迁移备份后复核最终路径失败");
            probe?.BackupFileCreated?.Invoke(targetHandle, targetPath);
            var written = await CopyToHandleAsync(
                normalizedSnapshotPath, targetHandle, cancellationToken).ConfigureAwait(false);
            RandomAccess.FlushToDisk(targetHandle);
            var actualSha256 = await ComputeHandleSha256Async(
                targetHandle, written, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException("迁移备份与已验证的私有快照哈希不一致。" );
            }
            return targetPath;
        }
        catch (Exception backupException)
        {
            if (targetHandle is not null)
            {
                try
                {
                    WindowsAnchoredFileSystem.DeleteByHandle(targetHandle, "按句柄清理迁移备份失败");
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(
                        "迁移备份失败，且无法按句柄清理本次创建的文件；可能存在 partial 残留。",
                        backupException, cleanupException);
                }
            }
            throw;
        }
        finally
        {
            targetHandle?.Dispose();
        }
    }

    private static string ResolveBackupTargetName(string backupRoot, string targetOverride)
    {
        var fullPath = Path.GetFullPath(targetOverride);
        var name = Path.GetFileName(fullPath);
        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(name)
            || name is "." or ".."
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(parent ?? string.Empty),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupRoot)),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("迁移备份覆盖名称必须是隔离备份目录下的单个文件名。");
        }
        return name;
    }

    private static async Task<long> CopyToHandleAsync(
        string sourcePath, SafeFileHandle destination, CancellationToken cancellationToken)
    {
        const int bufferSize = 128 * 1024;
        await using var source = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[bufferSize];
        long offset = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            await RandomAccess.WriteAsync(destination, buffer.AsMemory(0, read), offset, cancellationToken)
                .ConfigureAwait(false);
            offset += read;
        }
        return offset;
    }

    private static async Task<string> ComputeHandleSha256Async(
        SafeFileHandle handle, long length, CancellationToken cancellationToken)
    {
        const int bufferSize = 128 * 1024;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[bufferSize];
        long offset = 0;
        while (offset < length)
        {
            var read = await RandomAccess.ReadAsync(
                handle, buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - offset)), offset,
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("迁移备份在哈希复核期间提前结束。" );
            }
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        if (RandomAccess.GetLength(handle) != length)
        {
            throw new IOException("迁移备份长度在哈希复核期间发生变化。" );
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<SqliteConnection> OpenAsync(
        string path, SqliteOpenMode mode, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 2500; PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        Add(command, "$name", table);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task<HashSet<string>> ColumnsAsync(
        SqliteConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }
        return columns;
    }

    private static async Task<LegacyImportResult?> ReadMigrationMarkerResultAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var marker = await ReadMigrationMarkerAsync(connection, cancellationToken).ConfigureAwait(false);
        if (marker is not null)
        {
            if (marker.Status is "completed" or "skipped-native-data-exists")
            {
                var mappingCount = marker.MappingVersion == MappingVersion
                    && !string.IsNullOrWhiteSpace(marker.Source)
                    && marker.MappedSessions.HasValue
                    ? await CountSessionMappingsAsync(connection, marker.Source, cancellationToken)
                        .ConfigureAwait(false)
                    : -1;
                var traceable = marker.MappingVersion == MappingVersion
                    && marker.MappedSessions == mappingCount;
                var message = marker.Status == "skipped-native-data-exists"
                    ? "原生数据库已有数据，未导入旧版数据库；该标记不能证明旧版数据库已经完成过迁移，历史映射不可追溯。"
                    : traceable
                        ? "旧版数据库已经完成过迁移。"
                        : "旧版数据库已经完成过迁移；历史映射不可追溯。";
                return new(true, false, 0, 0, 0, "", message);
            }

            return new(true, false, 0, 0, 0, "",
                "原生迁移标记状态无法识别，已拒绝重复导入。");
        }
        return null;
    }

    private static async Task<MigrationMarker?> ReadMigrationMarkerAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM native_meta WHERE key = $key LIMIT 1";
        Add(command, "$key", MigrationKey);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result is null) return null;
        var value = Convert.ToString(result, CultureInfo.InvariantCulture) ?? "";

        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new("", 0, null, null);
            }

            var status = root.TryGetProperty("status", out var statusValue)
                && statusValue.ValueKind == JsonValueKind.String
                ? statusValue.GetString() ?? ""
                : "";
            var source = root.TryGetProperty("source", out var sourceValue)
                && sourceValue.ValueKind == JsonValueKind.String
                ? sourceValue.GetString()
                : null;
            var mappingVersion = root.TryGetProperty("mappingVersion", out var mappingVersionValue)
                && mappingVersionValue.TryGetInt32(out var parsedMappingVersion)
                ? parsedMappingVersion
                : 0;
            int? mappedSessions = root.TryGetProperty("mappedSessions", out var mappedSessionsValue)
                && mappedSessionsValue.TryGetInt32(out var parsedMappedSessions)
                ? parsedMappedSessions
                : null;
            return new(status, mappingVersion, source, mappedSessions);
        }
        catch (JsonException)
        {
            return new("", 0, null, null);
        }
    }

    private static async Task<int> CountSessionMappingsAsync(
        SqliteConnection connection, string source, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM native_meta WHERE substr(key, 1, length($prefix)) = $prefix";
        Add(command, "$prefix", SourceMappingKeyPrefix(source));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static async Task WriteMarkerAsync(
        SqliteConnection connection, object marker, CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO native_meta(key, value) VALUES($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        Add(command, "$key", MigrationKey);
        Add(command, "$value", JsonSerializer.Serialize(marker));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string? ValidateLegacy(LegacySnapshot legacy)
    {
        if (!legacy.HasRequiredTables)
        {
            return "旧版数据库缺少 sessions/checkins 表，未导入。";
        }

        var expected = legacy.UserVersion >= 1 && legacy.UserVersion <= 5 ? 0
            : legacy.UserVersion >= 6 && legacy.UserVersion <= 10 ? 3 : -1;
        if (expected < 0)
        {
            return $"旧库 PRAGMA user_version={legacy.UserVersion} 不在已核实的 v1-v10 范围内，已拒绝整批导入。";
        }
        if (legacy.IdentityColumnCount != expected)
        {
            return $"旧库 v{legacy.UserVersion} 的身份列契约不匹配，已拒绝整批导入。";
        }

        var sessionIds = new HashSet<long>();
        var names = new HashSet<(string Date, string Name)>();
        var identities = new HashSet<(string Source, string Uid, string Key)>();
        foreach (var session in legacy.Sessions)
        {
            if (!sessionIds.Add(session.Id))
            {
                return "旧库存在重复场次ID，已拒绝整批导入。";
            }
            var date = string.IsNullOrWhiteSpace(session.Date) ? "1970-01-01" : session.Date;
            var name = string.IsNullOrWhiteSpace(session.Name) ? "旧版场次" : session.Name;
            if (!names.Add((date, name)))
            {
                return "旧库存在同日同名的多个场次，已拒绝整批导入。";
            }
            var parts = new[] { session.ExternalSource, session.ExternalUid, session.ExternalKey }
                .Count(value => !string.IsNullOrWhiteSpace(value));
            if (parts is > 0 and < 3)
            {
                return "旧场次身份三元组部分为空，已拒绝整批导入。";
            }
            if (parts == 3 && !identities.Add((session.ExternalSource, session.ExternalUid, session.ExternalKey)))
            {
                return "旧库存在重复身份三元组，已拒绝整批导入。";
            }
        }
        return null;
    }

    private static string GetIdentityType(LegacySession session) =>
        string.IsNullOrWhiteSpace(session.ExternalSource)
            && string.IsNullOrWhiteSpace(session.ExternalUid)
            && string.IsNullOrWhiteSpace(session.ExternalKey) ? "none" : "external-triple";

    private static bool MatchesMapping(
        LegacySessionMapping mapping, string source, LegacySession session, string date, string name) =>
        string.Equals(mapping.Source, source, StringComparison.Ordinal)
        && mapping.OldSessionId == session.Id && mapping.NativeSessionId > 0
        && !string.IsNullOrWhiteSpace(mapping.BackupPath)
        && !string.IsNullOrWhiteSpace(mapping.Decision)
        && !string.IsNullOrWhiteSpace(mapping.Reason)
        && string.Equals(mapping.Date, date, StringComparison.Ordinal)
        && string.Equals(mapping.Name, name, StringComparison.Ordinal)
        && string.Equals(mapping.IdentityType, GetIdentityType(session), StringComparison.Ordinal)
        && string.Equals(mapping.ExternalSource, session.ExternalSource, StringComparison.Ordinal)
        && string.Equals(mapping.ExternalUid, session.ExternalUid, StringComparison.Ordinal)
        && string.Equals(mapping.ExternalKey, session.ExternalKey, StringComparison.Ordinal);

    private static string SourceMappingKeyPrefix(string source)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        return $"{SessionMappingKeyPrefix}{hash}:";
    }

    private static string SessionMappingKey(string source, long oldSessionId) =>
        $"{SourceMappingKeyPrefix(source)}{oldSessionId.ToString(CultureInfo.InvariantCulture)}";

    private static async Task<LegacySessionMapping?> ReadSessionMappingAsync(
        SqliteConnection connection, SqliteTransaction transaction, string source,
        long oldSessionId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM native_meta WHERE key = $key LIMIT 1";
        Add(command, "$key", SessionMappingKey(source, oldSessionId));
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result is null) return null;
        var value = Convert.ToString(result, CultureInfo.InvariantCulture) ?? "";
        try
        {
            return JsonSerializer.Deserialize<LegacySessionMapping>(value)
                ?? throw new JsonException("旧场次映射为空。");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("已持久化的旧场次映射无法读取。", exception);
        }
    }

    private static async Task WriteSessionMappingAsync(
        SqliteConnection connection, SqliteTransaction transaction, LegacySessionMapping mapping,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO native_meta(key, value) VALUES($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        Add(command, "$key", SessionMappingKey(mapping.Source, mapping.OldSessionId));
        Add(command, "$value", JsonSerializer.Serialize(mapping));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> SessionMatchesAsync(
        SqliteConnection connection, SqliteTransaction transaction, long id,
        string date, string name, CancellationToken cancellationToken) =>
        await ExistsAsync(connection, transaction,
            "SELECT 1 FROM sessions WHERE id = $id AND date = $date AND name = $name LIMIT 1",
            new[] { ("$id", (object)id), ("$date", (object)date), ("$name", (object)name) },
            cancellationToken).ConfigureAwait(false);

    private static async Task<long?> FindSessionAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        string date, string name, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM sessions WHERE date = $date AND name = $name LIMIT 1";
        Add(command, "$date", date);
        Add(command, "$name", name);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<bool> ExistsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string sql,
        IReadOnlyList<(string Name, object Value)> parameters, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            Add(command, parameter.Name, parameter.Value);
        }
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private static async Task<int> ScalarIntAsync(
        SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static string NormalizeStatus(string value) =>
        string.Equals(value, "ended", StringComparison.OrdinalIgnoreCase) ? "ended" : "active";

    private static string FallbackNow(string value) => string.IsNullOrWhiteSpace(value)
        ? DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        : value;

    private static string GetText(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture) ?? "";

    private static long GetLong(SqliteDataReader reader, int ordinal) =>
        long.TryParse(GetText(reader, ordinal), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : 0;

    private static int GetInt(SqliteDataReader reader, int ordinal) =>
        int.TryParse(GetText(reader, ordinal), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : 0;

    private static void Add(SqliteCommand command, string name, object value) =>
        command.Parameters.AddWithValue(name, value);

    private sealed record LegacySnapshot(
        bool HasRequiredTables,
        int UserVersion,
        int IdentityColumnCount,
        IReadOnlyList<LegacySession> Sessions,
        IReadOnlyList<LegacyCheckin> Checkins);

    private sealed record LegacySessionPlan(
        LegacySession Session, string Date, string Name, long? NativeSessionId);

    private sealed record LegacySessionMapping(
        string Source, string BackupPath, long OldSessionId, long NativeSessionId,
        string Date, string Name, string IdentityType,
        string ExternalSource, string ExternalUid, string ExternalKey,
        string Decision, string Reason);

    private sealed record MigrationMarker(
        string Status, int MappingVersion, string? Source, int? MappedSessions);

    private sealed record LegacySession(
        long Id, string Name, string Date, string OperatorCallsign, string RepeaterName,
        string StartedAt, string EndedAt, string ExcelPath, string Status,
        string CreatedAt, string UpdatedAt, string ExcelSheetName,
        string ExternalSource, string ExternalUid, string ExternalKey);

    private sealed record LegacyCheckin(
        long Id, long SessionId, int SequenceNo, string CheckinTime, string Callsign,
        string QthRaw, string QthStandard, string DeviceRaw, string DeviceStandard,
        string AntennaRaw, string AntennaStandard, string PowerRaw, string PowerStandard,
        string Signal, string Source, string RawInput, string Unmatched, int IsDeleted,
        string CreatedAt, string UpdatedAt);
}
