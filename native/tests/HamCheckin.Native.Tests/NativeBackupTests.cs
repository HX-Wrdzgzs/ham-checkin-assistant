using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Storage.NativeBackups;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Tests;

public sealed class NativeBackupTests
{
    [Fact]
    public async Task BackupRejectsUnsupportedSqliteUserVersionBeforePublish()
    {
        await using var fixture = await CreateFixtureAsync();
        await ExecuteSqlAsync(fixture.DatabasePath, "PRAGMA user_version = 1");

        var failure = await Assert.ThrowsAsync<IOException>(
            () => fixture.Service.CreateBackupAsync(Guid.NewGuid()));

        Assert.Contains("user_version", failure.ToString(), StringComparison.OrdinalIgnoreCase);
        AssertNoBackupArtifacts(fixture.BackupRoot);
    }

    [Fact]
    public async Task BackupRejectsUnsupportedNativeSchemaVersionBeforePublish()
    {
        await using var fixture = await CreateFixtureAsync();
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "UPDATE native_meta SET value = '99' WHERE key = 'schema_version'");

        var failure = await Assert.ThrowsAsync<IOException>(
            () => fixture.Service.CreateBackupAsync(Guid.NewGuid()));

        Assert.Contains("schema_version", failure.ToString(), StringComparison.OrdinalIgnoreCase);
        AssertNoBackupArtifacts(fixture.BackupRoot);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("99")]
    public async Task InitializeRejectsFutureNativeSchemaVersionBeforeMigration(string schemaVersion)
    {
        await using var fixture = await CreateFixtureAsync();
        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fixture.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE";
            Assert.Equal(
                "delete",
                Convert.ToString(
                    await command.ExecuteScalarAsync(),
                    CultureInfo.InvariantCulture)?.ToLowerInvariant());
        }

        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE sessions DROP COLUMN sheet_name");
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            $"UPDATE native_meta SET value = '{schemaVersion}' WHERE key = 'schema_version'");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Store.InitializeAsync());

        Assert.Contains("schema_version", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            schemaVersion,
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT value FROM native_meta WHERE key = 'schema_version'"));
        Assert.Equal(
            "delete",
            (await ReadScalarAsync(fixture.DatabasePath, "PRAGMA journal_mode")).ToLowerInvariant());
        Assert.Equal(
            "0",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name='sheet_name'"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Service.CreateBackupAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Service.RestoreBackupAsync(Guid.NewGuid()));
        AssertNoBackupArtifacts(fixture.BackupRoot);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task InitializeMigratesSupportedNativeSchemaVersionAfterMigrationSucceeds(
        int schemaVersion)
    {
        await using var fixture = await CreateFixtureAsync();
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE sessions DROP COLUMN sheet_name");
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            $"UPDATE native_meta SET value = '{schemaVersion}' WHERE key = 'schema_version'");

        await fixture.Store.InitializeAsync();

        Assert.Equal(
            "3",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT value FROM native_meta WHERE key = 'schema_version'"));
        Assert.Equal(
            "1",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name='sheet_name'"));
    }

    [Fact]
    public async Task InitializeRollsBackVersionAndAddedColumnWhenCurrentSchemaValidationFails()
    {
        await using var fixture = await CreateFixtureAsync();
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE sessions DROP COLUMN sheet_name");
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE checkins DROP COLUMN raw_input");
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "UPDATE native_meta SET value = '2' WHERE key = 'schema_version'");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Store.InitializeAsync());

        Assert.Contains("raw_input", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "2",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT value FROM native_meta WHERE key = 'schema_version'"));
        Assert.Equal(
            "0",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name='sheet_name'"));
        Assert.Equal(
            "0",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT COUNT(*) FROM pragma_table_info('checkins') WHERE name='raw_input'"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Service.CreateBackupAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Service.RestoreBackupAsync(Guid.NewGuid()));
        AssertNoBackupArtifacts(fixture.BackupRoot);
    }

    [Fact]
    public async Task InitializeUpgradesEarlyPreviewDatabaseWithoutNativeMetaAndKeepsRows()
    {
        await using var fixture = await CreateFixtureAsync();
        var firstSubmissionId = await ReadScalarAsync(
            fixture.DatabasePath,
            "SELECT submission_id FROM checkins ORDER BY id LIMIT 1");
        await ExecuteSqlAsync(fixture.DatabasePath, "DROP TABLE native_meta");
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE sessions DROP COLUMN sheet_name");

        await fixture.Store.InitializeAsync();

        Assert.Equal(
            "3",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT value FROM native_meta WHERE key = 'schema_version'"));
        Assert.Equal(
            "1",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name='sheet_name'"));
        Assert.Equal("1", await ReadScalarAsync(fixture.DatabasePath, "SELECT COUNT(*) FROM sessions"));
        Assert.Equal("2", await ReadScalarAsync(fixture.DatabasePath, "SELECT COUNT(*) FROM checkins"));
        Assert.Equal(
            firstSubmissionId,
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT submission_id FROM checkins ORDER BY id LIMIT 1"));
    }

    [Fact]
    public async Task InitializeRollsBackEarlyPreviewUpgradeWhenExistingSchemaIsInvalid()
    {
        await using var fixture = await CreateFixtureAsync();
        await ExecuteSqlAsync(fixture.DatabasePath, "DROP TABLE native_meta");
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE sessions DROP COLUMN sheet_name");
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE checkins DROP COLUMN raw_input");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => fixture.Store.InitializeAsync());

        Assert.Contains("raw_input", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "0",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='native_meta'"));
        Assert.Equal(
            "0",
            await ReadScalarAsync(
                fixture.DatabasePath,
                "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name='sheet_name'"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Service.CreateBackupAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Service.RestoreBackupAsync(Guid.NewGuid()));
        AssertNoBackupArtifacts(fixture.BackupRoot);
    }

    [Fact]
    public async Task BackupRejectsPartialMigrationSchemaBeforePublish()
    {
        await using var fixture = await CreateFixtureAsync();
        await ExecuteSqlAsync(
            fixture.DatabasePath,
            "ALTER TABLE sessions DROP COLUMN sheet_name");

        var failure = await Assert.ThrowsAsync<IOException>(
            () => fixture.Service.CreateBackupAsync(Guid.NewGuid()));

        Assert.Contains("sheet_name", failure.ToString(), StringComparison.OrdinalIgnoreCase);
        AssertNoBackupArtifacts(fixture.BackupRoot);
    }

    [Fact]
    public async Task PublicServiceRejectsOperationsBeforeInitializationWithoutFilesystemSideEffects()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ham-native-backup-readiness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var backupRoot = Path.Combine(root, "backup", "native");
        var store = new NativeStore(databasePath);
        var service = new NativeBackupService(store, backupRoot);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.CreateBackupAsync(Guid.NewGuid()));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.RestoreBackupAsync(Guid.NewGuid()));

            Assert.False(Directory.Exists(Path.GetDirectoryName(databasePath)!));
            Assert.False(File.Exists(databasePath));
            AssertNoBackupArtifacts(backupRoot);
        }
        finally
        {
            await store.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PublicServiceRejectsOperationsAfterInitializationFailureWithoutFilesystemSideEffects()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ham-native-backup-readiness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var backupRoot = Path.Combine(root, "backup", "native");
        await using (var seedStore = new NativeStore(databasePath))
        {
            await seedStore.InitializeAsync();
        }

        await ExecuteSqlAsync(databasePath, "DROP TABLE native_meta");
        await ExecuteSqlAsync(databasePath, "CREATE TABLE native_meta (invalid TEXT)");
        Assert.Equal(
            "1",
            await ReadScalarAsync(
                databasePath,
                "SELECT COUNT(*) FROM pragma_table_info('native_meta') WHERE name='invalid'"));
        var store = new NativeStore(databasePath);
        var service = new NativeBackupService(store, backupRoot);

        try
        {
            await Assert.ThrowsAsync<SqliteException>(() => store.InitializeAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.CreateBackupAsync(Guid.NewGuid()));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.RestoreBackupAsync(Guid.NewGuid()));

            AssertNoBackupArtifacts(backupRoot);
        }
        finally
        {
            await store.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CanceledInitializationLeavesStoreNotReadyAndAllowsRetry()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"ham-native-backup-canceled-initialize-{Guid.NewGuid():N}");
        var databasePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var backupRoot = Path.Combine(root, "backup", "native");
        var store = new NativeStore(databasePath);
        var service = new NativeBackupService(store, backupRoot);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.InitializeAsync(cancellation.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.CreateBackupAsync(Guid.NewGuid()));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.RestoreBackupAsync(Guid.NewGuid()));

            Assert.False(Directory.Exists(Path.GetDirectoryName(databasePath)!));
            Assert.False(File.Exists(databasePath));
            AssertNoBackupArtifacts(backupRoot);

            await store.InitializeAsync();
            var backup = await service.CreateBackupAsync(Guid.NewGuid());

            Assert.True(File.Exists(Path.Combine(
                backupRoot,
                $"backup-{backup.Sequence:D20}-{backup.BackupId}",
                "snapshot.db")));
        }
        finally
        {
            try
            {
                await store.DisposeAsync();
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }
    }

    [Fact]
    public async Task PublicServiceWaitsForInitializationAndRunsAfterItSucceeds()
    {
        await using var fixture = await CreateFixtureAsync();
        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        var isolatedBackupRoot = Path.Combine(
            Path.GetDirectoryName(fixture.BackupRoot)!, "readiness-backups");
        var independentCreateBackupRoot = Path.Combine(
            Path.GetDirectoryName(fixture.BackupRoot)!, "readiness-create-backups");
        var pendingCreateBackupRoot = Path.Combine(
            Path.GetDirectoryName(fixture.BackupRoot)!, "readiness-pending-create-backups");
        Directory.CreateDirectory(isolatedBackupRoot);
        var sourcePackage = Path.Combine(
            fixture.BackupRoot,
            $"backup-{backup.Sequence:D20}-{backup.BackupId}");
        var isolatedPackage = Path.Combine(isolatedBackupRoot, Path.GetFileName(sourcePackage));
        Directory.CreateDirectory(isolatedPackage);
        foreach (var sourceFile in Directory.EnumerateFiles(sourcePackage))
        {
            File.Copy(sourceFile, Path.Combine(isolatedPackage, Path.GetFileName(sourceFile)));
        }

        var restoreReachedCopy = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRestoreCopy = new ManualResetEventSlim();
        fixture.Service = new NativeBackupService(
            fixture.Store,
            isolatedBackupRoot,
            point =>
            {
                if (point == NativeBackupFaultPoint.BeforeRestoreCopy)
                {
                    restoreReachedCopy.TrySetResult(true);
                    if (!releaseRestoreCopy.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("Synthetic restore-copy gate timed out.");
                    }
                }
            });

        var backupId = Guid.ParseExact(backup.BackupId, "N");
        var restoreTask = fixture.Service.RestoreBackupAsync(backupId);
        Task? initializationTask = null;
        Task? pendingCreateTask = null;
        try
        {
            await restoreReachedCopy.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(Directory.EnumerateDirectories(
                Path.Combine(isolatedBackupRoot, "restored"), "staging-restore-*"));
            var entriesWhileRestorePaused = EnumerateBackupTree(isolatedBackupRoot);

            var independentCreateBackupId = Guid.NewGuid();
            var independentCreateService = new NativeBackupService(
                fixture.Store, independentCreateBackupRoot);
            var independentCreate = await independentCreateService
                .CreateBackupAsync(independentCreateBackupId)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(independentCreateBackupId.ToString("N"), independentCreate.BackupId);
            Assert.Single(Directory.EnumerateDirectories(independentCreateBackupRoot, "backup-*"));

            var initialization = fixture.Store.InitializeAsync();
            initializationTask = initialization;
            var pendingCreateBackupId = Guid.NewGuid();
            var pendingCreateService = new NativeBackupService(
                fixture.Store, pendingCreateBackupRoot);
            var pendingCreate = pendingCreateService.CreateBackupAsync(pendingCreateBackupId);
            pendingCreateTask = pendingCreate;
            Assert.False(initialization.IsCompleted);
            Assert.False(pendingCreate.IsCompleted);
            AssertNoBackupArtifacts(pendingCreateBackupRoot);
            var backupTreeUnchanged = entriesWhileRestorePaused.SequenceEqual(
                EnumerateBackupTree(isolatedBackupRoot), StringComparer.Ordinal);

            releaseRestoreCopy.Set();
            var restoredPath = await restoreTask.WaitAsync(TimeSpan.FromSeconds(30));
            await initialization.WaitAsync(TimeSpan.FromSeconds(30));
            var createdBackup = await pendingCreate.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(backupTreeUnchanged);
            Assert.Equal(pendingCreateBackupId.ToString("N"), createdBackup.BackupId);
            Assert.True(File.Exists(restoredPath));
            Assert.Single(Directory.EnumerateDirectories(pendingCreateBackupRoot, "backup-*"));
            Assert.Empty(Directory.EnumerateDirectories(
                Path.Combine(isolatedBackupRoot, "restored"), "staging-restore-*"));
        }
        finally
        {
            releaseRestoreCopy.Set();
            var tasks = new List<Task> { restoreTask };
            if (initializationTask is not null)
            {
                tasks.Add(initializationTask);
            }

            if (pendingCreateTask is not null)
            {
                tasks.Add(pendingCreateTask);
            }

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task BackupPublishesManifestAndRestoresACompleteIndependentCopy()
    {
        await using var fixture = await CreateFixtureAsync();
        var sourceBefore = await ReadDatabaseSnapshotAsync(fixture.DatabasePath);
        var markersBefore = await ReadSubmissionMarkersAsync(fixture.DatabasePath);
        var backupId = Guid.NewGuid();

        var backup = await fixture.Service.CreateBackupAsync(backupId);
        var packageDirectory = Path.Combine(
            fixture.BackupRoot,
            $"backup-{backup.Sequence:D20}-{backup.BackupId}");
        var manifestText = await File.ReadAllTextAsync(Path.Combine(packageDirectory, "manifest.json"));
        var manifest = JsonSerializer.Deserialize<NativeBackupManifest>(
            manifestText,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.NotNull(manifest);
        Assert.Equal(1, manifest!.FormatVersion);
        Assert.Equal(backupId.ToString("N"), manifest.BackupId);
        Assert.Equal(1, manifest.Sequence);
        Assert.Equal("ok", manifest.QuickCheck);
        Assert.Equal(0, manifest.ForeignKeyViolations);
        Assert.Null(manifest.Checkpoint);
        Assert.Contains("checkins", manifest.TableCounts.Keys);
        Assert.True(manifest.TableCounts["field_edit_audit"] > 0);
        Assert.Equal(sourceBefore, await ReadDatabaseSnapshotAsync(Path.Combine(packageDirectory, "snapshot.db")));
        Assert.Equal(markersBefore, await ReadSubmissionMarkersAsync(Path.Combine(packageDirectory, "snapshot.db")));
        Assert.False(File.Exists(Path.Combine(packageDirectory, "snapshot.db-wal")));
        Assert.False(File.Exists(Path.Combine(packageDirectory, "snapshot.db-shm")));

        var retry = await fixture.Service.CreateBackupAsync(backupId);
        Assert.Equal(backup.Sequence, retry.Sequence);
        var next = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        Assert.Equal(2, next.Sequence);

        var liveBeforeRestore = await ReadDatabaseSnapshotAsync(fixture.DatabasePath);
        var restoredPath = await fixture.Service.RestoreBackupAsync(backupId);
        var restoredRoot = Path.Combine(fixture.BackupRoot, "restored");
        Assert.StartsWith(
            Path.GetFullPath(restoredRoot) + Path.DirectorySeparatorChar,
            Path.GetFullPath(restoredPath),
            StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(Path.GetFullPath(fixture.DatabasePath), Path.GetFullPath(restoredPath));
        Assert.Equal(sourceBefore, await ReadDatabaseSnapshotAsync(restoredPath));
        Assert.Equal(liveBeforeRestore, await ReadDatabaseSnapshotAsync(fixture.DatabasePath));
        Assert.Contains(
            (await fixture.Service.ScanAsync()),
            item => item.State == "已恢复独立副本" && item.BackupId == backupId.ToString("N"));
    }

    [Fact]
    public async Task ScanReportsZeroUsageOnlyForMissingOrEmptyBackupRoot()
    {
        await using var fixture = await CreateFixtureAsync();

        Assert.Empty(await fixture.Service.ScanAsync());
        Assert.Contains("尚无 Native 备份", fixture.Service.InventoryStatus);
        Assert.Contains("占用 0 B", fixture.Service.InventoryStatus);

        Directory.CreateDirectory(fixture.BackupRoot);
        Assert.Empty(await fixture.Service.ScanAsync());
        Assert.Contains("已验证备份 0 个", fixture.Service.InventoryStatus);
        Assert.Contains("占用 0 B", fixture.Service.InventoryStatus);
    }

    [Fact]
    public async Task ScanReportsUnknownUsageWhenBackupRootInspectionFails()
    {
        await using var fixture = await CreateFixtureAsync(point =>
        {
            if (point == NativeBackupFaultPoint.BeforeInventoryRootCheck)
            {
                throw new UnauthorizedAccessException("synthetic backup-root access failure");
            }
        });
        Directory.CreateDirectory(fixture.BackupRoot);

        var failure = await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => fixture.Service.ScanAsync());

        Assert.Contains("synthetic backup-root access failure", failure.Message);
        Assert.Contains("目录占用未知", fixture.Service.InventoryStatus);
        Assert.DoesNotContain("尚无 Native 备份", fixture.Service.InventoryStatus);
        Assert.DoesNotContain("占用 0 B", fixture.Service.InventoryStatus);
    }

    [Fact]
    public async Task RestoreSerializesCompetingRestoresBeforeCreatingAnotherStagingDirectory()
    {
        await using var fixture = await CreateFixtureAsync();
        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        var enteredRestoreCopy = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredRestorePublish = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRestoreCopy = new ManualResetEventSlim();
        using var releaseRestorePublish = new ManualResetEventSlim();
        fixture.Service = new NativeBackupService(
            fixture.Store,
            fixture.BackupRoot,
            point =>
            {
                if (point == NativeBackupFaultPoint.BeforeRestoreCopy)
                {
                    enteredRestoreCopy.TrySetResult(true);
                    if (!releaseRestoreCopy.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("Synthetic restore-copy gate timed out.");
                    }
                }
                else if (point == NativeBackupFaultPoint.AfterRestorePublish)
                {
                    enteredRestorePublish.TrySetResult(true);
                    if (!releaseRestorePublish.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("Synthetic restore-publish gate timed out.");
                    }
                }
            });

        var backupId = Guid.ParseExact(backup.BackupId, "N");
        var firstRestore = fixture.Service.RestoreBackupAsync(backupId);
        var competingService = new NativeBackupService(fixture.Store, fixture.BackupRoot);
        var restoredRoot = Path.Combine(fixture.BackupRoot, "restored");
        Task<string>? stagingRestore = null;
        Task<string>? lookupRestore = null;
        Task<string>? publishRestore = null;
        try
        {
            await enteredRestoreCopy.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(Directory.EnumerateDirectories(restoredRoot, "staging-restore-*"));

            var stagingTask = competingService.RestoreBackupAsync(backupId);
            stagingRestore = stagingTask;
            var stagingConflict = await Assert.ThrowsAsync<IOException>(
                () => stagingTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("跨进程备份发布锁", stagingConflict.Message);
            Assert.Single(Directory.EnumerateDirectories(restoredRoot, "staging-restore-*"));
            Assert.Empty(Directory.EnumerateDirectories(restoredRoot, "restore-*"));

            var lookupTask = competingService.RestoreBackupAsync(Guid.NewGuid());
            lookupRestore = lookupTask;
            var lookupConflict = await Assert.ThrowsAsync<IOException>(
                () => lookupTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("跨进程备份发布锁", lookupConflict.Message);

            releaseRestoreCopy.Set();
            await enteredRestorePublish.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(Directory.EnumerateDirectories(restoredRoot, "restore-*"));

            var publishTask = competingService.RestoreBackupAsync(backupId);
            publishRestore = publishTask;
            var publishConflict = await Assert.ThrowsAsync<IOException>(
                () => publishTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("跨进程备份发布锁", publishConflict.Message);
            Assert.Empty(Directory.EnumerateDirectories(restoredRoot, "staging-restore-*"));
        }
        finally
        {
            releaseRestoreCopy.Set();
            releaseRestorePublish.Set();
            var tasks = new List<Task> { firstRestore };
            if (stagingRestore is not null)
            {
                tasks.Add(stagingRestore);
            }

            if (lookupRestore is not null)
            {
                tasks.Add(lookupRestore);
            }

            if (publishRestore is not null)
            {
                tasks.Add(publishRestore);
            }

            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (IOException)
            {
                // Competing restores are expected to fail while the publish lock is held.
            }
        }

        var restoredPath = await firstRestore.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(File.Exists(restoredPath));
        Assert.Empty(Directory.EnumerateDirectories(restoredRoot, "staging-restore-*"));
    }

    [Fact]
    public async Task CancellationAfterRestorePublishReportsPublishedResultPending()
    {
        await using var fixture = await CreateFixtureAsync();
        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        var activeDatabaseBeforeRestore = await ReadDatabaseSnapshotAsync(fixture.DatabasePath);
        fixture.Service = new NativeBackupService(
            fixture.Store,
            fixture.BackupRoot,
            point =>
            {
                if (point == NativeBackupFaultPoint.AfterRestorePublish)
                {
                    throw new OperationCanceledException("synthetic post-publish cancellation");
                }
            });

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Service.RestoreBackupAsync(Guid.ParseExact(backup.BackupId, "N")));
        var restoredRoot = Path.Combine(fixture.BackupRoot, "restored");
        var restoredDirectory = Path.Combine(restoredRoot, $"restore-{backup.BackupId}");

        Assert.Contains("已发布", failure.Message);
        Assert.DoesNotContain("未发布", failure.Message);
        Assert.True(File.Exists(Path.Combine(restoredDirectory, "snapshot.db")));
        Assert.Empty(Directory.EnumerateDirectories(restoredRoot, "staging-restore-*"));
        Assert.Equal(activeDatabaseBeforeRestore, await ReadDatabaseSnapshotAsync(fixture.DatabasePath));
        Assert.Contains(
            await fixture.Service.ScanAsync(),
            item => item.State == "已恢复独立副本" && item.BackupId == backup.BackupId);
    }

    [Fact]
    public async Task CancellationBeforeBackupPublishReportsUnpublishedResult()
    {
        var backupId = Guid.NewGuid();
        await using var fixture = await CreateFixtureAsync(point =>
        {
            if (point == NativeBackupFaultPoint.BeforePublish)
            {
                throw new OperationCanceledException("synthetic pre-publish cancellation");
            }
        });

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Service.CreateBackupAsync(backupId));

        Assert.Contains("备份已取消", failure.Message);
        Assert.Contains("未发布", failure.Message);
        Assert.DoesNotContain("已发布", failure.Message);
        Assert.Empty(Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
        Assert.Contains(await fixture.Service.ScanAsync(), item => item.State == "未发布暂存");
    }

    [Fact]
    public async Task CancellationAfterBackupPublishReportsPublishedResultPending()
    {
        var backupId = Guid.NewGuid();
        await using var fixture = await CreateFixtureAsync(point =>
        {
            if (point == NativeBackupFaultPoint.AfterPublish)
            {
                throw new OperationCanceledException("synthetic post-publish cancellation");
            }
        });

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            fixture.Service.CreateBackupAsync(backupId));

        Assert.Contains("已发布", failure.Message);
        Assert.Contains("最终复验/确认未完成", failure.Message);
        Assert.DoesNotContain("未发布", failure.Message);
        var packageDirectory = Assert.Single(
            Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
        Assert.True(Directory.Exists(packageDirectory));
        Assert.True(File.Exists(Path.Combine(packageDirectory, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(packageDirectory, "snapshot.db")));
        Assert.Contains(
            await fixture.Service.ScanAsync(),
            item => item.State == "已验证" && item.BackupId == backupId.ToString("N"));
    }

    [Fact]
    public async Task BackupDatabaseCapturesCommittedWalMarkersWithoutCopyingSidecars()
    {
        await using var fixture = await CreateFixtureAsync();
        await using var keeper = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fixture.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await keeper.OpenAsync();
        await using (var command = keeper.CreateCommand())
        {
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                INSERT INTO native_meta(key, value) VALUES('backup_wal_marker', 'WAL committed value');
                INSERT INTO checkins(
                    submission_id, session_id, sequence_no, checkin_time, callsign, raw_input,
                    created_at, updated_at)
                VALUES(
                    'wal-committed-tx', $sessionId, 3, '22:00', 'BA4WAL',
                    'WAL 原始输入', '2026-11-28T22:00:00+08:00', '2026-11-28T22:00:00+08:00');
                """;
            command.Parameters.AddWithValue("$sessionId", fixture.SessionId);
            await command.ExecuteNonQueryAsync();
        }

        await using var uncommitted = await keeper.BeginTransactionAsync();
        await using (var command = keeper.CreateCommand())
        {
            command.Transaction = (SqliteTransaction)uncommitted;
            command.CommandText = """
                INSERT INTO checkins(
                    submission_id, session_id, sequence_no, checkin_time, callsign, raw_input,
                    created_at, updated_at)
                VALUES(
                    'wal-uncommitted-tx', $sessionId, 4, '22:01', 'BA4PENDING',
                    '未提交 marker', '2026-11-28T22:01:00+08:00', '2026-11-28T22:01:00+08:00');
                """;
            command.Parameters.AddWithValue("$sessionId", fixture.SessionId);
            await command.ExecuteNonQueryAsync();
        }

        Assert.True(File.Exists(fixture.DatabasePath + "-wal"));
        Assert.True(File.Exists(fixture.DatabasePath + "-shm"));
        var expected = await ReadDatabaseSnapshotAsync(fixture.DatabasePath);
        var markers = await ReadSubmissionMarkersAsync(fixture.DatabasePath);

        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        var snapshotPath = Path.Combine(
            fixture.BackupRoot,
            $"backup-{backup.Sequence:D20}-{backup.BackupId}",
            "snapshot.db");

        Assert.Equal(expected, await ReadDatabaseSnapshotAsync(snapshotPath));
        Assert.Equal(markers, await ReadSubmissionMarkersAsync(snapshotPath));
        Assert.Contains("wal-committed-tx:3", markers);
        Assert.DoesNotContain(markers, marker => marker.StartsWith("wal-uncommitted-tx:", StringComparison.Ordinal));
        Assert.Equal(
            "WAL committed value",
            await ReadScalarAsync(snapshotPath,
                "SELECT value FROM native_meta WHERE key='backup_wal_marker'"));
        await uncommitted.RollbackAsync();
        Assert.Equal(expected, await ReadDatabaseSnapshotAsync(fixture.DatabasePath));
        Assert.False(File.Exists(snapshotPath + "-wal"));
        Assert.False(File.Exists(snapshotPath + "-shm"));
    }

    [Fact]
    public async Task BackupDatabaseAcceptsRollbackJournalSource()
    {
        await using var fixture = await CreateFixtureAsync();
        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fixture.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE";
            Assert.Equal(
                "delete",
                Convert.ToString(
                    await command.ExecuteScalarAsync(),
                    CultureInfo.InvariantCulture));
        }

        Assert.Equal("delete", await ReadScalarAsync(fixture.DatabasePath, "PRAGMA journal_mode"));
        var expected = await ReadDatabaseSnapshotAsync(fixture.DatabasePath);

        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        var snapshotPath = Path.Combine(
            fixture.BackupRoot,
            $"backup-{backup.Sequence:D20}-{backup.BackupId}",
            "snapshot.db");

        Assert.Equal(expected, await ReadDatabaseSnapshotAsync(snapshotPath));
        Assert.False(File.Exists(fixture.DatabasePath + "-wal"));
        Assert.False(File.Exists(snapshotPath + "-journal"));
    }

    [Fact]
    public async Task CorruptPackageIsVisibleAndCannotBeRestored()
    {
        await using var fixture = await CreateFixtureAsync();
        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        var package = Path.Combine(
            fixture.BackupRoot,
            $"backup-{backup.Sequence:D20}-{backup.BackupId}");
        await File.AppendAllTextAsync(Path.Combine(package, "snapshot.db"), "corruption");

        var inventory = await fixture.Service.ScanAsync();
        var unavailable = Assert.Single(inventory, item => item.State == "不可用/校验失败");
        Assert.Contains("SHA-256", unavailable.Details);
        Assert.Contains("不可用/校验失败", fixture.Service.InventoryStatus);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Service.RestoreBackupAsync(Guid.ParseExact(backup.BackupId, "N")));
        var restoredRoot = Path.Combine(fixture.BackupRoot, "restored");
        if (Directory.Exists(restoredRoot))
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(restoredRoot));
        }
    }

    [Fact]
    public async Task InsufficientSpaceFailureLeavesOnlyUnpublishedStaging()
    {
        await using var fixture = await CreateFixtureAsync(point =>
        {
            if (point == NativeBackupFaultPoint.BeforeSnapshot)
            {
                throw new IOException("synthetic disk-full fault");
            }
        });

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            fixture.Service.CreateBackupAsync(Guid.NewGuid()));
        Assert.Contains("synthetic disk-full fault", failure.ToString());
        Assert.Empty(Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
        Assert.Single(Directory.EnumerateDirectories(fixture.BackupRoot, "staging-*"));
    }

    [Fact]
    public async Task PermissionFailureIsNotReportedAsInsufficientSpace()
    {
        await using var fixture = await CreateFixtureAsync(point =>
        {
            if (point == NativeBackupFaultPoint.BeforeSnapshot)
            {
                throw new UnauthorizedAccessException("synthetic permission fault");
            }
        });

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            fixture.Service.CreateBackupAsync(Guid.NewGuid()));
        Assert.IsType<UnauthorizedAccessException>(failure.InnerException);
        Assert.Contains("UnauthorizedAccessException", failure.Message);
        Assert.Empty(Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
        Assert.Single(Directory.EnumerateDirectories(fixture.BackupRoot, "staging-*"));
    }

    [Fact]
    public async Task InterruptedStagingIsReportedAndNeverListedAsPublished()
    {
        await using var fixture = await CreateFixtureAsync(point =>
        {
            if (point == NativeBackupFaultPoint.BeforePublish)
            {
                throw new IOException("synthetic interruption before publish");
            }
        });

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            fixture.Service.CreateBackupAsync(Guid.NewGuid()));
        Assert.Contains("未发布", failure.Message);
        Assert.Empty(Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
        var inventory = await fixture.Service.ScanAsync();
        Assert.Contains(inventory, item => item.State == "未发布暂存");
        Assert.Contains("不会自动清理", fixture.Service.InventoryStatus);
    }

    [Fact]
    public async Task RestorePermissionFailureLeavesNoPublishedCopy()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Service = new NativeBackupService(
            fixture.Store,
            fixture.BackupRoot,
            point =>
            {
                if (point == NativeBackupFaultPoint.BeforeRestoreCopy)
                {
                    throw new UnauthorizedAccessException("synthetic restore permission fault");
                }
            });
        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            fixture.Service.RestoreBackupAsync(Guid.ParseExact(backup.BackupId, "N")));

        Assert.IsType<UnauthorizedAccessException>(failure.InnerException);
        Assert.Empty(Directory.EnumerateDirectories(
            Path.Combine(fixture.BackupRoot, "restored"), "restore-*"));
        Assert.Single(Directory.EnumerateDirectories(
            Path.Combine(fixture.BackupRoot, "restored"), "staging-restore-*"));
        Assert.Contains(
            await fixture.Service.ScanAsync(),
            item => item.State == "未发布恢复暂存");
    }

    [Fact]
    public async Task InterruptedRestoreStagingIsVisibleAndNeverPublished()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Service = new NativeBackupService(
            fixture.Store,
            fixture.BackupRoot,
            point =>
            {
                if (point == NativeBackupFaultPoint.BeforeRestorePublish)
                {
                    throw new IOException("synthetic restore interruption");
                }
            });
        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            fixture.Service.RestoreBackupAsync(Guid.ParseExact(backup.BackupId, "N")));

        Assert.Contains("未发布", failure.Message);
        Assert.Empty(Directory.EnumerateDirectories(
            Path.Combine(fixture.BackupRoot, "restored"), "restore-*"));
        Assert.Single(Directory.EnumerateDirectories(
            Path.Combine(fixture.BackupRoot, "restored"), "staging-restore-*"));
        Assert.Contains(
            await fixture.Service.ScanAsync(),
            item => item.State == "未发布恢复暂存");
        Assert.Contains("未被更改", failure.Message);
    }

    [Fact]
    public async Task OccupiedRestoreDestinationIsNeverOverwritten()
    {
        await using var fixture = await CreateFixtureAsync();
        var backup = await fixture.Service.CreateBackupAsync(Guid.NewGuid());
        var target = Path.Combine(
            fixture.BackupRoot,
            "restored",
            $"restore-{backup.BackupId}");
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "do not overwrite");

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            fixture.Service.RestoreBackupAsync(Guid.ParseExact(backup.BackupId, "N")));

        Assert.Contains("拒绝覆盖", failure.Message);
        Assert.Equal("do not overwrite", await File.ReadAllTextAsync(sentinel));
        Assert.False(File.Exists(Path.Combine(target, "snapshot.db")));
    }

    [Fact]
    public async Task PublishLockRejectsAContendingProcess()
    {
        await using var fixture = await CreateFixtureAsync();
        Directory.CreateDirectory(fixture.BackupRoot);
        var lockPath = Path.Combine(fixture.BackupRoot, ".publish.lock");
        var readyName = $"ham-backup-ready-{Guid.NewGuid():N}";
        var releaseName = $"ham-backup-release-{Guid.NewGuid():N}";
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, releaseName);
        var script = $"""
            $lock = [System.IO.File]::Open('{EscapePowerShell(lockPath)}', [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
            $ready = [System.Threading.EventWaitHandle]::OpenExisting('{readyName}')
            $ready.Set()
            $release = [System.Threading.EventWaitHandle]::OpenExisting('{releaseName}')
            $release.WaitOne()
            $lock.Dispose()
            """;
        var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var powerShell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        Assert.True(File.Exists(powerShell), "Windows PowerShell is required for the cross-process lock test.");
        var start = new ProcessStartInfo(powerShell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(encodedScript);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start lock-holder process.");
        var stderr = process.StandardError.ReadToEndAsync();

        try
        {
            // 就绪信号在取得文件锁之后才发出；冷启动的 PowerShell 在
            // 负载较高的 CI 机器上可能远超 15 秒，因此给足启动预算，
            // 并在子进程提前退出时立即带出 stderr 而不是干等超时。
            var readyTimeout = TimeSpan.FromSeconds(60);
            var readyWatch = Stopwatch.StartNew();
            while (!ready.WaitOne(TimeSpan.FromMilliseconds(250)))
            {
                if (process.HasExited)
                {
                    throw new InvalidOperationException(
                        $"Lock-holder process exited before acquiring the lock " +
                        $"(exit code {process.ExitCode}): {await stderr}");
                }

                Assert.True(
                    readyWatch.Elapsed < readyTimeout,
                    "Child process did not acquire the file lock within 60 seconds.");
            }

            var failure = await Assert.ThrowsAsync<IOException>(() =>
                fixture.Service.CreateBackupAsync(Guid.NewGuid()));
            Assert.Contains("跨进程备份发布锁", failure.Message);
            Assert.Empty(Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
        }
        finally
        {
            release.Set();
            if (!process.WaitForExit(20_000))
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task FailureAfterDirectoryMoveCanBeRecoveredByIdempotentRetry()
    {
        var backupId = Guid.NewGuid();
        var failOnce = true;
        await using var fixture = await CreateFixtureAsync(point =>
        {
            if (point == NativeBackupFaultPoint.AfterPublish && failOnce)
            {
                failOnce = false;
                throw new IOException("synthetic interruption after publish");
            }
        });

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            fixture.Service.CreateBackupAsync(backupId));
        Assert.Contains("已移动", failure.Message);
        var package = Assert.Single(Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
        Assert.True(File.Exists(Path.Combine(package, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(package, "snapshot.db")));

        var retry = await fixture.Service.CreateBackupAsync(backupId);
        Assert.Equal(1, retry.Sequence);
        Assert.Single(Directory.EnumerateDirectories(fixture.BackupRoot, "backup-*"));
    }

    private static async Task<TestFixture> CreateFixtureAsync(
        Action<NativeBackupFaultPoint>? faultInjector = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"ham-native-backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "data", "ham_checkin_native.db");
        var backupRoot = Path.Combine(root, "backup", "native");
        var store = new NativeStore(databasePath);
        await store.InitializeAsync();
        var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 11, 28));
        var parser = new InputParser(CatalogLoader.CreateBuiltIn());
        var first = await store.AddCheckinAsync(
            session,
            parser.Parse("ba4aaa njxw pd780 4.2m 5w mystery1 mystery2"));
        await store.AddCheckinAsync(session, parser.Parse("bd4bbb njxw pd780 5w"));
        var edit = await store.CreateFieldEditRequestAsync(first.Id, FieldKind.Qth);
        Assert.NotNull(edit);
        await store.ApplyFieldEditAsync(new FieldEditCommit(
            first.Id,
            FieldKind.Qth,
            edit!.CurrentValue,
            "江苏省南京市鼓楼区",
            "njgl",
            new[] { "mystery1" },
            true,
            edit.ExpectedUpdatedAt,
            "QTH 行政区库"));
        var service = new NativeBackupService(store, backupRoot, faultInjector);
        return new TestFixture(root, databasePath, backupRoot, store, service, session.Id);
    }

    private static void AssertNoBackupArtifacts(string backupRoot)
    {
        Assert.False(Directory.Exists(backupRoot));
        Assert.False(File.Exists(Path.Combine(backupRoot, ".publish.lock")));
        Assert.Empty(EnumerateBackupTree(backupRoot));
    }

    private static string[] EnumerateBackupTree(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray()
            : Array.Empty<string>();

    private static async Task ExecuteSqlAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ReadScalarAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture)
            ?? string.Empty;
    }

    private static async Task<IReadOnlyList<string>> ReadSubmissionMarkersAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT submission_id, sequence_no FROM checkins ORDER BY sequence_no";
        await using var reader = await command.ExecuteReaderAsync();
        var markers = new List<string>();
        var transactionIds = new HashSet<string>(StringComparer.Ordinal);
        var sequences = new HashSet<int>();
        while (await reader.ReadAsync())
        {
            var transactionId = reader.GetString(0);
            var sequence = reader.GetInt32(1);
            Assert.False(string.IsNullOrWhiteSpace(transactionId));
            Assert.True(sequence > 0);
            Assert.True(transactionIds.Add(transactionId));
            Assert.True(sequences.Add(sequence));
            markers.Add($"{transactionId}:{sequence}");
        }

        return markers;
    }

    private static async Task<SortedDictionary<string, string>> ReadDatabaseSnapshotAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();

        var tables = new List<(string Name, string Definition)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT name, sql FROM sqlite_master WHERE type='table' AND name NOT IN ('sqlite_master', 'sqlite_schema', 'sqlite_temp_master', 'sqlite_temp_schema') ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add((reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1)));
            }
        }

        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {QuoteIdentifier(table.Name)} ORDER BY rowid";
            await using var reader = await command.ExecuteReaderAsync();
            var output = new StringBuilder();
            output.AppendLine(table.Definition);
            output.AppendLine(JsonSerializer.Serialize(
                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray()));
            while (await reader.ReadAsync())
            {
                var row = new string[reader.FieldCount];
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    row[index] = FormatSqliteValue(reader.GetValue(index));
                }

                output.AppendLine(JsonSerializer.Serialize(row));
            }

            result.Add(table.Name, output.ToString());
        }

        return result;
    }

    private static string FormatSqliteValue(object value) => value switch
    {
        DBNull => "null",
        byte[] bytes => $"blob:{Convert.ToBase64String(bytes)}",
        string text => $"text:{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}",
        double number => $"real:{number.ToString("R", CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().FullName}:{Convert.ToString(value, CultureInfo.InvariantCulture)}"
    };

    private static string QuoteIdentifier(string value) =>
        $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static string EscapePowerShell(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    private sealed class TestFixture(
        string root,
        string databasePath,
        string backupRoot,
        NativeStore store,
        NativeBackupService service,
        long sessionId) : IAsyncDisposable
    {
        private NativeStore? _store = store;

        public string DatabasePath { get; } = databasePath;
        public string BackupRoot { get; } = backupRoot;
        public NativeStore Store { get; } = store;
        public NativeBackupService Service { get; set; } = service;
        public long SessionId { get; } = sessionId;

        public async Task ReleaseStoreAndClearPoolsAsync()
        {
            if (_store is { } activeStore)
            {
                _store = null;
                await activeStore.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
        }

        public async ValueTask DisposeAsync()
        {
            await ReleaseStoreAndClearPoolsAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
