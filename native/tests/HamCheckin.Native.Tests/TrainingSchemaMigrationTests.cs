using System.Globalization;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Training;
using Microsoft.Data.Sqlite;

namespace HamCheckin.Native.Tests;

/// <summary>
/// schema v3 → v4 迁移（契约 §1）：只增量建 4 张训练表与默认设置行，
/// 既有 checkins 的行数与内容必须逐字节不变。<c>NativeBackupTests</c> 已覆盖版本号推进，
/// 这里补「无训练表的旧库 + 业务数据不变」这一段。
/// </summary>
public sealed class TrainingSchemaMigrationTests
{
    private static readonly string[] TrainingTables =
    [
        "training_samples",
        "training_sample_edits",
        "training_upload_queue",
        "training_settings"
    ];

    [Fact]
    public async Task SchemaVersion3WithoutTrainingTablesUpgradesAndKeepsCheckins()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "ham-training-migration", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "ham_checkin_native.db");
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        try
        {
            long sessionId;
            var fingerprintBefore = string.Empty;
            var store = new NativeStore(databasePath);
            try
            {
                await store.InitializeAsync();
                var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 1));
                sessionId = session.Id;
                var parser = new InputParser(CatalogLoader.CreateBuiltIn());
                var parsed = parser.Parse("BA4AAA NJXW PD780 5W");
                for (var index = 0; index < 3; index++)
                {
                    await store.AddCheckinAsync(session, parsed, $"migration-seed-{index:D2}");
                }

                fingerprintBefore = await FingerprintAsync(databasePath);
            }
            finally
            {
                await store.DisposeAsync();
            }

            // 还原成「v3 且没有训练表」的旧库形态。
            await ExecuteAsync(
                databasePath,
                """
                DROP TABLE training_sample_edits;
                DROP TABLE training_upload_queue;
                DROP TABLE training_samples;
                DROP TABLE training_settings;
                UPDATE native_meta SET value = '3' WHERE key = 'schema_version';
                """);
            Assert.Equal("3", await ScalarAsync(
                databasePath, "SELECT value FROM native_meta WHERE key = 'schema_version'"));
            Assert.Equal("0", await ScalarAsync(
                databasePath,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE 'training%'"));

            var upgraded = new NativeStore(databasePath);
            try
            {
                await upgraded.InitializeAsync();

                Assert.Equal("4", await ScalarAsync(
                    databasePath, "SELECT value FROM native_meta WHERE key = 'schema_version'"));
                Assert.Equal("4", await ScalarAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE 'training%'"));
                foreach (var table in TrainingTables)
                {
                    Assert.Equal("1", await ScalarAsync(
                        databasePath,
                        $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{table}'"));
                }

                Assert.Equal(fingerprintBefore, await FingerprintAsync(databasePath));
                Assert.Equal(3, await upgraded.CountCheckinsAsync(sessionId));

                var training = new TrainingDataStore(databasePath);
                Assert.Equal("false", await training.GetSettingAsync("training.capture.enabled"));
                Assert.Equal("13", await ScalarAsync(
                    databasePath, "SELECT COUNT(*) FROM training_settings"));
                Assert.Equal(0, (await training.GetStatisticsAsync()).TotalSamples);

                await training.AddSampleAsync(TrainingSamples.Create("post-migration", sessionId: sessionId));
                Assert.Equal(1, (await training.GetStatisticsAsync()).TotalSamples);
            }
            finally
            {
                await upgraded.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task<string> FingerprintAsync(string databasePath)
    {
        const string sql = """
            SELECT group_concat(
                id || '|' || submission_id || '|' || session_id || '|' || sequence_no || '|' ||
                callsign || '|' || qth_standard || '|' || device_standard || '|' ||
                antenna_standard || '|' || power_standard || '|' || signal || '|' ||
                raw_input || '|' || unmatched || '|' || is_deleted, ';')
            FROM (SELECT * FROM checkins ORDER BY id)
            """;
        var content = await ScalarAsync(databasePath, sql);
        var count = await ScalarAsync(databasePath, "SELECT COUNT(*) FROM checkins");
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
        return string.Create(CultureInfo.InvariantCulture, $"{count}:{hash.ToLowerInvariant()}");
    }

    private static async Task<string> ScalarAsync(string databasePath, string sql)
    {
        await using var connection = await OpenAsync(databasePath);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? string.Empty
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static async Task ExecuteAsync(string databasePath, string sql)
    {
        await using var connection = await OpenAsync(databasePath);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<SqliteConnection> OpenAsync(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }
}
