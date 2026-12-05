using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace HamCheckin.Native.Core.Storage;

internal sealed class LegacyMigrationSnapshot : IAsyncDisposable
{
    private const int CopyBufferSize = 128 * 1024;
    private readonly List<SafeFileHandle> _sourceBarriers;
    private readonly string _privateDirectory;
    private SafeFileHandle? _targetReservation;

    private LegacyMigrationSnapshot(
        string sourcePath,
        string nativeDatabasePath,
        string privateDirectory,
        string snapshotPath,
        LegacyFileIdentity sourceIdentity,
        LegacyFileIdentity targetIdentity,
        string snapshotSha256,
        string schemaFingerprint,
        int userVersion,
        int sessionCount,
        int checkinCount,
        List<SafeFileHandle> sourceBarriers)
    {
        SourcePath = sourcePath;
        NativeDatabasePath = nativeDatabasePath;
        _privateDirectory = privateDirectory;
        SnapshotPath = snapshotPath;
        SourceIdentity = sourceIdentity;
        TargetIdentity = targetIdentity;
        SnapshotSha256 = snapshotSha256;
        SchemaFingerprint = schemaFingerprint;
        UserVersion = userVersion;
        SessionCount = sessionCount;
        CheckinCount = checkinCount;
        _sourceBarriers = sourceBarriers;
    }

    internal string SourcePath { get; }
    internal string NativeDatabasePath { get; }
    internal string SnapshotPath { get; }
    internal LegacyFileIdentity SourceIdentity { get; }
    internal LegacyFileIdentity TargetIdentity { get; }
    internal LegacyFileIdentity? TargetReservationIdentity { get; private set; }
    internal string SnapshotSha256 { get; }
    internal string SchemaFingerprint { get; }
    internal int UserVersion { get; }
    internal int SessionCount { get; }
    internal int CheckinCount { get; }

    internal static async Task<LegacyMigrationSnapshot> CaptureAsync(
        string selectedSourcePath,
        string nativeDatabasePath,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("旧库快照身份验证仅实现了 Windows FILE_ID_INFO。" );
        }

        var sourcePath = Path.GetFullPath(selectedSourcePath);
        var targetPath = Path.GetFullPath(nativeDatabasePath);
        EnsureNoReparsePath(sourcePath);
        EnsureNoReparsePath(targetPath);
        if (!File.Exists(sourcePath) || !File.Exists(targetPath))
        {
            throw new FileNotFoundException("所选旧库或已初始化的 Native 数据库不存在。", !File.Exists(sourcePath) ? sourcePath : targetPath);
        }

        var barriers = new List<SafeFileHandle>();
        string? privateDirectory = null;
        try
        {
            var sidecarsBefore = GetSidecarPaths(sourcePath);
            var sourceHandle = OpenReadBarrier(sourcePath);
            barriers.Add(sourceHandle);
            var sourceIdentity = GetIdentity(sourceHandle, "读取旧库身份失败");
            var targetIdentity = GetPathIdentity(targetPath, "读取 Native 目标身份失败");
            if (sourceIdentity == targetIdentity)
            {
                throw new InvalidDataException("所选旧库与 Native 目标是同一物理文件或硬链接别名。" );
            }

            var sidecarHandles = new Dictionary<string, (SafeFileHandle Handle, LegacyFileIdentity Identity)>(StringComparer.OrdinalIgnoreCase);
            if (sidecarsBefore.Contains(sourcePath + "-wal", StringComparer.OrdinalIgnoreCase)
                && sidecarsBefore.Contains(sourcePath + "-journal", StringComparer.OrdinalIgnoreCase))
            {
                throw new NotSupportedException("旧库同时存在 WAL 与 rollback journal，快照状态不明确。" );
            }
            foreach (var sidecar in sidecarsBefore)
            {
                EnsureNoReparsePath(sidecar);
                if (sidecar.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                var handle = OpenReadBarrier(sidecar);
                barriers.Add(handle);
                var identity = GetIdentity(handle, "读取旧库 sidecar 身份失败");
                if (identity == sourceIdentity || identity == targetIdentity)
                {
                    throw new InvalidDataException("旧库 sidecar 与源主库或 Native 目标别名。" );
                }
                sidecarHandles.Add(sidecar, (handle, identity));
            }

            EnsureSameSidecarSet(sourcePath, sidecarsBefore);
            var shmPresentBefore = File.Exists(sourcePath + "-shm");
            privateDirectory = Path.Combine(Path.GetTempPath(), $"HamCheckin.Native.LegacyMigration-{Guid.NewGuid():N}");
            Directory.CreateDirectory(privateDirectory);
            var workingPath = Path.Combine(privateDirectory, "working.db");
            await CopyHandleAsync(sourceHandle, workingPath, cancellationToken).ConfigureAwait(false);
            foreach (var sidecar in sidecarHandles)
            {
                var suffix = sidecar.Key.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ? "-wal" : "-journal";
                await CopyHandleAsync(sidecar.Value.Handle, workingPath + suffix, cancellationToken).ConfigureAwait(false);
            }

            EnsureSameSidecarSet(sourcePath, sidecarsBefore);
            if (File.Exists(sourcePath + "-shm") != shmPresentBefore)
            {
                throw new IOException("捕获期间旧库 SHM 文件状态发生变化。" );
            }
            if (GetPathIdentity(sourcePath, "复核旧库路径身份失败") != sourceIdentity
                || GetPathIdentity(targetPath, "复核 Native 目标路径身份失败") != targetIdentity)
            {
                throw new IOException("捕获期间源或 Native 目标文件身份发生变化。" );
            }
            foreach (var sidecar in sidecarHandles)
            {
                if (GetPathIdentity(sidecar.Key, "复核旧库 sidecar 身份失败") != sidecar.Value.Identity)
                {
                    throw new IOException("捕获期间旧库 sidecar 文件身份发生变化。" );
                }
            }

            var snapshotPath = Path.Combine(privateDirectory, "normalized.db");
            var metadata = await NormalizeAsync(workingPath, snapshotPath, cancellationToken).ConfigureAwait(false);
            var hash = await ComputeSha256Async(snapshotPath, cancellationToken).ConfigureAwait(false);
            return new LegacyMigrationSnapshot(
                sourcePath, targetPath, privateDirectory, snapshotPath, sourceIdentity, targetIdentity,
                hash, metadata.SchemaFingerprint, metadata.UserVersion, metadata.SessionCount,
                metadata.CheckinCount, barriers);
        }
        catch (Exception captureException)
        {
            foreach (var handle in barriers.AsEnumerable().Reverse())
            {
                handle.Dispose();
            }
            if (privateDirectory is not null && Directory.Exists(privateDirectory))
            {
                try
                {
                    Directory.Delete(privateDirectory, recursive: true);
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException("旧库捕获失败，且无法清理私有快照目录。", captureException, cleanupException);
                }
            }
            throw;
        }
    }

    internal void ReserveTarget(
        string nativeDatabasePath,
        LegacyFileIdentity expectedTargetIdentity,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetPath = Path.GetFullPath(nativeDatabasePath);
        if (!string.Equals(targetPath, NativeDatabasePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Native 目标路径与预检路径不一致。" );
        }
        if (_targetReservation is not null)
        {
            throw new InvalidOperationException("Native 目标 reservation 已经持有。" );
        }
        EnsureNoReparsePath(targetPath);
        SafeFileHandle? reservation = null;
        try
        {
            reservation = File.OpenHandle(
                targetPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Write,
                FileOptions.RandomAccess);
            var identity = GetIdentity(reservation, "取得 Native 目标 reservation 身份失败");
            if (identity != expectedTargetIdentity || identity != TargetIdentity || identity == SourceIdentity)
            {
                throw new InvalidDataException("Native 目标 reservation 身份与预检身份不匹配或指向旧库。" );
            }
            if (GetPathIdentity(targetPath, "reservation 后复核 Native 路径身份失败") != identity)
            {
                throw new IOException("Native 目标路径在 reservation 后发生变化。" );
            }
            _targetReservation = reservation;
            TargetReservationIdentity = identity;
        }
        catch
        {
            reservation?.Dispose();
            throw;
        }
    }

    internal void VerifyTargetPathIdentity(string nativeDatabasePath)
    {
        var reservationIdentity = TargetReservationIdentity
            ?? throw new InvalidOperationException("Native 目标 reservation 尚未建立。" );
        var targetPath = Path.GetFullPath(nativeDatabasePath);
        if (!string.Equals(targetPath, NativeDatabasePath, StringComparison.OrdinalIgnoreCase)
            || GetPathIdentity(targetPath, "复核 Native 目标路径身份失败") != reservationIdentity)
        {
            throw new IOException("Native SQLite 路径未绑定到持有的目标 reservation。" );
        }
    }

    public ValueTask DisposeAsync()
    {
        _targetReservation?.Dispose();
        _targetReservation = null;
        TargetReservationIdentity = null;
        foreach (var handle in _sourceBarriers.AsEnumerable().Reverse())
        {
            handle.Dispose();
        }
        _sourceBarriers.Clear();
        if (Directory.Exists(_privateDirectory))
        {
            try
            {
                Directory.Delete(_privateDirectory, recursive: true);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "旧库迁移快照目录清理失败；迁移结果不受影响：{0}", exception);
            }
        }
        return ValueTask.CompletedTask;
    }

    private static SafeFileHandle OpenReadBarrier(string path) => File.OpenHandle(
        path, FileMode.Open, FileAccess.Read, FileShare.Read,
        FileOptions.Asynchronous | FileOptions.RandomAccess);

    internal static LegacyFileIdentity GetIdentity(SafeFileHandle handle, string message)
    {
        if (WindowsFileIdentityProvider.TryGetIdentity(handle, out var identity, out var errorCode))
        {
            return identity;
        }
        throw new IOException($"{message}；GetFileInformationByHandleEx(FileIdInfo) 错误 {errorCode}。" );
    }

    internal static LegacyFileIdentity GetPathIdentity(string path, string message)
    {
        EnsureNoReparsePath(path);
        using var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.RandomAccess);
        return GetIdentity(handle, message);
    }

    private static IReadOnlyList<string> GetSidecarPaths(string sourcePath)
    {
        var directory = Path.GetDirectoryName(sourcePath)
            ?? throw new InvalidDataException("无法确定旧库所在目录。" );
        var fileName = Path.GetFileName(sourcePath);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "-wal", "-journal", "-shm" };
        foreach (var candidate in Directory.EnumerateFiles(directory, fileName + "-*", SearchOption.TopDirectoryOnly))
        {
            var suffix = Path.GetFileName(candidate)[fileName.Length..];
            if (!allowed.Contains(suffix))
            {
                throw new NotSupportedException($"旧库存在不支持的 sidecar 文件：{Path.GetFileName(candidate)}。" );
            }
        }
        return new[] { "-wal", "-journal", "-shm" }
            .Select(suffix => sourcePath + suffix)
            .Where(File.Exists)
            .ToArray();
    }

    private static void EnsureSameSidecarSet(string sourcePath, IReadOnlyList<string> expected)
    {
        var current = GetSidecarPaths(sourcePath);
        if (!current.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected))
        {
            throw new IOException("捕获期间旧库 sidecar 文件集发生变化。" );
        }
    }

    internal static void EnsureNoReparsePath(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new NotSupportedException("旧库迁移不支持经过 reparse point 或符号链接的路径。" );
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = parent;
        }
    }

    private static async Task CopyHandleAsync(
        SafeFileHandle source,
        string destination,
        CancellationToken cancellationToken)
    {
        var initialLength = RandomAccess.GetLength(source);
        await using var output = new FileStream(
            destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough | FileOptions.SequentialScan);
        var buffer = new byte[CopyBufferSize];
        long offset = 0;
        while (offset < initialLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await RandomAccess.ReadAsync(
                source, buffer.AsMemory(0, (int)Math.Min(buffer.Length, initialLength - offset)), offset,
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("旧库文件在私有捕获期间提前结束。" );
            }
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            offset += read;
        }
        if (RandomAccess.GetLength(source) != initialLength)
        {
            throw new IOException("旧库文件在私有捕获期间长度发生变化。" );
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private static async Task<SnapshotMetadata> NormalizeAsync(
        string workingPath,
        string snapshotPath,
        CancellationToken cancellationToken)
    {
        await using (var connection = await OpenPrivateAsync(workingPath, SqliteOpenMode.ReadWrite, cancellationToken)
            .ConfigureAwait(false))
        {
            var integrity = await ScalarTextAsync(connection, "PRAGMA integrity_check", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("旧库私有副本未通过 SQLite integrity_check。" );
            }
            await using var vacuum = connection.CreateCommand();
            vacuum.CommandText = "VACUUM INTO $target";
            vacuum.Parameters.AddWithValue("$target", snapshotPath);
            await vacuum.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var connection = await OpenPrivateAsync(snapshotPath, SqliteOpenMode.ReadWrite, cancellationToken)
            .ConfigureAwait(false))
        {
            var journalMode = await ScalarTextAsync(connection, "PRAGMA journal_mode = DELETE", cancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(journalMode, "delete", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("规范化私有快照无法切换为单文件 DELETE journal 模式。" );
            }
        }

        await using var verify = await OpenPrivateAsync(snapshotPath, SqliteOpenMode.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
        var finalIntegrity = await ScalarTextAsync(verify, "PRAGMA integrity_check", cancellationToken).ConfigureAwait(false);
        if (!string.Equals(finalIntegrity, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("规范化私有快照未通过 SQLite integrity_check。" );
        }
        var userVersion = await ScalarIntAsync(verify, "PRAGMA user_version", cancellationToken).ConfigureAwait(false);
        var sessionCount = await CountTableAsync(verify, "sessions", cancellationToken).ConfigureAwait(false);
        var checkinCount = await CountTableAsync(verify, "checkins", cancellationToken).ConfigureAwait(false);
        var schemaFingerprint = await ComputeSchemaFingerprintAsync(verify, cancellationToken).ConfigureAwait(false);
        return new(userVersion, sessionCount, checkinCount, schemaFingerprint);
    }

    private static async Task<SqliteConnection> OpenPrivateAsync(
        string path,
        SqliteOpenMode mode,
        CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var timeout = connection.CreateCommand();
        timeout.CommandText = "PRAGMA busy_timeout = 2500";
        await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<int> CountTableAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        await using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        exists.Parameters.AddWithValue("$name", table);
        if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            return 0;
        }
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return await ScalarIntAsync(count, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ComputeSchemaFingerprintAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            for (var i = 0; i < 3; i++)
            {
                var value = reader.IsDBNull(i) ? string.Empty : reader.GetString(i);
                var bytes = Encoding.UTF8.GetBytes(value);
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<string> ScalarTextAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static async Task<int> ScalarIntAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> ScalarIntAsync(
        SqliteCommand command,
        CancellationToken cancellationToken) =>
        Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);

    private sealed record SnapshotMetadata(
        int UserVersion,
        int SessionCount,
        int CheckinCount,
        string SchemaFingerprint);
}