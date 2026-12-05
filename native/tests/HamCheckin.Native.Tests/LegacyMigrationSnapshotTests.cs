using System.Security.Cryptography;
using System.Text;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.Tests;

public sealed class LegacyMigrationSnapshotTests
{
    [Fact]
    public async Task CapturesNormalizedSnapshotAndLeavesSourceAndShmUnchanged()
    {
        var root = CreateTestRoot();
        var sourcePath = Path.Combine(root, "legacy.db");
        var nativePath = Path.Combine(root, "native.db");
        var shmPath = sourcePath + "-shm";
        try
        {
            await CreateDatabaseAsync(sourcePath, "PRAGMA user_version=5; CREATE TABLE sessions(id INTEGER PRIMARY KEY,name TEXT); CREATE TABLE checkins(id INTEGER PRIMARY KEY,session_id INTEGER); INSERT INTO sessions VALUES(1,'source'); INSERT INTO checkins VALUES(2,1);");
            await CreateDatabaseAsync(nativePath, "CREATE TABLE native_sentinel(value TEXT); INSERT INTO native_sentinel VALUES('target');");
            var sourceBytes = await File.ReadAllBytesAsync(sourcePath);
            var shmBytes = Encoding.UTF8.GetBytes("synthetic-shm-sentinel");
            await File.WriteAllBytesAsync(shmPath, shmBytes);

            await using var snapshot = await LegacyMigrationSnapshot.CaptureAsync(
                sourcePath, nativePath, CancellationToken.None);

            Assert.ThrowsAny<IOException>(() =>
            {
                using var writer = File.OpenHandle(sourcePath, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
            });
            Assert.Equal(Path.GetFullPath(sourcePath), snapshot.SourcePath);
            Assert.Equal(5, snapshot.UserVersion);
            Assert.Equal(1, snapshot.SessionCount);
            Assert.Equal(1, snapshot.CheckinCount);
            Assert.Equal(64, snapshot.SnapshotSha256.Length);
            Assert.Equal(64, snapshot.SchemaFingerprint.Length);
            Assert.Equal(snapshot.SnapshotSha256, await ComputeSha256Async(snapshot.SnapshotPath));
            Assert.Equal("1", await ReadScalarAsync(snapshot.SnapshotPath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("1", await ReadScalarAsync(snapshot.SnapshotPath, "SELECT COUNT(*) FROM checkins"));
            Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath));
            Assert.Equal(shmBytes, await File.ReadAllBytesAsync(shmPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExistingWriteCapableSourceHandleRejectsCapture()
    {
        var root = CreateTestRoot();
        var sourcePath = Path.Combine(root, "legacy.db");
        var nativePath = Path.Combine(root, "native.db");
        try
        {
            await CreateDatabaseAsync(sourcePath, "CREATE TABLE sessions(id INTEGER PRIMARY KEY);");
            await CreateDatabaseAsync(nativePath, "CREATE TABLE native_sentinel(value TEXT);");
            await using var writer = new FileStream(
                sourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

            await Assert.ThrowsAnyAsync<IOException>(async () =>
                await LegacyMigrationSnapshot.CaptureAsync(sourcePath, nativePath, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-journal")]
    public async Task ExistingWriteCapableSidecarHandleRejectsCapture(string suffix)
    {
        var root = CreateTestRoot();
        var sourcePath = Path.Combine(root, "legacy.db");
        var nativePath = Path.Combine(root, "native.db");
        try
        {
            await CreateDatabaseAsync(sourcePath, "CREATE TABLE sessions(id INTEGER PRIMARY KEY);");
            await CreateDatabaseAsync(nativePath, "CREATE TABLE native_sentinel(value TEXT);");
            var sidecarPath = sourcePath + suffix;
            await File.WriteAllTextAsync(sidecarPath, "synthetic sidecar");
            using var writer = new FileStream(
                sidecarPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

            await Assert.ThrowsAnyAsync<IOException>(async () =>
                await LegacyMigrationSnapshot.CaptureAsync(sourcePath, nativePath, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TargetReservationBindsSqlitePathAndRejectsReplacement()
    {
        var root = CreateTestRoot();
        var sourcePath = Path.Combine(root, "legacy.db");
        var nativePath = Path.Combine(root, "native.db");
        var replacementPath = Path.Combine(root, "replacement.db");
        try
        {
            await CreateDatabaseAsync(sourcePath, "CREATE TABLE source_sentinel(value TEXT); INSERT INTO source_sentinel VALUES('source');");
            await CreateDatabaseAsync(nativePath, "CREATE TABLE target_sentinel(value TEXT); INSERT INTO target_sentinel VALUES('target');");
            await File.WriteAllTextAsync(replacementPath, "replacement");
            var sourceBefore = await File.ReadAllBytesAsync(sourcePath);

            await using var snapshot = await LegacyMigrationSnapshot.CaptureAsync(
                sourcePath, nativePath, CancellationToken.None);
            snapshot.ReserveTarget(nativePath, snapshot.TargetIdentity, CancellationToken.None);
            Assert.Equal(snapshot.TargetIdentity, snapshot.TargetReservationIdentity);
            snapshot.VerifyTargetPathIdentity(nativePath);

            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO target_sentinel VALUES('sqlite-opened-reservation')";
                await command.ExecuteNonQueryAsync();
                snapshot.VerifyTargetPathIdentity(nativePath);
            }

            var replacementRejected = false;
            try
            {
                File.Move(replacementPath, nativePath, overwrite: true);
            }
            catch (IOException)
            {
                replacementRejected = true;
            }
            catch (UnauthorizedAccessException)
            {
                replacementRejected = true;
            }

            Assert.True(replacementRejected, "Replacing the reserved target must fail closed.");
            snapshot.VerifyTargetPathIdentity(nativePath);
            Assert.True(File.Exists(replacementPath));
            Assert.Equal("2", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM target_sentinel"));
            Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TargetReplacementBeforeReservationFailsAgainstPreflightIdentity()
    {
        var root = CreateTestRoot();
        var sourcePath = Path.Combine(root, "legacy.db");
        var nativePath = Path.Combine(root, "native.db");
        var replacementPath = Path.Combine(root, "replacement.db");
        var previousPath = Path.Combine(root, "previous.db");
        try
        {
            await CreateDatabaseAsync(sourcePath, "CREATE TABLE sessions(id INTEGER PRIMARY KEY);");
            await CreateDatabaseAsync(nativePath, "CREATE TABLE native_sentinel(value TEXT);");
            await CreateDatabaseAsync(replacementPath, "CREATE TABLE replaced_sentinel(value TEXT);");
            await using var snapshot = await LegacyMigrationSnapshot.CaptureAsync(
                sourcePath, nativePath, CancellationToken.None);
            var preflightIdentity = snapshot.TargetIdentity;

            File.Move(nativePath, previousPath);
            File.Move(replacementPath, nativePath);

            Assert.Throws<InvalidDataException>(() =>
                snapshot.ReserveTarget(nativePath, preflightIdentity, CancellationToken.None));
            Assert.Null(snapshot.TargetReservationIdentity);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SourcePathReplacementChangesPhysicalIdentity()
    {
        var root = CreateTestRoot();
        var sourcePath = Path.Combine(root, "legacy.db");
        var replacementPath = Path.Combine(root, "replacement.db");
        var previousPath = Path.Combine(root, "previous.db");
        var nativePath = Path.Combine(root, "native.db");
        try
        {
            await CreateDatabaseAsync(sourcePath, "CREATE TABLE sessions(id INTEGER PRIMARY KEY,name TEXT); INSERT INTO sessions VALUES(1,'original');");
            await CreateDatabaseAsync(nativePath, "CREATE TABLE native_sentinel(value TEXT);");
            LegacyFileIdentity originalIdentity;
            await using (var original = await LegacyMigrationSnapshot.CaptureAsync(
                sourcePath, nativePath, CancellationToken.None))
            {
                originalIdentity = original.SourceIdentity;
            }

            await CreateDatabaseAsync(replacementPath, "CREATE TABLE sessions(id INTEGER PRIMARY KEY,name TEXT); INSERT INTO sessions VALUES(1,'replacement');");
            File.Move(sourcePath, previousPath);
            File.Move(replacementPath, sourcePath);

            await using var replacement = await LegacyMigrationSnapshot.CaptureAsync(
                sourcePath, nativePath, CancellationToken.None);
            Assert.NotEqual(originalIdentity, replacement.SourceIdentity);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RecaptureFromSameSourceIdentityDetectsChangedSnapshotContents()
    {
        var root = CreateTestRoot();
        var sourcePath = Path.Combine(root, "legacy.db");
        var nativePath = Path.Combine(root, "native.db");
        try
        {
            await CreateDatabaseAsync(sourcePath, "CREATE TABLE sessions(id INTEGER PRIMARY KEY,name TEXT); INSERT INTO sessions VALUES(1,'before');");
            await CreateDatabaseAsync(nativePath, "CREATE TABLE native_sentinel(value TEXT);");
            LegacyFileIdentity firstIdentity;
            string firstHash;
            await using (var first = await LegacyMigrationSnapshot.CaptureAsync(
                sourcePath, nativePath, CancellationToken.None))
            {
                firstIdentity = first.SourceIdentity;
                firstHash = first.SnapshotSha256;
            }

            await using (var connection = await OpenConnectionAsync(sourcePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO sessions VALUES(2,'after')";
                await command.ExecuteNonQueryAsync();
            }

            await using var second = await LegacyMigrationSnapshot.CaptureAsync(
                sourcePath, nativePath, CancellationToken.None);
            Assert.Equal(firstIdentity, second.SourceIdentity);
            Assert.NotEqual(firstHash, second.SnapshotSha256);
            Assert.Equal(2, second.SessionCount);
            Assert.Equal("2", await ReadScalarAsync(second.SnapshotPath, "SELECT COUNT(*) FROM sessions"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static string CreateTestRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ham-native-legacy-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task CreateDatabaseAsync(string path, string commandText)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadWriteCreate);
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<SqliteConnection> OpenConnectionAsync(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<string> ReadScalarAsync(string path, string sql)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadOnly);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }
}