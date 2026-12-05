using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Tests;

/// <summary>
/// NAT-T020 Core 切片：总数、keyset 分页、最早定位与导出全量读取。
/// 每个用例使用独立的 Temp SQLite，不访问生产库或 Excel。
/// </summary>
public sealed class NativeStorePagingTests
{
    private static readonly InputParser Parser = new(CatalogLoader.CreateBuiltIn());
    private static readonly int[] FiveRowNewestFirst = [5, 4, 3, 1];
    private static readonly int[] FiveRowOldestFirst = [1, 3, 4, 5];

    [Theory]
    [InlineData(301)]
    [InlineData(5001)]
    public async Task CountAndKeysetPagesCoverEveryRowExactlyOnce(int total)
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var session = await fixture.Store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
        await SeedAsync(fixture.Store, session, total);

        Assert.Equal(total, await fixture.Store.CountCheckinsAsync(session.Id));

        var seen = new List<CheckinEntry>();
        long? before = null;
        while (true)
        {
            var page = await fixture.Store.LoadCheckinsPageAsync(session.Id, before, 200);
            if (page.Count == 0)
            {
                break;
            }

            Assert.Equal(Math.Min(200, total - seen.Count), page.Count);
            for (var index = 1; index < page.Count; index++)
            {
                Assert.True(page[index - 1].SequenceNo > page[index].SequenceNo);
            }

            seen.AddRange(page);
            before = page[^1].SequenceNo;
        }

        Assert.Equal(total, seen.Count);
        Assert.Equal(Enumerable.Range(1, total).Reverse(), seen.Select(static row => row.SequenceNo));
        Assert.Equal(seen.Count, seen.Select(static row => row.Id).Distinct().Count());

        var oldest = await fixture.Store.LoadOldestCheckinsAsync(session.Id, 200);
        Assert.Equal(Math.Min(200, total), oldest.Count);
        Assert.Equal(1, oldest[0].SequenceNo);
        Assert.Equal(Enumerable.Range(1, oldest.Count), oldest.Select(static row => row.SequenceNo));

        // 最后一页边界：before=2 只剩 seq1，before=1 为空。
        var lastPage = await fixture.Store.LoadCheckinsPageAsync(session.Id, 2, 200);
        Assert.Single(lastPage);
        Assert.Equal(1, lastPage[0].SequenceNo);
        Assert.Empty(await fixture.Store.LoadCheckinsPageAsync(session.Id, 1, 200));
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(5001)]
    [InlineData(10000)]
    [InlineData(10001)]
    public async Task ExportLoadReturnsEveryRowWithoutFiveThousandClamp(int total)
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var session = await fixture.Store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
        await SeedAsync(fixture.Store, session, total);

        Assert.Equal(total, await fixture.Store.CountCheckinsAsync(session.Id));
        var rows = await fixture.Store.LoadAllForExportAsync(session.Id);
        Assert.Equal(total, rows.Count);
        Assert.Equal(total, rows[0].SequenceNo);
        Assert.Equal(1, rows[^1].SequenceNo);
        Assert.Equal(Enumerable.Range(1, total).Reverse(), rows.Select(static row => row.SequenceNo));
        Assert.Equal(rows.Count, rows.Select(static row => row.Id).Distinct().Count());
    }

    [Fact]
    public async Task SoftDeletedRowsAreExcludedFromCountPagesOldestAndExport()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var session = await fixture.Store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 4));
        await SeedAsync(fixture.Store, session, 5);

        await using (var connection = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "UPDATE checkins SET is_deleted = 1 WHERE session_id = $session AND sequence_no = 2";
            command.Parameters.AddWithValue("$session", session.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        Assert.Equal(4, await fixture.Store.CountCheckinsAsync(session.Id));
        Assert.Equal(
            FiveRowNewestFirst,
            (await fixture.Store.LoadCheckinsPageAsync(session.Id, null, 200))
                .Select(static row => row.SequenceNo));
        Assert.Equal(
            FiveRowOldestFirst,
            (await fixture.Store.LoadOldestCheckinsAsync(session.Id, 200))
                .Select(static row => row.SequenceNo));
        var export = await fixture.Store.LoadAllForExportAsync(session.Id);
        Assert.Equal(4, export.Count);
        Assert.Equal(FiveRowNewestFirst, export.Select(static row => row.SequenceNo));
    }

    private static async Task SeedAsync(NativeStore store, SessionInfo session, int total)
    {
        var result = Parser.Parse("BA4AAA NJXW PD780 5W");
        Assert.True(result.CanSubmit);
        for (var index = 0; index < total; index++)
        {
            await store.AddCheckinAsync(session, result, $"paging-seed-{index:D5}");
        }
    }

    private sealed class StoreFixture : IAsyncDisposable
    {
        private StoreFixture(string root, string databasePath, NativeStore store)
        {
            Root = root;
            DatabasePath = databasePath;
            Store = store;
        }

        public string Root { get; }

        public string DatabasePath { get; }

        public NativeStore Store { get; }

        public static async Task<StoreFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), $"ham-native-paging-{Guid.NewGuid():N}");
            var databasePath = Path.Combine(root, "data", "test.db");
            var store = new NativeStore(databasePath);
            await store.InitializeAsync();
            return new StoreFixture(root, databasePath, store);
        }

        public async ValueTask DisposeAsync()
        {
            await Store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
