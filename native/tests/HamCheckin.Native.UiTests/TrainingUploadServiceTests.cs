using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Training;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// 众包上传循环（契约 §4/§5）用假 <see cref="HttpMessageHandler"/> 验证：
/// 422 拆批不丢样本、429/5xx 进 retry_wait、duplicate 空 serverSampleId 不抛、
/// 端点缺失或贡献关闭时一个请求都不发。
/// </summary>
public sealed class TrainingUploadServiceTests
{
    private const string Endpoint = "https://training.example.workers.dev/";
    private const string BadCallsign = "BA4BAD";

    [Fact]
    public async Task BatchRejectedWith422IsSplitSoOnlyBadSampleIsRejected()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(
            ["BA4AAA", "BA4BAD", "BA4CCC", "BA4DDD"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var handler = new ScriptedHandler((request, body, _) =>
        {
            if (IsRegister(request))
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            }

            var samples = ReadSamples(body);
            var containsBad = samples.Any(static sample => CallsignOf(sample) == BadCallsign);
            if (containsBad)
            {
                return Json(
                    HttpStatusCode.UnprocessableEntity,
                    Error("CONTENT_HASH_MISMATCH", "样本校验失败"));
            }

            return Json(HttpStatusCode.OK, AcceptedResults(samples));        });
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();

        var states = await fixture.ReadStatesAsync();
        Assert.True(
            4 == states.Count,
            $"队列行数 {states.Count}，lastError={service.LastError}");
        Assert.True(
            3 == states.Values.Count(static state => state == "accepted"),
            $"accepted 数不符：{string.Join(",", states.Select(static pair => $"{pair.Key}={pair.Value}"))}，lastError={service.LastError}");
        Assert.Equal(1, states.Values.Count(static state => state == "rejected"));
        Assert.DoesNotContain("retry_wait", states.Values);
        Assert.Equal(4, sampleIds.Count);
        Assert.Equal(4, await fixture.CountSamplesAsync());
        Assert.True(handler.RequestCount >= 5, $"预期发生拆批重试，实际请求数 {handler.RequestCount}。");
    }

    [Theory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task RateLimitAndServerErrorsLeaveSamplesInRetryWait(int statusCode)
    {
        await using var fixture = await UploadFixture.CreateAsync();
        await fixture.SeedSamplesAsync(["BA4AAA", "BA4BBB"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var handler = new ScriptedHandler((request, _, _) => IsRegister(request)
            ? Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true })
            : Json((HttpStatusCode)statusCode, Error("SERVER_BUSY", "稍后重试")));
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();

        var states = await fixture.ReadStatesAsync();
        Assert.Equal(2, states.Count);
        Assert.All(states.Values, static state => Assert.Equal("retry_wait", state));
        Assert.Equal(2, await fixture.CountSamplesAsync());
        Assert.NotEmpty(service.LastError);
    }

    [Fact]
    public async Task DuplicateResultWithoutServerSampleIdDoesNotThrow()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var handler = new ScriptedHandler((request, body, _) =>
        {
            if (IsRegister(request))
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            }

            return Json(HttpStatusCode.OK, DuplicateResults(ReadSamples(body)));
        });
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();

        var states = await fixture.ReadStatesAsync();
        Assert.Equal("duplicate", states[sampleIds[0]]);
        Assert.Equal(
            string.Empty,
            await fixture.ReadServerSampleIdAsync(sampleIds[0]));
        Assert.Empty(service.LastError);
        Assert.Equal(1, await fixture.CountSamplesAsync());
    }

    [Theory]
    [InlineData("0", Endpoint)]
    [InlineData("1", "")]
    [InlineData("1", "http://insecure.example.com/")]
    public async Task DisabledContributionOrUnusableEndpointSendsNoRequest(
        string contribution,
        string endpoint)
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: endpoint, contribution: contribution);

        var handler = new ScriptedHandler(static (_, _, _) =>
            Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true }));
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();

        Assert.Equal(0, handler.RequestCount);
        var states = await fixture.ReadStatesAsync();
        Assert.Equal("queued", states[sampleIds[0]]);
        Assert.Empty(service.LastError);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("")]
    public async Task StaleOrMissingConsentVersionSendsNoRequest(string consent)
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1", consent: consent);

        var handler = new ScriptedHandler(static (_, _, _) =>
            Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true }));
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();

        Assert.Equal(0, handler.RequestCount);
        var states = await fixture.ReadStatesAsync();
        Assert.Equal("queued", states[sampleIds[0]]);
        Assert.Empty(service.LastError);
    }

    [Fact]
    public async Task StaleConsentBlocksUploadButStillAllowsContributorStatusAndWithdraw()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1", consent: "1");

        var handler = new ScriptedHandler((request, _, _) => IsPath(request, "samples:withdraw")
            ? Json(HttpStatusCode.OK, WithdrawResult(withdrawn: 1, unknown: 0))
            : IsPath(request, "contributors/me")
                ? Json(HttpStatusCode.OK, new JsonObject
                {
                    ["state"] = "active",
                    ["stats"] = new JsonObject { ["pending"] = 0, ["accepted"] = 3, ["rejected"] = 0 }
                })
                : Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true }));
        using var service = fixture.CreateService(handler);

        // 上传/登记仍要求现行同意：旧 v1 同意一个请求都不发，样本留在 queued。
        await service.UploadNowAsync();
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal("queued", (await fixture.ReadStatesAsync())[sampleIds[0]]);

        // 状态查询与撤回不依赖同意版本：旧同意也必须能查到贡献进度并撤回已上传样本。
        var status = await service.GetContributorStatusAsync();
        Assert.NotNull(status);
        Assert.Equal(3, status!.Accepted);
        Assert.Equal(1, handler.CountRequestsEndingWith("/v1/contributors/me"));

        var outcome = await service.WithdrawAsync(sampleIds[0]);
        Assert.True(outcome.Succeeded);
        Assert.Equal(1, handler.CountRequestsEndingWith("/v1/samples:withdraw"));
        Assert.Equal("withdrawn", (await fixture.ReadStatesAsync())[sampleIds[0]]);
    }

    [Fact]
    public async Task WithdrawUsesServerSampleIdAndMarksLocalStateWithdrawn()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var handler = new ScriptedHandler((request, body, _) =>
        {
            if (IsRegister(request))
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            }

            if (IsPath(request, "samples:batch"))
            {
                return Json(HttpStatusCode.OK, AcceptedWithServerId(sampleIds[0], "srv-9"));
            }

            return Json(HttpStatusCode.OK, WithdrawResult(withdrawn: 1, unknown: 0));
        });
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();
        Assert.Equal("accepted", (await fixture.ReadStatesAsync())[sampleIds[0]]);

        var outcome = await service.WithdrawAsync(sampleIds[0]);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.Withdrawn);
        Assert.Equal(0, outcome.Unknown);
        var (path, body) = handler.SingleRequestEndingWith("samples:withdraw");
        Assert.EndsWith("/v1/samples:withdraw", path, StringComparison.Ordinal);
        var payload = JsonNode.Parse(body)!.AsObject();
        var serverIds = payload["serverSampleIds"]!.AsArray();
        Assert.Equal(1, serverIds.Count);
        Assert.Equal("srv-9", serverIds[0]!.GetValue<string>());
        Assert.False(payload.ContainsKey("contentHashes"), "按 serverSampleId 撤回时不得再发 contentHashes。");
        Assert.Equal("withdrawn", (await fixture.ReadStatesAsync())[sampleIds[0]]);
        Assert.Empty(service.LastError);
    }

    [Fact]
    public async Task WithdrawResultWithZeroWithdrawnIsFailureAndLeavesLocalStateAccepted()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var handler = new ScriptedHandler((request, body, _) => IsRegister(request)
            ? Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true })
            : IsPath(request, "samples:batch")
                ? Json(HttpStatusCode.OK, AcceptedWithServerId(sampleIds[0], "srv-9"))
                : Json(HttpStatusCode.OK, WithdrawResult(withdrawn: 0, unknown: 1)));
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();
        var outcome = await service.WithdrawAsync(sampleIds[0]);

        Assert.False(outcome.Succeeded);
        Assert.Equal(0, outcome.Withdrawn);
        Assert.Equal(1, outcome.Unknown);
        Assert.Equal("accepted", (await fixture.ReadStatesAsync())[sampleIds[0]]);
        Assert.Contains("撤回未生效", service.LastError, StringComparison.Ordinal);
        Assert.Contains("撤回未生效", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithdrawFallsBackToRedactedContentHashWhenServerSampleIdMissing()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"], rawInput: "BA4AAA NJXW R6 5W 13812345678");
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var handler = new ScriptedHandler((request, body, _) =>
        {
            if (IsRegister(request))
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            }

            if (IsPath(request, "samples:batch"))
            {
                return Json(HttpStatusCode.OK, DuplicateResults(ReadSamples(body)));
            }

            return Json(HttpStatusCode.OK, WithdrawResult(withdrawn: 1, unknown: 0));
        });
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();
        Assert.Equal("duplicate", (await fixture.ReadStatesAsync())[sampleIds[0]]);
        Assert.Equal(string.Empty, await fixture.ReadServerSampleIdAsync(sampleIds[0]));

        var stored = await fixture.Training.GetSampleAsync(sampleIds[0]);
        Assert.NotNull(stored);
        var wireHash = TrainingPrivacyFilter.RedactForUpload(stored!).Sample.ContentHash;
        Assert.NotEqual(stored!.ContentHash, wireHash);

        var outcome = await service.WithdrawAsync(sampleIds[0]);

        Assert.True(outcome.Succeeded);
        var (_, body) = handler.SingleRequestEndingWith("samples:withdraw");
        var payload = JsonNode.Parse(body)!.AsObject();
        Assert.False(payload.ContainsKey("serverSampleIds"), "无服务端 id 时不得伪造 serverSampleIds。");
        var hashes = payload["contentHashes"]!.AsArray();
        Assert.Equal(1, hashes.Count);
        Assert.Equal(wireHash, hashes[0]!.GetValue<string>());
        Assert.Equal("withdrawn", (await fixture.ReadStatesAsync())[sampleIds[0]]);
    }

    [Fact]
    public async Task WithdrawWithUnconfiguredEndpointSendsNoRequest()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        var sampleIds = await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: string.Empty, contribution: "0");

        var handler = new ScriptedHandler(static (_, _, _) =>
            Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true }));
        using var service = fixture.CreateService(handler);

        var outcome = await service.WithdrawAsync(sampleIds[0]);

        Assert.False(outcome.Succeeded);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal("queued", (await fixture.ReadStatesAsync())[sampleIds[0]]);
    }

    [Fact]
    public async Task RegisterIsSentOncePerSignatureAndAgainAfterPublicCallsignChange()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var handler = new ScriptedHandler(static (request, body, _) => IsRegister(request)
            ? Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true })
            : Json(HttpStatusCode.OK, AcceptedResults(ReadSamples(body))));
        using var service = fixture.CreateService(handler);

        await service.UploadNowAsync();
        Assert.Equal(1, handler.CountRequestsEndingWith("contributors:register"));

        await fixture.SeedOneSampleAsync("BA4BBB", 1);
        await service.UploadNowAsync();
        Assert.Equal(1, handler.CountRequestsEndingWith("contributors:register"));

        await fixture.Training.SetSettingAsync("training.contribution.public_callsign", "1");
        await fixture.SeedOneSampleAsync("BA4CCC", 2);
        await service.UploadNowAsync();

        Assert.Equal(2, handler.CountRequestsEndingWith("contributors:register"));
        Assert.Equal(3, handler.CountRequestsEndingWith("samples:batch"));
        // 「该批前」：换签名那次注册必须发生在对应批次之前，而不是事后补注册。
        var requests = handler.Requests;
        var lastRegister = requests.Count - 1 - requests.Reverse()
            .ToList().FindIndex(static request => request.Path.EndsWith("contributors:register", StringComparison.Ordinal));
        var lastBatch = requests.Count - 1 - requests.Reverse()
            .ToList().FindIndex(static request => request.Path.EndsWith("samples:batch", StringComparison.Ordinal));
        Assert.True(lastRegister < lastBatch, $"注册应在批次前：register@{lastRegister} batch@{lastBatch}");
        Assert.Equal(
            $"BA4TEST|1|{TrainingConsentPolicy.CurrentVersion}",
            await fixture.Training.GetSettingAsync("training.contribution.registered_signature"));
    }

    [Fact]
    public async Task RegisteredSignatureIsPersistedSoRestartDoesNotRegisterAgain()
    {
        await using var fixture = await UploadFixture.CreateAsync();
        await fixture.SeedSamplesAsync(["BA4AAA"]);
        await fixture.UseSettingsAsync(endpoint: Endpoint, contribution: "1");

        var firstHandler = new ScriptedHandler(static (request, body, _) => IsRegister(request)
            ? Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true })
            : Json(HttpStatusCode.OK, AcceptedResults(ReadSamples(body))));
        using (var first = fixture.CreateService(firstHandler))
        {
            await first.UploadNowAsync();
        }

        Assert.Equal(1, firstHandler.CountRequestsEndingWith("contributors:register"));
        Assert.Equal(
            $"BA4TEST|0|{TrainingConsentPolicy.CurrentVersion}",
            await fixture.Training.GetSettingAsync("training.contribution.registered_signature"));

        await fixture.SeedOneSampleAsync("BA4BBB", 1);
        var secondHandler = new ScriptedHandler(static (request, body, _) => IsRegister(request)
            ? Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true })
            : Json(HttpStatusCode.OK, AcceptedResults(ReadSamples(body))));
        using var restarted = fixture.CreateService(secondHandler);
        await restarted.LoadRegisteredSignatureAsync();
        await restarted.UploadNowAsync();

        Assert.Equal(0, secondHandler.CountRequestsEndingWith("contributors:register"));
        Assert.Equal(1, secondHandler.CountRequestsEndingWith("samples:batch"));
    }

    private static JsonObject AcceptedWithServerId(string sampleId, string serverSampleId) => new()
    {
        ["results"] = new JsonArray(new JsonObject
        {
            ["clientSampleId"] = sampleId,
            ["status"] = "accepted",
            ["serverSampleId"] = serverSampleId
        })
    };

    private static JsonObject WithdrawResult(int withdrawn, int unknown) => new()
    {
        ["withdrawn"] = withdrawn,
        ["unknown"] = unknown
    };

    private static bool IsRegister(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.EndsWith("contributors:register", StringComparison.Ordinal);

    private static bool IsPath(HttpRequestMessage request, string suffix) =>
        request.RequestUri!.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal);

    private static JsonArray ReadSamples(string body) =>
        JsonNode.Parse(body)!.AsObject()["samples"]!.AsArray();

    private static string SampleIdOf(JsonNode? sample) =>
        sample!["clientSampleId"]!.GetValue<string>();

    private static string CallsignOf(JsonNode? sample) =>
        sample!["final"]!["callsign"]!.GetValue<string>();

    private static JsonObject AcceptedResults(JsonArray samples)    {
        var results = new JsonArray();
        foreach (var sample in samples)
        {
            var id = SampleIdOf(sample);
            results.Add(new JsonObject
            {
                ["clientSampleId"] = id,
                ["status"] = "accepted",
                ["serverSampleId"] = "srv-" + id
            });
        }

        return new JsonObject { ["results"] = results };
    }

    private static JsonObject DuplicateResults(JsonArray samples)
    {
        var results = new JsonArray();
        foreach (var sample in samples)
        {
            results.Add(new JsonObject
            {
                ["clientSampleId"] = SampleIdOf(sample),
                ["status"] = "duplicate",
                ["reasonCode"] = "ALREADY_IMPORTED"
            });
        }

        return new JsonObject { ["results"] = results };
    }

    private static JsonObject Error(string code, string message) => new()
    {
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonObject payload) => new(status)
    {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
    };

    /// <summary>按路径脚本化响应，并记录真实发出的请求数（用来断言「一个都没发」）。</summary>
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, int, HttpResponseMessage> _respond;
        private readonly List<(string Path, string Body)> _requests = new();
        private int _count;

        internal ScriptedHandler(Func<HttpRequestMessage, string, int, HttpResponseMessage> respond) =>
            _respond = respond;

        internal int RequestCount => Volatile.Read(ref _count);

        internal IReadOnlyList<(string Path, string Body)> Requests => _requests;

        internal int CountRequestsEndingWith(string suffix) =>
            _requests.Count(request => request.Path.EndsWith(suffix, StringComparison.Ordinal));

        internal (string Path, string Body) SingleRequestEndingWith(string suffix) =>
            Assert.Single(_requests, request => request.Path.EndsWith(suffix, StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var index = Interlocked.Increment(ref _count);
            lock (_requests)
            {
                _requests.Add((request.RequestUri!.AbsolutePath, body));
            }

            return _respond(request, body, index);
        }
    }

    /// <summary>独立临时 SQLite（schema v4）+ 已确认并已入队的样本；不触网、不碰生产库。</summary>
    private sealed class UploadFixture : IAsyncDisposable
    {
        private UploadFixture(string root, string databasePath, TrainingDataStore training)
        {
            Root = root;
            DatabasePath = databasePath;
            Training = training;
        }

        private string Root { get; }

        private string DatabasePath { get; }

        internal TrainingDataStore Training { get; }

        internal static async Task<UploadFixture> CreateAsync()
        {
            var root = Path.Combine(
                Path.GetTempPath(), "HAMCheckin.Native.UiTests", $"training-upload-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var databasePath = Path.Combine(root, "data", "ham_checkin_native.db");
            var store = new NativeStore(databasePath);
            try
            {
                await store.InitializeAsync();
            }
            finally
            {
                await store.DisposeAsync();
            }

            return new UploadFixture(root, databasePath, new TrainingDataStore(databasePath));
        }

        internal async Task<IReadOnlyList<string>> SeedSamplesAsync(
            string[] callsigns,
            string? rawInput = null)
        {
            var ids = new List<string>(callsigns.Length);
            for (var index = 0; index < callsigns.Length; index++)
            {
                var id = $"upload-{index:D2}";
                var final = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TrainingFieldNames.Callsign] = callsigns[index],
                    [TrainingFieldNames.Qth] = string.Empty,
                    [TrainingFieldNames.Device] = string.Empty,
                    [TrainingFieldNames.Antenna] = string.Empty,
                    [TrainingFieldNames.Power] = string.Empty,
                    [TrainingFieldNames.Signal] = string.Empty,
                    [TrainingFieldNames.Note] = string.Empty
                };
                await Training.AddSampleAsync(BuildSample(id, index, final, rawInput));
                Assert.True(await Training.EnqueueForUploadAsync(id));
                ids.Add(id);
            }

            return ids;
        }

        /// <summary>追加一条样本（不入队），用于需要「前一轮已耗尽队列」的注册签名用例。</summary>
        internal async Task<string> SeedOneSampleAsync(string callsign, int index)
        {
            var id = $"upload-extra-{index:D2}";
            var final = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TrainingFieldNames.Callsign] = callsign,
                [TrainingFieldNames.Qth] = string.Empty,
                [TrainingFieldNames.Device] = string.Empty,
                [TrainingFieldNames.Antenna] = string.Empty,
                [TrainingFieldNames.Power] = string.Empty,
                [TrainingFieldNames.Signal] = string.Empty,
                [TrainingFieldNames.Note] = string.Empty
            };
            await Training.AddSampleAsync(BuildSample(id, index + 5, final, null));
            Assert.True(await Training.EnqueueForUploadAsync(id));
            return id;
        }

        internal async Task UseSettingsAsync(
            string endpoint,
            string contribution,
            string consent = TrainingConsentPolicy.CurrentVersion)
        {
            await Training.SetSettingAsync("training.capture.enabled", "1");
            await Training.SetSettingAsync("training.contribution.enabled", contribution);
            await Training.SetSettingAsync("training.contribution.endpoint", endpoint);
            await Training.SetSettingAsync("training.contribution.token", "test-token");
            await Training.SetSettingAsync("training.contribution.contributor_callsign", "BA4TEST");
            await Training.SetSettingAsync("training.privacy.consent_version", consent);
        }

        internal TrainingUploadService CreateService(HttpMessageHandler handler) =>
            new(Training, new HttpClient(handler, disposeHandler: true));

        internal Task<int> CountSamplesAsync() =>
            CountAsync("SELECT COUNT(*) FROM training_samples");

        internal async Task<Dictionary<string, string>> ReadStatesAsync()
        {
            var states = new Dictionary<string, string>(StringComparer.Ordinal);
            await using var connection = Open();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT sample_id, state FROM training_upload_queue";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                states[reader.GetString(0)] = reader.GetString(1);
            }

            return states;
        }

        internal async Task<string> ReadServerSampleIdAsync(string sampleId)
        {
            await using var connection = Open();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT server_sample_id FROM training_upload_queue WHERE sample_id = $id";
            command.Parameters.AddWithValue("$id", sampleId);
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? string.Empty : (string)value;
        }

        private async Task<int> CountAsync(string sql)
        {
            await using var connection = Open();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        private SqliteConnection Open() => new(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());

        private static TrainingSample BuildSample(
            string id,
            int index,
            IReadOnlyDictionary<string, string> final,
            string? rawInput) =>
            new(
                id,
                1,
                null,
                $"2026-12-0{index + 1}T08:00:00Z",
                TrainingOrigin.Rule,
                confirmed: true,
                rawInputAvailable: true,
                rawInput: rawInput ?? "BA4AAA NJXW R6 5W",
                TrainingInputChannel.Keyboard,
                ["BA4AAA", "NJXW", "R6", "5W"],
                Array.Empty<string>(),
                "test-parser-1",
                TrainingNoteOrigin.None,
                new Dictionary<string, ParseField>(StringComparer.Ordinal)
                {
                    [TrainingFieldNames.Callsign] = new("BA4AAA", "输入", 1.0, "BA4AAA")
                },
                final,
                confirmedAt: $"2026-12-0{index + 1}T08:00:00Z");

        public async ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
            }

            await Task.CompletedTask;
        }
    }
}
