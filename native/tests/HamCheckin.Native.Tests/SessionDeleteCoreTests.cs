using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Export;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.Tests;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "xUnit invokes IAsyncLifetime.DisposeAsync after every test instance.")]
public sealed class SessionDeleteCoreTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ham-session-delete-{Guid.NewGuid():N}");
    private NativeStore _store = null!;
    private readonly InputParser _parser = new(CatalogLoader.CreateBuiltIn());

    public async Task InitializeAsync()
    {
        _store = new NativeStore(Path.Combine(_root, "data", "test.db"));
        await _store.InitializeAsync();
    }

    [Fact]
    public async Task DeleteSessionRemovesAllCheckinsAndAuditDescendantsButPreservesUnrelatedData()
    {
        var target = await _store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 11, 27));
        var unrelated = await _store.CreateSessionAsync("保留场次", "2026-11-27");
        var targetAudited = await AddAuditedCheckinAsync(target, "BA4AAA NJXW PD780 5W");
        var targetSoftDeleted = await _store.AddCheckinAsync(
            target, _parser.Parse("BA4AAB NJXW PD780 5W"));
        var unrelatedAudited = await AddAuditedCheckinAsync(unrelated, "BA4AAC NJXW PD780 5W");

        await using (var connection = await OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE checkins SET is_deleted = 1 WHERE id = $id";
            command.Parameters.AddWithValue("$id", targetSoftDeleted.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var externalDirectory = Path.Combine(_root, "external");
        Directory.CreateDirectory(externalDirectory);
        const string workbookFileName = "session-delete-sentinel.xlsx";
        var workbookPath = Path.Combine(externalDirectory, workbookFileName);
        await new ExcelExportService().ExportAsync(
            target,
            new[] { targetAudited },
            new ExcelExportTarget(externalDirectory, workbookFileName, false));
        var workbookHash = Convert.ToHexString(
            SHA256.HashData(await File.ReadAllBytesAsync(workbookPath)));

        Assert.Equal(2, await _store.DeleteSessionAsync(target.Id));

        Assert.Equal(
            workbookHash,
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(workbookPath))));
        Assert.Null(await _store.GetSessionAsync(target.Id));
        Assert.Empty(await _store.LoadAllForExportAsync(target.Id));
        Assert.NotNull(await _store.GetSessionAsync(unrelated.Id));
        Assert.Contains(await _store.LoadAllForExportAsync(unrelated.Id),
            row => row.Id == unrelatedAudited.Id);
        Assert.Equal(1, await CountAsync(
            "SELECT COUNT(*) FROM field_edit_audit WHERE checkin_id = $id", unrelatedAudited.Id));
        Assert.Equal(0, await CountAsync(
            "SELECT COUNT(*) FROM field_edit_audit WHERE checkin_id = $id", targetAudited.Id));
        Assert.Equal("ok", await _store.QuickCheckAsync());
        await AssertForeignKeysValidAsync();
    }

    [Fact]
    public async Task DeleteSessionRollsBackCheckinsAndAuditWhenSessionDeleteFails()
    {
        var session = await _store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 11, 27));
        var row = await AddAuditedCheckinAsync(session, "BA4AAA NJXW PD780 5W");
        await using (var connection = await OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER fail_session_delete
                BEFORE DELETE ON sessions
                BEGIN
                    SELECT RAISE(ABORT, 'injected session deletion failure');
                END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => _store.DeleteSessionAsync(session.Id));

        Assert.NotNull(await _store.GetSessionAsync(session.Id));
        Assert.Contains(await _store.LoadAllForExportAsync(session.Id), item => item.Id == row.Id);
        Assert.Equal(1, await CountAsync(
            "SELECT COUNT(*) FROM field_edit_audit WHERE checkin_id = $id", row.Id));
        Assert.Equal("ok", await _store.QuickCheckAsync());
        await AssertForeignKeysValidAsync();
    }

    [Fact]
    public async Task DeleteSessionThrowsWhenSessionDoesNotExist()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _store.DeleteSessionAsync(long.MaxValue));
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<CheckinEntry> AddAuditedCheckinAsync(SessionInfo session, string rawInput)
    {
        var row = await _store.AddCheckinAsync(session, _parser.Parse(rawInput));
        var request = await _store.CreateFieldEditRequestAsync(row.Id, FieldKind.Qth);
        Assert.NotNull(request);
        await _store.ApplyFieldEditAsync(new FieldEditCommit(
            row.Id,
            FieldKind.Qth,
            request!.CurrentValue,
            "江苏省南京市鼓楼区",
            "南京市鼓楼区",
            Array.Empty<string>(),
            false,
            request.ExpectedUpdatedAt,
            "场次删除测试"));
        return row;
    }

    private async Task<SqliteConnection> OpenConnectionAsync()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _store.DatabasePath
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }

    private async Task<int> CountAsync(string sql, long checkinId)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", checkinId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task AssertForeignKeysValidAsync()
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_check";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.False(await reader.ReadAsync());
    }
}