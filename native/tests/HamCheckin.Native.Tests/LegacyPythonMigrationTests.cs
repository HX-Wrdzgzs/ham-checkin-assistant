using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace HamCheckin.Native.Tests;

public sealed class LegacyPythonMigrationTests
{
    [Fact]
    public async Task PublicPreflightAndImportStayFailClosedForExplicitSource()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var selectedPath = Path.Combine(root, "data", "selected.db");
        var otherPath = Path.Combine(root, "data", "other.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(selectedPath, "CREATE TABLE sessions(id INTEGER PRIMARY KEY); CREATE TABLE checkins(id INTEGER PRIMARY KEY);");
            await CreateDatabaseAsync(otherPath, "CREATE TABLE fallback_sentinel(value TEXT); INSERT INTO fallback_sentinel VALUES('not selected');");
            await using var store = new NativeStore(nativePath);
            await store.InitializeAsync();
            var nativeSessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");
            var selectedBefore = await ReadLegacySnapshotAsync(selectedPath);
            var otherBefore = await ReadScalarAsync(otherPath, "SELECT value FROM fallback_sentinel");

            var preflight = await LegacyPythonMigration.PreflightAsync(selectedPath, nativePath);
            Assert.Equal(Path.GetFullPath(selectedPath), preflight.SelectedSourcePath);
            Assert.False(preflight.CanImport);
            Assert.Equal("BlockedUnsupportedPlatform", preflight.MigrationState);
            Assert.Equal("NotChecked", preflight.SourcePresence);
            AssertNotRead(preflight.SchemaRead);
            AssertNotRead(preflight.MigrationVersionRead);
            AssertNotRead(preflight.FingerprintRead);
            AssertNotRead(preflight.HashRead);
            AssertNotRead(preflight.RowCountRead);
            Assert.Contains("allowlist 为空", preflight.BlockReason);
            Assert.Empty(preflight.SnapshotSha256);
            Assert.Empty(preflight.SchemaFingerprint);
            Assert.Equal(0, preflight.UserVersion);
            Assert.Equal(0, preflight.SessionCount);
            Assert.Equal(0, preflight.CheckinCount);
            Assert.Null(preflight.SourceIdentity);
            Assert.Null(preflight.TargetIdentity);

            var changedSelection = await LegacyPythonMigration.TryImportAsync(
                otherPath, nativePath, preflight, backupRoot);
            Assert.True(changedSelection.Blocked);
            var rejected = await LegacyPythonMigration.TryImportAsync(
                selectedPath, nativePath, preflight, backupRoot);
            Assert.True(rejected.Blocked);
            Assert.False(rejected.Imported);
            Assert.False(Directory.Exists(backupRoot));
            Assert.Equal(nativeSessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal(selectedBefore, await ReadLegacySnapshotAsync(selectedPath));
            Assert.Equal(otherBefore, await ReadScalarAsync(otherPath, "SELECT value FROM fallback_sentinel"));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task PreflightBlockedReceiptDoesNotDistinguishExistingOrMissingSource()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var existingPath = Path.Combine(root, "data", "existing-legacy.db");
        var missingPath = Path.Combine(root, "data", "missing-legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(existingPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(7, 'existing', '2026-11-29');
                """);
            await using var store = new NativeStore(nativePath);
            await store.InitializeAsync();
            var existingBytes = await File.ReadAllBytesAsync(existingPath);
            var existingWriteTime = File.GetLastWriteTimeUtc(existingPath);
            var nativeSessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");

            var existingReceipt = await LegacyPythonMigration.PreflightAsync(existingPath, nativePath);
            var missingReceipt = await LegacyPythonMigration.PreflightAsync(missingPath, nativePath);

            Assert.Equal(Path.GetFullPath(existingPath), existingReceipt.SelectedSourcePath);
            Assert.Equal(Path.GetFullPath(missingPath), missingReceipt.SelectedSourcePath);
            Assert.Equal(existingReceipt.NativeDatabasePath, missingReceipt.NativeDatabasePath);
            Assert.Equal(existingReceipt.MigrationState, missingReceipt.MigrationState);
            Assert.Equal(existingReceipt.SourcePresence, missingReceipt.SourcePresence);
            Assert.Equal(existingReceipt.CanImport, missingReceipt.CanImport);
            Assert.Equal(existingReceipt.BlockReason, missingReceipt.BlockReason);
            Assert.Equal(existingReceipt.SchemaRead, missingReceipt.SchemaRead);
            Assert.Equal(existingReceipt.MigrationVersionRead, missingReceipt.MigrationVersionRead);
            Assert.Equal(existingReceipt.FingerprintRead, missingReceipt.FingerprintRead);
            Assert.Equal(existingReceipt.HashRead, missingReceipt.HashRead);
            Assert.Equal(existingReceipt.RowCountRead, missingReceipt.RowCountRead);
            Assert.Equal(existingReceipt.SnapshotSha256, missingReceipt.SnapshotSha256);
            Assert.Equal(existingReceipt.SchemaFingerprint, missingReceipt.SchemaFingerprint);
            Assert.Equal(existingReceipt.UserVersion, missingReceipt.UserVersion);
            Assert.Equal(existingReceipt.SessionCount, missingReceipt.SessionCount);
            Assert.Equal(existingReceipt.CheckinCount, missingReceipt.CheckinCount);
            Assert.Equal(existingReceipt.Conflicts, missingReceipt.Conflicts);
            Assert.Equal(existingReceipt.SourceIdentity, missingReceipt.SourceIdentity);
            Assert.Equal(existingReceipt.TargetIdentity, missingReceipt.TargetIdentity);

            Assert.Equal(existingBytes, await File.ReadAllBytesAsync(existingPath));
            Assert.Equal(existingWriteTime, File.GetLastWriteTimeUtc(existingPath));
            Assert.False(Directory.Exists(backupRoot));
            Assert.Equal(nativeSessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task PreflightEmptySelectionDoesNotFallBackToDefaultLegacySource()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await using var store = new NativeStore(nativePath);
            await store.InitializeAsync();
            var nativeSessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");

            var receipt = await LegacyPythonMigration.PreflightAsync("", nativePath);

            Assert.Equal("", receipt.SelectedSourcePath);
            Assert.False(receipt.CanImport);
            Assert.Equal("BlockedUnsupportedPlatform", receipt.MigrationState);
            Assert.Equal("NotChecked", receipt.SourcePresence);
            AssertNotRead(receipt.SchemaRead);
            AssertNotRead(receipt.MigrationVersionRead);
            AssertNotRead(receipt.FingerprintRead);
            AssertNotRead(receipt.HashRead);
            AssertNotRead(receipt.RowCountRead);
            Assert.Contains("未选择显式旧源路径", receipt.BlockReason);

            var result = await LegacyPythonMigration.TryImportAsync("", nativePath, receipt, backupRoot);

            Assert.True(result.Blocked);
            Assert.False(result.Imported);
            Assert.Contains("未选择显式旧源路径", result.Message);
            Assert.False(Directory.Exists(backupRoot));
            Assert.Equal(nativeSessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task SourceWriterBarrierFailurePrecedesBackupAndMigrationTransaction()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, "PRAGMA user_version=1; CREATE TABLE sessions(id INTEGER PRIMARY KEY,name TEXT,date TEXT); CREATE TABLE checkins(id INTEGER PRIMARY KEY,session_id INTEGER); INSERT INTO sessions VALUES(1,'synthetic','2026-11-29');");
            await using var store = new NativeStore(nativePath);
            await store.InitializeAsync();
            var sourceBefore = await ReadLegacySnapshotAsync(legacyPath);
            var nativeSessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");
            var probe = new LegacyMigrationExecutionProbe();
            await using var writer = new FileStream(
                legacyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

            await Assert.ThrowsAnyAsync<IOException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(
                    nativePath, legacyPath, backupRoot, probe: probe));

            Assert.Equal(0, probe.BeginTransactionCount);
            Assert.Equal(0, probe.RollbackCount);
            Assert.Equal(0, probe.CommitCount);
            Assert.Equal(0, probe.BackupCreateNewCount);
            Assert.False(Directory.Exists(backupRoot));
            Assert.Equal(nativeSessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(legacyPath));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }
    [Fact]
    public async Task BackupRootReparsePointOutsideSyntheticRootIsRejected()
    {
        var root = CreateTestRoot();
        var outsideRoot = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        var outsideSentinel = Path.Combine(outsideRoot, "outside-sentinel.txt");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, 'junction', '2026-11-29');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var sourceBefore = await ReadLegacySnapshotAsync(legacyPath);
            var sessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");
            await File.WriteAllTextAsync(outsideSentinel, "outside sentinel");
            CreateJunction(backupRoot, outsideRoot);

            // 该用例在路径式 EnsureNoReparsePath 早速守卫处拒绝，尚未进入句柄锚定；
            // 句柄级 no-follow/follow 身份比对由 AnchoredDirectoryLookupRejectsJunctionIdentityMismatch 直接覆盖。
            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot));

            Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outsideSentinel));
            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(legacyPath));
            Assert.Equal(sessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Single(Directory.EnumerateFileSystemEntries(outsideRoot));
        }
        finally
        {
            DeleteJunction(backupRoot);
            DeleteTestRoot(root);
            DeleteTestRoot(outsideRoot);
        }
    }

    [Fact]
    public void AnchoredDirectoryLookupRejectsJunctionIdentityMismatch()
    {
        var root = CreateTestRoot();
        var outsideRoot = CreateTestRoot();
        var junctionPath = Path.Combine(root, "junction");
        var outsideSentinel = Path.Combine(outsideRoot, "outside-sentinel.txt");
        try
        {
            File.WriteAllText(outsideSentinel, "outside sentinel");
            CreateJunction(junctionPath, outsideRoot);

            var exception = Assert.Throws<IOException>(() =>
                WindowsAnchoredFileSystem.OpenDirectoryAnchored(junctionPath));

            Assert.Contains("reparse point", exception.Message);
            Assert.Equal("outside sentinel", File.ReadAllText(outsideSentinel));
            Assert.Single(Directory.EnumerateFileSystemEntries(outsideRoot));
        }
        finally
        {
            DeleteJunction(junctionPath);
            DeleteTestRoot(root);
            DeleteTestRoot(outsideRoot);
        }
    }

    [Fact]
    public async Task ConcurrentBackupRootReplacementStaysInsideAnchoredDirectory()
    {
        var root = CreateTestRoot();
        var outsideRoot = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        var pinnedRoot = Path.Combine(root, "pinned");
        var outsideSentinel = Path.Combine(outsideRoot, "outside-sentinel.txt");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, 'anchored', '2026-11-29');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            await File.WriteAllTextAsync(outsideSentinel, "outside sentinel");
            var probe = new LegacyMigrationExecutionProbe
            {
                BackupDirectoryAnchored = _ =>
                {
                    Directory.Move(backupRoot, pinnedRoot);
                    CreateJunction(backupRoot, outsideRoot);
                }
            };

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(
                nativePath, legacyPath, backupRoot, probe: probe);

            Assert.True(result.Imported);
            Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outsideSentinel));
            Assert.Single(Directory.EnumerateFileSystemEntries(outsideRoot));
            var pinnedBackups = Directory.GetFiles(pinnedRoot);
            Assert.Single(pinnedBackups);
            Assert.True(File.Exists(result.BackupPath));
            Assert.True(
                Path.GetFullPath(result.BackupPath).StartsWith(
                    Path.GetFullPath(pinnedRoot), StringComparison.OrdinalIgnoreCase),
                result.BackupPath);
        }
        finally
        {
            DeleteJunction(backupRoot);
            DeleteTestRoot(root);
            DeleteTestRoot(outsideRoot);
        }
    }

    [Fact]
    public async Task ConcurrentBackupTargetReplacementDeletesOnlyTheCreatedFile()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        const string sentinel = "replacement sentinel";
        string? sentinelPath = null;
        string? renamedPath = null;
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, 'target race', '2026-11-29');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var sessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");
            var probe = new LegacyMigrationExecutionProbe
            {
                BackupFileCreated = (handle, path) =>
                {
                    sentinelPath = path;
                    renamedPath = Path.Combine(Path.GetDirectoryName(path)!, "renamed-capture.db");
                    RenameByHandle(handle, renamedPath);
                    File.WriteAllText(path, sentinel);
                    throw new IOException("injected target replacement failure");
                }
            };

            var exception = await Assert.ThrowsAsync<IOException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(
                    nativePath, legacyPath, backupRoot, probe: probe));

            Assert.Contains("injected target replacement failure", exception.Message);
            Assert.NotNull(sentinelPath);
            Assert.NotNull(renamedPath);
            Assert.Equal(sentinel, await File.ReadAllTextAsync(sentinelPath));
            Assert.False(File.Exists(renamedPath));
            var onlyBackupFile = Assert.Single(Directory.GetFiles(backupRoot));
            Assert.Equal(Path.GetFullPath(sentinelPath), Path.GetFullPath(onlyBackupFile));
            Assert.Equal(sessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal(1, probe.RollbackCount);
            Assert.Equal(0, probe.CommitCount);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task CancellationAfterBackupCreationDeletesCreatedFileByHandle()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        using var cancellation = new CancellationTokenSource();
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, 'cancelled backup', '2026-11-29');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var sessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");
            var probe = new LegacyMigrationExecutionProbe
            {
                BackupFileCreated = (_, _) => cancellation.Cancel()
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(
                    nativePath, legacyPath, backupRoot, cancellation.Token, probe));

            Assert.Empty(Directory.GetFiles(backupRoot));
            Assert.Equal(sessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal(1, probe.RollbackCount);
            Assert.Equal(0, probe.CommitCount);
            Assert.Equal(1, probe.BackupCreateNewCount);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task AnchoredBackupRootMovedOutsideSyntheticRootFailsClosedAndRemovesPartial()
    {
        var root = CreateTestRoot();
        var outsideRoot = CreateTestRoot();
        var movedRoot = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        var movedBackup = Path.Combine(movedRoot, "moved-backup");
        var outsideSentinel = Path.Combine(outsideRoot, "outside-sentinel.txt");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, 'moved root', '2026-11-29');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var sourceBefore = await ReadLegacySnapshotAsync(legacyPath);
            var sessionsBefore = await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions");
            await File.WriteAllTextAsync(outsideSentinel, "outside sentinel");
            var probe = new LegacyMigrationExecutionProbe
            {
                BackupDirectoryAnchored = _ =>
                {
                    Directory.Move(backupRoot, movedBackup);
                    CreateJunction(backupRoot, outsideRoot);
                }
            };

            var exception = await Assert.ThrowsAsync<IOException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(
                    nativePath, legacyPath, backupRoot, probe: probe));

            Assert.Contains("最终路径", exception.Message);
            Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outsideSentinel));
            Assert.Single(Directory.EnumerateFileSystemEntries(outsideRoot));
            Assert.Empty(Directory.EnumerateFileSystemEntries(movedBackup));
            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(legacyPath));
            Assert.Equal(sessionsBefore, await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
        }
        finally
        {
            DeleteJunction(backupRoot);
            DeleteTestRoot(root);
            DeleteTestRoot(outsideRoot);
            DeleteTestRoot(movedRoot);
        }
    }

    [Fact]
    public async Task BackupCreateNewCollisionPreservesExistingSentinel()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        var collisionPath = Path.Combine(backupRoot, "existing-sentinel.db");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, 'collision', '2026-11-29');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            Directory.CreateDirectory(backupRoot);
            await File.WriteAllTextAsync(collisionPath, "preserve this sentinel");
            var probe = new LegacyMigrationExecutionProbe { BackupTargetOverride = collisionPath };

            await Assert.ThrowsAnyAsync<IOException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(
                    nativePath, legacyPath, backupRoot, probe: probe));

            Assert.Equal("preserve this sentinel", await File.ReadAllTextAsync(collisionPath));
            Assert.Equal(1, probe.RollbackCount);
            Assert.Equal(0, probe.CommitCount);
            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task RollbackFailurePreservesOriginalMigrationFailure()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    callsign TEXT, raw_input TEXT, is_deleted INTEGER);
                INSERT INTO sessions VALUES(1, 'rollback failure', '2026-11-29');
                INSERT INTO checkins VALUES(1, 1, 1, 'BA4ROLLBACK', 'trigger failure', 0);
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE TRIGGER reject_legacy_checkin BEFORE INSERT ON checkins
                    WHEN NEW.submission_id LIKE 'legacy-python:%'
                    BEGIN SELECT RAISE(ABORT, 'injected migration failure'); END;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var rollbackFailure = new IOException("injected rollback failure");
            var probe = new LegacyMigrationExecutionProbe { RollbackFailure = rollbackFailure };
            var failure = await Assert.ThrowsAsync<AggregateException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(
                    nativePath, legacyPath, backupRoot, probe: probe));

            Assert.Contains(failure.InnerExceptions, exception => exception is SqliteException);
            Assert.Contains(failure.InnerExceptions, exception => ReferenceEquals(exception, rollbackFailure));
            Assert.Equal(0, probe.RollbackCount);
            Assert.Equal(0, probe.CommitCount);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task SnapshotCleanupFailureWarnsWithoutChangingCommittedResult()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "native.db");
        var legacyPath = Path.Combine(root, "data", "legacy.db");
        var backupRoot = Path.Combine(root, "backup");
        FileStream? cleanupBlocker = null;
        string? snapshotDirectory = null;
        using var traceOutput = new StringWriter();
        using var traceListener = new TextWriterTraceListener(traceOutput);
        Trace.Listeners.Add(traceListener);
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, 'committed', '2026-11-29');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var probe = new LegacyMigrationExecutionProbe
            {
                SnapshotCaptured = snapshotPath =>
                {
                    snapshotDirectory = Path.GetDirectoryName(snapshotPath);
                    var blockerPath = Path.Combine(snapshotDirectory!, "cleanup-blocker");
                    cleanupBlocker = new FileStream(
                        blockerPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                }
            };

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(
                nativePath, legacyPath, backupRoot, probe: probe);
            Trace.Flush();

            Assert.True(result.Imported);
            Assert.Equal(1, probe.CommitCount);
            Assert.Contains("旧库迁移快照目录清理失败", traceOutput.ToString());
            Assert.True(Directory.Exists(snapshotDirectory));
        }
        finally
        {
            Trace.Listeners.Remove(traceListener);
            cleanupBlocker?.Dispose();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task ImportsEveryAvailableFieldAndPreservesReadableLegacyCopyAndBackup()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(
                    id INTEGER PRIMARY KEY, name TEXT, date TEXT, operator_callsign TEXT,
                    repeater_name TEXT, started_at TEXT, ended_at TEXT, excel_path TEXT,
                    excel_sheet_name TEXT, status TEXT, created_at TEXT, updated_at TEXT);
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    checkin_time TEXT, callsign TEXT, qth_raw TEXT, qth_standard TEXT,
                    device_raw TEXT, device_standard TEXT, antenna_raw TEXT,
                    antenna_standard TEXT, power_raw TEXT, power_standard TEXT,
                    signal TEXT, source TEXT, raw_input TEXT, unmatched TEXT,
                    is_deleted INTEGER, created_at TEXT, updated_at TEXT);
                INSERT INTO sessions VALUES(17, '第17场点名', '2026-09-12', 'BA4OLD',
                    '旧中继台', '2026-09-12T20:00:00+08:00', '2026-09-12T22:00:00+08:00',
                    'legacy.xlsx', 'sheet-7', 'ended', '2026-09-12T19:00:00+08:00',
                    '2026-09-12T22:01:00+08:00');
                INSERT INTO checkins VALUES(91, 17, 4, '21:04', 'BA4TEST', 'qth raw',
                    '江苏省南京市玄武区', 'device raw', '设备标准名', 'antenna raw', '天线标准名',
                    'power raw', '功率标准值', '59+', 'fixture-source', '完整原始输入',
                    '未识别内容', 0, '2026-09-12T21:04:00+08:00',
                    '2026-09-12T21:05:00+08:00');
                """);
            var sourceBefore = await ReadLegacySnapshotAsync(legacyPath);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));

            var probe = new LegacyMigrationExecutionProbe();
            var result = await LegacyPythonMigration.TryImportSyntheticAsync(
                nativePath, legacyPath, backupRoot, probe: probe);

            Assert.True(result.Imported);
            Assert.Equal(1, result.ImportedSessions);
            Assert.Equal(1, result.ImportedCheckins);
            Assert.Equal(0, result.SkippedCheckins);
            Assert.Equal(1, probe.BeginTransactionCount);
            Assert.Equal(0, probe.RollbackCount);
            Assert.Equal(1, probe.CommitCount);
            Assert.Equal(1, probe.BackupCreateNewCount);
            Assert.True(File.Exists(result.BackupPath));
            Assert.True(File.Exists(legacyPath));

            var session = await ReadSingleRowAsync(nativePath, """
                SELECT id, name, date, status, operator_callsign, repeater_name,
                       workbook_path, sheet_name, started_at, ended_at, created_at, updated_at
                FROM sessions
                """);
            Assert.NotEqual("17", session[0]);
            Assert.Equal(new[]
            {
                "第17场点名", "2026-09-12", "ended", "BA4OLD", "旧中继台", "legacy.xlsx",
                "sheet-7", "2026-09-12T20:00:00+08:00", "2026-09-12T22:00:00+08:00",
                "2026-09-12T19:00:00+08:00", "2026-09-12T22:01:00+08:00"
            }, session.Skip(1));

            var checkin = await ReadSingleRowAsync(nativePath, """
                SELECT id, submission_id, session_id, sequence_no, checkin_time, callsign,
                       qth_raw, qth_standard, device_raw, device_standard, antenna_raw,
                       antenna_standard, power_raw, power_standard, signal, source, raw_input,
                       unmatched, is_deleted, excel_sync_status, created_at, updated_at
                FROM checkins
                """);
            Assert.NotEqual("91", checkin[0]);
            Assert.Equal(new[]
            {
                "legacy-python:91", session[0], "4", "21:04", "BA4TEST", "qth raw",
                "江苏省南京市玄武区", "device raw", "设备标准名", "antenna raw", "天线标准名",
                "power raw", "功率标准值", "59+", "fixture-source", "完整原始输入",
                "未识别内容", "0", "deferred", "2026-09-12T21:04:00+08:00",
                "2026-09-12T21:05:00+08:00"
            }, checkin.Skip(1));

            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(legacyPath));
            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(result.BackupPath));
            var mappingRow = await ReadSingleRowAsync(nativePath,
                "SELECT value FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'");
            using (var mapping = JsonDocument.Parse(mappingRow[0]))
            {
                Assert.Equal("none", mapping.RootElement.GetProperty("IdentityType").GetString());
                Assert.Equal("created", mapping.RootElement.GetProperty("Decision").GetString());
                Assert.Equal("17", mapping.RootElement.GetProperty("OldSessionId").GetInt64().ToString());
                Assert.Equal(session[0], mapping.RootElement.GetProperty("NativeSessionId").GetInt64().ToString());
                Assert.Equal(result.BackupPath, mapping.RootElement.GetProperty("BackupPath").GetString());
            }
            using (var marker = JsonDocument.Parse(await ReadMigrationMarkerAsync(nativePath)))
            {
                Assert.Equal(1, marker.RootElement.GetProperty("mappingVersion").GetInt32());
                Assert.Equal(1, marker.RootElement.GetProperty("mappedSessions").GetInt32());
            }
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadOnly))
            await using (var foreignKeyCheck = connection.CreateCommand())
            {
                foreignKeyCheck.CommandText = "PRAGMA foreign_key_check";
                await using var reader = await foreignKeyCheck.ExecuteReaderAsync();
                Assert.False(await reader.ReadAsync());
            }
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    public async Task ExistingInvalidSessionMappingFailsClosed(string mappingValue)
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    callsign TEXT, raw_input TEXT, is_deleted INTEGER);
                INSERT INTO sessions VALUES(1, '映射拒绝场次', '2026-11-15');
                INSERT INTO checkins VALUES(10, 1, 1, 'BA4TEST', 'fixture', 0);
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();

            var first = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);
            Assert.True(first.Imported, first.Message);

            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    DELETE FROM native_meta WHERE key = 'legacy_python_import';
                    UPDATE native_meta SET value = $value
                    WHERE key LIKE 'legacy_python_session_map:%';
                    """;
                command.Parameters.AddWithValue("$value", mappingValue);
                await command.ExecuteNonQueryAsync();
            }

            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot));

            Assert.Equal("1", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("1", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM checkins"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.Equal("1", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }


    [Fact]
    public async Task AppliesDefaultsForNullAndMissingLegacyColumnsAndIds()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(
                    name TEXT, date TEXT, started_at TEXT, ended_at TEXT,
                    created_at TEXT, updated_at TEXT);
                CREATE TABLE checkins(
                    checkin_time TEXT, callsign TEXT, source TEXT,
                    created_at TEXT, updated_at TEXT);
                INSERT INTO sessions VALUES(NULL, NULL, NULL, NULL, '', NULL);
                INSERT INTO checkins VALUES(NULL, NULL, NULL, NULL, NULL);
                INSERT INTO checkins VALUES(NULL, NULL, NULL, NULL, NULL);
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var earliest = DateTimeOffset.UtcNow.AddMinutes(-1);

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            var latest = DateTimeOffset.UtcNow.AddMinutes(1);
            Assert.True(result.Imported);
            Assert.Equal(1, result.ImportedSessions);
            Assert.Equal(1, result.ImportedCheckins);
            Assert.Equal(1, result.SkippedCheckins);

            var session = await ReadSingleRowAsync(nativePath, """
                SELECT id, name, date, status, operator_callsign, repeater_name,
                       workbook_path, sheet_name, started_at, ended_at, created_at, updated_at
                FROM sessions
                """);
            Assert.Equal(new[] { "旧版场次", "1970-01-01", "active", "", "", "", "" },
                session.Skip(1).Take(7));
            AssertCurrentUtc(session[8], earliest, latest);
            Assert.Equal("", session[9]);
            AssertCurrentUtc(session[10], earliest, latest);
            AssertCurrentUtc(session[11], earliest, latest);

            var checkin = await ReadSingleRowAsync(nativePath, """
                SELECT id, submission_id, session_id, sequence_no, checkin_time, callsign,
                       qth_raw, qth_standard, device_raw, device_standard, antenna_raw,
                       antenna_standard, power_raw, power_standard, signal, source, raw_input,
                       unmatched, is_deleted, excel_sync_status, created_at, updated_at
                FROM checkins
                """);
            Assert.Equal("legacy-python:0", checkin[1]);
            Assert.Equal(session[0], checkin[2]);
            Assert.Equal("1", checkin[3]);
            Assert.All(checkin.Skip(4).Take(11), value => Assert.Equal("", value));
            Assert.Equal("legacy-python", checkin[15]);
            Assert.Equal("", checkin[16]);
            Assert.Equal("", checkin[17]);
            Assert.Equal("0", checkin[18]);
            Assert.Equal("deferred", checkin[19]);
            AssertCurrentUtc(checkin[20], earliest, latest);
            AssertCurrentUtc(checkin[21], earliest, latest);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }


    [Fact]
    public async Task ImportsNewSessionSkipsIneligibleRowsRepairsSequencesAndDoesNotRepeat()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(
                    id INTEGER PRIMARY KEY, name TEXT, date TEXT,
                    operator_callsign TEXT, repeater_name TEXT, status TEXT);
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    callsign TEXT, raw_input TEXT, is_deleted INTEGER);
                INSERT INTO sessions VALUES(80, '复用场次', '2026-10-03',
                    '旧操作员', '旧中继', 'ended');
                INSERT INTO checkins VALUES(404, 80, 7, 'BA4DUP', 'duplicate', 0);
                INSERT INTO checkins VALUES(405, 80, 8, 'BA4DEL', 'deleted', 1);
                INSERT INTO checkins VALUES(406, 999, 9, 'BA4MISS', 'unmapped', 0);
                INSERT INTO checkins VALUES(407, 80, 0, 'BA4FIRST', 'invalid sequence', 0);
                INSERT INTO checkins VALUES(408, 80, 1, 'BA4NEXT', 'sequence conflict', 0);
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var existingSession = await nativeStore.CreateSessionAsync(
                "其他原生场次", "2026-10-02", "N0CALL", "现有中继", "existing.xlsx", "existing-sheet");
            await InsertNativeCheckinAsync(nativePath, existingSession.Id,
                "legacy-python:404", 55, isDeleted: true);

            var first = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.True(first.Imported);
            Assert.Equal(1, first.ImportedSessions);
            Assert.Equal(2, first.ImportedCheckins);
            Assert.Equal(3, first.SkippedCheckins);
            var sessions = await nativeStore.ListSessionsAsync();
            var importedSession = Assert.Single(sessions.Where(session => session.Name == "复用场次"));
            Assert.Equal("ended", importedSession.Status);
            Assert.Equal("旧操作员", importedSession.OperatorCallsign);
            Assert.Equal("旧中继", importedSession.RepeaterName);
            var unchangedSession = Assert.Single(sessions.Where(session => session.Id == existingSession.Id));
            Assert.Equal("N0CALL", unchangedSession.OperatorCallsign);
            Assert.Equal("existing.xlsx", unchangedSession.WorkbookPath);
            Assert.Equal("existing-sheet", unchangedSession.SheetName);

            var rows = await nativeStore.LoadRecentAsync(importedSession.Id, 20);
            Assert.Equal(new[] { 1, 2 }, rows.OrderBy(row => row.SequenceNo).Select(row => row.SequenceNo));
            Assert.Equal(new[] { "BA4FIRST", "BA4NEXT" }, rows.OrderBy(row => row.SequenceNo).Select(row => row.Callsign));
            using (var marker = JsonDocument.Parse(await ReadMigrationMarkerAsync(nativePath)))
            {
                Assert.Equal("completed", marker.RootElement.GetProperty("status").GetString());
                Assert.Equal(1, marker.RootElement.GetProperty("sessions").GetInt32());
                Assert.Equal(2, marker.RootElement.GetProperty("checkins").GetInt32());
                Assert.Equal(3, marker.RootElement.GetProperty("skipped").GetInt32());
            }

            var second = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);
            Assert.False(second.Imported);
            Assert.Contains("已经完成过迁移", second.Message);
            Assert.Equal(2, (await nativeStore.LoadRecentAsync(importedSession.Id, 20)).Count);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("skipped-native-data-exists")]
    public async Task LegacyMarkersRemainTerminalAndReportUntraceableMappings(string markerStatus)
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER, callsign TEXT);
                INSERT INTO sessions VALUES(9, '未导入场次', '2026-10-04');
                INSERT INTO checkins VALUES(10, 9, 'BA4LEGACY');
                """);
            var sourceBefore = await ReadLegacySnapshotAsync(legacyPath);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var existingSession = await nativeStore.CreateSessionAsync("现有场次", "2026-10-05");
            await InsertNativeCheckinAsync(nativePath, existingSession.Id,
                "native-existing", 1, isDeleted: false);
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var markerCommand = connection.CreateCommand())
            {
                markerCommand.CommandText = "INSERT INTO native_meta(key, value) VALUES('legacy_python_import', $value)";
                markerCommand.Parameters.AddWithValue("$value", JsonSerializer.Serialize(new { status = markerStatus }));
                await markerCommand.ExecuteNonQueryAsync();
            }

            var first = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.False(first.Imported);
            Assert.Equal(0, first.ImportedSessions);
            Assert.Equal(0, first.ImportedCheckins);
            Assert.Contains("已经完成过迁移", first.Message);
            Assert.Contains("不可追溯", first.Message);
            using (var marker = JsonDocument.Parse(await ReadMigrationMarkerAsync(nativePath)))
            {
                Assert.Equal(markerStatus, marker.RootElement.GetProperty("status").GetString());
            }
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));

            var second = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);
            Assert.False(second.Imported);
            Assert.Contains("已经完成过迁移", second.Message);
            Assert.Contains("不可追溯", second.Message);
            Assert.False(Directory.Exists(backupRoot));
            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(legacyPath));
            Assert.Single(await nativeStore.LoadRecentAsync(existingSession.Id, 20));
            Assert.Single(await nativeStore.ListSessionsAsync());
            File.Delete(legacyPath);
            var withoutSource = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);
            Assert.False(withoutSource.Imported);
            Assert.Contains("不可追溯", withoutSource.Message);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{\"status\":\"pending\"}")]
    [InlineData(null)]
    public async Task ExistingInvalidMigrationMarkerFailsClosed(string? markerValue)
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(1, '标记拒绝场次', '2026-11-15');
                """);
            await CreateDatabaseAsync(nativePath, """
                CREATE TABLE native_meta(key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE sessions(id INTEGER PRIMARY KEY);
                """);
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO native_meta(key, value) VALUES('legacy_python_import', $value)";
                command.Parameters.AddWithValue("$value", (object?)markerValue ?? DBNull.Value);
                await command.ExecuteNonQueryAsync();
            }

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.False(result.Imported);
            Assert.Contains("迁移标记状态无法识别", result.Message);
            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("1", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.False(Directory.Exists(backupRoot));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(5, false, false)]
    [InlineData(6, true, false)]
    [InlineData(10, true, false)]
    [InlineData(6, true, true)]
    public async Task SupportsVerifiedVersionsAndPersistsSessionIdentity(
        int version, bool hasIdentityColumns, bool blankIdentity)
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            var columns = hasIdentityColumns ? ", external_source, external_uid, external_key" : "";
            var definitions = hasIdentityColumns
                ? ", external_source TEXT, external_uid TEXT, external_key TEXT" : "";
            var values = !hasIdentityColumns ? "" : blankIdentity ? ", NULL, '', '  '" : ", 'feed', 'uid-1', 'key-1'";
            await CreateDatabaseAsync(legacyPath, $"""
                PRAGMA user_version = {version};
                CREATE TABLE sessions(
                    id INTEGER PRIMARY KEY, name TEXT, date TEXT,
                    operator_callsign TEXT, repeater_name TEXT{definitions});
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    callsign TEXT, raw_input TEXT, is_deleted INTEGER);
                INSERT INTO sessions(id, name, date, operator_callsign, repeater_name{columns})
                    VALUES(1, '版本场次', '2026-11-15', 'operator', 'repeater'{values});
                INSERT INTO checkins VALUES(10, 1, 1, 'BA4TEST', 'fixture', 0);
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.True(result.Imported, result.Message);
            Assert.Equal(1, result.ImportedSessions);
            Assert.Equal(1, result.ImportedCheckins);
            var mappingRow = await ReadSingleRowAsync(nativePath,
                "SELECT value FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'");
            using (var mapping = JsonDocument.Parse(mappingRow[0]))
            {
                var expectedIdentityType = hasIdentityColumns && !blankIdentity ? "external-triple" : "none";
                Assert.Equal(expectedIdentityType, mapping.RootElement.GetProperty("IdentityType").GetString());
                Assert.Equal(hasIdentityColumns && !blankIdentity ? "feed" : "",
                    mapping.RootElement.GetProperty("ExternalSource").GetString() ?? "");
                Assert.Equal("created", mapping.RootElement.GetProperty("Decision").GetString());
                Assert.False(string.IsNullOrWhiteSpace(mapping.RootElement.GetProperty("Reason").GetString()));
            }
            using (var marker = JsonDocument.Parse(await ReadMigrationMarkerAsync(nativePath)))
            {
                Assert.Equal(1, marker.RootElement.GetProperty("mappingVersion").GetInt32());
                Assert.Equal(1, marker.RootElement.GetProperty("mappedSessions").GetInt32());
            }
            await using var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadOnly);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_key_check";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.False(await reader.ReadAsync());
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(11, 0)]
    [InlineData(6, 0)]
    [InlineData(1, 3)]
    [InlineData(6, 1)]
    [InlineData(10, 2)]
    public async Task UnsupportedVersionOrIdentityColumnsFailTheWholeBatch(int version, int columnCount)
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            var names = new[] { "external_source", "external_uid", "external_key" };
            var definitions = string.Join(", ", names.Take(columnCount).Select(name => $"{name} TEXT"));
            var columns = columnCount == 0 ? "" : ", " + string.Join(", ", names.Take(columnCount));
            var values = columnCount == 0 ? "" : ", " + string.Join(", ", Enumerable.Repeat("'value'", columnCount));
            await CreateDatabaseAsync(legacyPath, $"""
                PRAGMA user_version = {version};
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT{(columnCount == 0 ? "" : ", " + definitions)});
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions(id, name, date{columns})
                    VALUES(1, '不匹配场次', '2026-11-15'{values});
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.False(result.Imported);
            Assert.Contains("已拒绝整批导入", result.Message);
            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));
            Assert.False(Directory.Exists(backupRoot));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("duplicate-identity")]
    [InlineData("duplicate-date-name")]
    [InlineData("duplicate-session-id")]
    public async Task PartialOrDuplicateIdentityAndSessionKeysFailTheWholeBatch(string failureCase)
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            var rows = failureCase switch
            {
                "partial" => "(1, '有效场次', '2026-11-01', 'feed', 'uid-1', 'key-1'), " +
                    "(2, '部分空场次', '2026-11-02', 'feed', '', 'key-2')",
                "duplicate-identity" => "(1, '首场', '2026-11-01', 'feed', 'uid-1', 'same-key'), " +
                    "(2, '次场', '2026-11-02', 'feed', 'uid-1', 'same-key')",
                "duplicate-session-id" => "(1, '首场', '2026-11-01', 'feed', 'uid-1', 'key-1'), " +
                    "(1, '次场', '2026-11-02', 'feed', 'uid-2', 'key-2')",
                _ => "(1, '同名场次', '2026-11-01', 'feed', 'uid-1', 'key-1'), " +
                    "(2, '同名场次', '2026-11-01', 'feed', 'uid-2', 'key-2')"
            };
            await CreateDatabaseAsync(legacyPath, $"""
                PRAGMA user_version = 6;
                CREATE TABLE sessions(
                    id INTEGER, name TEXT, date TEXT,
                    external_source TEXT, external_uid TEXT, external_key TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES {rows};
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.False(result.Imported);
            Assert.Contains("已拒绝整批导入", result.Message);
            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));
            Assert.False(Directory.Exists(backupRoot));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }


    [Fact]
    public async Task ExactPersistedMappingAllowsReplayWithoutCreatingAnotherSessionOrCheckin()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 6;
                CREATE TABLE sessions(
                    id INTEGER PRIMARY KEY, name TEXT, date TEXT,
                    operator_callsign TEXT, repeater_name TEXT,
                    external_source TEXT, external_uid TEXT, external_key TEXT);
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    callsign TEXT, raw_input TEXT, is_deleted INTEGER);
                INSERT INTO sessions VALUES(42, '映射重放', '2026-11-12', 'operator', 'repeater',
                    'catalog', 'uid-42', 'session-42');
                INSERT INTO checkins VALUES(90, 42, 1, 'BA4REPLAY', 'once', 0);
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var first = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);
            Assert.True(first.Imported, first.Message);
            Assert.Equal(1, first.ImportedSessions);
            Assert.Equal(1, first.ImportedCheckins);
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM native_meta WHERE key = 'legacy_python_import'";
                await command.ExecuteNonQueryAsync();
            }

            var replay = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.True(replay.Imported, replay.Message);
            Assert.Equal(0, replay.ImportedSessions);
            Assert.Equal(0, replay.ImportedCheckins);
            Assert.Equal(1, replay.SkippedCheckins);
            Assert.Equal("1", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("1", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM checkins"));
            Assert.Equal("1", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));
            var mappingRow = await ReadSingleRowAsync(nativePath,
                "SELECT value FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'");
            using var mapping = JsonDocument.Parse(mappingRow[0]);
            Assert.Equal("reused-exact-map", mapping.RootElement.GetProperty("Decision").GetString());
            Assert.Equal("exact-persisted-old-to-native-session-mapping",
                mapping.RootElement.GetProperty("Reason").GetString());
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM native_meta WHERE key = 'legacy_python_import'";
                await command.ExecuteNonQueryAsync();
            }
            await using (var connection = await OpenConnectionAsync(legacyPath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE sessions SET external_key = 'changed-key' WHERE id = 42";
                await command.ExecuteNonQueryAsync();
            }
            var changedIdentity = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);
            Assert.False(changedIdentity.Imported);
            Assert.Contains("映射与源记录不一致", changedIdentity.Message);
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.Equal("1", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("1", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM checkins"));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }


    [Fact]
    public async Task PersistsSeparateMappingsAndCheckinsForEachLegacySession()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 6;
                CREATE TABLE sessions(
                    id INTEGER PRIMARY KEY, name TEXT, date TEXT,
                    external_source TEXT, external_uid TEXT, external_key TEXT);
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    callsign TEXT, raw_input TEXT, is_deleted INTEGER);
                INSERT INTO sessions VALUES(11, '第一场', '2026-11-10', 'feed', 'uid-11', 'key-11');
                INSERT INTO sessions VALUES(22, '第二场', '2026-11-11', 'feed', 'uid-22', 'key-22');
                INSERT INTO checkins VALUES(101, 11, 1, 'BA4FIRST', 'first', 0);
                INSERT INTO checkins VALUES(202, 22, 1, 'BA4SECOND', 'second', 0);
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.True(result.Imported, result.Message);
            Assert.Equal(2, result.ImportedSessions);
            Assert.Equal(2, result.ImportedCheckins);
            var nativeIdsByOldId = new Dictionary<long, long>();
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadOnly))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT value FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    using var mapping = JsonDocument.Parse(reader.GetString(0));
                    nativeIdsByOldId.Add(
                        mapping.RootElement.GetProperty("OldSessionId").GetInt64(),
                        mapping.RootElement.GetProperty("NativeSessionId").GetInt64());
                }
            }
            Assert.Equal(2, nativeIdsByOldId.Count);
            Assert.NotEqual(nativeIdsByOldId[11], nativeIdsByOldId[22]);
            using (var marker = JsonDocument.Parse(await ReadMigrationMarkerAsync(nativePath)))
            {
                Assert.Equal(2, marker.RootElement.GetProperty("mappedSessions").GetInt32());
            }
            Assert.Equal(nativeIdsByOldId[11].ToString(CultureInfo.InvariantCulture),
                (await ReadSingleRowAsync(nativePath,
                    "SELECT session_id FROM checkins WHERE submission_id = 'legacy-python:101'"))[0]);
            Assert.Equal(nativeIdsByOldId[22].ToString(CultureInfo.InvariantCulture),
                (await ReadSingleRowAsync(nativePath,
                    "SELECT session_id FROM checkins WHERE submission_id = 'legacy-python:202'"))[0]);
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }


    [Fact]
    public async Task ExistingSameNameSessionConflictsEvenWhenOperatorAndRepeaterMatch()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 6;
                CREATE TABLE sessions(
                    id INTEGER PRIMARY KEY, name TEXT, date TEXT,
                    operator_callsign TEXT, repeater_name TEXT,
                    external_source TEXT, external_uid TEXT, external_key TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(7, '精确冲突', '2026-11-14', 'BA4SAME', '同一中继',
                    'catalog', 'uid-7', 'session-7');
                """);
            var sourceBefore = await ReadLegacySnapshotAsync(legacyPath);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            var existing = await nativeStore.CreateSessionAsync(
                "精确冲突", "2026-11-14", "BA4SAME", "同一中继");

            var result = await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot);

            Assert.False(result.Imported);
            Assert.Contains("没有精确且已持久化", result.Message);
            Assert.Equal(existing.Id.ToString(CultureInfo.InvariantCulture),
                (await ReadSingleRowAsync(nativePath, "SELECT id FROM sessions"))[0]);
            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM checkins"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));
            Assert.False(Directory.Exists(backupRoot));
            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(legacyPath));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }


    [Fact]
    public async Task CheckinFailureRollsBackSessionMappingAndCompletionMarker()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(
                    id INTEGER PRIMARY KEY, session_id INTEGER, sequence_no INTEGER,
                    callsign TEXT, raw_input TEXT, is_deleted INTEGER);
                INSERT INTO sessions VALUES(8, '回滚场次', '2026-11-13');
                INSERT INTO checkins VALUES(80, 8, 1, 'BA4ROLLBACK', 'failure', 0);
                """);
            var sourceBefore = await ReadLegacySnapshotAsync(legacyPath);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            await using (var connection = await OpenConnectionAsync(nativePath, SqliteOpenMode.ReadWrite))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE TRIGGER reject_legacy_checkin BEFORE INSERT ON checkins
                    WHEN NEW.submission_id LIKE 'legacy-python:%'
                    BEGIN SELECT RAISE(ABORT, 'injected test failure'); END;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var probe = new LegacyMigrationExecutionProbe();
            await Assert.ThrowsAsync<SqliteException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot, probe: probe));

            Assert.Equal(1, probe.BeginTransactionCount);
            Assert.Equal(1, probe.RollbackCount);
            Assert.Equal(0, probe.CommitCount);
            Assert.Equal(1, probe.BackupCreateNewCount);
            Assert.True(Directory.Exists(backupRoot));
            Assert.Single(Directory.EnumerateFiles(backupRoot, "*.db"));
            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM checkins"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));
            Assert.Equal(sourceBefore, await ReadLegacySnapshotAsync(legacyPath));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }


    [Fact]
    public async Task CancellationDoesNotWriteMappingsOrCompletionMarker()
    {
        var root = CreateTestRoot();
        var nativePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var legacyPath = Path.Combine(root, "data", "ham_checkin.db");
        var backupRoot = Path.Combine(root, "backup");
        try
        {
            await CreateDatabaseAsync(legacyPath, """
                PRAGMA user_version = 1;
                CREATE TABLE sessions(id INTEGER PRIMARY KEY, name TEXT, date TEXT);
                CREATE TABLE checkins(id INTEGER PRIMARY KEY, session_id INTEGER);
                INSERT INTO sessions VALUES(9, '取消场次', '2026-11-12');
                """);
            await using var nativeStore = new NativeStore(nativePath);
            await nativeStore.InitializeAsync();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await LegacyPythonMigration.TryImportSyntheticAsync(nativePath, legacyPath, backupRoot, cancellation.Token));

            Assert.Equal("0", await ReadScalarAsync(nativePath, "SELECT COUNT(*) FROM sessions"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key = 'legacy_python_import'"));
            Assert.Equal("0", await ReadScalarAsync(nativePath,
                "SELECT COUNT(*) FROM native_meta WHERE key LIKE 'legacy_python_session_map:%'"));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var output = RunCmd("mklink", "/J", linkPath, targetPath);
        if (!Directory.Exists(linkPath))
        {
            throw new IOException($"mklink /J 未创建 junction：{linkPath}；{output}");
        }
    }

    private static void DeleteJunction(string linkPath)
    {
        if (Directory.Exists(linkPath) || File.Exists(linkPath))
        {
            RunCmd("rmdir", linkPath);
        }
    }

    private static string RunCmd(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new IOException("无法启动 cmd.exe。");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException(
                $"cmd.exe {string.Join(' ', arguments)} 退出码 {process.ExitCode}：{stdout}{stderr}");
        }
        return stdout;
    }

    private static void RenameByHandle(SafeFileHandle handle, string destinationPath)
    {
        var ntPath = @"\??\" + Path.GetFullPath(destinationPath);
        var nameBytes = Encoding.Unicode.GetBytes(ntPath);
        var headerSize = Marshal.SizeOf<FileRenameInfoHeader>();
        var rootOffset = (int)Marshal.OffsetOf<FileRenameInfoHeader>(
            nameof(FileRenameInfoHeader.RootDirectory));
        var nameLengthOffset = (int)Marshal.OffsetOf<FileRenameInfoHeader>(
            nameof(FileRenameInfoHeader.FileNameLength));
        var fileNameOffset = nameLengthOffset + sizeof(uint);
        // FILE_RENAME_INFO 自带 WCHAR FileName[1] 且结构体按指针对齐；
        // 原生最小合法缓冲区是 sizeof(FILE_RENAME_INFO)+FileNameLength，不能只传 fileNameOffset+len。
        var bufferSize = headerSize + nameBytes.Length;
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            // 必须清零整个缓冲区：文件名之后的尾部字节若残留也会被原生重命名解析读到，导致间歇 123/206。
            for (var i = 0; i < bufferSize; i++)
            {
                Marshal.WriteByte(buffer, i, 0);
            }
            Marshal.WriteIntPtr(buffer, rootOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, nameLengthOffset, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(buffer, fileNameOffset), nameBytes.Length);
            if (!SetFileInformationByHandle(
                    handle, FileRenameInfoClass, buffer, (uint)bufferSize))
            {
                throw new IOException(
                    $"SetFileInformationByHandle(FileRenameInfo) 错误 {Marshal.GetLastWin32Error()}。" );
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void AssertNotRead(LegacyMigrationFieldRead field)
    {
        Assert.Equal("NotRead", field.Status);
        Assert.False(string.IsNullOrWhiteSpace(field.Reason));
    }

    private static string CreateTestRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ham-native-migration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTestRoot(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static async Task CreateDatabaseAsync(string path, string commandText)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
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

    private static async Task<string[]> ReadSingleRowAsync(string path, string commandText)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadOnly);
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var values = new string[reader.FieldCount];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "";
        }
        Assert.False(await reader.ReadAsync());
        return values;
    }

    private static async Task<LegacyDatabaseSnapshot> ReadLegacySnapshotAsync(string path)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadOnly);
        var schema = await ReadRowsAsJsonAsync(connection, """
            SELECT name, sql FROM sqlite_master
            WHERE type = 'table' AND name IN ('sessions', 'checkins')
            ORDER BY name
            """);
        var sessions = await ReadRowsAsJsonAsync(connection, "SELECT * FROM sessions ORDER BY rowid");
        var checkins = await ReadRowsAsJsonAsync(connection, "SELECT * FROM checkins ORDER BY rowid");
        return new LegacyDatabaseSnapshot(schema, sessions, checkins);
    }

    private static async Task<string> ReadRowsAsJsonAsync(SqliteConnection connection, string commandText)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string?[]>();
        while (await reader.ReadAsync())
        {
            var row = new string?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i)
                    ? null
                    : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
            }
            rows.Add(row);
        }
        return JsonSerializer.Serialize(rows);
    }

    private static async Task InsertNativeCheckinAsync(
        string path, long sessionId, string submissionId, int sequenceNo, bool isDeleted)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadWrite);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO checkins(
                submission_id, session_id, sequence_no, checkin_time, callsign, raw_input,
                is_deleted, created_at, updated_at)
            VALUES($submission, $session, $sequence, '20:00', 'BA4SEED', 'seed row',
                   $deleted, '2026-10-03T20:00:00Z', '2026-10-03T20:00:00Z')
            """;
        command.Parameters.AddWithValue("$submission", submissionId);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$sequence", sequenceNo);
        command.Parameters.AddWithValue("$deleted", isDeleted ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ReadScalarAsync(string path, string commandText)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadOnly);
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
    }

    private static async Task<string> ReadMigrationMarkerAsync(string path)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadOnly);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM native_meta WHERE key = 'legacy_python_import'";
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture)
            ?? throw new InvalidOperationException("迁移标记缺失。");
    }

    private static void AssertCurrentUtc(string value, DateTimeOffset earliest, DateTimeOffset latest)
    {
        Assert.True(DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var timestamp));
        Assert.Equal(TimeSpan.Zero, timestamp.Offset);
        Assert.InRange(timestamp, earliest, latest);
    }

    private sealed record LegacyDatabaseSnapshot(string Schema, string Sessions, string Checkins);

    private const int FileRenameInfoClass = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfoHeader
    {
        [MarshalAs(UnmanagedType.Bool)]
        internal bool ReplaceIfExists;
        internal IntPtr RootDirectory;
        internal uint FileNameLength;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        IntPtr fileInformation,
        uint bufferSize);
}
