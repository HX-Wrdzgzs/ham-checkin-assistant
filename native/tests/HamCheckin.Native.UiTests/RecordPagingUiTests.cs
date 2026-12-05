using System.IO;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Export;
using HamCheckin.Native.Core.Lan;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// NAT-T020 VM 切片：总数、keyset 加载更多、最早定位、切场丢弃旧结果与编辑/导出。
/// 只使用独立 Temp SQLite；不启动真实 WPF 窗口，不访问生产库/Excel/网络。
/// 本类含有 5001 条播种与 Excel 生成，独占运行以免拖慢其他对时序敏感的 UI 测试。
/// </summary>
[CollectionDefinition("NAT-T020 record paging", DisableParallelization = true)]
public sealed class RecordPagingTestGroup
{
}

[Collection("NAT-T020 record paging")]
public sealed class RecordPagingUiTests
{
    private static readonly InputParser Parser = new(CatalogLoader.CreateBuiltIn());
    private static readonly int[] TwoNewestFirst = [2, 1];
    private static readonly int[] ThreeNewestFirst = [3, 2, 1];

    [Theory]
    [InlineData(301)]
    [InlineData(5001)]
    public async Task FirstPageLoadMoreAndSubmitKeepTotalsConsistent(int total)
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, total);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);

            Assert.Equal(total, viewModel.RecordTotal);
            Assert.Equal($"共 {total} 条", viewModel.RecordCountText);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            Assert.Equal(total, viewModel.RecordEntries[0].SequenceNo);
            Assert.Equal(total - 199, viewModel.RecordEntries[^1].SequenceNo);
            Assert.Equal(300, viewModel.Checkins.Count);
            Assert.Equal(total, viewModel.Checkins[0].SequenceNo);
            Assert.True(viewModel.CanLoadMoreRecords);

            var guard = 0;
            while (viewModel.CanLoadMoreRecords && guard++ < 100)
            {
                await viewModel.LoadMoreRecordsAsync();
            }

            Assert.Equal(total, viewModel.RecordEntries.Count);
            Assert.Equal(
                Enumerable.Range(1, total).Reverse(),
                viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.Equal(
                total,
                viewModel.RecordEntries.Select(static row => row.Id).Distinct().Count());
            Assert.False(viewModel.CanLoadMoreRecords);
            Assert.False(viewModel.LoadMoreRecordsCommand.CanExecute(null));

            viewModel.SetInputText("BA4ZZZ NJXW R6 5W");
            await viewModel.SubmitForTestingAsync();
            Assert.Equal(300, viewModel.Checkins.Count);
            Assert.Equal(total + 1, viewModel.RecordTotal);
            Assert.Equal(total + 1, viewModel.RecordEntries[0].SequenceNo);
        }
        finally
        {
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Theory]
    [InlineData(301)]
    [InlineData(5001)]
    public async Task LocateOldestLoadsSeqOneAfterRestart(int total)
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var databasePath = Path.Combine(root, "data", "ham_checkin_native.db");
            var seedStore = await CreateStoreAsync(databasePath);
            var session = await seedStore.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(seedStore, session, total);
            await seedStore.DisposeAsync();

            viewModel = CreateViewModel(root, new NativeStore(databasePath));
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.DoesNotContain(viewModel.RecordEntries, static row => row.SequenceNo == 1);

            CheckinEntry? located = null;
            viewModel.RecordLocateRequested += row => located = row;
            await viewModel.LocateOldestRecordAsync();

            Assert.NotNull(located);
            Assert.Equal(1, located!.SequenceNo);
            Assert.Equal(1, viewModel.RecordEntries[^1].SequenceNo);
            Assert.Equal(total, viewModel.RecordEntries[0].SequenceNo);
            // 定位保留当前最新页，再补最早一页；301 条可补齐，5001 条为 200+200。
            Assert.Equal(total <= 400 ? total : 400, viewModel.RecordEntries.Count);
            Assert.Equal(
                viewModel.RecordEntries.Count,
                viewModel.RecordEntries.Select(static row => row.Id).Distinct().Count());
            Assert.Equal($"共 {total} 条", viewModel.RecordCountText);
            Assert.False(viewModel.CanLoadMoreRecords);

            located = null;
            await viewModel.LocateOldestRecordAsync();
            Assert.Equal(1, located?.SequenceNo);

            await DisposeAsync(viewModel);
            viewModel = null;

            viewModel = CreateViewModel(root, new NativeStore(databasePath));
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);

            // 重启后切回同一场次，分页仍然可用且不重复。
            await viewModel.SelectSessionAsync(session.Id);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            await viewModel.LoadMoreRecordsAsync();
            Assert.Equal(Math.Min(total, 400), viewModel.RecordEntries.Count);
            Assert.Equal(
                viewModel.RecordEntries.Count,
                viewModel.RecordEntries.Select(static row => row.Id).Distinct().Count());
            Assert.Equal(
                Math.Min(total, 400),
                viewModel.RecordEntries[0].SequenceNo - viewModel.RecordEntries[^1].SequenceNo + 1);

            CheckinEntry? restarted = null;
            viewModel.RecordLocateRequested += row => restarted = row;
            await viewModel.LocateOldestRecordAsync();

            Assert.Equal(1, restarted?.SequenceNo);
            Assert.Equal(1, viewModel.RecordEntries[^1].SequenceNo);
            Assert.Equal(total, viewModel.RecordEntries[0].SequenceNo);
            // 301 条已全部载入时定位只选中既有 seq1；5001 条则在已载 400 行上补最早 200 行。
            Assert.Equal(Math.Min(total, 600), viewModel.RecordEntries.Count);
            Assert.Equal(
                viewModel.RecordEntries.Count,
                viewModel.RecordEntries.Select(static row => row.Id).Distinct().Count());
            Assert.False(viewModel.CanLoadMoreRecords);
        }
        finally
        {
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SwitchingSessionResetsRecordsAndDiscardsStaleLoad()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var first = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, first, 301);
            var second = await store.CreateSessionAsync("切换目标", "2026-12-05");
            await SeedAsync(store, second, 3);

            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.Equal(first.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal(301, viewModel.RecordTotal);

            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.RecordsLoadGateForTesting = async (sessionId, cancellationToken) =>
            {
                if (sessionId != first.Id)
                {
                    return;
                }
                gateEntered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            };

            var stale = viewModel.SelectSessionAsync(first.Id);
            await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.SelectSessionAsync(second.Id);

            Assert.Equal(second.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal("切换目标", viewModel.SessionTitle);
            Assert.Equal(3, viewModel.RecordTotal);
            Assert.Equal(3, viewModel.RecordEntries.Count);
            Assert.All(viewModel.RecordEntries, row => Assert.Equal(second.Id, row.SessionId));

            viewModel.RecordsLoadGateForTesting = null;
            gate.SetResult();
            await stale.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(second.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal("切换目标", viewModel.SessionTitle);
            Assert.Equal(3, viewModel.RecordTotal);
            Assert.Equal(3, viewModel.RecordEntries.Count);
            Assert.All(viewModel.RecordEntries, row => Assert.Equal(second.Id, row.SessionId));

            await viewModel.SelectSessionAsync(first.Id);
            Assert.Equal(301, viewModel.RecordTotal);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            Assert.Equal(301, viewModel.RecordEntries[0].SequenceNo);
        }
        finally
        {
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Theory]
    [InlineData(301)]
    [InlineData(5001)]
    public async Task FieldEditUpdatesBothCollectionsAndExportUsesEveryRow(int total)
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, total);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);

            var row = viewModel.RecordEntries[0];
            Assert.Equal(total, row.SequenceNo);
            var request = await viewModel.CreateFieldEditRequestAsync(row, FieldKind.Device);
            Assert.NotNull(request);
            await viewModel.ApplyFieldEditAsync(new FieldEditCommit(
                row.Id,
                FieldKind.Device,
                request!.CurrentValue,
                "摩托罗拉 R6",
                "r6",
                Array.Empty<string>(),
                RemoveConsumedTokens: false,
                request.ExpectedUpdatedAt,
                "测试编辑"));

            Assert.Equal("摩托罗拉 R6", viewModel.RecordEntries[0].Device);
            var recent = viewModel.Checkins.First(item => item.Id == row.Id);
            Assert.Equal("摩托罗拉 R6", recent.Device);
            Assert.Equal(viewModel.RecordEntries[0], recent);

            var currentSession = await viewModel.GetSessionAsync()
                ?? throw new InvalidOperationException("场次未加载。");
            var exportDirectory = Path.Combine(root, "exports");
            Directory.CreateDirectory(exportDirectory);
            var fileName = $"records-{total}.xlsx";
            await viewModel.ExportSnapshotAsync(
                currentSession,
                new ExcelExportTarget(exportDirectory, fileName, false));

            Assert.Contains($"已导出 {total} 条", viewModel.StatusMessage, StringComparison.Ordinal);
            Assert.True(
                File.Exists(Path.Combine(exportDirectory, fileName)),
                viewModel.StatusMessage);
            var exported = await store.LoadAllForExportAsync(session.Id);
            Assert.Equal(total, exported.Count);
            Assert.Contains(exported, item => item.SequenceNo == 1);
            Assert.Contains(exported, item => item.SequenceNo == total);
            Assert.Contains(exported, item => item.Id == row.Id && item.Device == "摩托罗拉 R6");
        }
        finally
        {
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RefreshAfterLanApprovalDiscardsStaleLoadMore()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, 301);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            Assert.Equal(102, viewModel.RecordEntries[^1].SequenceNo);

            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.RecordsLoadGateForTesting = async (sessionId, cancellationToken) =>
            {
                if (sessionId != session.Id)
                {
                    return;
                }
                gateEntered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            };

            // LoadMore 已捕获旧尾游标(102)但尚未读回；此时刷新把首页重置为新数据。
            var staleLoad = viewModel.LoadMoreRecordsAsync();
            await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var parsed = Parser.Parse("BA4ZZZ NJXW R6 5W");
            var added = await store.AddCheckinAsync(session, parsed, "lan-refresh-stale-page");
            await viewModel.RefreshAfterLanApprovalAsync(
                new LanApprovalResult(LanApprovalStatus.Approved, null, added));
            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            Assert.Equal(302, viewModel.RecordEntries[0].SequenceNo);
            Assert.Equal(103, viewModel.RecordEntries[^1].SequenceNo);

            viewModel.RecordsLoadGateForTesting = null;
            gate.SetResult();
            await staleLoad.WaitAsync(TimeSpan.FromSeconds(30));

            // 旧游标页(101..1)不得追加到刷新后的首页后面。
            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            Assert.Equal(103, viewModel.RecordEntries[^1].SequenceNo);

            await viewModel.LoadMoreRecordsAsync();
            Assert.Equal(302, viewModel.RecordEntries.Count);
            Assert.Equal(
                Enumerable.Range(1, 302).Reverse(),
                viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.False(viewModel.CanLoadMoreRecords);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsLoadGateForTesting = null;
            }
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SelectInFlightSurvivesLanApprovalRefreshAndKeepsNewSession()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var first = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, first, 301);
            var second = await store.CreateSessionAsync("切换目标", "2026-12-05");
            await SeedAsync(store, second, 3);

            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.Equal(first.Id, (await viewModel.GetSessionAsync())!.Id);

            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.RecordsLoadGateForTesting = async (sessionId, cancellationToken) =>
            {
                if (sessionId != second.Id)
                {
                    return;
                }
                gateEntered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            };

            // 切场先启动并在读取第二场前挂起；手机审批刷新随后启动并完成。
            var selection = viewModel.SelectSessionAsync(second.Id);
            await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var parsed = Parser.Parse("BA4ZZZ NJXW R6 5W");
            var added = await store.AddCheckinAsync(first, parsed, "lan-refresh-before-select");
            await viewModel.RefreshAfterLanApprovalAsync(
                new LanApprovalResult(LanApprovalStatus.Approved, null, added));
            Assert.Equal(first.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal(302, viewModel.RecordTotal);

            viewModel.RecordsLoadGateForTesting = null;
            gate.SetResult();
            await selection.WaitAsync(TimeSpan.FromSeconds(30));

            // 后完成的刷新不得作废旧场次切场：最终状态必须是新场次且无旧场次记录。
            Assert.Equal(second.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal("切换目标", viewModel.SessionTitle);
            Assert.Equal(3, viewModel.RecordTotal);
            Assert.Equal(3, viewModel.RecordEntries.Count);
            Assert.Equal(3, viewModel.RecordEntries[0].SequenceNo);
            Assert.Equal(1, viewModel.RecordEntries[^1].SequenceNo);
            Assert.All(viewModel.RecordEntries, row => Assert.Equal(second.Id, row.SessionId));
            Assert.All(viewModel.Checkins, row => Assert.Equal(second.Id, row.SessionId));
            Assert.False(viewModel.IsRecordsLoading);
            Assert.Equal(302, await store.CountCheckinsAsync(first.Id));
            Assert.Equal(3, await store.CountCheckinsAsync(second.Id));
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsLoadGateForTesting = null;
            }
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task PageAndTotalShareSnapshotWhenCommitLandsBeforeLoad()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, 1);

            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.Equal(1, viewModel.RecordTotal);
            Assert.Single(viewModel.RecordEntries);

            // 切场调用 Store 前提交第 2 条：页与总数必须来自同一快照（都含新行）。
            // 旧实现“先页后 COUNT”会让 Total=2、首页仍只有 seq1，而 LoadMore 的
            // keyset 只能向下取序号，永远补不回更新行。
            CheckinEntry? committed = null;
            viewModel.RecordsLoadGateForTesting = async (sessionId, cancellationToken) =>
            {
                if (sessionId != session.Id)
                {
                    return;
                }
                committed = await store.AddCheckinAsync(
                    session, Parser.Parse("BA4ZZZ NJXW R6 5W"), "commit-before-load",
                    cancellationToken: cancellationToken);
            };

            await viewModel.SelectSessionAsync(session.Id);
            viewModel.RecordsLoadGateForTesting = null;

            Assert.NotNull(committed);
            Assert.Equal(2, viewModel.RecordTotal);
            Assert.Equal(2, viewModel.RecordEntries.Count);
            Assert.Equal(TwoNewestFirst, viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.False(viewModel.CanLoadMoreRecords);
            Assert.False(viewModel.LoadMoreRecordsCommand.CanExecute(null));

            // 首页已含全部记录：LoadMore 不追加、不空转。
            await viewModel.LoadMoreRecordsAsync();
            Assert.Equal(TwoNewestFirst, viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.False(viewModel.IsRecordsLoading);

            var snapshot = await store.LoadCheckinsPageWithCountAsync(session.Id, null, 200);
            Assert.Equal(2, snapshot.Total);
            Assert.Equal(snapshot.Total, snapshot.Items.Count);

            // 第二个连接持有未提交的新行跨过 Store 调用：读事务看到一致旧快照；
            // 提交后下一次调用同时看到 3 条。
            await using (var writer = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await writer.OpenAsync();
                await using var transaction = writer.BeginTransaction();
                await InsertRawCheckinAsync(writer, transaction, session.Id, 3);
                var duringWriter = await store.LoadCheckinsPageWithCountAsync(session.Id, null, 200);
                Assert.Equal(2, duringWriter.Total);
                Assert.Equal(duringWriter.Total, duringWriter.Items.Count);
                await transaction.CommitAsync();
            }

            var afterCommit = await store.LoadCheckinsPageWithCountAsync(session.Id, null, 200);
            Assert.Equal(3, afterCommit.Total);
            Assert.Equal(3, afterCommit.Items.Count);
            Assert.Equal(3, afterCommit.Items[0].SequenceNo);

            // 空页也必须带回同一快照的总数。
            var emptyPage = await store.LoadCheckinsPageWithCountAsync(session.Id, 1, 200);
            Assert.Equal(3, emptyPage.Total);
            Assert.Empty(emptyPage.Items);

            // 刷新（重新切场）后新行可达，总数与首页仍一致。
            await viewModel.SelectSessionAsync(session.Id);
            Assert.Equal(3, viewModel.RecordTotal);
            Assert.Equal(
                ThreeNewestFirst,
                viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.False(viewModel.CanLoadMoreRecords);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsLoadGateForTesting = null;
            }
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SubmitAfterRefreshDoesNotDoubleCountTotal()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, 301);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);

            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.SubmitAfterSaveGateForTesting = async () =>
            {
                gateEntered.TrySetResult();
                await gate.Task;
            };
            viewModel.SetInputText("BA4ZZZ NJXW R6 5W");
            var submit = viewModel.SubmitForTestingAsync();
            await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // SQLite 已提交第 302 条；刷新在 Submit 更新列表前把它读回首页。
            var saved = Assert.Single(await store.LoadRecentAsync(session.Id, 1));
            Assert.Equal(302, saved.SequenceNo);
            await viewModel.RefreshAfterLanApprovalAsync(
                new LanApprovalResult(LanApprovalStatus.Approved, null, saved));
            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            Assert.Equal(saved.Id, viewModel.RecordEntries[0].Id);

            viewModel.SubmitAfterSaveGateForTesting = null;
            gate.SetResult();
            await submit.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Single(viewModel.RecordEntries, row => row.Id == saved.Id);
            Assert.Equal(saved.Id, viewModel.RecordEntries[0].Id);
            Assert.Equal(saved.Id, viewModel.Checkins[0].Id);

            var guard = 0;
            while (viewModel.CanLoadMoreRecords && guard++ < 10)
            {
                await viewModel.LoadMoreRecordsAsync();
            }
            Assert.Equal(302, viewModel.RecordEntries.Count);
            Assert.Equal(302, viewModel.RecordTotal);
            Assert.False(viewModel.CanLoadMoreRecords);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.SubmitAfterSaveGateForTesting = null;
            }
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SubmitDuringStalePageApplyKeepsRowAndTotal()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, 301);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.Equal(301, viewModel.RecordTotal);

            // 页快照已读回(301..102)但应用挂起；此时本地提交第 302 条，再放行旧页。
            viewModel.RecordsApplyGateForTesting = async sessionId =>
            {
                if (sessionId != session.Id)
                {
                    return;
                }
                applyEntered.TrySetResult();
                await applyGate.Task;
            };
            var staleApply = viewModel.SelectSessionAsync(session.Id);
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            viewModel.SetInputText("BA4ZZZ NJXW R6 5W");
            await viewModel.SubmitForTestingAsync();
            var submitted = viewModel.RecordEntries[0];
            Assert.Equal(302, submitted.SequenceNo);
            Assert.Equal(302, viewModel.RecordTotal);

            viewModel.RecordsApplyGateForTesting = null;
            applyGate.SetResult();
            await staleApply.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Equal(submitted.Id, viewModel.RecordEntries[0].Id);
            Assert.Single(viewModel.RecordEntries, row => row.Id == submitted.Id);
            Assert.Equal(302, await store.CountCheckinsAsync(session.Id));

            var guard = 0;
            while (viewModel.CanLoadMoreRecords && guard++ < 10)
            {
                await viewModel.LoadMoreRecordsAsync();
            }
            Assert.Equal(302, viewModel.RecordEntries.Count);
            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Equal(
                Enumerable.Range(1, 302).Reverse(),
                viewModel.RecordEntries.Select(static row => row.SequenceNo));
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsApplyGateForTesting = null;
            }
            applyGate.TrySetResult();
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task PageReadAfterSubmitKeepsSingleRowAndTotal()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, 301);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);

            // 反向顺序：先提交第 302 条，页读取在其后开始（页已含它），应用再挂起。
            viewModel.SetInputText("BA4ZZZ NJXW R6 5W");
            await viewModel.SubmitForTestingAsync();
            var submitted = viewModel.RecordEntries[0];
            Assert.Equal(302, submitted.SequenceNo);
            Assert.Equal(302, viewModel.RecordTotal);

            viewModel.RecordsApplyGateForTesting = async sessionId =>
            {
                if (sessionId != session.Id)
                {
                    return;
                }
                applyEntered.TrySetResult();
                await applyGate.Task;
            };
            var apply = viewModel.SelectSessionAsync(session.Id);
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            viewModel.RecordsApplyGateForTesting = null;
            applyGate.SetResult();
            await apply.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Equal(submitted.Id, viewModel.RecordEntries[0].Id);
            Assert.Single(viewModel.RecordEntries, row => row.Id == submitted.Id);
            Assert.Equal(200, viewModel.RecordEntries.Count);
            Assert.Equal(302, await store.CountCheckinsAsync(session.Id));

            var guard = 0;
            while (viewModel.CanLoadMoreRecords && guard++ < 10)
            {
                await viewModel.LoadMoreRecordsAsync();
            }
            Assert.Equal(302, viewModel.RecordEntries.Count);
            Assert.Equal(302, viewModel.RecordTotal);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsApplyGateForTesting = null;
            }
            applyGate.TrySetResult();
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task RefreshDuringStalePageApplyKeepsSubmittedRow()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, session, 301);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            var approvalAnchor = viewModel.RecordEntries[0];

            // 刷新页快照(301..102)已读回但应用挂起；本地提交第 302 条后再放行。
            viewModel.RecordsApplyGateForTesting = async sessionId =>
            {
                if (sessionId != session.Id)
                {
                    return;
                }
                applyEntered.TrySetResult();
                await applyGate.Task;
            };
            var refresh = viewModel.RefreshAfterLanApprovalAsync(
                new LanApprovalResult(LanApprovalStatus.Approved, null, approvalAnchor));
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            viewModel.SetInputText("BA4ZZZ NJXW R6 5W");
            await viewModel.SubmitForTestingAsync();
            var submitted = viewModel.RecordEntries[0];
            Assert.Equal(302, submitted.SequenceNo);

            viewModel.RecordsApplyGateForTesting = null;
            applyGate.SetResult();
            await refresh.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Equal(submitted.Id, viewModel.RecordEntries[0].Id);
            Assert.Single(viewModel.RecordEntries, row => row.Id == submitted.Id);
            Assert.Equal(302, await store.CountCheckinsAsync(session.Id));

            var guard = 0;
            while (viewModel.CanLoadMoreRecords && guard++ < 10)
            {
                await viewModel.LoadMoreRecordsAsync();
            }
            Assert.Equal(302, viewModel.RecordEntries.Count);
            Assert.Equal(302, viewModel.RecordTotal);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsApplyGateForTesting = null;
            }
            applyGate.TrySetResult();
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SwitchingSessionDropsPendingRowFromPreviousSession()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        var submitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var first = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, first, 301);
            var second = await store.CreateSessionAsync("切换目标", "2026-12-05");
            await SeedAsync(store, second, 3);
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);

            // 第一场提交已落库但列表更新挂起；随后切到第二场，旧 pending 不得污染。
            viewModel.SubmitAfterSaveGateForTesting = async () =>
            {
                submitEntered.TrySetResult();
                await submitGate.Task;
            };
            viewModel.SetInputText("BA4ZZZ NJXW R6 5W");
            var submit = viewModel.SubmitForTestingAsync();
            await submitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await viewModel.SelectSessionAsync(second.Id);
            Assert.Equal(second.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal(3, viewModel.RecordTotal);
            Assert.All(viewModel.RecordEntries, row => Assert.Equal(second.Id, row.SessionId));

            viewModel.SubmitAfterSaveGateForTesting = null;
            submitGate.SetResult();
            await submit.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(3, viewModel.RecordTotal);
            Assert.Equal(ThreeNewestFirst, viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.All(viewModel.RecordEntries, row => Assert.Equal(second.Id, row.SessionId));
            Assert.Equal(302, await store.CountCheckinsAsync(first.Id));

            // 回到第一场：页读取在提交之后，行自然在且不重复。
            await viewModel.SelectSessionAsync(first.Id);
            Assert.Equal(302, viewModel.RecordTotal);
            Assert.Single(viewModel.RecordEntries, row => row.SequenceNo == 302);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.SubmitAfterSaveGateForTesting = null;
            }
            submitGate.TrySetResult();
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SwitchingSessionDiscardsStaleLoadMore()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var first = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, first, 301);
            var second = await store.CreateSessionAsync("切换目标", "2026-12-05");
            await SeedAsync(store, second, 3);

            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.Equal(first.Id, (await viewModel.GetSessionAsync())!.Id);

            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.RecordsLoadGateForTesting = async (sessionId, cancellationToken) =>
            {
                if (sessionId != first.Id)
                {
                    return;
                }
                gateEntered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            };

            var staleLoad = viewModel.LoadMoreRecordsAsync();
            await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.SelectSessionAsync(second.Id);

            viewModel.RecordsLoadGateForTesting = null;
            gate.SetResult();
            await staleLoad.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(second.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal(3, viewModel.RecordTotal);
            Assert.Equal(new[] { 3, 2, 1 }, viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.All(viewModel.RecordEntries, row => Assert.Equal(second.Id, row.SessionId));
            Assert.False(viewModel.IsRecordsLoading);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsLoadGateForTesting = null;
            }
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task SwitchingSessionDiscardsStaleLocate()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var first = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            await SeedAsync(store, first, 301);
            var second = await store.CreateSessionAsync("切换目标", "2026-12-05");
            await SeedAsync(store, second, 3);

            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);
            Assert.Equal(first.Id, (await viewModel.GetSessionAsync())!.Id);

            CheckinEntry? located = null;
            viewModel.RecordLocateRequested += row => located = row;
            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.RecordsLoadGateForTesting = async (sessionId, cancellationToken) =>
            {
                if (sessionId != first.Id)
                {
                    return;
                }
                gateEntered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken);
            };

            var staleLocate = viewModel.LocateOldestRecordAsync();
            await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.SelectSessionAsync(second.Id);

            viewModel.RecordsLoadGateForTesting = null;
            gate.SetResult();
            await staleLocate.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Null(located);
            Assert.Equal(second.Id, (await viewModel.GetSessionAsync())!.Id);
            Assert.Equal(3, viewModel.RecordTotal);
            Assert.Equal(new[] { 3, 2, 1 }, viewModel.RecordEntries.Select(static row => row.SequenceNo));
            Assert.False(viewModel.IsRecordsLoading);
        }
        finally
        {
            if (viewModel is not null)
            {
                viewModel.RecordsLoadGateForTesting = null;
            }
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    [Fact]
    public async Task EmptyAndSingleRecordSessionsKeepCommandsConsistent()
    {
        var root = CreateRoot();
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        MainViewModel? viewModel = null;
        try
        {
            RuntimeOptions.Configure(disableNetwork: true);
            var store = await CreateStoreAsync(Path.Combine(root, "data", "ham_checkin_native.db"));
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
            viewModel = CreateViewModel(root, store);
            await viewModel.InitializeAsync();
            await AwaitStartupAsync(viewModel);

            Assert.Equal(0, viewModel.RecordTotal);
            Assert.Empty(viewModel.RecordEntries);
            Assert.False(viewModel.CanLoadMoreRecords);
            Assert.False(viewModel.LoadMoreRecordsCommand.CanExecute(null));
            Assert.False(viewModel.LocateOldestRecordCommand.CanExecute(null));

            CheckinEntry? located = null;
            viewModel.RecordLocateRequested += row => located = row;
            await viewModel.LocateOldestRecordAsync();
            Assert.Null(located);
            Assert.Empty(viewModel.RecordEntries);

            var parsed = Parser.Parse("BA4AAA NJXW PD780 5W");
            await store.AddCheckinAsync(session, parsed, "single-record");
            await viewModel.SelectSessionAsync(session.Id);

            Assert.Equal(1, viewModel.RecordTotal);
            Assert.Single(viewModel.RecordEntries);
            Assert.False(viewModel.CanLoadMoreRecords);
            Assert.True(viewModel.LocateOldestRecordCommand.CanExecute(null));

            await viewModel.LocateOldestRecordAsync();
            Assert.Equal(1, located?.SequenceNo);
            Assert.Single(viewModel.RecordEntries);
            Assert.Equal(1, viewModel.RecordEntries[0].SequenceNo);
        }
        finally
        {
            await DisposeAsync(viewModel);
            ResetRuntime(previousNetworkMode);
            Cleanup(root);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "HAMCheckin.Native.UiTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task<NativeStore> CreateStoreAsync(string databasePath)
    {
        var store = new NativeStore(databasePath);
        await store.InitializeAsync();
        return store;
    }

    private static MainViewModel CreateViewModel(string root, NativeStore store) =>
        new(new CatalogService(), store,
            catalogDataRoot: Path.Combine(root, "data"), importLegacyDatabase: false);

    private static async Task SeedAsync(NativeStore store, SessionInfo session, int total)
    {
        var result = Parser.Parse("BA4AAA NJXW PD780 5W");
        Assert.True(result.CanSubmit);
        for (var index = 0; index < total; index++)
        {
            await store.AddCheckinAsync(session, result, $"records-seed-{session.Id}-{index:D5}");
        }
    }

    private static async Task InsertRawCheckinAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sessionId,
        int sequenceNo)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO checkins(
                submission_id, session_id, sequence_no, checkin_time, callsign,
                raw_input, created_at, updated_at)
            VALUES($submission, $session, $sequence, $time, 'BA4RAW', $raw, $time, $time)
            """;
        var now = DateTime.UtcNow.ToString("O");
        command.Parameters.AddWithValue("$submission", $"raw-writer-{Guid.NewGuid():N}");
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$sequence", sequenceNo);
        command.Parameters.AddWithValue("$time", now);
        command.Parameters.AddWithValue("$raw", "BA4RAW NJXW R6 5W");
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AwaitStartupAsync(MainViewModel viewModel)
    {
        if (viewModel.StartupUpdateCheckTask is not null)
        {
            await viewModel.StartupUpdateCheckTask.WaitAsync(TimeSpan.FromSeconds(30));
        }
        if (viewModel.StartupCatalogLoadTask is not null)
        {
            await viewModel.StartupCatalogLoadTask.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static async Task DisposeAsync(MainViewModel? viewModel)
    {
        if (viewModel is not null)
        {
            await viewModel.DisposeAsync();
        }
    }

    private static void ResetRuntime(bool previousNetworkMode) =>
        RuntimeOptions.Configure(
            fixedNow: null,
            storeDelayMilliseconds: 0,
            disableNetwork: previousNetworkMode);

    private static void Cleanup(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
