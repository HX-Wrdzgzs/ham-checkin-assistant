using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Training;
using HamCheckin.Native.Core.Updates;

namespace HamCheckin.Native.App.Infrastructure;

/// <summary>训练样本的库内设置键；文本值与 <c>NativeStore</c> 的默认行保持同一套字面量。</summary>
internal static class TrainingSettingsKeys
{
    internal const string CaptureEnabled = "training.capture.enabled";
    internal const string ContributionEnabled = "training.contribution.enabled";
    internal const string Endpoint = "training.contribution.endpoint";
    /// <summary>用户显式保存过服务地址（含清空）：为 "1" 时不再用默认地址填充空值。</summary>
    internal const string EndpointTouched = "training.contribution.endpoint_touched";
    internal const string Token = "training.contribution.token";
    internal const string ContributorCallsign = "training.contribution.contributor_callsign";
    internal const string PublicCallsign = "training.contribution.public_callsign";
    internal const string ConsentVersion = "training.privacy.consent_version";
    internal const string ConsentedAt = "training.privacy.consented_at";
    internal const string StoppedAt = "training.contribution.stopped_at";

    /// <summary>上次成功注册时上行的署名签名（callsign|public|consent），用于判定是否需要重新注册。</summary>
    internal const string RegisteredSignature = "training.contribution.registered_signature";

    /// <summary>本版本写入 <c>"1"/"0"</c>；同时接受 <c>"true"/"false"</c> 以便兼容默认行。</summary>
    internal static bool IsOn(string? value) =>
        string.Equals(value, "1", StringComparison.Ordinal)
        || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    internal static string ToStoreValue(bool value) => value ? "1" : "0";
}

/// <summary>个人贡献进度（<c>GET /v1/contributors/me</c> 的可展示子集）。</summary>
public sealed record ContributorStatus(string State, int Pending, int Accepted, int Rejected)
{
    public bool IsBlocked => string.Equals(State, "blocked", StringComparison.Ordinal);
}

/// <summary>一次撤回的结果；<see cref="Unknown"/> 是服务端未找到的条数（可能早已撤回）。</summary>
public sealed record WithdrawOutcome(bool Succeeded, int Withdrawn, int Unknown, string Message);

/// <summary>
/// 众包上传循环（契约 §4/§5）：取队列 → 隐私打码 → 组报文 → 逐条回写结论。
/// 一切异常都在本类内部收敛成队列状态或 <see cref="LastError"/>，绝不冒泡到 UI 与提交热路径。
/// </summary>
public sealed class TrainingUploadService : IDisposable
{
    private const int MaxBatchSamples = 50;
    /// <summary>整批被拒时的拆批层数上限：50 → 25 → … → 1 共 6 层。</summary>
    private const int MaxSplitDepth = 6;
    private const string BatchSchema = "hamcheckin.training.batch/1";
    private const string SampleSchema = "hamcheckin.training.sample/1";
    private const string ContributorSchema = "hamcheckin.training.contributor/1";
    private const string WithdrawSchema = "hamcheckin.training.withdraw/1";

    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(60);

    private readonly TrainingDataStore _store;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private CancellationTokenSource? _loopCancellation;
    private Task? _loop;
    /// <summary>上次成功注册的署名签名；与上行的 callsign/public/consent 不同即重新注册。</summary>
    private string _registeredSignature = string.Empty;
    private int _batchSize = MaxBatchSamples;
    private string _lastError = string.Empty;
    /// <summary>本进程（含重启前）观察到的逐条上传状态；Core 不提供逐条查询，只能自己记账。</summary>
    private readonly ConcurrentDictionary<string, TrainingUploadState> _observedStates = new(StringComparer.Ordinal);

    public TrainingUploadService(TrainingDataStore store, HttpClient? httpClient = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttpClient = true;
        }
        else
        {
            _http = httpClient;
        }
    }

    /// <summary>最近一次失败的中文摘要；成功一轮后清空。设置页「上次错误」直接读它。</summary>
    public string LastError => _lastError;

    /// <summary>逐条上传状态（本进程观察到的最新值）；列表用它决定是否允许撤回。</summary>
    public bool TryGetObservedState(string sampleId, out TrainingUploadState state) =>
        _observedStates.TryGetValue(sampleId, out state);

    /// <summary>暂停/清空时丢弃观察记账，避免列表继续显示「待上传」而统计已是 0。</summary>
    public void ClearObservedStates() => _observedStates.Clear();

    /// <summary>入队/编辑后丢弃该样本的旧结论：内容已变，旧的「已通过」不再成立。</summary>
    public void ForgetObservedState(string sampleId) => _observedStates.TryRemove(sampleId, out _);

    /// <summary>启动时读入上次成功注册的署名签名，避免每次启动都白注册一次。</summary>
    public async Task LoadRegisteredSignatureAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _store.GetSettingAsync(TrainingSettingsKeys.RegisteredSignature, cancellationToken)
            .ConfigureAwait(false);
        _registeredSignature = (stored ?? string.Empty).Trim();
    }

    /// <summary>后台循环：启动即跑一轮，之后空闲 60 秒一轮，或被 <see cref="Signal"/> 立即唤醒。</summary>
    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _loopCancellation = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_loopCancellation.Token));
    }

    public void Stop()
    {
        _loopCancellation?.Cancel();
        _loopCancellation?.Dispose();
        _loopCancellation = null;
        _loop = null;
    }

    /// <summary>唤醒后台循环（新样本入队、用户点「立即上传」）；不阻塞调用方。</summary>
    public void Signal()
    {
        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    public Task UploadNowAsync(CancellationToken cancellationToken = default) =>
        RunPassAsync(cancellationToken);

    /// <summary>个人贡献进度；端点未配置、令牌缺失或服务端非 200 时返回 null（UI 显示「不可用」）。</summary>
    public async Task<ContributorStatus?> GetContributorStatusAsync(CancellationToken cancellationToken = default)
    {
        var settings = await ReadSettingsAsync(
            requireContributionOn: false, requireCurrentConsent: false, cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Combine(settings.Endpoint, "v1/contributors/me"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false));
            var root = document.RootElement;
            var state = root.TryGetProperty("state", out var stateElement) ? stateElement.GetString() ?? "" : "";
            var pending = 0;
            var accepted = 0;
            var rejected = 0;
            if (root.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
            {
                pending = ReadInt(stats, "pending");
                accepted = ReadInt(stats, "accepted");
                rejected = ReadInt(stats, "rejected");
            }

            return new ContributorStatus(state, pending, accepted, rejected);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _lastError = Describe(exception);
            return null;
        }
    }

    /// <summary>
    /// 撤回（服务端 index.js:350-386）：只把该样本标为 withdrawn（不再用于训练），不删行；
    /// 请求体是打码后样本的 contentHashes。2xx 后本地状态同步为 withdrawn。
    /// </summary>
    public async Task<WithdrawOutcome> WithdrawAsync(
        string sampleId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sampleId))
        {
            return new WithdrawOutcome(false, 0, 0, "样本 id 为空，未撤回。");
        }

        var sample = await _store.GetSampleAsync(sampleId, cancellationToken).ConfigureAwait(false);
        if (sample is null)
        {
            return new WithdrawOutcome(false, 0, 0, "本地找不到该样本，未撤回。");
        }

        // 撤回不依赖同意版本：协议升版后旧同意不能让用户撤不回已上传样本。
        var settings = await ReadSettingsAsync(
            requireContributionOn: false, requireCurrentConsent: false, cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            return new WithdrawOutcome(false, 0, 0, "未配置服务地址或缺少贡献令牌，撤回已跳过。");
        }

        // 优先按服务端样本 id 撤回：样本上传后被编辑过时 final/hash 已变，
        // 用旧 hash 会查不到旧行（服务端仍保留）。只有 duplicate（无 id）才回落 contentHash。
        var record = await _store.GetUploadRecordAsync(sampleId, cancellationToken).ConfigureAwait(false);
        var serverSampleId = record?.ServerSampleId ?? string.Empty;
        JsonObject payload;
        if (serverSampleId.Length > 0)
        {
            payload = new JsonObject
            {
                ["schema"] = WithdrawSchema,
                ["serverSampleIds"] = new JsonArray(serverSampleId)
            };
        }
        else
        {
            var (wire, _) = TrainingPrivacyFilter.RedactForUpload(sample);
            payload = new JsonObject
            {
                ["schema"] = WithdrawSchema,
                ["contentHashes"] = new JsonArray(wire.ContentHash)
            };
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            Combine(settings.Endpoint, "v1/samples:withdraw"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        request.Headers.TryAddWithoutValidation("X-Client-Version", NativeVersion.Current);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var (errorCode, errorMessage) = ReadError(body);
                _lastError = $"撤回失败：HTTP {(int)response.StatusCode}（{errorCode}）{errorMessage}";
                return new WithdrawOutcome(false, 0, 0, _lastError);
            }

            var withdrawn = 0;
            var unknown = 0;
            using (var document = JsonDocument.Parse(body))
            {
                withdrawn = ReadInt(document.RootElement, "withdrawn");
                unknown = ReadInt(document.RootElement, "unknown");
            }

            // 只有真的改标了才算成功：withdrawn=0 说明服务端查不到这条，旧数据仍在，
            // 绝不能把本地置 withdrawn 骗自己。
            if (withdrawn == 0)
            {
                _lastError = $"服务端仍保留该样本（withdrawn=0，unknown={unknown}），撤回未生效，可稍后重试。";
                return new WithdrawOutcome(false, withdrawn, unknown, _lastError);
            }

            var localNote = string.Empty;
            try
            {
                await _store.WithdrawAsync(sampleId, null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // 服务端已经改标：本地失败只能算「待刷新」，不能向用户报「撤回失败」。
                Trace.TraceWarning($"撤回已生效但本地状态同步失败：{exception}");
                localNote = "服务端已撤回，本地状态待刷新。";
            }

            _lastError = string.Empty;
            _observedStates[sampleId] = TrainingUploadState.Withdrawn;
            var message = unknown > 0
                ? $"服务端已标记撤回；另有 {unknown} 条在服务端未找到（可能早已撤回）。{localNote}"
                : $"服务端已把该样本标记为撤回（不再用于训练）。{localNote}";
            return new WithdrawOutcome(true, withdrawn, unknown, message);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            _lastError = $"撤回失败：{Describe(exception)}";
            return new WithdrawOutcome(false, 0, 0, _lastError);
        }
    }

    public void Dispose()
    {
        Stop();
        _passGate.Dispose();
        _wake.Dispose();
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunPassAsync(cancellationToken).ConfigureAwait(false);
                await _wake.WaitAsync(IdleInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                // 循环本身不允许死掉：记下原因后等待下一轮，排队样本保持原状态。
                _lastError = Describe(exception);
                try
                {
                    await Task.Delay(IdleInterval, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RunPassAsync(CancellationToken cancellationToken)
    {
        // 已有轮次在跑就不排队：上传永远不与自身并发，也不拖慢调用方。
        if (!await _passGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var settings = await ReadSettingsAsync(
                requireContributionOn: true, requireCurrentConsent: true, cancellationToken).ConfigureAwait(false);
            if (settings is null)
            {
                return;
            }

            var claims = await _store.ClaimUploadBatchAsync(_batchSize, null, cancellationToken).ConfigureAwait(false);
            if (claims.Count == 0)
            {
                return;
            }

            if (!string.Equals(_registeredSignature, settings.Signature, StringComparison.Ordinal)
                && !await RegisterAsync(settings, cancellationToken).ConfigureAwait(false))
            {
                await MarkAsync(claims, TrainingUploadState.RetryWait, "REGISTER_FAILED", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await SendBatchAsync(settings, claims, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _lastError = Describe(exception);
        }
        finally
        {
            _passGate.Release();
        }
    }

    /// <summary>
    /// 发一批；服务端校验是「全有或全无」，422/413 时把该批拆半重试，
    /// 直到单条仍被拒才把它标 rejected——避免一条违约拖垮整批好样本。
    /// </summary>
    private async Task SendBatchAsync(
        UploadSettings settings,
        IReadOnlyList<TrainingUploadClaim> claims,
        int splitDepth,
        CancellationToken cancellationToken)
    {
        var samples = new JsonArray();
        var wireHashes = new List<string>(claims.Count);
        foreach (var claim in claims)
        {
            var payload = BuildSamplePayload(claim.Sample);
            wireHashes.Add(payload["contentHash"]!.GetValue<string>());
            samples.Add(payload);
        }

        var batch = new JsonObject
        {
            ["schema"] = BatchSchema,
            ["clientVersion"] = NativeVersion.Current,
            ["sentAt"] = FormatUtc(DateTimeOffset.UtcNow),
            ["contributor"] = new JsonObject
            {
                ["callsign"] = settings.Callsign,
                ["publicCallsign"] = settings.PublicCallsign,
                ["consentVersion"] = settings.ConsentVersion
            },
            ["samples"] = samples
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, Combine(settings.Endpoint, "v1/samples:batch"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        // 服务端本版本不读这两个头，但契约要求发；幂等仍由请求体 contentHash 唯一索引保证。
        request.Headers.TryAddWithoutValidation("X-Client-Version", NativeVersion.Current);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", HashBatch(wireHashes));
        request.Content = new StringContent(batch.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            _lastError = $"网络请求失败：{Describe(exception)}";
            await MarkAsync(claims, TrainingUploadState.RetryWait, "NETWORK", cancellationToken).ConfigureAwait(false);
            return;
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var (code, message) = ReadError(body);
                // 50 → 25 → 12 → 6 → 3 → 2 → 1：最多 6 层，必然收敛到单条。
                if (status is 422 or 413 && claims.Count > 1 && splitDepth < MaxSplitDepth)
                {
                    var half = claims.Count / 2;
                    var first = claims.Take(half).ToArray();
                    var second = claims.Skip(half).ToArray();
                    _lastError = $"服务端拒绝了整批（HTTP {status} {code}），已拆批重试：{message}";
                    Trace.TraceWarning(
                        $"训练样本上传整批被拒，拆成 {first.Length}+{second.Length} 条重试：{status} {code}");
                    await SendBatchAsync(settings, first, splitDepth + 1, cancellationToken).ConfigureAwait(false);
                    await SendBatchAsync(settings, second, splitDepth + 1, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await HandleFailureAsync(response, body, claims, cancellationToken).ConfigureAwait(false);
                return;
            }

            await ApplyResultsAsync(body, claims, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleFailureAsync(
        HttpResponseMessage response,
        string body,
        IReadOnlyList<TrainingUploadClaim> claims,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var (code, message) = ReadError(body);
        _lastError = string.IsNullOrWhiteSpace(message)
            ? $"服务端返回 HTTP {status}（{code}）"
            : $"服务端返回 HTTP {status}（{code}）：{message}";

        // 显式白名单：只有数据问题（400/415/422）才把样本判死；
        // 令牌/配置/瞬时问题一律留在队列里重试，避免配置错了就永久丢样本。
        TrainingUploadState state;
        switch (status)
        {
            case 400:
            case 415:
            case 422:
                state = TrainingUploadState.Rejected;
                break;
            case 401:
                _registeredSignature = string.Empty;
                _lastError = "贡献令牌无效，请关闭后重新开启众包贡献。";
                state = TrainingUploadState.RetryWait;
                break;
            case 403:
                _lastError = "该贡献者已被服务端封禁，上传已停止；请联系服务端维护者。";
                state = TrainingUploadState.Blocked;
                break;
            case 413:
                // 单批过大：下一次减半重试，样本不丢。
                _batchSize = Math.Max(1, _batchSize / 2);
                state = TrainingUploadState.RetryWait;
                break;
            default:
                state = TrainingUploadState.RetryWait;
                break;
        }

        if (state != TrainingUploadState.RetryWait)
        {
            message = string.IsNullOrWhiteSpace(message) ? _lastError : message;
        }

        await MarkAsync(claims, state, code, cancellationToken, message).ConfigureAwait(false);
    }

    private async Task ApplyResultsAsync(
        string body,
        IReadOnlyList<TrainingUploadClaim> claims,
        CancellationToken cancellationToken)
    {
        var outcomes = new Dictionary<string, TrainingUploadOutcome>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("results", out var results)
                && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in results.EnumerateArray())
                {
                    var clientSampleId = item.TryGetProperty("clientSampleId", out var idElement)
                        ? idElement.GetString() ?? ""
                        : "";
                    if (clientSampleId.Length == 0)
                    {
                        continue;
                    }

                    var serverStatus = item.TryGetProperty("status", out var statusElement)
                        ? statusElement.GetString() ?? ""
                        : "";
                    outcomes[clientSampleId] = new TrainingUploadOutcome(
                        clientSampleId,
                        MapServerStatus(serverStatus),
                        ReadString(item, "serverSampleId"),
                        ReadString(item, "reasonCode"),
                        ReadString(item, "reason"));
                }
            }
        }
        catch (JsonException exception)
        {
            _lastError = $"上传响应无法解析：{exception.Message}";
            await MarkAsync(claims, TrainingUploadState.RetryWait, "INVALID_RESPONSE", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var failed = false;
        var rejected = 0;
        string rejectedCode = string.Empty;
        foreach (var claim in claims)
        {
            var outcome = outcomes.TryGetValue(claim.Sample.SampleId, out var found)
                ? found
                : new TrainingUploadOutcome(claim.Sample.SampleId, TrainingUploadState.RetryWait,
                    ErrorCode: "MISSING_RESULT");
            if (outcome.Status == TrainingUploadState.RetryWait)
            {
                failed = true;
            }
            else if (outcome.Status is TrainingUploadState.Rejected or TrainingUploadState.Blocked)
            {
                rejected++;
                rejectedCode = outcome.ErrorCode;
            }

            await _store.ApplyUploadResultAsync(outcome, null, cancellationToken).ConfigureAwait(false);
            _observedStates[outcome.SampleId] = outcome.Status;
        }

        if (failed)
        {
            _lastError = "服务端未返回全部样本的处理结论，已留待重试。";
        }
        else if (rejected > 0)
        {
            _lastError = $"服务端驳回 {rejected} 条样本（{rejectedCode}）";
        }
        else
        {
            _batchSize = MaxBatchSamples;
            _lastError = string.Empty;
        }
    }

    private async Task MarkAsync(
        IReadOnlyList<TrainingUploadClaim> claims,
        TrainingUploadState state,
        string errorCode,
        CancellationToken cancellationToken,
        string? error = null)
    {
        var message = error ?? _lastError;
        foreach (var claim in claims)
        {
            await _store.ApplyUploadResultAsync(
                new TrainingUploadOutcome(claim.Sample.SampleId, state, ErrorCode: errorCode, Error: message),
                null,
                cancellationToken).ConfigureAwait(false);
            _observedStates[claim.Sample.SampleId] = state;
        }
    }

    private async Task<bool> RegisterAsync(UploadSettings settings, CancellationToken cancellationToken)
    {
        var register = new JsonObject
        {
            ["schema"] = ContributorSchema,
            ["callsign"] = settings.Callsign,
            ["publicCallsign"] = settings.PublicCallsign,
            ["consentVersion"] = settings.ConsentVersion,
            ["clientVersion"] = NativeVersion.Current
        };

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            Combine(settings.Endpoint, "v1/contributors:register"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        request.Content = new StringContent(register.ToJsonString(), Encoding.UTF8, "application/json");

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                _registeredSignature = settings.Signature;
                // 签名落库：重启后无需为同一署名再注册一次。
                await _store.SetSettingAsync(
                    TrainingSettingsKeys.RegisteredSignature, settings.Signature, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            var (code, message) = ReadError(await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false));
            _registeredSignature = string.Empty;
            _lastError = $"贡献令牌注册失败：HTTP {(int)response.StatusCode}（{code}）{message}";
            return false;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            _lastError = $"贡献令牌注册失败：{Describe(exception)}";
            return false;
        }
    }

    private async Task<UploadSettings?> ReadSettingsAsync(
        bool requireContributionOn,
        bool requireCurrentConsent,
        CancellationToken cancellationToken)
    {
        if (requireContributionOn)
        {
            var enabled = await _store.GetSettingAsync(TrainingSettingsKeys.ContributionEnabled, cancellationToken)
                .ConfigureAwait(false);
            if (!TrainingSettingsKeys.IsOn(enabled))
            {
                return null;
            }
        }

        var endpointText = await _store.GetSettingAsync(TrainingSettingsKeys.Endpoint, cancellationToken)
            .ConfigureAwait(false);
        if (!TryBuildEndpoint(endpointText, out var endpoint))
        {
            return null;
        }

        var token = await _store.GetSettingAsync(TrainingSettingsKeys.Token, cancellationToken).ConfigureAwait(false);
        var consent = await _store.GetSettingAsync(TrainingSettingsKeys.ConsentVersion, cancellationToken)
            .ConfigureAwait(false);
        var trimmedConsent = (consent ?? string.Empty).Trim();
        // 登记/上传要求同意等于现行版本（协议升版后旧同意 "1" 即失效）；
        // 查询贡献状态与撤回不依赖同意版本（撤回端点也不校验 consentVersion），
        // 否则旧同意会挡住用户撤回已上传样本和查看贡献进度。
        if (string.IsNullOrWhiteSpace(token)
            || (requireCurrentConsent
                && !string.Equals(trimmedConsent, TrainingConsentPolicy.CurrentVersion, StringComparison.Ordinal)))
        {
            return null;
        }

        var callsign = await _store.GetSettingAsync(TrainingSettingsKeys.ContributorCallsign, cancellationToken)
            .ConfigureAwait(false);
        var publicCallsign = await _store.GetSettingAsync(TrainingSettingsKeys.PublicCallsign, cancellationToken)
            .ConfigureAwait(false);
        var trimmedCallsign = (callsign ?? string.Empty).Trim();
        return new UploadSettings(
            endpoint,
            token.Trim(),
            trimmedConsent,
            trimmedCallsign,
            trimmedCallsign.Length > 0 && TrainingSettingsKeys.IsOn(publicCallsign));
    }

    /// <summary>上传端点必须是可解析的 https 绝对地址；留空或非法即视为「上传禁用」。</summary>
    internal static bool TryBuildEndpoint(string? raw, out Uri endpoint)
    {
        endpoint = new Uri("https://localhost/");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(parsed.Host))
        {
            return false;
        }

        endpoint = parsed;
        return true;
    }

    private static JsonObject BuildSamplePayload(TrainingSample sample)
    {
        var (safe, noteRedacted) = TrainingPrivacyFilter.RedactForUpload(sample);
        // 整段原文都是敏感信息时打码结果为空：如实声明「没有可上传的原文」，
        // 否则服务端按 validated 契约 §6 判 rawInputAvailable/rawInput 不自洽。
        if (safe.RawInputAvailable && string.IsNullOrWhiteSpace(safe.RawInput))
        {
            safe = safe with { RawInputAvailable = false, RawInput = string.Empty };
        }

        var parsed = new JsonObject();
        foreach (var field in TrainingFieldNames.Ordered)
        {
            var value = safe.Parsed.TryGetValue(field, out var parsedField) ? parsedField : ParseField.Empty;
            var candidates = new JsonArray();
            foreach (var candidate in value.Candidates ?? [])
            {
                candidates.Add(candidate);
            }

            parsed[field] = new JsonObject
            {
                ["value"] = value.Value ?? string.Empty,
                ["source"] = value.Source ?? string.Empty,
                ["confidence"] = double.IsFinite(value.Confidence) ? Math.Clamp(value.Confidence, 0d, 1d) : 0d,
                ["raw"] = value.Raw ?? string.Empty,
                ["candidates"] = candidates
            };
        }

        var final = new JsonObject();
        foreach (var field in TrainingFieldNames.Ordered)
        {
            final[field] = safe.Final.TryGetValue(field, out var value) ? value ?? string.Empty : string.Empty;
        }

        var tokens = new JsonArray();
        foreach (var token in safe.Tokens)
        {
            tokens.Add(token);
        }

        var unmatched = new JsonArray();
        foreach (var token in safe.Unmatched)
        {
            unmatched.Add(token);
        }

        var edits = new JsonArray();
        foreach (var edit in safe.Edits)
        {
            edits.Add(new JsonObject
            {
                ["field"] = edit.Field,
                ["oldValue"] = edit.OldValue,
                ["newValue"] = edit.NewValue,
                ["oldSource"] = edit.OldSource,
                ["newSource"] = edit.NewSource,
                ["appliedAt"] = edit.AppliedAt
            });
        }

        return new JsonObject
        {
            ["schema"] = SampleSchema,
            ["clientSampleId"] = safe.SampleId,
            ["contentHash"] = safe.ContentHash,
            ["createdAt"] = safe.CreatedAt,
            ["confirmed"] = safe.Confirmed,
            ["confirmedAt"] = safe.ConfirmedAt,
            ["origin"] = FormatOrigin(safe.Origin),
            ["inputChannel"] = FormatInputChannel(safe.InputChannel),
            ["parserVersion"] = safe.ParserVersion,
            ["rawInputAvailable"] = safe.RawInputAvailable,
            ["rawInput"] = safe.RawInput,
            ["tokens"] = tokens,
            ["unmatched"] = unmatched,
            ["noteOrigin"] = FormatNoteOrigin(safe.NoteOrigin),
            ["noteRedacted"] = noteRedacted,
            ["parsed"] = parsed,
            ["final"] = final,
            ["changedFields"] = safe.ChangedFields,
            ["edits"] = edits
        };
    }

    private static TrainingUploadState MapServerStatus(string status) => status switch
    {
        "accepted" => TrainingUploadState.Accepted,
        "duplicate" => TrainingUploadState.Duplicate,
        // 契约 §5：被审核驳回的重复上传。
        "sampled_out" => TrainingUploadState.Rejected,
        _ => TrainingUploadState.Rejected
    };

    private static Uri Combine(Uri endpoint, string relativePath)
    {
        var root = endpoint.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return new Uri($"{root}/{relativePath}", UriKind.Absolute);
    }

    private static (string Code, string Message) ReadError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return (ReadString(document.RootElement, "code"), ReadString(document.RootElement, "message"));
        }
        catch (JsonException)
        {
            return ("UNKNOWN", body.Length > 200 ? body[..200] : body);
        }
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed) ? parsed : 0;

    private static string Describe(Exception exception) =>
        exception is TaskCanceledException ? "请求超时" : $"{exception.GetType().Name}: {exception.Message}";

    /// <summary>批次级幂等键：对打码后的 contentHash 序列取 SHA-256（服务端不读，仅满足契约）。</summary>
    private static string HashBatch(IReadOnlyList<string> contentHashes) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001F', contentHashes))))
            .ToLowerInvariant();

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatOrigin(TrainingOrigin value) => value switch
    {
        TrainingOrigin.Rule => "rule",
        TrainingOrigin.Manual => "manual",
        TrainingOrigin.New => "new",
        _ => "manual"
    };

    private static string FormatInputChannel(TrainingInputChannel value) => value switch
    {
        TrainingInputChannel.Keyboard => "keyboard",
        TrainingInputChannel.Speech => "speech",
        TrainingInputChannel.Import => "import",
        _ => "keyboard"
    };

    private static string FormatNoteOrigin(TrainingNoteOrigin value) => value switch
    {
        TrainingNoteOrigin.None => "none",
        TrainingNoteOrigin.Unmatched => "unmatched",
        TrainingNoteOrigin.Manual => "manual",
        _ => "none"
    };

    private sealed record UploadSettings(
        Uri Endpoint,
        string Token,
        string ConsentVersion,
        string Callsign,
        bool PublicCallsign)
    {
        /// <summary>署名签名：服务端只在 register 时更新 callsign/public_callsign，变了就要重注册。</summary>
        internal string Signature => $"{Callsign}|{(PublicCallsign ? "1" : "0")}|{ConsentVersion}";
    }
}
