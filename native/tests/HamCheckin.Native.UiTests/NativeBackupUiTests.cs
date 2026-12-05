using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.App.Views;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Storage.NativeBackups;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

[Collection("Native WPF application")]
public sealed class NativeBackupUiTests
{
    private readonly WpfDispatcherFixture _fixture;

    public NativeBackupUiTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public Task BackupAndRestoreAreUnavailableUntilInitializationSucceeds()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "HAMCheckin.Native.UiTests",
            $"native-backup-readiness-{Guid.NewGuid():N}");
        var previousDataRootWasOverridden = AppPaths.IsOverridden;
        var previousDataRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            NativeStore? store = null;
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            SqliteConnection? lockConnection = null;
            try
            {
                Directory.CreateDirectory(root);
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(
                    fixedNow: new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.FromHours(8)),
                    disableNetwork: true,
                    storeDelayMilliseconds: 0);
                store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var backupService = new NativeBackupService(
                    store, AppPaths.NativeBackupRoot);
                await backupService.CreateBackupAsync(Guid.NewGuid());
                lockConnection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = AppPaths.NativeDatabasePath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false
                }.ToString());
                await lockConnection.OpenAsync();
                await using (var lockCommand = lockConnection.CreateCommand())
                {
                    lockCommand.CommandText = "BEGIN EXCLUSIVE";
                    await lockCommand.ExecuteNonQueryAsync();
                }

                viewModel = new MainViewModel(
                    new CatalogService(),
                    store,
                    catalogDataRoot: AppPaths.DataRoot,
                    importLegacyDatabase: false);
                await viewModel.RefreshNativeBackupInventoryAsync();
                Assert.NotNull(viewModel.SelectedNativeBackup);
                Assert.Equal("已验证", viewModel.SelectedNativeBackup?.State);
                var canExecuteChangedCount = 0;
                var restoreCanExecuteChangedCount = 0;
                viewModel.CreateNativeBackupCommand.CanExecuteChanged +=
                    (_, _) => canExecuteChangedCount++;
                viewModel.RestoreNativeBackupCommand.CanExecuteChanged +=
                    (_, _) => restoreCanExecuteChangedCount++;
                var initialization = viewModel.InitializeAsync();
                Assert.False(initialization.IsCompleted);

                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                await RefreshBindingsAsync(view);
                Assert.True(view.IsLoaded, "MainView 未加载，不能验证恢复按钮绑定值。");
                var createButton = Assert.IsType<Button>(
                    view.FindName("CreateNativeBackupButton"));
                var restoreButton = Assert.IsType<Button>(
                    view.FindName("RestoreNativeBackupButton"));
                Assert.False(viewModel.RestoreNativeBackupCommand.CanExecute(null));
                Assert.False(viewModel.CreateNativeBackupCommand.CanExecute(null));
                Assert.False(createButton.IsEnabled);
                Assert.False(restoreButton.IsEnabled);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => viewModel.CreateNativeBackupAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => viewModel.RestoreSelectedNativeBackupAsync());
                Assert.Single(viewModel.NativeBackupPackages);

                await using (var unlockCommand = lockConnection.CreateCommand())
                {
                    unlockCommand.CommandText = "ROLLBACK";
                    await unlockCommand.ExecuteNonQueryAsync();
                }

                await initialization;
                await RefreshBindingsAsync(view);
                Assert.True(viewModel.CreateNativeBackupCommand.CanExecute(null));
                Assert.True(restoreCanExecuteChangedCount > 0);
                Assert.True(viewModel.RestoreNativeBackupCommand.CanExecute(null));
                Assert.True(createButton.IsEnabled);
                Assert.True(restoreButton.IsEnabled);
                Assert.True(canExecuteChangedCount > 0);

                await using (var relockCommand = lockConnection.CreateCommand())
                {
                    relockCommand.CommandText = "BEGIN EXCLUSIVE";
                    await relockCommand.ExecuteNonQueryAsync();
                }

                var reinitialization = viewModel.InitializeAsync();
                Assert.False(reinitialization.IsCompleted);
                await RefreshBindingsAsync(view);
                Assert.False(viewModel.CreateNativeBackupCommand.CanExecute(null));
                Assert.False(viewModel.RestoreNativeBackupCommand.CanExecute(null));
                Assert.False(createButton.IsEnabled);
                Assert.False(restoreButton.IsEnabled);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => viewModel.CreateNativeBackupAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => viewModel.RestoreSelectedNativeBackupAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => viewModel.InitializeAsync());
                Assert.False(reinitialization.IsCompleted);
                Assert.False(viewModel.CreateNativeBackupCommand.CanExecute(null));
                Assert.False(viewModel.RestoreNativeBackupCommand.CanExecute(null));

                await using (var unlockCommand = lockConnection.CreateCommand())
                {
                    unlockCommand.CommandText = "ROLLBACK";
                    await unlockCommand.ExecuteNonQueryAsync();
                }

                await reinitialization;
                await RefreshBindingsAsync(view);
                Assert.True(viewModel.CreateNativeBackupCommand.CanExecute(null));
                Assert.True(viewModel.RestoreNativeBackupCommand.CanExecute(null));
                Assert.True(createButton.IsEnabled);
                Assert.True(restoreButton.IsEnabled);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (lockConnection is not null)
                {
                    await lockConnection.DisposeAsync();
                }

                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }
                else if (store is not null)
                {
                    await store.DisposeAsync();
                }

                RuntimeOptions.Configure(
                    fixedNow: null,
                    disableNetwork: previousNetworkMode,
                    storeDelayMilliseconds: 0);
                AppPaths.ConfigureDataRoot(
                    previousDataRootWasOverridden ? previousDataRoot : null);
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        });
    }

    [Fact]
    public Task BackupAndRestoreRemainUnavailableAfterInitializationFailure()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "HAMCheckin.Native.UiTests",
            $"native-backup-init-failure-{Guid.NewGuid():N}");
        var previousDataRootWasOverridden = AppPaths.IsOverridden;
        var previousDataRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            NativeStore? store = null;
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                Directory.CreateDirectory(root);
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(
                    fixedNow: new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.FromHours(8)),
                    disableNetwork: true,
                    storeDelayMilliseconds: 0);
                await using (var backupSourceStore = new NativeStore(
                    Path.Combine(root, "backup-source.db")))
                {
                    await backupSourceStore.InitializeAsync();
                    var backupService = new NativeBackupService(
                        backupSourceStore, AppPaths.NativeBackupRoot);
                    await backupService.CreateBackupAsync(Guid.NewGuid());
                }
                var blockingFile = Path.Combine(root, "not-a-directory");
                await File.WriteAllTextAsync(blockingFile, "synthetic initialization failure");
                store = new NativeStore(Path.Combine(blockingFile, "database.db"));
                viewModel = new MainViewModel(
                    new CatalogService(),
                    store,
                    catalogDataRoot: AppPaths.DataRoot,
                    importLegacyDatabase: false);
                await viewModel.RefreshNativeBackupInventoryAsync();
                Assert.NotNull(viewModel.SelectedNativeBackup);
                Assert.Equal("已验证", viewModel.SelectedNativeBackup?.State);
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                await RefreshBindingsAsync(view);
                Assert.True(view.IsLoaded, "MainView 未加载，不能验证备份按钮绑定值。");
                var createButton = Assert.IsType<Button>(
                    view.FindName("CreateNativeBackupButton"));
                var restoreButton = Assert.IsType<Button>(
                    view.FindName("RestoreNativeBackupButton"));
                Assert.False(createButton.IsEnabled);
                Assert.False(restoreButton.IsEnabled);
                var createCanExecuteChangedCount = 0;
                var restoreCanExecuteChangedCount = 0;
                viewModel.CreateNativeBackupCommand.CanExecuteChanged +=
                    (_, _) => createCanExecuteChangedCount++;
                viewModel.RestoreNativeBackupCommand.CanExecuteChanged +=
                    (_, _) => restoreCanExecuteChangedCount++;

                await Assert.ThrowsAnyAsync<Exception>(() => viewModel.InitializeAsync());
                await RefreshBindingsAsync(view);

                Assert.False(viewModel.CreateNativeBackupCommand.CanExecute(null));
                Assert.False(viewModel.RestoreNativeBackupCommand.CanExecute(null));
                Assert.False(createButton.IsEnabled);
                Assert.False(restoreButton.IsEnabled);
                Assert.True(createCanExecuteChangedCount > 0);
                Assert.True(restoreCanExecuteChangedCount > 0);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => viewModel.RestoreSelectedNativeBackupAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => viewModel.CreateNativeBackupAsync());
                Assert.Single(viewModel.NativeBackupPackages);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }
                else if (store is not null)
                {
                    await store.DisposeAsync();
                }

                RuntimeOptions.Configure(
                    fixedNow: null,
                    disableNetwork: previousNetworkMode,
                    storeDelayMilliseconds: 0);
                AppPaths.ConfigureDataRoot(
                    previousDataRootWasOverridden ? previousDataRoot : null);
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        });
    }

    [Fact]
    public Task DirectCreateAndRestoreFailuresUpdateOperationStatus()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "HAMCheckin.Native.UiTests",
            $"native-backup-direct-failure-{Guid.NewGuid():N}");
        var previousDataRootWasOverridden = AppPaths.IsOverridden;
        var previousDataRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            NativeStore? store = null;
            MainViewModel? viewModel = null;
            try
            {
                Directory.CreateDirectory(root);
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(
                    fixedNow: new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.FromHours(8)),
                    disableNetwork: true,
                    storeDelayMilliseconds: 0);
                store = new NativeStore(AppPaths.NativeDatabasePath);
                viewModel = new MainViewModel(
                    new CatalogService(),
                    store,
                    catalogDataRoot: AppPaths.DataRoot,
                    importLegacyDatabase: false);
                await viewModel.InitializeAsync();

                var operationStatuses = new List<string>();
                viewModel.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.NativeBackupOperationStatus))
                    {
                        operationStatuses.Add(viewModel.NativeBackupOperationStatus);
                    }
                };

                Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.NativeBackupRoot)!);
                File.WriteAllText(AppPaths.NativeBackupRoot, "blocking file");
                await Assert.ThrowsAsync<IOException>(
                    () => viewModel.CreateNativeBackupAsync());
                Assert.StartsWith("正在准备 Native 备份", operationStatuses[0]);
                Assert.Contains("失败", viewModel.NativeBackupOperationStatus);
                Assert.Contains("IOException", viewModel.NativeBackupOperationStatus);
                File.Delete(AppPaths.NativeBackupRoot);

                await viewModel.CreateNativeBackupAsync();
                Assert.Contains("已验证并发布备份", viewModel.NativeBackupOperationStatus);
                var selectedBackup = Assert.IsType<NativeBackupManifest>(
                    viewModel.SelectedNativeBackup);
                Directory.CreateDirectory(Path.Combine(
                    AppPaths.NativeRestoredRoot,
                    $"restore-{selectedBackup.BackupId}"));
                operationStatuses.Clear();

                await Assert.ThrowsAsync<IOException>(
                    () => viewModel.RestoreSelectedNativeBackupAsync());
                await Dispatcher.CurrentDispatcher.InvokeAsync(
                    () => { }, DispatcherPriority.ApplicationIdle);
                Assert.StartsWith("正在准备 Native 备份恢复", operationStatuses[0]);
                Assert.Contains("失败", viewModel.NativeBackupOperationStatus);
                Assert.Contains("IOException", viewModel.NativeBackupOperationStatus);
            }
            finally
            {
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }
                else if (store is not null)
                {
                    await store.DisposeAsync();
                }

                RuntimeOptions.Configure(
                    fixedNow: null,
                    disableNetwork: previousNetworkMode,
                    storeDelayMilliseconds: 0);
                AppPaths.ConfigureDataRoot(
                    previousDataRootWasOverridden ? previousDataRoot : null);
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        });
    }

    [Fact]
    public Task CreateBackupCommandFailureReportsOnce()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "HAMCheckin.Native.UiTests",
            $"native-backup-command-failure-{Guid.NewGuid():N}");
        var previousDataRootWasOverridden = AppPaths.IsOverridden;
        var previousDataRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            NativeStore? store = null;
            MainViewModel? viewModel = null;
            try
            {
                Directory.CreateDirectory(root);
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(
                    fixedNow: new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.FromHours(8)),
                    disableNetwork: true,
                    storeDelayMilliseconds: 0);
                store = new NativeStore(AppPaths.NativeDatabasePath);
                viewModel = new MainViewModel(
                    new CatalogService(),
                    store,
                    catalogDataRoot: AppPaths.DataRoot,
                    importLegacyDatabase: false);
                await viewModel.InitializeAsync();

                var operationStatuses = new List<string>();
                var failureMessageNotifications = 0;
                var commandCompleted = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                viewModel.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.NativeBackupOperationStatus))
                    {
                        operationStatuses.Add(viewModel.NativeBackupOperationStatus);
                    }
                    else if (args.PropertyName == nameof(MainViewModel.StatusMessage)
                        && viewModel.StatusMessage.StartsWith(
                            "操作失败", StringComparison.Ordinal))
                    {
                        failureMessageNotifications++;
                    }
                };
                viewModel.CreateNativeBackupCommand.CanExecuteChanged += (_, _) =>
                {
                    if (viewModel.CreateNativeBackupCommand.CanExecute(null))
                    {
                        commandCompleted.TrySetResult(true);
                    }
                };

                Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.NativeBackupRoot)!);
                File.WriteAllText(AppPaths.NativeBackupRoot, "blocking file");
                viewModel.CreateNativeBackupCommand.Execute(null);
                await commandCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Dispatcher.CurrentDispatcher.InvokeAsync(
                    () => { }, DispatcherPriority.ApplicationIdle);

                Assert.StartsWith("正在准备 Native 备份", operationStatuses[0]);
                Assert.Equal(2, operationStatuses.Count);
                Assert.Contains("失败", viewModel.NativeBackupOperationStatus);
                Assert.Equal(1, failureMessageNotifications);
            }
            finally
            {
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }
                else if (store is not null)
                {
                    await store.DisposeAsync();
                }

                RuntimeOptions.Configure(
                    fixedNow: null,
                    disableNetwork: previousNetworkMode,
                    storeDelayMilliseconds: 0);
                AppPaths.ConfigureDataRoot(
                    previousDataRootWasOverridden ? previousDataRoot : null);
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        });
    }

    [Fact]
    public Task BackupAndRestoreSettingsUseOnlyAnIndependentCopy()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "HAMCheckin.Native.UiTests",
            $"native-backup-{Guid.NewGuid():N}");
        var previousDataRootWasOverridden = AppPaths.IsOverridden;
        var previousDataRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            NativeStore? store = null;
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                Directory.CreateDirectory(root);
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(
                    fixedNow: new DateTimeOffset(2026, 11, 28, 21, 0, 0, TimeSpan.FromHours(8)),
                    disableNetwork: true,
                    storeDelayMilliseconds: 0);
                store = new NativeStore(AppPaths.NativeDatabasePath);
                viewModel = new MainViewModel(
                    new CatalogService(),
                    store,
                    catalogDataRoot: AppPaths.DataRoot,
                    importLegacyDatabase: false);
                await viewModel.InitializeAsync();
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                await RefreshBindingsAsync(view);
                Assert.True(view.IsLoaded, "MainView 未加载，不能验证备份设置绑定值。");

                var privacyWarning = Assert.IsType<TextBlock>(
                    view.FindName("NativeBackupPrivacyWarning"));
                var storageWarning = Assert.IsType<TextBlock>(
                    view.FindName("NativeBackupStorageWarning"));
                var destination = Assert.IsType<TextBlock>(
                    view.FindName("NativeBackupRestoreRootText"));
                var createButton = Assert.IsType<Button>(
                    view.FindName("CreateNativeBackupButton"));
                var restoreButton = Assert.IsType<Button>(
                    view.FindName("RestoreNativeBackupButton"));
                Assert.Contains("不加密", privacyWarning.Text);
                Assert.Contains("无限期保留", storageWarning.Text);
                Assert.Contains("不会自动清理", storageWarning.Text);
                Assert.Equal(AppPaths.NativeRestoredRoot, destination.Text);
                Assert.False(restoreButton.IsEnabled);
                Assert.True(createButton.IsEnabled);

                var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 11, 28));
                await store.AddCheckinAsync(
                    session,
                    new InputParser(CatalogLoader.CreateBuiltIn())
                        .Parse("ba4aaa njxw pd780 5w ui-backup-sentinel"));
                var liveCount = await ReadCheckinCountAsync(AppPaths.NativeDatabasePath);

                await viewModel.CreateNativeBackupAsync();
                await RefreshBindingsAsync(view);
                Assert.Single(viewModel.NativeBackupPackages, package => package.State == "已验证");
                Assert.True(restoreButton.IsEnabled);
                var inventory = Assert.IsType<TextBlock>(
                    view.FindName("NativeBackupInventoryStatusText"));
                Assert.Contains("已验证备份 1 个", inventory.Text);

                await viewModel.RestoreSelectedNativeBackupAsync();
                await RefreshBindingsAsync(view);

                Assert.Equal(liveCount, await ReadCheckinCountAsync(AppPaths.NativeDatabasePath));
                Assert.Contains("独立副本", viewModel.NativeBackupOperationStatus);
                Assert.Contains(
                    Path.GetFullPath(AppPaths.NativeRestoredRoot),
                    viewModel.NativeBackupOperationStatus,
                    StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(
                    Path.Combine(
                        AppPaths.NativeRestoredRoot,
                        $"restore-{viewModel.SelectedNativeBackup!.BackupId}",
                        "snapshot.db")));
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }
                else if (store is not null)
                {
                    await store.DisposeAsync();
                }

                RuntimeOptions.Configure(
                    fixedNow: null,
                    disableNetwork: previousNetworkMode,
                    storeDelayMilliseconds: 0);
                AppPaths.ConfigureDataRoot(
                    previousDataRootWasOverridden ? previousDataRoot : null);
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        });
    }

    private static async Task RefreshBindingsAsync(MainView view)
    {
        await view.Dispatcher.InvokeAsync(
            view.UpdateLayout,
            DispatcherPriority.ApplicationIdle);
    }

    private Task RunOnUiThreadAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.Run(async () =>
        {
            try
            {
                await action();
                completion.TrySetResult(true);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    private static async Task<long> ReadCheckinCountAsync(string databasePath)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM checkins";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
