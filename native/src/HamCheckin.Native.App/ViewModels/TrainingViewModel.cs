using System.Buffers.Text;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Input;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Training;
using HamCheckin.Native.Core.Updates;

namespace HamCheckin.Native.App.ViewModels;

/// <summary>
/// 训练样本的设置、列表、导出与上传接线。采集钩子（提交/字段修正）也在这里：
/// 所有异常只记 <see cref="Trace"/>，绝不影响点名提交。
/// </summary>
public sealed class TrainingViewModel : ObservableObject
{
    internal const string ConsentVersionValue = TrainingConsentPolicy.CurrentVersion;
    private const int PageLimit = 200;
    private static readonly string ParserVersion = $"native-rule/{NativeVersion.Current}";
    private static readonly TimeSpan ContributorStatusInterval = TimeSpan.FromSeconds(60);

    private readonly TrainingDataStore? _store;
    private readonly TrainingUploadService? _upload;
    private readonly Func<long?> _currentSessionId;
    private readonly Dictionary<string, TrainingUploadState> _observedStates = new(StringComparer.Ordinal);

    private bool _captureEnabled;
    private bool _contributionEnabled;
    private string _endpoint = string.Empty;
    private string _contributorCallsign = string.Empty;
    private bool _publicCallsign;
    private string _consentVersion = string.Empty;
    private string _stoppedAt = string.Empty;
    private bool _loading;
    private bool _hasError;
    private int _pendingUpload;
    private int _failedUpload;
    private DateTimeOffset _lastContributorStatusUtc = DateTimeOffset.MinValue;
    private bool _contributorStatusInFlight;
    private TrainingSampleRow? _selectedSample;
    private TrainingSessionOption? _selectedSessionOption;
    private TrainingListOption? _selectedOriginOption;
    private TrainingListOption? _selectedUploadStateOption;
    private bool _onlyUnconfirmed;
    private bool _includeUnconfirmedInExport;
    private string _pageStatus = "训练数据只保存在本机；开启收集后每次提交会写入一条本地样本。";
    private string _listHint = string.Empty;
    private string _statsTotalText = "样本总数 0";
    private string _statsConfirmedText = "已确认 0";
    private string _statsCorrectedText = "纠错数 0";
    private string _statsPendingText = "待上传 0";
    private string _contributionStatusText = "未配置服务地址，上传已禁用";
    private string _contributorStatsText = "个人贡献：不可用（未配置服务地址）";

    public TrainingViewModel(
        TrainingDataStore? store,
        TrainingUploadService? upload,
        Func<long?> currentSessionId)
    {
        _store = store;
        _upload = upload;
        _currentSessionId = currentSessionId ?? throw new ArgumentNullException(nameof(currentSessionId));

        SessionOptions.Add(new TrainingSessionOption(null, "全部场次"));
        OriginOptions.Add(new TrainingListOption(null, "全部来源"));
        OriginOptions.Add(new TrainingListOption("rule", "规则解析"));
        OriginOptions.Add(new TrainingListOption("manual", "人工录入"));
        OriginOptions.Add(new TrainingListOption("new", "人工新建"));
        UploadStateOptions.Add(new TrainingListOption(null, "全部上传状态"));
        UploadStateOptions.Add(new TrainingListOption("not_queued", "未入队"));
        UploadStateOptions.Add(new TrainingListOption("pending", "待上传"));
        UploadStateOptions.Add(new TrainingListOption("accepted", "已通过"));
        UploadStateOptions.Add(new TrainingListOption("duplicate", "重复"));
        UploadStateOptions.Add(new TrainingListOption("rejected", "已驳回"));
        UploadStateOptions.Add(new TrainingListOption("blocked", "已封禁"));
        UploadStateOptions.Add(new TrainingListOption("failed", "上传失败"));
        UploadStateOptions.Add(new TrainingListOption("withdrawn", "已撤回"));
        _selectedSessionOption = SessionOptions[0];
        _selectedOriginOption = OriginOptions[0];
        _selectedUploadStateOption = UploadStateOptions[0];

        RefreshCommand = new AsyncRelayCommand(() => ReloadAsync());
        UploadNowCommand = new AsyncRelayCommand(() => UploadNowAsync());
        RetryFailedCommand = new AsyncRelayCommand(() => RetryFailedAsync());
    }

    public bool CaptureEnabled
    {
        get => _captureEnabled;
        private set
        {
            if (SetProperty(ref _captureEnabled, value))
            {
                OnPropertyChanged(nameof(CanEnableContribution));
                OnPropertyChanged(nameof(CanToggleContribution));
                OnPropertyChanged(nameof(CaptureHintText));
            }
        }
    }

    public bool ContributionEnabled
    {
        get => _contributionEnabled;
        private set
        {
            if (SetProperty(ref _contributionEnabled, value))
            {
                OnPropertyChanged(nameof(CanToggleContribution));
                OnPropertyChanged(nameof(CanWithdrawSelected));
            }
        }
    }

    /// <summary>服务地址原文；留空 = 上传禁用。</summary>
    public string Endpoint
    {
        get => _endpoint;
        set
        {
            if (!SetProperty(ref _endpoint, value ?? string.Empty))
            {
                return;
            }

            OnPropertyChanged(nameof(EndpointError));
            OnPropertyChanged(nameof(CanEnableContribution));
            OnPropertyChanged(nameof(CanToggleContribution));
            OnPropertyChanged(nameof(CanWithdrawSelected));
        }
    }

    public string ContributorCallsign
    {
        get => _contributorCallsign;
        set
        {
            if (!SetProperty(ref _contributorCallsign, value ?? string.Empty))
            {
                return;
            }

            OnPropertyChanged(nameof(CanTogglePublicCallsign));
        }
    }

    public bool PublicCallsign
    {
        get => _publicCallsign;
        private set => SetProperty(ref _publicCallsign, value);
    }

    public bool CanTogglePublicCallsign => ContributorCallsign.Trim().Length > 0;

    public string EndpointError => EndpointStatus(Endpoint);

    public bool CanEnableContribution => CaptureEnabled && EndpointError.Length == 0;

    /// <summary>已开启时永远允许关闭，即使当前配置已不再满足开启条件。</summary>
    public bool CanToggleContribution => ContributionEnabled || CanEnableContribution;

    public string CaptureHintText => CaptureEnabled
        ? "正在本机记录训练样本；关闭后不再新增，已记录的样本可随时导出或删除。"
        : "仅本地保存，可随时关闭，不影响点名。";

    public string PageStatus
    {
        get => _pageStatus;
        private set => SetProperty(ref _pageStatus, value);
    }

    /// <summary>刷新列表进行中；驱动列表区 Loading 遮罩。</summary>
    public bool IsLoading
    {
        get => _loading;
        private set
        {
            if (_loading == value)
            {
                return;
            }

            _loading = value;
            OnPropertyChanged(nameof(IsLoading));
        }
    }

    /// <summary>当前 <see cref="PageStatus"/> 是否为真实失败措辞；驱动 Error 横幅。</summary>
    public bool HasError
    {
        get => _hasError;
        private set => SetProperty(ref _hasError, value);
    }

    public string ListHint
    {
        get => _listHint;
        private set => SetProperty(ref _listHint, value);
    }

    public string ContributionStatusText
    {
        get => _contributionStatusText;
        private set => SetProperty(ref _contributionStatusText, value);
    }

    public string ContributorStatsText
    {
        get => _contributorStatsText;
        private set => SetProperty(ref _contributorStatsText, value);
    }

    public string StatsTotalText
    {
        get => _statsTotalText;
        private set => SetProperty(ref _statsTotalText, value);
    }

    public string StatsConfirmedText
    {
        get => _statsConfirmedText;
        private set => SetProperty(ref _statsConfirmedText, value);
    }

    public string StatsCorrectedText
    {
        get => _statsCorrectedText;
        private set => SetProperty(ref _statsCorrectedText, value);
    }

    public string StatsPendingText
    {
        get => _statsPendingText;
        private set => SetProperty(ref _statsPendingText, value);
    }

    public ObservableCollection<TrainingSampleRow> Samples { get; } = new();

    public ObservableCollection<TrainingSessionOption> SessionOptions { get; } = new();

    public ObservableCollection<TrainingListOption> OriginOptions { get; } = new();

    public ObservableCollection<TrainingListOption> UploadStateOptions { get; } = new();

    public TrainingSampleRow? SelectedSample
    {
        get => _selectedSample;
        set
        {
            if (SetProperty(ref _selectedSample, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(CanWithdrawSelected));
            }
        }
    }

    public TrainingSessionOption? SelectedSessionOption
    {
        get => _selectedSessionOption;
        set => SetProperty(ref _selectedSessionOption, value);
    }

    public TrainingListOption? SelectedOriginOption
    {
        get => _selectedOriginOption;
        set => SetProperty(ref _selectedOriginOption, value);
    }

    public TrainingListOption? SelectedUploadStateOption
    {
        get => _selectedUploadStateOption;
        set => SetProperty(ref _selectedUploadStateOption, value);
    }

    /// <summary>列表筛选：只看未确认样本（未确认样本永远不使用「已确认」标签）。</summary>
    public bool OnlyUnconfirmed
    {
        get => _onlyUnconfirmed;
        set => SetProperty(ref _onlyUnconfirmed, value);
    }

    /// <summary>导出是否包含未确认样本（契约 §3 默认只导已确认）。</summary>
    public bool IncludeUnconfirmedInExport
    {
        get => _includeUnconfirmedInExport;
        set => SetProperty(ref _includeUnconfirmedInExport, value);
    }

    public bool HasSamples => Samples.Count > 0;

    public bool HasSelection => SelectedSample is not null;

    /// <summary>只有服务端已接受/判为重复、且贡献与端点仍有效的样本才能撤回。</summary>
    public bool CanWithdrawSelected =>
        SelectedSample?.UploadStateKey is "accepted" or "duplicate"
        && ContributionEnabled
        && Endpoint.Trim().Length > 0
        && EndpointError.Length == 0;

    public bool IsEmpty => !HasSamples;

    /// <summary>有 failed 行才允许点「重试失败项」。</summary>
    public bool HasFailedSamples => _failedUpload > 0;

    public string EmptyStateText => _store is null
        ? "预览模式：不读取训练数据。"
        : "还没有训练样本。开启「训练数据收集」后，每次提交点名都会写入一条本地样本。";

    public ICommand RefreshCommand { get; }

    public ICommand UploadNowCommand { get; }

    public ICommand RetryFailedCommand { get; }

    /// <summary>启动时读一次设置与统计；<c>RecoverStaleUploadsAsync</c> 由 MainViewModel 在初始化时调用。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            PageStatus = "预览模式：不读写训练数据。";
            HasError = false;
            return;
        }

        try
        {
            _captureEnabled = TrainingSettingsKeys.IsOn(
                await _store.GetSettingAsync(TrainingSettingsKeys.CaptureEnabled, cancellationToken)
                    .ConfigureAwait(true));
            _contributionEnabled = TrainingSettingsKeys.IsOn(
                await _store.GetSettingAsync(TrainingSettingsKeys.ContributionEnabled, cancellationToken)
                    .ConfigureAwait(true));
            var savedEndpoint = await _store.GetSettingAsync(TrainingSettingsKeys.Endpoint, cancellationToken)
                .ConfigureAwait(true) ?? string.Empty;
            var endpointTouched = await _store
                .GetSettingAsync(TrainingSettingsKeys.EndpointTouched, cancellationToken)
                .ConfigureAwait(true) ?? string.Empty;
            // 未显式改过地址时用默认服务；显式清空后保持为空（= 禁用上传）。
            _endpoint = !string.IsNullOrWhiteSpace(savedEndpoint) || endpointTouched == "1"
                ? savedEndpoint
                : TrainingServiceDefaults.DefaultEndpoint;
            _contributorCallsign = await _store
                .GetSettingAsync(TrainingSettingsKeys.ContributorCallsign, cancellationToken)
                .ConfigureAwait(true) ?? string.Empty;
            _publicCallsign = TrainingSettingsKeys.IsOn(
                await _store.GetSettingAsync(TrainingSettingsKeys.PublicCallsign, cancellationToken)
                    .ConfigureAwait(true));
            // 存储值统一 Trim 后再比较，与上传侧（TrainingUploadService）校验一致。
            _consentVersion = (await _store.GetSettingAsync(TrainingSettingsKeys.ConsentVersion, cancellationToken)
                .ConfigureAwait(true) ?? string.Empty).Trim();
            _stoppedAt = await _store.GetSettingAsync(TrainingSettingsKeys.StoppedAt, cancellationToken)
                .ConfigureAwait(true) ?? string.Empty;

            // 协议升版后旧同意在启动时即失效：停止贡献并清空待上传队列、关闭采集，
            // 让随后的 MainViewModel 看到 ContributionEnabled=false 而不启动上传。
            var consentExpired = !string.Equals(_consentVersion, ConsentVersionValue, StringComparison.Ordinal);
            var pauseFailed = false;
            if (consentExpired && _contributionEnabled)
            {
                await PauseContributionAsync(cancellationToken).ConfigureAwait(true);
                pauseFailed = HasError;
            }

            if (consentExpired && _captureEnabled)
            {
                await _store.SetSettingAsync(TrainingSettingsKeys.CaptureEnabled, "0", cancellationToken)
                    .ConfigureAwait(true);
                _captureEnabled = false;
            }

            RaiseSettingsChanged();
            await ReloadAsync(cancellationToken).ConfigureAwait(true);
            if (consentExpired && !pauseFailed)
            {
                // 首次运行（从未同意）与旧版本同意分开提示：首次用户没有「协议已更新」可言。
                PageStatus = _consentVersion.Length == 0
                    ? "请阅读并同意《用户隐私协议》后再开启训练数据收集与众包贡献。"
                    : "隐私协议已更新，请重新确认后再开启训练数据收集与众包贡献。";
                HasError = false;
            }
            else if (pauseFailed)
            {
                // 暂停失败不能被随后的 Reload 成功状态掩盖。
                HasError = true;
            }
        }
        catch (Exception exception)
        {
            Fail($"训练数据状态读取失败：{exception.Message}");
            Trace.TraceWarning($"训练数据状态读取失败：{exception}");
        }
    }

    /// <summary>同意当前版本隐私协议后才允许开启收集/贡献；旧版本同意记录需要重新确认。</summary>
    public bool RequiresConsent => !string.Equals(_consentVersion, ConsentVersionValue, StringComparison.Ordinal);

    /// <summary>
    /// 记录当前隐私协议版本与同意时间（调用方已展示完整协议并由用户点击同意）。
    /// 返回是否真的写库成功：调用方必须据此决定是否继续开启采集/贡献。
    /// </summary>
    public async Task<bool> AcceptConsentAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            PageStatus = "预览模式：不读写训练数据。";
            HasError = false;
            return false;
        }

        try
        {
            // 版本写入放在最后：两步任一步失败都不能留下「有版本无时间」的已同意假象。
            await _store.SetSettingAsync(
                TrainingSettingsKeys.ConsentedAt, FormatUtc(DateTimeOffset.UtcNow), cancellationToken)
                .ConfigureAwait(true);
            await _store.SetSettingAsync(
                TrainingSettingsKeys.ConsentVersion, ConsentVersionValue, cancellationToken).ConfigureAwait(true);
            _consentVersion = ConsentVersionValue;
            OnPropertyChanged(nameof(RequiresConsent));
            return true;
        }
        catch (Exception exception)
        {
            Fail($"隐私协议确认保存失败：{exception.Message}");
            Trace.TraceWarning($"隐私协议确认保存失败：{exception}");
            return false;
        }
    }

    private void RaiseSettingsChanged()
    {
        OnPropertyChanged(nameof(RequiresConsent));
        OnPropertyChanged(nameof(CaptureEnabled));
        OnPropertyChanged(nameof(ContributionEnabled));
        OnPropertyChanged(nameof(Endpoint));
        OnPropertyChanged(nameof(ContributorCallsign));
        OnPropertyChanged(nameof(PublicCallsign));
        OnPropertyChanged(nameof(EndpointError));
        OnPropertyChanged(nameof(CanEnableContribution));
        OnPropertyChanged(nameof(CanToggleContribution));
        OnPropertyChanged(nameof(CanTogglePublicCallsign));
        OnPropertyChanged(nameof(CaptureHintText));
    }

    public async Task ApplyCaptureAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            PageStatus = "预览模式：不读写训练数据。";
            HasError = false;
            return;
        }

        if (enabled && RequiresConsent)
        {
            // 兜底：只有同意已写入当前版本，才允许开启采集；失败文案保持不动。
            PageStatus = "请先同意隐私协议，再开启训练数据收集。";
            HasError = false;
            return;
        }

        try
        {
            await _store.SetSettingAsync(
                TrainingSettingsKeys.CaptureEnabled,
                TrainingSettingsKeys.ToStoreValue(enabled),
                cancellationToken).ConfigureAwait(true);
            CaptureEnabled = enabled;
            PageStatus = enabled ? "训练数据收集已开启，样本只保存在本机。" : "训练数据收集已关闭。";
            HasError = false;
            if (!enabled && ContributionEnabled)
            {
                // 不再采集就没有新样本可贡献；同时清空待上传队列，避免继续上传。
                await PauseContributionAsync(cancellationToken).ConfigureAwait(true);
                PageStatus = "训练数据收集已关闭，众包贡献已随之暂停。";
                HasError = false;
            }

            UpdateContributionStatus();
        }
        catch (Exception exception)
        {
            Fail($"训练数据收集开关保存失败：{exception.Message}");
            Trace.TraceWarning($"训练数据收集开关保存失败：{exception}");
        }
    }

    /// <summary>开启贡献（调用方已弹过隐私确认框）。返回是否真的开启。</summary>
    public async Task<bool> EnableContributionAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            PageStatus = "预览模式：不读写训练数据。";
            HasError = false;
            return false;
        }

        if (!CaptureEnabled)
        {
            PageStatus = "请先开启「训练数据收集」，再开启众包贡献。";
            HasError = false;
            return false;
        }

        if (EndpointError.Length > 0)
        {
            PageStatus = EndpointError;
            HasError = false;
            return false;
        }

        if (RequiresConsent)
        {
            // 同意只由 AcceptConsentAsync（弹窗路径）写入，这里不再代写。
            PageStatus = "请先同意隐私协议，再开启众包贡献。";
            HasError = false;
            return false;
        }

        try
        {
            var token = await _store.GetSettingAsync(TrainingSettingsKeys.Token, cancellationToken)
                .ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(token))
            {
                // 令牌只在本机生成后上行；客户端不内置任何管理密钥。
                await _store.SetSettingAsync(
                    TrainingSettingsKeys.Token, CreateContributorToken(), cancellationToken).ConfigureAwait(true);
            }

            await _store.SetSettingAsync(
                TrainingSettingsKeys.Endpoint, Endpoint.Trim(), cancellationToken).ConfigureAwait(true);
            await _store.SetSettingAsync(
                TrainingSettingsKeys.ContributorCallsign,
                ContributorCallsign.Trim(),
                cancellationToken).ConfigureAwait(true);
            await _store.SetSettingAsync(
                TrainingSettingsKeys.PublicCallsign,
                TrainingSettingsKeys.ToStoreValue(PublicCallsign && CanTogglePublicCallsign),
                cancellationToken).ConfigureAwait(true);
            await _store.SetSettingAsync(
                TrainingSettingsKeys.ContributionEnabled, "1", cancellationToken).ConfigureAwait(true);
            await _store.SetSettingAsync(TrainingSettingsKeys.StoppedAt, string.Empty, cancellationToken)
                .ConfigureAwait(true);

            ContributionEnabled = true;
            _stoppedAt = string.Empty;
            _upload?.Start();
            _upload?.Signal();
            PageStatus = "众包贡献已开启：已确认样本将在后台上传，可随时暂停或撤回。";
            HasError = false;
            UpdateContributionStatus();
            StartContributorStatusRefresh(cancellationToken);
            return true;
        }
        catch (Exception exception)
        {
            Fail($"开启众包贡献失败：{exception.Message}");
            Trace.TraceWarning($"开启众包贡献失败：{exception}");
            return false;
        }
    }

    /// <summary>暂停贡献：关开关、清空待上传队列；已上传的样本不受影响。</summary>
    public async Task PauseContributionAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            return;
        }

        try
        {
            await _store.SetSettingAsync(
                TrainingSettingsKeys.ContributionEnabled, "0", cancellationToken).ConfigureAwait(true);
            _stoppedAt = FormatUtc(DateTimeOffset.UtcNow);
            await _store.SetSettingAsync(TrainingSettingsKeys.StoppedAt, _stoppedAt, cancellationToken)
                .ConfigureAwait(true);
            await _store.PauseContributionAsync(cancellationToken).ConfigureAwait(true);
            ContributionEnabled = false;
            // 队列已被清空：观察记账必须一起丢弃，否则列表仍显示「待上传」。
            _observedStates.Clear();
            _upload?.ClearObservedStates();
            _upload?.Stop();
            PageStatus = "众包贡献已暂停：待上传队列已清空，未上传的样本仍在本机。";
            HasError = false;
            UpdateContributionStatus();
            await ReloadAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            Fail($"暂停众包贡献失败：{exception.Message}");
            Trace.TraceWarning($"暂停众包贡献失败：{exception}");
        }
    }

    public async Task ApplyEndpointAsync(CancellationToken cancellationToken = default)
    {
        // 留空是合法输入（= 禁用上传），只有非空且不合法的地址才拒绝保存。
        if (_store is null || (Endpoint.Trim().Length > 0 && EndpointError.Length > 0))
        {
            return;
        }

        try
        {
            await _store.SetSettingAsync(
                TrainingSettingsKeys.Endpoint, Endpoint.Trim(), cancellationToken).ConfigureAwait(true);
            await _store.SetSettingAsync(
                TrainingSettingsKeys.EndpointTouched, "1", cancellationToken).ConfigureAwait(true);
            PageStatus = Endpoint.Trim().Length == 0 ? "服务地址已清空，上传已禁用。" : "服务地址已保存。";
            HasError = false;
            UpdateContributionStatus();
        }
        catch (Exception exception)
        {
            Fail($"服务地址保存失败：{exception.Message}");
        }
    }

    public async Task ApplyContributorCallsignAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            return;
        }

        try
        {
            await _store.SetSettingAsync(
                TrainingSettingsKeys.ContributorCallsign,
                ContributorCallsign.Trim(),
                cancellationToken).ConfigureAwait(true);
            if (!CanTogglePublicCallsign && PublicCallsign)
            {
                await _store.SetSettingAsync(
                    TrainingSettingsKeys.PublicCallsign, "0", cancellationToken).ConfigureAwait(true);
                PublicCallsign = false;
            }
            HasError = false;
        }
        catch (Exception exception)
        {
            Fail($"贡献者呼号保存失败：{exception.Message}");
        }
    }

    public async Task ApplyPublicCallsignAsync(bool value, CancellationToken cancellationToken = default)
    {
        if (_store is null || (value && !CanTogglePublicCallsign))
        {
            return;
        }

        try
        {
            await _store.SetSettingAsync(
                TrainingSettingsKeys.PublicCallsign,
                TrainingSettingsKeys.ToStoreValue(value),
                cancellationToken).ConfigureAwait(true);
            PublicCallsign = value;
            HasError = false;
        }
        catch (Exception exception)
        {
            Fail($"公开呼号设置保存失败：{exception.Message}");
        }
    }

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            PageStatus = "预览模式：不读写训练数据。";
            HasError = false;
            return;
        }

        if (_loading)
        {
            return;
        }

        IsLoading = true;
        try
        {
            var statistics = await _store.GetStatisticsAsync(cancellationToken).ConfigureAwait(true);
            var sessions = await _store.GetSessionSummariesAsync(cancellationToken).ConfigureAwait(true);
            RebuildSessionOptions(sessions);
            ApplyStatistics(statistics);

            var samples = await _store.QuerySamplesAsync(
                new TrainingSampleFilter
                {
                    SessionId = SelectedSessionOption?.SessionId,
                    Origin = ParseOrigin(SelectedOriginOption?.Value),
                    IncludeUnconfirmed = true,
                    Limit = PageLimit
                },
                cancellationToken).ConfigureAwait(true);

            var uploadFilter = SelectedUploadStateOption?.Value;
            var aggregateHasQueue = HasAnyQueueState(statistics);
            Samples.Clear();
            foreach (var sample in samples)
            {
                if (OnlyUnconfirmed && sample.Confirmed)
                {
                    continue;
                }

                var row = ToRow(sample, aggregateHasQueue);
                if (uploadFilter is not null
                    && !string.Equals(row.UploadStateKey, uploadFilter, StringComparison.Ordinal))
                {
                    continue;
                }

                Samples.Add(row);
            }

            SelectedSample = null;
            OnPropertyChanged(nameof(HasSamples));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(EmptyStateText));
            ListHint = samples.Count >= PageLimit
                ? $"按创建时间升序显示前 {PageLimit} 条；更早的样本请先缩小场次或来源筛选。"
                : string.Empty;
            UpdateContributionStatus();
            StartContributorStatusRefresh(cancellationToken);
            HasError = false;
        }
        catch (Exception exception)
        {
            Fail($"训练数据读取失败：{exception.Message}");
            Trace.TraceWarning($"训练数据读取失败：{exception}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>导出 JSONL；<paramref name="currentSessionOnly"/> 为 true 时只导当前场次。</summary>
    public async Task<int> ExportAsync(
        string path,
        bool currentSessionOnly,
        CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            PageStatus = "预览模式：不读写训练数据。";
            HasError = false;
            return 0;
        }

        var sessionId = currentSessionOnly
            ? _currentSessionId() ?? SelectedSessionOption?.SessionId
            : SelectedSessionOption?.SessionId;
        if (currentSessionOnly && sessionId is null)
        {
            PageStatus = "当前没有打开任何场次，无法按场次导出。";
            HasError = false;
            return 0;
        }

        var filter = new TrainingSampleFilter
        {
            SessionId = sessionId,
            Origin = currentSessionOnly ? null : ParseOrigin(SelectedOriginOption?.Value),
            IncludeUnconfirmed = IncludeUnconfirmedInExport
        };

        try
        {
            var samples = await _store.QuerySamplesAsync(filter, cancellationToken).ConfigureAwait(true);
            await using var stream = new FileStream(
                path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            var lines = await TrainingJsonlExporter.ExportAsync(stream, samples, cancellationToken)
                .ConfigureAwait(true);
            PageStatus = currentSessionOnly
                ? $"已按当前场次导出 {lines} 条样本到 {Path.GetFileName(path)}。"
                : $"已导出 {lines} 条样本到 {Path.GetFileName(path)}。";
            HasError = false;
            return lines;
        }
        catch (Exception exception)
        {
            Fail($"导出失败：{exception.Message}");
            Trace.TraceWarning($"训练样本导出失败：{exception}");
            return 0;
        }
    }

    public async Task<bool> DeleteSelectedAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null || SelectedSample is null)
        {
            return false;
        }

        var sampleId = SelectedSample.Sample.SampleId;
        try
        {
            var deleted = await _store.DeleteSampleAsync(sampleId, cancellationToken).ConfigureAwait(true);
            PageStatus = deleted ? "已删除 1 条训练样本；点名记录未受影响。" : "该样本已不存在。";
            HasError = false;
            await ReloadAsync(cancellationToken).ConfigureAwait(true);
            return deleted;
        }
        catch (Exception exception)
        {
            Fail($"删除训练样本失败：{exception.Message}");
            return false;
        }
    }

    /// <summary>清空所有训练样本（调用方已做二次确认）。</summary>
    public async Task<int> ClearAllAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            return 0;
        }

        try
        {
            var removed = await _store.ClearSamplesAsync(cancellationToken).ConfigureAwait(true);
            _observedStates.Clear();
            PageStatus = $"已清空 {removed} 条训练样本；点名记录未受影响。";
            HasError = false;
            await ReloadAsync(cancellationToken).ConfigureAwait(true);
            return removed;
        }
        catch (Exception exception)
        {
            Fail($"清空训练样本失败：{exception.Message}");
            return 0;
        }
    }

    public async Task UploadNowAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null || _upload is null)
        {
            PageStatus = "预览模式：不发起上传。";
            HasError = false;
            return;
        }

        if (!ContributionEnabled)
        {
            PageStatus = "众包贡献未开启，已跳过上传。";
            HasError = false;
            return;
        }

        try
        {
            PageStatus = "正在上传队列中的样本…";
            HasError = false;
            await _upload.UploadNowAsync(cancellationToken).ConfigureAwait(true);
            await ReloadAsync(cancellationToken).ConfigureAwait(true);
            PageStatus = _upload.LastError.Length == 0
                ? "上传完成：队列中的样本都已处理。"
                : $"上传未全部完成：{_upload.LastError}";
            HasError = _upload.LastError.Length != 0;
        }
        catch (Exception exception)
        {
            Fail($"上传失败：{exception.Message}");
            Trace.TraceWarning($"训练样本上传失败：{exception}");
        }
    }

    /// <summary>编辑弹窗保存：按 <see cref="TrainingSample.SampleId"/> 覆盖，并为每个变化字段记一条修正。</summary>
    public async Task<bool> ApplySampleEditAsync(
        IReadOnlyDictionary<string, string> newFinal,
        CancellationToken cancellationToken = default)
    {
        if (_store is null || SelectedSample is null)
        {
            return false;
        }

        var sample = SelectedSample.Sample;
        var appliedAt = FormatUtc(DateTimeOffset.UtcNow);
        var final = new Dictionary<string, string>(sample.Final, StringComparer.Ordinal);
        var edits = new List<TrainingFieldEdit>(sample.Edits);
        foreach (var field in TrainingFieldNames.Ordered)
        {
            if (!newFinal.TryGetValue(field, out var next))
            {
                continue;
            }

            var previous = sample.Final.TryGetValue(field, out var value) ? value ?? string.Empty : string.Empty;
            next ??= string.Empty;
            if (string.Equals(previous, next, StringComparison.Ordinal))
            {
                continue;
            }

            final[field] = next;
            edits.Add(new TrainingFieldEdit(
                field, previous, next, TrainingEditOrigin.Manual, appliedAt: appliedAt));
        }

        if (edits.Count == sample.Edits.Count)
        {
            PageStatus = "没有字段变化，未写入修正记录。";
            HasError = false;
            return false;
        }

        try
        {
            await _store.AddSampleAsync(sample with { Final = final, Edits = edits }, cancellationToken)
                .ConfigureAwait(true);
            PageStatus = "样本已更新，字段修正已记入本地样本。";
            HasError = false;
            // 内容变了：贡献开启时按新内容重新排队，并作废旧的「已通过」观察态。
            var contributionOn = TrainingSettingsKeys.IsOn(
                await _store.GetSettingAsync(TrainingSettingsKeys.ContributionEnabled, cancellationToken)
                    .ConfigureAwait(true));
            if (contributionOn)
            {
                await _store.EnqueueForUploadAsync(sample.SampleId, null, cancellationToken).ConfigureAwait(true);
                _upload?.ForgetObservedState(sample.SampleId);
                _observedStates[sample.SampleId] = TrainingUploadState.Queued;
                _upload?.Signal();
                PageStatus = "样本已更新并重新排队上传，旧的服务端样本需手动撤回。";
            }

            await ReloadAsync(cancellationToken).ConfigureAwait(true);
            return true;
        }
        catch (Exception exception)
        {
            Fail($"保存样本修正失败：{exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// 提交成功后写入一条已确认样本（契约 §2/§5）。任何异常只记 Trace：
    /// 点名已经落库，训练数据采集不得改变提交结果、也不得抛回 UI 线程。
    /// </summary>
    public async Task CaptureSubmittedAsync(
        SessionInfo session,
        CheckinEntry row,
        string draftText,
        ParseResult parsed)
    {
        if (_store is null)
        {
            return;
        }

        try
        {
            var captureEnabled = TrainingSettingsKeys.IsOn(
                await _store.GetSettingAsync(TrainingSettingsKeys.CaptureEnabled).ConfigureAwait(true));
            if (!captureEnabled)
            {
                return;
            }

            var sample = BuildSubmittedSample(session, row, draftText, parsed);
            await _store.AddSampleAsync(sample).ConfigureAwait(true);
            var contributionOn = TrainingSettingsKeys.IsOn(
                await _store.GetSettingAsync(TrainingSettingsKeys.ContributionEnabled).ConfigureAwait(true));
            if (contributionOn)
            {
                await _store.EnqueueForUploadAsync(sample.SampleId).ConfigureAwait(true);
                _observedStates[sample.SampleId] = TrainingUploadState.Queued;
                _upload?.Signal();
            }
            else
            {
                _observedStates[sample.SampleId] = TrainingUploadState.NotQueued;
            }
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"训练样本采集失败（点名记录不受影响）：{exception}");
        }
    }

    /// <summary>字段修正成功后同步训练样本的 final/edits；找不到样本或失败只记 Trace。</summary>
    public async Task RecordFieldEditAsync(
        CheckinEntry updated,
        FieldKind field,
        string oldValue,
        CancellationToken cancellationToken = default)
    {
        if (_store is null || !TryMapField(field, out var fieldName))
        {
            return;
        }

        try
        {
            // 按 checkinId 直查：场次样本超过分页上限时扫描会漏掉最新那条纠错。
            var sample = updated.Id > 0
                ? await _store.GetSampleByCheckinAsync(updated.Id, cancellationToken).ConfigureAwait(true)
                : null;
            if (sample is null)
            {
                return;
            }

            var newValue = FieldValue(updated, field);
            if (string.Equals(newValue, oldValue, StringComparison.Ordinal))
            {
                return;
            }

            var final = new Dictionary<string, string>(sample.Final, StringComparer.Ordinal)
            {
                [fieldName] = newValue
            };
            var edits = new List<TrainingFieldEdit>(sample.Edits)
            {
                new TrainingFieldEdit(
                    fieldName,
                    oldValue,
                    newValue,
                    TrainingEditOrigin.Manual,
                    appliedAt: FormatUtc(DateTimeOffset.UtcNow))
            };

            await _store.AddSampleAsync(sample with { Final = final, Edits = edits }, cancellationToken)
                .ConfigureAwait(true);
            var contributionOn = TrainingSettingsKeys.IsOn(
                await _store.GetSettingAsync(TrainingSettingsKeys.ContributionEnabled, cancellationToken)
                    .ConfigureAwait(true));
            if (contributionOn)
            {
                // final 变了 → contentHash 变了，按新内容重新排队；旧结论作废。
                await _store.EnqueueForUploadAsync(sample.SampleId, null, cancellationToken).ConfigureAwait(true);
                _upload?.ForgetObservedState(sample.SampleId);
                _observedStates[sample.SampleId] = TrainingUploadState.Queued;
                _upload?.Signal();
            }
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"训练样本字段修正同步失败（点名记录不受影响）：{exception}");
        }
    }

    private static TrainingSample BuildSubmittedSample(
        SessionInfo session,
        CheckinEntry row,
        string draftText,
        ParseResult parsed)
    {
        // rawInputAvailable 只反映「当时草稿是否非空」：绝不用最终记录反填原文。
        var rawInputAvailable = !string.IsNullOrWhiteSpace(draftText);
        var unmatchedText = (row.Unmatched ?? string.Empty).Trim();
        // 当前提交路径恒为 rule（能提交就说明规则解析出了呼号）；
        // manual = 无原文的人工录入、new = 有原文但规则全空后人工新建，预留给导入/语音链路。
        var origin = rawInputAvailable && !string.IsNullOrWhiteSpace(parsed.Callsign.Value)
            ? TrainingOrigin.Rule
            : rawInputAvailable ? TrainingOrigin.New : TrainingOrigin.Manual;
        var parsedFields = new Dictionary<string, ParseField>(StringComparer.Ordinal)
        {
            [TrainingFieldNames.Callsign] = parsed.Callsign,
            [TrainingFieldNames.Qth] = parsed.Qth,
            [TrainingFieldNames.Device] = parsed.Device,
            [TrainingFieldNames.Antenna] = parsed.Antenna,
            [TrainingFieldNames.Power] = parsed.Power,
            [TrainingFieldNames.Signal] = parsed.Signal,
            // 服务端 validate.js 明确要求 parsed.note 恒为空：备注只存在于 final.note，
            // 规则引擎没有 note 概念（契约 §2）。
            [TrainingFieldNames.Note] = ParseField.Empty
        };
        var final = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TrainingFieldNames.Callsign] = row.Callsign,
            [TrainingFieldNames.Qth] = row.Qth,
            [TrainingFieldNames.Device] = row.Device,
            [TrainingFieldNames.Antenna] = row.Antenna,
            [TrainingFieldNames.Power] = row.Power,
            [TrainingFieldNames.Signal] = row.Signal,
            [TrainingFieldNames.Note] = unmatchedText
        };
        var now = FormatUtc(DateTimeOffset.UtcNow);

        return new TrainingSample(
            Guid.NewGuid().ToString("N"),
            session.Id,
            row.Id,
            now,
            origin,
            confirmed: true,
            rawInputAvailable,
            rawInputAvailable ? draftText : string.Empty,
            TrainingInputChannel.Keyboard,
            parsed.Tokens,
            parsed.Unmatched,
            ParserVersion,
            unmatchedText.Length > 0 ? TrainingNoteOrigin.Unmatched : TrainingNoteOrigin.None,
            parsedFields,
            final,
            confirmedAt: now);
    }

    private void ApplyStatistics(TrainingStatistics statistics)
    {
        StatsTotalText = $"样本总数 {statistics.TotalSamples}";
        StatsConfirmedText = $"已确认 {statistics.ConfirmedSamples}";
        StatsCorrectedText = $"纠错数 {statistics.CorrectedSamples}";
        _pendingUpload = Count(statistics, TrainingUploadState.Queued)
            + Count(statistics, TrainingUploadState.Uploading)
            + Count(statistics, TrainingUploadState.RetryWait);
        StatsPendingText = $"待上传 {_pendingUpload}";
        _failedUpload = Count(statistics, TrainingUploadState.Failed);
        OnPropertyChanged(nameof(HasFailedSamples));
    }

    private static int Count(TrainingStatistics statistics, TrainingUploadState state) =>
        statistics.ByUploadState.TryGetValue(state, out var value) ? value : 0;

    private static bool HasAnyQueueState(TrainingStatistics statistics) =>
        statistics.ByUploadState.Any(pair => pair.Key != TrainingUploadState.NotQueued && pair.Value > 0);

    private TrainingSampleRow ToRow(TrainingSample sample, bool aggregateHasQueue)
    {
        // 逐条上传状态不在本地样本表内：只认本次运行观察到的状态；
        // 队列整体为空时「未入队」才可断言，否则如实写「未知」。
        // 服务端结论（本次运行观察到）优先；其次本地采集/入队时记的状态；
        // 队列整体为空时才可断言「未入队」，否则如实「未知」。
        var state = _upload is not null && _upload.TryGetObservedState(sample.SampleId, out var fromServer)
            ? fromServer
            : _observedStates.TryGetValue(sample.SampleId, out var observed)
                ? observed
                : aggregateHasQueue ? (TrainingUploadState?)null : TrainingUploadState.NotQueued;
        var callsign = FinalValue(sample, TrainingFieldNames.Callsign);
        if (callsign.Length == 0 && sample.Parsed.TryGetValue(TrainingFieldNames.Callsign, out var parsedCallsign))
        {
            callsign = parsedCallsign.Value ?? string.Empty;
        }

        return new TrainingSampleRow(
            sample,
            DisplayTime(sample.CreatedAt),
            callsign,
            FinalValue(sample, TrainingFieldNames.Device),
            FinalValue(sample, TrainingFieldNames.Qth),
            OriginLabel(sample.Origin),
            sample.Confirmed ? "已确认" : "未确认",
            state is null ? "unknown" : UploadStateKey(state.Value),
            state is null ? "未知" : UploadStateLabel(state.Value));
    }

    private static string FinalValue(TrainingSample sample, string field) =>
        sample.Final.TryGetValue(field, out var value) ? value ?? string.Empty : string.Empty;

    private static string DisplayTime(string createdAt) =>
        DateTimeOffset.TryParse(
            createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : createdAt;

    private static string OriginLabel(TrainingOrigin origin) => origin switch
    {
        TrainingOrigin.Rule => "规则",
        TrainingOrigin.Manual => "人工",
        TrainingOrigin.New => "新增",
        _ => "未知"
    };

    private static string UploadStateKey(TrainingUploadState state) => state switch
    {
        TrainingUploadState.Queued or TrainingUploadState.Uploading or TrainingUploadState.RetryWait => "pending",
        TrainingUploadState.Accepted => "accepted",
        TrainingUploadState.Duplicate => "duplicate",
        TrainingUploadState.Rejected => "rejected",
        TrainingUploadState.Blocked => "blocked",
        TrainingUploadState.Failed => "failed",
        TrainingUploadState.Withdrawn => "withdrawn",
        _ => "not_queued"
    };

    private static string UploadStateLabel(TrainingUploadState state) => state switch
    {
        TrainingUploadState.NotQueued => "未入队",
        TrainingUploadState.Queued => "待上传",
        TrainingUploadState.Uploading => "上传中",
        TrainingUploadState.RetryWait => "等待重试",
        TrainingUploadState.Accepted => "已通过",
        TrainingUploadState.Duplicate => "重复",
        TrainingUploadState.Rejected => "已驳回",
        TrainingUploadState.Blocked => "已封禁",
        TrainingUploadState.Withdrawn => "已撤回",
        TrainingUploadState.Failed => "上传失败",
        _ => "未知"
    };

    private static TrainingOrigin? ParseOrigin(string? value) => value switch
    {
        "rule" => TrainingOrigin.Rule,
        "manual" => TrainingOrigin.Manual,
        "new" => TrainingOrigin.New,
        _ => null
    };

    private void RebuildSessionOptions(IReadOnlyList<TrainingSessionSummary> sessions)
    {
        var previous = SelectedSessionOption?.SessionId;
        SessionOptions.Clear();
        SessionOptions.Add(new TrainingSessionOption(null, "全部场次"));
        foreach (var session in sessions)
        {
            SessionOptions.Add(new TrainingSessionOption(
                session.SessionId,
                $"场次 #{session.SessionId} · {session.SampleCount} 条样本"));
        }

        SelectedSessionOption = SessionOptions.FirstOrDefault(option => option.SessionId == previous)
            ?? SessionOptions[0];

        // #355：Clear() 已抹除 ComboBox 选择；重建的新选项若与旧值 record-equal，
        // SetProperty 等值判定会吞掉通知，选择框保持空白。无条件再通知一次，
        // 让 TwoWay 绑定重读当前实例（若已通知过则为无害的重复读取）。
        OnPropertyChanged(nameof(SelectedSessionOption));
    }

    private void UpdateContributionStatus()
    {
        var parts = new List<string>();
        if (Endpoint.Trim().Length == 0)
        {
            parts.Add("未配置服务地址，上传已禁用");
        }
        else if (EndpointError.Length > 0)
        {
            parts.Add(EndpointError);
        }

        parts.Add(ContributionEnabled ? "众包贡献已开启" : "众包贡献已关闭");
        parts.Add($"待上传 {_pendingUpload} 条");
        if (_upload is { } upload && upload.LastError.Length > 0)
        {
            parts.Add($"上次错误：{upload.LastError}");
        }

        if (!ContributionEnabled && _stoppedAt.Length > 0)
        {
            parts.Add("已暂停");
        }

        ContributionStatusText = string.Join(" · ", parts);
    }

    /// <summary>个人贡献进度走网络：后台刷新，绝不让页面刷新等它，且 60 秒内不重复请求。</summary>
    private void StartContributorStatusRefresh(CancellationToken cancellationToken)
    {
        if (_contributorStatusInFlight
            || DateTimeOffset.UtcNow - _lastContributorStatusUtc < ContributorStatusInterval)
        {
            return;
        }

        _contributorStatusInFlight = true;
        _lastContributorStatusUtc = DateTimeOffset.UtcNow;
        _ = RefreshContributorStatusAsync(cancellationToken);
    }

    private async Task RefreshContributorStatusAsync(CancellationToken cancellationToken)
    {
        if (_upload is null || Endpoint.Trim().Length == 0 || EndpointError.Length > 0)
        {
            ContributorStatsText = "个人贡献：不可用（未配置服务地址）";
            return;
        }

        try
        {
            var status = await _upload.GetContributorStatusAsync(cancellationToken).ConfigureAwait(true);
            ContributorStatsText = status is null
                ? "个人贡献：不可用（服务端未响应或令牌未注册）"
                : $"个人贡献：待审 {status.Pending}、通过 {status.Accepted}、驳回 {status.Rejected}"
                  + (status.IsBlocked ? "（该贡献者已被封禁）" : string.Empty);
            UpdateContributionStatus();
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
            {
                ContributorStatsText = "个人贡献：不可用（服务端未响应或令牌未注册）";
                Trace.TraceWarning($"个人贡献状态读取失败：{exception}");
            }
        }
        finally
        {
            _contributorStatusInFlight = false;
        }
    }

    /// <summary>把 failed 行逐条重新排队（attempts 归零、错误清空）；没有失败项时什么都不做。</summary>
    public async Task<int> RetryFailedAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            return 0;
        }

        if (_failedUpload == 0)
        {
            PageStatus = "没有上传失败的样本需要重试。";
            HasError = false;
            return 0;
        }

        try
        {
            var samples = await _store.QuerySamplesAsync(
                new TrainingSampleFilter { IncludeUnconfirmed = true },
                cancellationToken).ConfigureAwait(true);
            var requeued = 0;
            foreach (var sample in samples)
            {
                var record = await _store.GetUploadRecordAsync(sample.SampleId, cancellationToken)
                    .ConfigureAwait(true);
                if (record?.State != TrainingUploadState.Failed)
                {
                    continue;
                }

                if (await _store.RequeueFailedAsync(sample.SampleId, cancellationToken).ConfigureAwait(true))
                {
                    _upload?.ForgetObservedState(sample.SampleId);
                    _observedStates[sample.SampleId] = TrainingUploadState.Queued;
                    requeued++;
                }
            }

            if (requeued > 0)
            {
                _upload?.Signal();
            }

            PageStatus = requeued > 0
                ? $"已把 {requeued} 条失败样本重新排队，等待后台上传。"
                : "没有可重新排队的失败样本。";
            HasError = false;
            await ReloadAsync(cancellationToken).ConfigureAwait(true);
            return requeued;
        }
        catch (Exception exception)
        {
            Fail($"重试失败项时出错：{exception.Message}");
            Trace.TraceWarning($"训练样本重排失败项出错：{exception}");
            return 0;
        }
    }

    /// <summary>撤回选中样本：服务端只标记 withdrawn（不再用于训练），本地同步后刷新列表。</summary>
    public async Task<bool> WithdrawSelectedAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null || _upload is null || SelectedSample is not { } row)
        {
            PageStatus = "请先选中一条已上传的样本。";
            HasError = false;
            return false;
        }

        if (!CanWithdrawSelected)
        {
            PageStatus = "只有状态为「已通过」「重复」且贡献开启的样本才能撤回。";
            HasError = false;
            return false;
        }

        try
        {
            var outcome = await _upload.WithdrawAsync(row.Sample.SampleId, cancellationToken).ConfigureAwait(true);
            PageStatus = outcome.Message;
            HasError = !outcome.Succeeded;
            if (outcome.Succeeded)
            {
                await ReloadAsync(cancellationToken).ConfigureAwait(true);
            }

            return outcome.Succeeded;
        }
        catch (Exception exception)
        {
            Fail($"撤回失败：{exception.Message}");
            Trace.TraceWarning($"训练样本撤回失败：{exception}");
            return false;
        }
    }

    private void Fail(string message)
    {
        PageStatus = message;
        HasError = true;
    }

    private static string EndpointStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "请填写服务地址（https），留空即禁用上传。";
        }

        return TrainingUploadService.TryBuildEndpoint(raw, out _)
            ? string.Empty
            : "服务地址必须是可解析的 https 地址，例如 https://hamtrain.example.workers.dev。";
    }

    private static bool TryMapField(FieldKind field, out string fieldName)
    {
        fieldName = field switch
        {
            FieldKind.Callsign => TrainingFieldNames.Callsign,
            FieldKind.Qth => TrainingFieldNames.Qth,
            FieldKind.Device => TrainingFieldNames.Device,
            FieldKind.Antenna => TrainingFieldNames.Antenna,
            FieldKind.Power => TrainingFieldNames.Power,
            FieldKind.Signal => TrainingFieldNames.Signal,
            _ => string.Empty
        };
        return fieldName.Length > 0;
    }

    private static string FieldValue(CheckinEntry row, FieldKind field) => field switch
    {
        FieldKind.Callsign => row.Callsign,
        FieldKind.Qth => row.Qth,
        FieldKind.Device => row.Device,
        FieldKind.Antenna => row.Antenna,
        FieldKind.Power => row.Power,
        FieldKind.Signal => row.Signal,
        _ => string.Empty
    };

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string CreateContributorToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
