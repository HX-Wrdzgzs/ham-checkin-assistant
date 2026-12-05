using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Core.Storage.NativeBackups;

public sealed class NativeBackupService
{
    private const int CurrentFormatVersion = 1;
    private const string SnapshotFileName = "snapshot.db";
    private const string ManifestFileName = "manifest.json";
    private const string PublishLockFileName = ".publish.lock";
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly NativeStore _store;
    private readonly string _databasePath;
    private readonly string _nativeBackupRoot;
    private readonly string _restoredRoot;
    private readonly Action<NativeBackupFaultPoint>? _faultInjector;

    public NativeBackupService(NativeStore store, string nativeBackupRoot)
        : this(store, nativeBackupRoot, null)
    {
    }

    internal NativeBackupService(
        NativeStore store,
        string nativeBackupRoot,
        Action<NativeBackupFaultPoint>? faultInjector)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeBackupRoot);
        _store = store;
        _databasePath = Path.GetFullPath(store.DatabasePath);
        _nativeBackupRoot = Path.GetFullPath(nativeBackupRoot);
        _restoredRoot = Path.Combine(_nativeBackupRoot, "restored");
        _faultInjector = faultInjector;
    }

    public string RestoreRootPath => _restoredRoot;

    public string InventoryStatus { get; private set; } = "尚未扫描备份目录。";

    public async Task<IReadOnlyList<NativeBackupManifest>> ScanAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await Task.Run(
                () => ScanCoreAsync(cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            InventoryStatus = $"备份状态读取失败，Native 备份目录占用未知：{exception.GetType().Name}: {exception.Message}";
            throw;
        }
    }

    public async Task<NativeBackupManifest> CreateBackupAsync(
        Guid backupId,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var readinessLease = await _store.AcquireReadyLeaseAsync(cancellationToken)
            .ConfigureAwait(false);
        if (backupId == Guid.Empty)
        {
            throw new ArgumentException("备份 ID 不能为空。", nameof(backupId));
        }

        if (!File.Exists(_databasePath))
        {
            throw new FileNotFoundException("Native 数据库不存在；未创建备份。", _databasePath);
        }

        try
        {
            _ = await InspectDatabaseAsync(
                _databasePath,
                cancellationToken,
                allowWalJournalMode: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new IOException(
                $"备份未发布；Native 数据库未通过只读完整性预检。 {exception.GetType().Name}: {exception.Message}",
                exception);
        }

        Directory.CreateDirectory(_nativeBackupRoot);
        EnsureOrdinaryDirectory(_nativeBackupRoot);
        progress?.Report("正在获取跨进程备份发布锁…");
        await using var publishLock = AcquirePublishLock();
        progress?.Report("发布锁已取得；正在扫描已发布 manifest 并分配序号…");

        string? publishedDirectory = null;
        try
        {
            var sequence = await NextSequenceAsync(cancellationToken).ConfigureAwait(false);
            var existing = await FindPublishedBackupAsync(backupId, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                progress?.Report($"备份 #{existing.Sequence} 已发布；重试返回既有包。");
                return existing;
            }
            var stagingDirectory = Path.Combine(
                _nativeBackupRoot,
                $"staging-{backupId:N}-{Guid.NewGuid():N}");
            var finalDirectory = Path.Combine(_nativeBackupRoot, BackupDirectoryName(sequence, backupId));
            Directory.CreateDirectory(stagingDirectory);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                Inject(NativeBackupFaultPoint.BeforeSnapshot);
                progress?.Report("正在同卷暂存 SQLite 在线快照…");
                var snapshotPath = Path.Combine(stagingDirectory, SnapshotFileName);
                await Task.Run(
                    () => CreateSqliteSnapshot(snapshotPath),
                    cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                progress?.Report("正在对暂存快照执行只读完整性校验…");
                var sha256 = await ComputeSha256Async(snapshotPath, cancellationToken)
                    .ConfigureAwait(false);
                var inspection = await InspectDatabaseAsync(snapshotPath, cancellationToken)
                    .ConfigureAwait(false);
                var manifest = new NativeBackupManifest
                {
                    FormatVersion = CurrentFormatVersion,
                    BackupId = backupId.ToString("N"),
                    Sequence = sequence,
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                    SchemaVersion = inspection.SchemaVersion,
                    SqliteRuntimeVersion = inspection.SqliteRuntimeVersion,
                    TableCounts = inspection.TableCounts,
                    Sha256 = sha256,
                    QuickCheck = inspection.QuickCheck,
                    ForeignKeyViolations = inspection.ForeignKeyViolations,
                    Checkpoint = null
                };
                await WriteManifestAsync(
                    Path.Combine(stagingDirectory, ManifestFileName),
                    manifest,
                    cancellationToken).ConfigureAwait(false);
                _ = await ValidatePackageAsync(stagingDirectory, null, cancellationToken)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                Inject(NativeBackupFaultPoint.BeforePublish);
                progress?.Report("暂存包已验证；正在同卷移动到已发布目录…");
                if (Directory.Exists(finalDirectory) || File.Exists(finalDirectory))
                {
                    throw new IOException("发布目标已被占用；未覆盖现有内容。");
                }

                Directory.Move(stagingDirectory, finalDirectory);
                publishedDirectory = finalDirectory;
                Inject(NativeBackupFaultPoint.AfterPublish);
                var verified = await ValidatePackageAsync(
                    finalDirectory,
                    BackupDirectoryName(sequence, backupId),
                    cancellationToken).ConfigureAwait(false);
                progress?.Report($"备份 #{sequence} 已发布并复验。");
                return verified;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                var outcome = publishedDirectory is not null
                    ? $"包已移动到“{publishedDirectory}”，但最终复验/确认未完成；请刷新状态核验。"
                    : $"备份未发布；未完成暂存保留在“{stagingDirectory}”，不会作为可恢复备份。";
                throw new IOException(
                    $"{outcome} {exception.GetType().Name}: {exception.Message}",
                    exception);
            }
        }
        catch (OperationCanceledException exception)
        {
            var outcome = publishedDirectory is not null
                ? $"备份已发布到“{publishedDirectory}”，但取消导致最终复验/确认未完成；请刷新状态核验。"
                : "备份已取消；任何未发布暂存都不会被认作备份。";
            progress?.Report(outcome);
            throw new OperationCanceledException(outcome, exception, cancellationToken);
        }
    }

    public async Task<string> RestoreBackupAsync(
        Guid backupId,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var readinessLease = await _store.AcquireReadyLeaseAsync(cancellationToken)
            .ConfigureAwait(false);
        if (backupId == Guid.Empty)
        {
            throw new ArgumentException("备份 ID 不能为空。", nameof(backupId));
        }

        if (!Directory.Exists(_nativeBackupRoot))
        {
            throw new DirectoryNotFoundException("Native 备份目录不存在。");
        }

        EnsureOrdinaryDirectory(_nativeBackupRoot);
        progress?.Report("正在获取跨进程备份发布锁…");
        await using var publishLock = AcquirePublishLock();
        var sourceDirectory = await FindPublishedBackupDirectoryAsync(
            backupId, cancellationToken).ConfigureAwait(false);
        if (sourceDirectory is null)
        {
            throw new FileNotFoundException($"找不到已发布备份 {backupId:N}。");
        }

        progress?.Report("正在只读校验所选备份…");
        _ = await ValidatePackageAsync(
            sourceDirectory,
            Path.GetFileName(sourceDirectory),
            cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(_restoredRoot);
        EnsureOrdinaryDirectory(_restoredRoot);
        var restoredDirectory = Path.Combine(_restoredRoot, RestoreDirectoryName(backupId));
        if (Directory.Exists(restoredDirectory) || File.Exists(restoredDirectory))
        {
            throw new IOException($"恢复目标已占用，拒绝覆盖：{restoredDirectory}");
        }

        var stagingDirectory = Path.Combine(
            _restoredRoot,
            $"staging-restore-{backupId:N}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        var published = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Inject(NativeBackupFaultPoint.BeforeRestoreCopy);
            progress?.Report($"正在“{_restoredRoot}”同卷暂存独立副本…");
            await CopyFileAsync(
                Path.Combine(sourceDirectory, SnapshotFileName),
                Path.Combine(stagingDirectory, SnapshotFileName),
                cancellationToken).ConfigureAwait(false);
            await CopyFileAsync(
                Path.Combine(sourceDirectory, ManifestFileName),
                Path.Combine(stagingDirectory, ManifestFileName),
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            Inject(NativeBackupFaultPoint.BeforeRestorePublish);
            progress?.Report("正在只读复验恢复副本并发布到固定隔离目录…");
            _ = await ValidatePackageAsync(stagingDirectory, null, cancellationToken)
                .ConfigureAwait(false);
            EnsureRestorePathIsIndependent(
                Path.Combine(restoredDirectory, SnapshotFileName));
            if (Directory.Exists(restoredDirectory) || File.Exists(restoredDirectory))
            {
                throw new IOException($"恢复目标已被占用，拒绝覆盖：{restoredDirectory}");
            }

            Directory.Move(stagingDirectory, restoredDirectory);
            published = true;
            Inject(NativeBackupFaultPoint.AfterRestorePublish);
            _ = await ValidatePackageAsync(
                restoredDirectory,
                RestoreDirectoryName(backupId),
                cancellationToken).ConfigureAwait(false);
            progress?.Report(
                $"已生成未激活的独立恢复副本；当前活动数据库未更改：{Path.Combine(restoredDirectory, SnapshotFileName)}");
            return Path.Combine(restoredDirectory, SnapshotFileName);
        }
        catch (OperationCanceledException exception)
        {
            if (published)
            {
                var publishedOutcome =
                    $"恢复副本已发布到“{restoredDirectory}”，但取消导致最终复验/确认未完成；请刷新状态核验。活动数据库未被替换。";
                progress?.Report(publishedOutcome);
                throw new OperationCanceledException(publishedOutcome, exception, cancellationToken);
            }

            const string outcome = "恢复已取消；独立副本尚未发布，暂存保留且不会被认作恢复副本。";
            progress?.Report(outcome);
            throw new OperationCanceledException(outcome, exception, cancellationToken);
        }
        catch (Exception exception)
        {
            var outcome = published
                ? $"恢复副本已移动到“{restoredDirectory}”，但最终复验/确认未完成；请刷新状态核验。活动数据库未被替换。"
                : $"恢复失败；未发布独立副本，暂存保留在“{stagingDirectory}”。活动数据库未被更改。";
            throw new IOException(
                $"{outcome} {exception.GetType().Name}: {exception.Message}",
                exception);
        }
    }

    private async Task<IReadOnlyList<NativeBackupManifest>> ScanCoreAsync(
        CancellationToken cancellationToken)
    {
        FileAttributes rootAttributes;
        try
        {
            Inject(NativeBackupFaultPoint.BeforeInventoryRootCheck);
            rootAttributes = File.GetAttributes(_nativeBackupRoot);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            InventoryStatus =
                $"尚无 Native 备份；固定目录：{_nativeBackupRoot}；Native 备份目录占用 0 B；{AvailableSpaceDescription(_nativeBackupRoot)}";
            return Array.Empty<NativeBackupManifest>();
        }

        if ((rootAttributes & FileAttributes.Directory) == 0)
        {
            throw new InvalidDataException($"Native 备份路径不是目录：{_nativeBackupRoot}");
        }

        EnsureOrdinaryDirectory(_nativeBackupRoot);
        var results = new List<NativeBackupManifest>();
        foreach (var directory in Directory.EnumerateDirectories(
                     _nativeBackupRoot, "backup-*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                results.Add(await ValidatePackageAsync(
                    directory, Path.GetFileName(directory), cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                results.Add(StatusEntry(
                    Path.GetFileName(directory),
                    "不可用/校验失败",
                    directory,
                    exception.Message));
            }
        }

        if (Directory.Exists(_restoredRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(
                         _restoredRoot, "restore-*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var name = Path.GetFileName(directory);
                    var manifest = await ValidatePackageAsync(
                        directory, name, cancellationToken).ConfigureAwait(false);
                    results.Add(manifest with
                    {
                        State = "已恢复独立副本",
                        Details = Path.Combine(directory, SnapshotFileName)
                    });
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    results.Add(StatusEntry(
                        Path.GetFileName(directory),
                        "恢复副本校验失败",
                        directory,
                        exception.Message));
                }
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(
                     _nativeBackupRoot, "staging-*", SearchOption.TopDirectoryOnly))
        {
            results.Add(StatusEntry(
                Path.GetFileName(directory),
                "未发布暂存",
                directory,
                "可能仍在创建，也可能是中断后遗留；不会作为可恢复备份，也不会自动清理。"));
        }

        if (Directory.Exists(_restoredRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(
                         _restoredRoot, "staging-restore-*", SearchOption.TopDirectoryOnly))
            {
                results.Add(StatusEntry(
                    Path.GetFileName(directory),
                    "未发布恢复暂存",
                    directory,
                    "可能仍在恢复，也可能是中断后遗留；不会作为恢复副本，也不会自动清理。"));
            }
        }

        var validCount = results.Count(item => item.State == "已验证");
        var restoredCount = results.Count(item => item.State == "已恢复独立副本");
        var invalid = results.Where(item =>
            item.State.Contains("失败", StringComparison.Ordinal)
            || item.State.Contains("不可用", StringComparison.Ordinal));
        var staging = results.Where(item => item.State.Contains("暂存", StringComparison.Ordinal));
        var totalBytes = MeasureDirectoryBytes(_nativeBackupRoot);
        var space = AvailableSpaceDescription(_nativeBackupRoot);
        var details = invalid.Select(item => $"{item.State} {item.BackupId}: {item.Details}")
            .Concat(staging.Select(item => $"{item.State} {item.BackupId}: {item.Details}"));
        var suffix = details.Any() ? $"；注意：{string.Join("；", details)}" : string.Empty;
        InventoryStatus =
            $"已验证备份 {validCount} 个，已恢复独立副本 {restoredCount} 个；Native 备份目录占用 {FormatBytes(totalBytes)}；{space}{suffix}";
        return results
            .OrderByDescending(item => item.Sequence)
            .ThenBy(item => item.State, StringComparer.Ordinal)
            .ThenBy(item => item.BackupId, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<long> NextSequenceAsync(CancellationToken cancellationToken)
    {
        long maximum = 0;
        var sequences = new HashSet<long>();
        var backupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in Directory.EnumerateDirectories(
                     _nativeBackupRoot, "backup-*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = await ReadManifestAsync(directory, cancellationToken).ConfigureAwait(false);
            ValidateManifestShape(manifest);
            if (!string.Equals(
                    Path.GetFileName(directory),
                    BackupDirectoryName(manifest.Sequence, Guid.ParseExact(manifest.BackupId, "N")),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"已发布目录与 manifest 不匹配，拒绝分配新序号：{directory}");
            }

            if (!sequences.Add(manifest.Sequence))
            {
                throw new InvalidDataException(
                    $"发现重复备份序号 {manifest.Sequence}；拒绝发布新包。");
            }

            if (!backupIds.Add(manifest.BackupId))
            {
                throw new InvalidDataException(
                    $"发现重复备份 ID {manifest.BackupId}；拒绝发布新包。");
            }

            maximum = Math.Max(maximum, manifest.Sequence);
        }

        return checked(maximum + 1);
    }

    private async Task<NativeBackupManifest?> FindPublishedBackupAsync(
        Guid backupId,
        CancellationToken cancellationToken)
    {
        var directory = await FindPublishedBackupDirectoryAsync(
            backupId, cancellationToken).ConfigureAwait(false);
        if (directory is null)
        {
            return null;
        }

        return await ValidatePackageAsync(
            directory, Path.GetFileName(directory), cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> FindPublishedBackupDirectoryAsync(
        Guid backupId,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_nativeBackupRoot))
        {
            return null;
        }

        foreach (var directory in Directory.EnumerateDirectories(
                     _nativeBackupRoot, "backup-*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = await ReadManifestAsync(directory, cancellationToken).ConfigureAwait(false);
            if (string.Equals(manifest.BackupId, backupId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                return directory;
            }
        }

        return null;
    }

    private async Task<NativeBackupManifest> ValidatePackageAsync(
        string directory,
        string? expectedDirectoryName,
        CancellationToken cancellationToken)
    {
        var directoryInfo = new DirectoryInfo(directory);
        if (!directoryInfo.Exists
            || (directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("备份包目录不存在或是重解析点。");
        }

        var manifest = await ReadManifestAsync(directory, cancellationToken).ConfigureAwait(false);
        ValidateManifestShape(manifest);
        var id = Guid.ParseExact(manifest.BackupId, "N");
        if (expectedDirectoryName is not null
            && !string.Equals(
                expectedDirectoryName,
                expectedDirectoryName.StartsWith("backup-", StringComparison.Ordinal)
                    ? BackupDirectoryName(manifest.Sequence, id)
                    : RestoreDirectoryName(id),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("目录名与 manifest 的备份 ID/序号不匹配。");
        }

        var snapshotPath = Path.Combine(directory, SnapshotFileName);
        var snapshotInfo = new FileInfo(snapshotPath);
        if (!snapshotInfo.Exists || (snapshotInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("备份包缺少普通文件 snapshot.db。");
        }

        if (File.Exists(snapshotPath + "-wal")
            || File.Exists(snapshotPath + "-shm")
            || File.Exists(snapshotPath + "-journal"))
        {
            throw new InvalidDataException("备份包依赖 SQLite sidecar；拒绝作为完整 Native 备份。");
        }

        var actualHash = await ComputeSha256Async(snapshotPath, cancellationToken)
            .ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(manifest.Sha256),
                Convert.FromHexString(actualHash)))
        {
            throw new InvalidDataException("snapshot.db 的 SHA-256 与 manifest 不匹配。");
        }

        var inspection = await InspectDatabaseAsync(snapshotPath, cancellationToken)
            .ConfigureAwait(false);
        if (inspection.QuickCheck != "ok"
            || inspection.ForeignKeyViolations != 0
            || inspection.SchemaVersion != manifest.SchemaVersion
            || !string.Equals(
                inspection.SqliteRuntimeVersion,
                manifest.SqliteRuntimeVersion,
                StringComparison.Ordinal)
            || !TableCountsMatch(manifest.TableCounts, inspection.TableCounts))
        {
            throw new InvalidDataException(
                "SQLite 只读校验与 manifest 不一致（quick_check、外键、schema、引擎版本或表计数）。");
        }

        return manifest with
        {
            State = "已验证",
            Details = directory,
        };
    }

    private async Task<NativeBackupManifest> ReadManifestAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, ManifestFileName);
        var info = new FileInfo(path);
        if (!info.Exists
            || (info.Attributes & FileAttributes.ReparsePoint) != 0
            || info.Length > 1024 * 1024)
        {
            throw new InvalidDataException("manifest.json 不存在、不是普通文件或超过 1 MiB。");
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync<NativeBackupManifest>(
                   stream, ManifestJsonOptions, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidDataException("manifest.json 内容为空。");
    }

    private static void ValidateManifestShape(NativeBackupManifest manifest)
    {
        if (manifest.FormatVersion != CurrentFormatVersion
            || string.IsNullOrWhiteSpace(manifest.BackupId)
            || !Guid.TryParseExact(manifest.BackupId, "N", out _)
            || manifest.Sequence <= 0
            || manifest.CreatedAtUtc == default
            || manifest.CreatedAtUtc.Offset != TimeSpan.Zero
            || manifest.SchemaVersion <= 0
            || string.IsNullOrWhiteSpace(manifest.SqliteRuntimeVersion)
            || manifest.TableCounts is null
            || manifest.TableCounts.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value < 0)
            || string.IsNullOrWhiteSpace(manifest.Sha256)
            || manifest.Sha256.Length != 64
            || manifest.QuickCheck != "ok"
            || manifest.ForeignKeyViolations != 0
            || manifest.Checkpoint is not null)
        {
            throw new InvalidDataException("manifest.json 的 Native 备份字段无效或不受支持。");
        }

        try
        {
            _ = Convert.FromHexString(manifest.Sha256);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("manifest.json 的 SHA-256 不是十六进制值。", exception);
        }
    }

    private void CreateSqliteSnapshot(string snapshotPath)
    {
        var source = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        };
        var destination = new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        };

        using var sourceConnection = new SqliteConnection(source.ToString());
        using var destinationConnection = new SqliteConnection(destination.ToString());
        sourceConnection.Open();
        destinationConnection.Open();
        sourceConnection.BackupDatabase(destinationConnection);

        using var command = destinationConnection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE";
        var journalMode = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!string.Equals(journalMode, "delete", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException(
                $"无法将快照整理为独立 SQLite 文件（journal_mode={journalMode ?? "unknown"}）。");
        }
    }

    private static async Task<DatabaseInspection> InspectDatabaseAsync(
        string databasePath,
        CancellationToken cancellationToken,
        bool allowWalJournalMode = false)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var quickCheck = await NativeStore.QuickCheckAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        var foreignKeyViolations = 0;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA foreign_key_check";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                foreignKeyViolations = checked(foreignKeyViolations + 1);
            }
        }

        var schemaVersion = await NativeStore.ValidateCurrentSchemaAsync(
            connection, cancellationToken).ConfigureAwait(false);

        string sqliteRuntimeVersion;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT sqlite_version()";
            sqliteRuntimeVersion = Convert.ToString(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture) ?? string.Empty;
        }

        string journalMode;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode";
            journalMode = Convert.ToString(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture) ?? string.Empty;
        }

        if (!string.Equals(journalMode, "delete", StringComparison.OrdinalIgnoreCase)
            && !(allowWalJournalMode
                && string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase)))
        {
            if (allowWalJournalMode)
            {
                throw new InvalidDataException(
                    $"SQLite 活动数据库 journal_mode 不受支持（journal_mode={journalMode}）。");
            }

            throw new InvalidDataException(
                $"SQLite 包不是独立数据库文件（journal_mode={journalMode}）。");
        }

        var tableNames = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT IN ('sqlite_master', 'sqlite_schema', 'sqlite_temp_master', 'sqlite_temp_schema') ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tableNames.Add(reader.GetString(0));
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM checkins
                     WHERE COALESCE(trim(submission_id), '') = '' OR sequence_no <= 0)
                    + (SELECT COUNT(*) FROM (
                        SELECT submission_id FROM checkins
                        GROUP BY submission_id HAVING COUNT(*) > 1))
                    + (SELECT COUNT(*) FROM (
                        SELECT session_id, sequence_no FROM checkins
                        WHERE is_deleted = 0
                        GROUP BY session_id, sequence_no HAVING COUNT(*) > 1))
                """;
            var markerViolations = Convert.ToInt64(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            if (markerViolations != 0)
            {
                throw new InvalidDataException(
                    $"P/J 提交标记无效：TxId=submission_id 与 Seq=sequence_no 不完整或不唯一（{markerViolations}）。");
            }
        }

        var tableCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var tableName in tableNames)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {QuoteIdentifier(tableName)}";
            tableCounts.Add(tableName, Convert.ToInt64(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture));
        }

        if (quickCheck != "ok")
        {
            throw new InvalidDataException($"SQLite quick_check 失败：{quickCheck}");
        }

        if (foreignKeyViolations != 0)
        {
            throw new InvalidDataException(
                $"SQLite foreign_key_check 发现 {foreignKeyViolations} 条违规。");
        }

        return new DatabaseInspection(
            schemaVersion,
            sqliteRuntimeVersion,
            quickCheck,
            foreignKeyViolations,
            tableCounts);
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task WriteManifestAsync(
        string path,
        NativeBackupManifest manifest,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            16 * 1024,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await JsonSerializer.SerializeAsync(
            stream, manifest, ManifestJsonOptions, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private static async Task CopyFileAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await source.CopyToAsync(destination, 64 * 1024, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        destination.Flush(flushToDisk: true);
    }

    private FileStream AcquirePublishLock()
    {
        try
        {
            return new FileStream(
                Path.Combine(_nativeBackupRoot, PublishLockFileName),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException exception)
        {
            throw new IOException(
                $"无法取得跨进程备份发布锁；另一个进程可能正在扫描/发布。未发布新备份。{exception.Message}",
                exception);
        }
    }

    private static void EnsureOrdinaryDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"Native 备份目录不存在或是重解析点：{path}");
        }
    }

    private void EnsureRestorePathIsIndependent(string destinationPath)
    {
        var fullDestination = Path.GetFullPath(destinationPath);
        if (string.Equals(fullDestination, _databasePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("恢复目标与活动 Native 数据库相同，拒绝继续。");
        }
    }

    private void Inject(NativeBackupFaultPoint point) => _faultInjector?.Invoke(point);

    private static bool TableCountsMatch(
        IReadOnlyDictionary<string, long> expected,
        IReadOnlyDictionary<string, long> actual) =>
        expected.Count == actual.Count
        && expected.All(pair =>
            actual.TryGetValue(pair.Key, out var count) && count == pair.Value);

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static NativeBackupManifest StatusEntry(
        string id,
        string state,
        string path,
        string details) =>
        new()
        {
            BackupId = id,
            State = state,
            Details = $"{path}: {details}",
        };

    private static long MeasureDirectoryBytes(string path)
    {
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            var directory = new DirectoryInfo(current);
            foreach (var file in directory.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    total = checked(total + file.Length);
                }
            }

            foreach (var child in directory.EnumerateDirectories())
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    pending.Push(child.FullName);
                }
            }
        }

        return total;
    }

    private static string AvailableSpaceDescription(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
            {
                return "可用空间未知：无法识别备份卷。";
            }

            var drive = new DriveInfo(root);
            return $"可用空间 {FormatBytes(drive.AvailableFreeSpace)}";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return $"可用空间未知：{exception.Message}";
        }
    }

    private static string FormatBytes(long bytes)
    {
        const double divisor = 1024d;
        var value = (double)bytes;
        var unit = "B";
        foreach (var next in new[] { "KiB", "MiB", "GiB", "TiB" })
        {
            if (value < divisor)
            {
                break;
            }

            value /= divisor;
            unit = next;
        }

        return $"{value:0.##} {unit}";
    }

    private static string BackupDirectoryName(long sequence, Guid backupId) =>
        $"backup-{sequence:D20}-{backupId:N}";

    private static string RestoreDirectoryName(Guid backupId) =>
        $"restore-{backupId:N}";

    private sealed record DatabaseInspection(
        int SchemaVersion,
        string SqliteRuntimeVersion,
        string QuickCheck,
        int ForeignKeyViolations,
        Dictionary<string, long> TableCounts);
}

internal enum NativeBackupFaultPoint
{
    BeforeSnapshot,
    BeforePublish,
    AfterPublish,
    BeforeRestoreCopy,
    BeforeRestorePublish,
    AfterRestorePublish,
    BeforeInventoryRootCheck
}
