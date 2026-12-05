using System.IO;
using System.Net;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.App.Views;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Lan;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Export;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

[Collection("Native WPF application")]
public sealed class SessionDeleteUiTests
{
    private readonly WpfDispatcherFixture _fixture;

    public SessionDeleteUiTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public Task DeletingCurrentAndLastSessionCreatesReplacementAndRefreshesRecords() =>
        RunWithViewModelAsync(async (viewModel, store) =>
        {
            var session = Assert.IsType<SessionInfo>(await viewModel.GetSessionAsync());
            var parser = new InputParser(CatalogLoader.CreateBuiltIn());
            var row = await store.AddCheckinAsync(session, parser.Parse("BA4AAA NJXW PD780 5W"));
            await viewModel.SelectSessionAsync(session.Id);
            Assert.Contains(viewModel.Checkins, item => item.Id == row.Id);

            await viewModel.DeleteSessionAsync(session.Id);

            Assert.Null(await store.GetSessionAsync(session.Id));
            var replacement = await viewModel.GetSessionAsync();
            Assert.NotNull(replacement);
            Assert.NotEqual(session.Id, replacement!.Id);
            Assert.Empty(viewModel.Checkins);
            Assert.Equal(replacement.Name, viewModel.SessionTitle);
            Assert.Contains("已删除", viewModel.StatusMessage);
        });

    [Fact]
    public Task DeletingNonCurrentSessionLeavesCurrentSessionAndRowsUnchanged() =>
        RunWithViewModelAsync(async (viewModel, store) =>
        {
            var current = Assert.IsType<SessionInfo>(await viewModel.GetSessionAsync());
            var other = await store.CreateSessionAsync("非当前场次", "2026-11-27");
            var parser = new InputParser(CatalogLoader.CreateBuiltIn());
            var currentRow = await store.AddCheckinAsync(current, parser.Parse("BA4AAA NJXW PD780 5W"));
            await store.AddCheckinAsync(other, parser.Parse("BA4AAB NJXW PD780 5W"));
            await viewModel.SelectSessionAsync(current.Id);

            await viewModel.DeleteSessionAsync(other.Id);

            Assert.Null(await store.GetSessionAsync(other.Id));
            Assert.Equal(current.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Collection(viewModel.Checkins, row => Assert.Equal(currentRow.Id, row.Id));
        });

    [Fact]
    public Task DeleteIsBlockedByLanRunningPendingAndApprovalEvenAfterStopClearsQueue() =>
        RunWithViewModelAsync(async (viewModel, _) =>
        {
            var session = Assert.IsType<SessionInfo>(await viewModel.GetSessionAsync());
            var parser = new InputParser(CatalogLoader.CreateBuiltIn());
            var panel = viewModel.LanPanel;
            var queue = QueueOf(panel);

            AddPending(panel, queue, parser, "pending-delete-check");
            var pendingException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => viewModel.DeleteSessionAsync(session.Id));
            Assert.Contains("待确认", pendingException.Message);
            panel.Reject(panel.PendingItems.Single());
            Assert.False(panel.HasPending);

            SetLanBusy(panel, true);
            var transitionException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => viewModel.DeleteSessionAsync(session.Id));
            Assert.Contains("启停", transitionException.Message);
            SetLanBusy(panel, false);

            await panel.StartForTestingAsync(IPAddress.Loopback, 0);
            Assert.True(panel.IsRunning);
            var runningException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => viewModel.DeleteSessionAsync(session.Id));
            Assert.Contains("运行", runningException.Message);

            AddPending(panel, queue, parser, "approval-delete-check");
            var approval = panel.ApproveAsync(panel.PendingItems.Single());
            Assert.True(panel.HasApprovalInFlight);
            await panel.StopAsync();
            Assert.False(panel.IsRunning);
            Assert.False(panel.HasPending);

            var approvalException = await Assert.ThrowsAsync<InvalidOperationException>(
                () => viewModel.DeleteSessionAsync(session.Id));
            Assert.Contains("审批", approvalException.Message);
            await approval;
            Assert.False(panel.HasApprovalInFlight);
        }, storeDelayMilliseconds: 1500);

    [Fact]
    public Task DeleteIsBlockedWhileTheSameSessionIsBeingExported() =>
        RunWithViewModelAsync(async (viewModel, store) =>
        {
            var session = Assert.IsType<SessionInfo>(await viewModel.GetSessionAsync());
            var export = viewModel.ExportSnapshotAsync(
                session,
                new ExcelExportTarget(Path.GetDirectoryName(store.DatabasePath)!, "session-delete.xlsx", false));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => viewModel.DeleteSessionAsync(session.Id));

            Assert.Contains("正在导出", exception.Message);
            Assert.NotNull(await store.GetSessionAsync(session.Id));
            await export;
        });

    [Fact]
    public Task ReplacementFailureStatesDeletionWasCommittedAndClearsStaleView() =>
        RunWithViewModelAsync(async (viewModel, store) =>
        {
            var session = Assert.IsType<SessionInfo>(await viewModel.GetSessionAsync());
            var parser = new InputParser(CatalogLoader.CreateBuiltIn());
            await store.AddCheckinAsync(session, parser.Parse("BA4AAA NJXW PD780 5W"));
            await viewModel.SelectSessionAsync(session.Id);
            await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER fail_replacement
                    BEFORE INSERT ON sessions
                    BEGIN
                        SELECT RAISE(ABORT, 'injected replacement failure');
                    END;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => viewModel.DeleteSessionAsync(session.Id));

            Assert.Contains("删除已提交、替代场次创建失败", exception.Message);
            Assert.Contains("删除已提交、替代场次创建失败", viewModel.StatusMessage);
            Assert.Null(await viewModel.GetSessionAsync());
            Assert.Null(await store.GetSessionAsync(session.Id));
            Assert.Empty(viewModel.Checkins);
            Assert.Equal(string.Empty, viewModel.SessionTitle);
        });

    [Fact]
    public Task CancelledPermanentDeleteLeavesSessionAndCheckinsUnchanged() =>
        RunWithViewModelAsync(async (viewModel, store) =>
        {
            var session = Assert.IsType<SessionInfo>(await viewModel.GetSessionAsync());
            var parser = new InputParser(CatalogLoader.CreateBuiltIn());
            var row = await store.AddCheckinAsync(session, parser.Parse("BA4AAA NJXW PD780 5W"));
            await viewModel.SelectSessionAsync(session.Id);

            var sessionBefore = await store.GetSessionAsync(session.Id);
            var checkinsBefore = (await store.LoadAllForExportAsync(session.Id)).ToArray();
            var displayedCheckinsBefore = viewModel.Checkins.ToArray();

            var deleted = await MainView.DeleteSessionIfConfirmedAsync(
                viewModel, session.Id, MessageBoxResult.Cancel);

            Assert.False(deleted);
            Assert.Equal(sessionBefore, await store.GetSessionAsync(session.Id));
            Assert.Equal(checkinsBefore, await store.LoadAllForExportAsync(session.Id));
            Assert.Equal(displayedCheckinsBefore, viewModel.Checkins.ToArray());
            Assert.Contains(checkinsBefore, item => item.Id == row.Id);
        });

    [Fact]
    public void PickerReturnsDeleteRequestAndPreservesSelectedSession()
    {
        var session = new SessionInfo(42, "测试场次", "2026-11-27", "active", 1);
        _fixture.Run(() =>
        {
            var picker = new SessionPickerWindow(new[] { session });
            picker.Loaded += (_, _) =>
            {
                var button = Assert.IsType<Button>(picker.FindName("DeleteSessionButton"));
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            };

            Assert.True(picker.ShowDialog() == true);
            Assert.Equal(session.Id, picker.DeleteRequestedSessionId);
            Assert.Same(session, picker.SelectedSession);
        });
    }

    private Task RunWithViewModelAsync(
        Func<MainViewModel, NativeStore, Task> test,
        int storeDelayMilliseconds = 0) => RunOnUiThreadAsync(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "HAMCheckin.Native.UiTests", $"session-delete-{Guid.NewGuid():N}");
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        RuntimeOptions.Configure(
            fixedNow: new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.FromHours(8)),
            disableNetwork: true,
            storeDelayMilliseconds: 0);
        NativeStore? store = null;
        MainViewModel? viewModel = null;
        try
        {
            store = new NativeStore(Path.Combine(root, "data", "test.db"), storeDelayMilliseconds);
            viewModel = new MainViewModel(
                new CatalogService(),
                store,
                catalogDataRoot: Path.Combine(root, "data"),
                importLegacyDatabase: false);
            await viewModel.InitializeAsync();
            await test(viewModel, store);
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

            RuntimeOptions.Configure(fixedNow: null, storeDelayMilliseconds: 0, disableNetwork: previousNetworkMode);
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    });

    private Task RunOnUiThreadAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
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

    private static LanPendingQueue QueueOf(LanPanelViewModel panel) =>
        (LanPendingQueue)typeof(LanPanelViewModel)
            .GetField("_queue", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(panel)!;

    private static void SetLanBusy(LanPanelViewModel panel, bool busy) =>
        typeof(LanPanelViewModel)
            .GetProperty(nameof(LanPanelViewModel.IsBusy))!
            .SetValue(panel, busy);
    private static void AddPending(
        LanPanelViewModel panel,
        LanPendingQueue queue,
        InputParser parser,
        string submissionId)
    {
        var result = queue.Enqueue(submissionId, parser.Parse("BA4AAA NJXW PD780 5W"));
        Assert.Equal(LanEnqueueStatus.Created, result.Status);
        typeof(LanPanelViewModel)
            .GetMethod("RefreshPendingRows", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(panel, null);
    }
}