using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using HamCheckin.Native.Core.Updates;

namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 匿名使用统计心跳：每天最多向默认服务发送一次安装 ID、应用版本与平台。
/// 所有失败都只返回 false，不更新发送日期、不抛异常，也绝不进入点名热路径。
/// </summary>
public sealed class UsageHeartbeatService : IDisposable
{
    /// <summary>匿名统计开关键："1"/"true" 开，"0"/"false" 关，缺失视为开。</summary>
    public const string AnalyticsEnabledKey = "usage.analytics.enabled";
    internal const string InstallIdKey = "usage.install_id";
    internal const string LastPingDayKey = "usage.last_ping_day";
    private const string PingSchema = "hamcheckin.usage.ping/1";
    private const string Platform = "win-x64";

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Func<DateTimeOffset> _utcNow;

    public UsageHeartbeatService(HttpClient? httpClient = null, Func<DateTimeOffset>? utcNow = null)
    {
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <summary>只释放本类自建的 HttpClient；测试注入的 HttpClient 由调用方负责。</summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }

    /// <summary>设置缺失视为开启；仅 "0"/"false" 表示关闭。</summary>
    public static bool IsAnalyticsEnabled(string? value) =>
        !(string.Equals(value, "0", StringComparison.Ordinal)
          || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase));

    /// <summary>今天（UTC，yyyyMMdd）已经发送过则不再发送；成功才记录发送日期。</summary>
    public async Task<bool> TryPingAsync(
        TrainingDataStore store,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        try
        {
            var enabled = await store.GetSettingAsync(AnalyticsEnabledKey, cancellationToken).ConfigureAwait(false);
            if (!IsAnalyticsEnabled(enabled))
            {
                return false;
            }

            var today = _utcNow().UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var lastPingDay = await store.GetSettingAsync(LastPingDayKey, cancellationToken).ConfigureAwait(false);
            if (string.Equals(lastPingDay, today, StringComparison.Ordinal))
            {
                return false;
            }

            // 安装 ID 在发送前生成并持久化：首次即使发送失败也保留同一个随机 ID。
            var installId = await store.GetSettingAsync(InstallIdKey, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(installId))
            {
                installId = Guid.NewGuid().ToString("D");
                await store.SetSettingAsync(InstallIdKey, installId, cancellationToken).ConfigureAwait(false);
            }

            var body = JsonSerializer.Serialize(new
            {
                schema = PingSchema,
                installId,
                version = NativeVersion.Current,
                platform = Platform
            });
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{TrainingServiceDefaults.DefaultEndpoint}/v1/usage:ping")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            await store.SetSettingAsync(LastPingDayKey, today, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"匿名使用统计心跳失败：{exception}");
            return false;
        }
    }
}
