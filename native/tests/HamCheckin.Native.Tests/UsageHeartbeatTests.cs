using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using HamCheckin.Native.Core.Training;
using HamCheckin.Native.Core.Updates;

namespace HamCheckin.Native.Tests;

/// <summary>
/// 匿名使用统计心跳：独立临时 SQLite + fake HttpMessageHandler，不访问真实网络与服务。
/// </summary>
public sealed class UsageHeartbeatTests
{
    private static readonly string PingUrl = $"{TrainingServiceDefaults.DefaultEndpoint}/v1/usage:ping";

    [Fact]
    public async Task FirstPingPostsExpectedPayloadAndPersistsInstallIdAndDay()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler);
        var now = new DateTimeOffset(2026, 12, 27, 1, 2, 3, TimeSpan.Zero);
        var service = new UsageHeartbeatService(client, () => now);

        var sent = await service.TryPingAsync(fixture.Training);

        Assert.True(sent);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(
            "https://hamtrain.2338680148.workers.dev/v1/usage:ping",
            request.Uri);
        Assert.Equal(PingUrl, request.Uri);
        using var document = JsonDocument.Parse(request.Body);
        Assert.Equal("hamcheckin.usage.ping/1", document.RootElement.GetProperty("schema").GetString());
        var installId = document.RootElement.GetProperty("installId").GetString();
        Assert.True(Guid.TryParse(installId, out _), "installId 应为随机 UUID。");
        Assert.Equal(NativeVersion.Current, document.RootElement.GetProperty("version").GetString());
        Assert.Equal("win-x64", document.RootElement.GetProperty("platform").GetString());
        Assert.Equal(installId, await fixture.Training.GetSettingAsync("usage.install_id"));
        Assert.Equal("20261227", await fixture.Training.GetSettingAsync("usage.last_ping_day"));
    }

    [Fact]
    public async Task SecondPingOnSameUtcDayDoesNotSend()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler);
        var now = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        var service = new UsageHeartbeatService(client, () => now);

        Assert.True(await service.TryPingAsync(fixture.Training));
        var second = await service.TryPingAsync(fixture.Training);

        Assert.False(second);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    public async Task DisabledSettingSkipsPingWithoutRequest(string disabledValue)
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        await fixture.Training.SetSettingAsync("usage.analytics.enabled", disabledValue);
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler);
        var service = new UsageHeartbeatService(client, () => new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero));

        var sent = await service.TryPingAsync(fixture.Training);

        Assert.False(sent);
        Assert.Empty(handler.Requests);
        Assert.Equal(string.Empty, await fixture.Training.GetSettingAsync("usage.last_ping_day"));
        Assert.Equal(string.Empty, await fixture.Training.GetSettingAsync("usage.install_id"));
    }

    [Fact]
    public async Task ServerErrorReturnsFalseKeepsDayEmptyAndRetriesWithSameInstallId()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        var handler = new RecordingHandler { Status = HttpStatusCode.InternalServerError };
        using var client = new HttpClient(handler);
        var service = new UsageHeartbeatService(client, () => new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero));

        var failed = await service.TryPingAsync(fixture.Training);

        Assert.False(failed);
        Assert.Single(handler.Requests);
        Assert.Equal(string.Empty, await fixture.Training.GetSettingAsync("usage.last_ping_day"));
        var installId = await fixture.Training.GetSettingAsync("usage.install_id");
        Assert.True(Guid.TryParse(installId, out _), "首次发送失败也应保留已生成的安装 ID。");

        handler.Status = HttpStatusCode.OK;
        var retried = await service.TryPingAsync(fixture.Training);

        Assert.True(retried);
        Assert.Equal(2, handler.Requests.Count);
        using var retryBody = JsonDocument.Parse(handler.Requests[1].Body);
        Assert.Equal(installId, retryBody.RootElement.GetProperty("installId").GetString());
        Assert.Equal("20261227", await fixture.Training.GetSettingAsync("usage.last_ping_day"));
    }

    [Fact]
    public async Task NextUtcDaySendsAgainWithSameInstallId()
    {
        await using var fixture = await TrainingTestDatabase.CreateAsync();
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler);
        var now = new DateTimeOffset(2026, 12, 27, 23, 59, 0, TimeSpan.Zero);
        var service = new UsageHeartbeatService(client, () => now);

        Assert.True(await service.TryPingAsync(fixture.Training));
        now = now.AddDays(1);
        var nextDay = await service.TryPingAsync(fixture.Training);

        Assert.True(nextDay);
        Assert.Equal(2, handler.Requests.Count);
        using var first = JsonDocument.Parse(handler.Requests[0].Body);
        using var second = JsonDocument.Parse(handler.Requests[1].Body);
        var installId = first.RootElement.GetProperty("installId").GetString();
        Assert.Equal(installId, second.RootElement.GetProperty("installId").GetString());
        Assert.Equal(installId, await fixture.Training.GetSettingAsync("usage.install_id"));
        Assert.Equal("20261228", await fixture.Training.GetSettingAsync("usage.last_ping_day"));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string Body)> Requests { get; } = new();

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, body));
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(
                    "{\"schema\":\"hamcheckin.usage.ping/1\",\"status\":\"ok\"}",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
