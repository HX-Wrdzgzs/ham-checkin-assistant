using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Export;
using HamCheckin.Native.Core.Lan;
using HamCheckin.Native.Core.Memory;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Storage.NativeBackups;
using HamCheckin.Native.Core.Training;
using HamCheckin.Native.Core.Updates;

namespace HamCheckin.Native.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int CallsignMemoryDebounceMilliseconds = 200;
    private const string CallsignMemorySource = "呼号记忆";
    private const int RecentCheckinCacheLimit = 300;
    private const int RecordPageSize = 200;

    private readonly CatalogService _catalogService;
    private readonly InputParser _parser;
    private readonly FieldParser _fieldParser;
    private readonly NativeStore? _store;
    private readonly CallsignMemoryService? _callsignMemory;
    private readonly MiitCatalogSyncService _miitSyncService;
    private readonly string? _catalogDataRoot;
    private readonly ExcelExportService _exporter = new();
    private readonly object _exportGate = new();
    private readonly Dictionary<long, int> _exportsInFlight = new();
    private readonly QuickInputDraftService _draftService = new();
    private readonly NativeUpdateService _updates;
    private readonly NativeBackupService? _nativeBackupService;
    private readonly TrainingDataStore? _trainingStore;
    private readonly TrainingUploadService? _trainingUpload;
    private readonly bool _loadPersistedShortcuts;
    private bool _shortcutSettingsLoaded;
    private ShortcutSettingsState _shortcutLoadState = ShortcutSettingsState.Missing;
    private bool _canEditShortcuts;
    private CancellationTokenSource? _catalogCancellation;
    private long _catalogOperationGeneration;
    private long _catalogSyncGeneration;
    private CancellationTokenSource? _updateCancellation;
    private readonly object _usagePingGate = new();
    private CancellationTokenSource? _usagePingCancellation;
    private UsageHeartbeatService? _usageHeartbeat;
    private bool _usageStatsEnabled = true;
    private SessionInfo? _session;
    private ParseResult _parseResult = ParseResult.Empty;
    private string _callsign = string.Empty;
    private string _qth = string.Empty;
    private string _device = string.Empty;
    private string _antenna = string.Empty;
    private string _power = string.Empty;
    private string _signal = string.Empty;
    private string _unmatched = string.Empty;
    private string _sessionTitle = "第1场点名";
    private string _sessionDate = RuntimeOptions.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private string _operatorCallsign = string.Empty;
    private string _repeaterName = "江苏省中继";
    private string _sessionStatus = "进行中";
    private string _statusMessage = "正在准备本地录入…";
    private string _taskSummary = "无后台任务";
    private string _catalogSummary = "内置现场词典可立即使用；资料库在后台加载";
    private string _catalogQuery = string.Empty;
    private string _miitStatus = "尚未下载工信部电台型号库";
    private string _locationStatus = "全国行政区基础索引；详细地点按省市包管理";
    private string _updateStatus = $"启动后后台检查更新 · 当前 {NativeVersion.Current}";
    private string _databasePath = AppPaths.NativeDatabasePath;
    private string _legacyMigrationStatus = "未选择旧版数据库。";
    private string _nativeBackupInventoryStatus = "尚未扫描备份目录；点击刷新查看已验证包。";
    private string _nativeBackupOperationStatus = "尚未执行备份或恢复。";
    private NativeBackupManifest? _selectedNativeBackup;
    private string _currentPage = "Quick";
    private bool _isReady;
    private volatile bool _initializationComplete;
    private int _initializationInProgress;
    private bool _animationsEnabled = true;
    private bool _isCatalogBusy;
    private bool _isCatalogCancelling;
    private long? _sessionDeleteInProgressId;
    private int _nextSequence = 1;
    private long _parsedInputRevision = -1;
    private long _selectedQthRevision = -1;
    private string _selectedQthRaw = string.Empty;
    private string _selectedQthCanonical = string.Empty;
    private long _lastParseMicroseconds;
    private CancellationTokenSource? _callsignMemoryCancellation;
    private CallsignMemorySnapshot? _callsignMemorySnapshot;
    private readonly List<CallsignHintOverride> _callsignHintOverrides = new();
    private readonly List<SuggestionUndoSnapshot> _suggestionUndoHistory = new();
    private const int MaxSuggestionUndoEntries = 16;
    private string _callsignMemoryCallsign = string.Empty;
    private string _callsignMemoryPendingCallsign = string.Empty;
    private string _callsignMemoryLastTime = string.Empty;
    private long? _recordsSessionId;
    private int _recordTotal;
    private bool _isRecordsLoading;
    private bool _recordsAtOldest;
    // RecordEntries/RecordTotal 的整页 revision。初始化、切场、手机审批刷新、定位最早
    // 等任何整页替换都必须先 ++；在途 LoadMore/Locate 读到旧 revision 时整体丢弃结果。
    private long _recordsLoadGeneration;
    // 切场选择 revision：只由 SelectSessionAsync 递增。手机审批刷新等整页操作只推进
    // _recordsLoadGeneration，不得让在途切场失效。
    private long _sessionSelectionGeneration;
    // 本地提交成功、但可能晚于在途页快照的行。页应用时按场次并回顶部，直到一个在
    // 提交之后才开始读取的页快照确认包含它；切场丢弃旧场次，避免污染新场次。
    private readonly List<PendingSubmittedCheckin> _pendingSubmittedCheckins = new();
    private long _recordsCommitRevision;

    public MainViewModel()
        : this(new CatalogService(), new NativeStore(), loadPersistedShortcuts: true)
    {
    }

    internal MainViewModel(
        CatalogService catalogService,
        NativeStore? store,
        NativeUpdateService? updates = null,
        string? catalogDataRoot = null,
        bool importLegacyDatabase = true,
        bool loadPersistedShortcuts = false)
    {
        _catalogService = catalogService;
        _parser = new InputParser(catalogService);
        _fieldParser = new FieldParser(catalogService);
        _store = store;
        _loadPersistedShortcuts = loadPersistedShortcuts;
        _nativeBackupService = store is null
            ? null
            : new NativeBackupService(store, AppPaths.NativeBackupRoot);
        _callsignMemory = store is null ? null : new CallsignMemoryService(store);
        _trainingStore = store is null ? null : new TrainingDataStore(store.DatabasePath);
        _trainingUpload = _trainingStore is null ? null : new TrainingUploadService(_trainingStore);
        Training = new TrainingViewModel(_trainingStore, _trainingUpload, () => _session?.Id);
        _updates = updates ?? new NativeUpdateService();
        _catalogDataRoot = catalogDataRoot;
        ImportLegacyDatabase = importLegacyDatabase;
        _miitSyncService = new MiitCatalogSyncService();
        LanPanel = new LanPanelViewModel(
            _parser,
            store,
            () => CurrentSessionSnapshot,
            RefreshAfterLanApprovalAsync);
        _draftService.Changed += DraftService_Changed;
        SubmitCommand = new AsyncRelayCommand(
            SubmitAsync,
            () => IsReady && _parseResult.CanSubmit && _session?.Status == "active",
            SetFailure);
        SearchCatalogCommand = new RelayCommand(SearchCatalog);
        ClearCommand = new RelayCommand(() => SetInputText(string.Empty));
        ExportCommand = new RelayCommand(RequestExport);
        RefreshCatalogCommand = new AsyncRelayCommand(() => RefreshCatalogAsync(false), null, SetFailure);
        FirstMiitDownloadCommand = new AsyncRelayCommand(() => RefreshCatalogAsync(true), null, SetFailure);
        FullMiitDownloadCommand = new AsyncRelayCommand(() => RefreshCatalogAsync(true), null, SetFailure);
        ResumeMiitCommand = new AsyncRelayCommand(ResumeMiitAsync, null, SetFailure);
        CancelMiitCommand = new RelayCommand(CancelCatalog);
        RefreshNativeBackupsCommand = new AsyncRelayCommand(
            () => RefreshNativeBackupInventoryAsync(), null, SetNativeBackupFailure);
        CreateNativeBackupCommand = new AsyncRelayCommand(
            () => CreateNativeBackupAsync(),
            () => _nativeBackupService is not null && _initializationComplete);
        RestoreNativeBackupCommand = new AsyncRelayCommand(
            () => RestoreSelectedNativeBackupAsync(),
            () => _nativeBackupService is not null
                && _initializationComplete
                && SelectedNativeBackup?.State == "已验证");
        ApplyShortcutSnapshot(CreateDefaultShortcuts());
        SetShortcutStatus("快捷键使用默认配置");
        LoadMoreRecordsCommand = new AsyncRelayCommand(
            () => LoadMoreRecordsAsync(), () => CanLoadMoreRecords, SetFailure);
        LocateOldestRecordCommand = new AsyncRelayCommand(
            () => LocateOldestRecordAsync(),
            () => !IsRecordsLoading && _recordsSessionId is not null && RecordTotal > 0,
            SetFailure);
    }
    public event EventHandler? ParseUpdated;
    public event EventHandler? SubmissionSucceeded;
    public event EventHandler? CheckinsChanged;
    public event EventHandler? QuickWindowRequested;
    public event Action<CheckinEntry>? RecordLocateRequested;
    public event EventHandler<ShortcutChangedEventArgs>? ShortcutsChanged;
    public event EventHandler<QuickInputDraftChangedEventArgs>? InputDraftChanged;
    public event Action<SessionInfo>? ExportRequested;

    /// <summary>
    /// Exposed only to isolated UI tests so the test can await the launch
    /// check without sleeping or relying on a real GitHub request.
    /// </summary>
    internal Task? StartupUpdateCheckTask { get; private set; }

    /// <summary>
    /// 启动资料库后台加载任务，仅供隔离测试等待其完成，避免 headless
    /// 测试线程与后台重解析同时操作 ObservableCollection。
    /// </summary>
    internal Task? StartupCatalogLoadTask { get; private set; }

    internal Func<CancellationToken, Task>? QthPackageTreeRefreshForTesting { get; set; }

    internal Func<long, CancellationToken, Task>? RecordsLoadGateForTesting { get; set; }

    /// <summary>
    /// 仅供隔离测试在页快照已读回、尚未写入 RecordEntries 之前挂起页应用，
    /// 以复现“快照早于提交、应用晚于提交”的顺序。
    /// </summary>
    internal Func<long, Task>? RecordsApplyGateForTesting { get; set; }

    /// <summary>
    /// 仅供隔离测试在 SQLite 提交完成、ViewModel 更新列表之前暂停提交，
    /// 以复现“刷新已包含新行”的并发顺序。
    /// </summary>
    internal Func<Task>? SubmitAfterSaveGateForTesting { get; set; }

    internal Func<bool, IProgress<MiitSyncProgress>?, CancellationToken, Task<MiitSyncReport>>? MiitSyncForTesting { get; set; }

    private bool ImportLegacyDatabase { get; }
    public bool CanStartLegacyMigration => ImportLegacyDatabase;
    public string LegacyMigrationStatus
    {
        get => _legacyMigrationStatus;
        private set => SetProperty(ref _legacyMigrationStatus, value);
    }

    public ObservableCollection<CheckinEntry> Checkins { get; } = new();
    public IEnumerable<CheckinEntry> RecentCheckins => Checkins.Take(3);
    public ObservableCollection<CheckinEntry> RecordEntries { get; } = new();

    public int RecordTotal
    {
        get => _recordTotal;
        private set
        {
            if (!SetProperty(ref _recordTotal, value))
            {
                return;
            }

            OnPropertyChanged(nameof(RecordCountText));
            NotifyRecordListChanged();
        }
    }

    public string RecordCountText => $"共 {RecordTotal} 条";

    public bool CanLoadMoreRecords =>
        !IsRecordsLoading
        && !_recordsAtOldest
        && _recordsSessionId is not null
        && RecordEntries.Count < RecordTotal;

    public bool IsRecordsLoading
    {
        get => _isRecordsLoading;
        private set
        {
            if (SetProperty(ref _isRecordsLoading, value))
            {
                NotifyRecordListChanged();
            }
        }
    }
    public ObservableCollection<DeviceCandidate> CatalogResults { get; } = new();
    public ObservableCollection<ShortcutBinding> ShortcutBindings { get; } = new();
    public ObservableCollection<QthPackageNode> QthPackages { get; } = new();
    public ObservableCollection<string> QthCandidates { get; } = new();
    public ObservableCollection<CallsignHintChip> CallsignHints { get; } = new();
    public ObservableCollection<NativeBackupManifest> NativeBackupPackages { get; } = new();
    public LanPanelViewModel LanPanel { get; }

    /// <summary>训练数据设置、列表与上传接线（设置页卡片 + 「训练数据」页共用）。</summary>
    public TrainingViewModel Training { get; }

    /// <summary>匿名使用统计开关；缺失设置时默认开启。</summary>
    public bool UsageStatsEnabled
    {
        get => _usageStatsEnabled;
        private set => SetProperty(ref _usageStatsEnabled, value);
    }

    public ICommand SubmitCommand { get; }
    public ICommand SearchCatalogCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand RefreshCatalogCommand { get; }
    public ICommand FirstMiitDownloadCommand { get; }
    public ICommand FullMiitDownloadCommand { get; }
    public ICommand ResumeMiitCommand { get; }
    public ICommand CancelMiitCommand { get; }
    public ICommand RefreshNativeBackupsCommand { get; }
    public ICommand CreateNativeBackupCommand { get; }
    public ICommand RestoreNativeBackupCommand { get; }
    public ICommand LoadMoreRecordsCommand { get; }
    public ICommand LocateOldestRecordCommand { get; }

    public string InputText => _draftService.Current.Text;
    public long InputRevision => _draftService.Current.Revision;
    public QuickInputDraftSnapshot InputDraft => _draftService.Current;

    public void SetInputText(string? text) => _draftService.SetProgrammatic(text);

    public QuickInputDraftSnapshot ApplyInputEdit(
        string originId,
        long baseRevision,
        string text,
        bool isImeComposing = false,
        bool isActiveEditor = true) =>
        _draftService.ApplyUserEdit(originId, baseRevision, text, isImeComposing, isActiveEditor);

    public QuickInputDraftSnapshot SetImeCompositionState(string originId, bool isComposing) =>
        _draftService.SetImeCompositionState(originId, isComposing);

    public string Callsign { get => _callsign; private set => SetProperty(ref _callsign, value); }
    public string Qth { get => _qth; private set => SetProperty(ref _qth, value); }
    public string Device { get => _device; private set => SetProperty(ref _device, value); }
    public string Antenna { get => _antenna; private set => SetProperty(ref _antenna, value); }
    public string Power { get => _power; private set => SetProperty(ref _power, value); }
    public string Signal { get => _signal; private set => SetProperty(ref _signal, value); }
    public string Unmatched { get => _unmatched; private set => SetProperty(ref _unmatched, value); }
    public string SessionTitle { get => _sessionTitle; private set => SetProperty(ref _sessionTitle, value); }
    public string SessionDate { get => _sessionDate; private set => SetProperty(ref _sessionDate, value); }
    public string OperatorCallsign { get => _operatorCallsign; set => SetProperty(ref _operatorCallsign, value); }
    public string RepeaterName { get => _repeaterName; set => SetProperty(ref _repeaterName, value); }
    public string SessionStatus { get => _sessionStatus; private set => SetProperty(ref _sessionStatus, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string TaskSummary { get => _taskSummary; private set => SetProperty(ref _taskSummary, value); }
    public string CatalogSummary { get => _catalogSummary; private set => SetProperty(ref _catalogSummary, value); }
    public string MiitStatus { get => _miitStatus; private set => SetProperty(ref _miitStatus, value); }
    public string LocationStatus { get => _locationStatus; private set => SetProperty(ref _locationStatus, value); }
    public string UpdateStatus { get => _updateStatus; private set => SetProperty(ref _updateStatus, value); }
    public string DatabasePath { get => _databasePath; private set => SetProperty(ref _databasePath, value); }
    public string NativeBackupInventoryStatus
    {
        get => _nativeBackupInventoryStatus;
        private set => SetProperty(ref _nativeBackupInventoryStatus, value);
    }
    public string NativeBackupOperationStatus
    {
        get => _nativeBackupOperationStatus;
        private set => SetProperty(ref _nativeBackupOperationStatus, value);
    }
    public string NativeBackupRestoreRoot => _nativeBackupService?.RestoreRootPath ?? AppPaths.NativeRestoredRoot;
    public NativeBackupManifest? SelectedNativeBackup
    {
        get => _selectedNativeBackup;
        set
        {
            if (!SetProperty(ref _selectedNativeBackup, value))
            {
                return;
            }

            if (RestoreNativeBackupCommand is AsyncRelayCommand command)
            {
                command.RaiseCanExecuteChanged();
            }
        }
    }
    public string CurrentPage { get => _currentPage; set => SetProperty(ref _currentPage, value); }

    /// <summary>手机批准路径在点击时读取的场次快照；不参与解析热路径。</summary>
    internal LanSessionSnapshot? CurrentSessionSnapshot
    {
        get
        {
            var session = _session;
            return session is null
                ? null
                : new LanSessionSnapshot(session.Id, session.Name, session.Date, session.Status);
        }
    }

    public long LastParseMicroseconds { get => _lastParseMicroseconds; private set => SetProperty(ref _lastParseMicroseconds, value); }
    public int NextSequence { get => _nextSequence; private set => SetProperty(ref _nextSequence, value); }
    public bool IsCatalogBusy
    {
        get => _isCatalogBusy;
        private set
        {
            if (SetProperty(ref _isCatalogBusy, value))
            {
                OnPropertyChanged(nameof(CanStartCatalog));
            }
        }
    }

    public bool CanStartCatalog => !IsCatalogBusy;

    public bool IsCatalogCancelling
    {
        get => _isCatalogCancelling;
        private set => SetProperty(ref _isCatalogCancelling, value);
    }

    public string SessionMeta =>
        $"{SessionDate} · 主控 {Display(OperatorCallsign, "未设置")} · 中继 {Display(RepeaterName, "未设置")} · 下一序号 {NextSequence}";

    public string CurrentUnmatchedDisplay => string.IsNullOrWhiteSpace(Unmatched) ? "无" : Unmatched;
    public bool HasQthCandidates => QthCandidates.Count > 0;

    /// <summary>最近一次历史记录的到达时刻，只作参考，不可点击、不参与应用。</summary>
    public string CallsignMemoryLastTimeDisplay => _callsignMemoryLastTime;
    public bool HasCallsignMemoryHints => CallsignHints.Count > 0;
    public bool CanUndoCallsignHint =>
        _suggestionUndoHistory.Count > 0
        && _suggestionUndoHistory[^1].Action.Kind == SuggestionKind.Hint;
    public bool CanUndoSuggestion =>
        _suggestionUndoHistory.Count > 0
        && _suggestionUndoHistory[^1].Draft == CurrentDraftIdentity();
    public bool IsCallsignHintRowVisible => HasCallsignMemoryHints || CanUndoCallsignHint || CanUndoSuggestion;

    /// <summary>
    /// Explicitly accepts one displayed QTH candidate without replacing the
    /// raw input.  The selected result is kept in the parsed snapshot so the
    /// subsequent submit cannot silently re-parse the ambiguous abbreviation.
    /// </summary>
    public void SelectQthCandidate(string canonical)
    {
        if (string.Equals(_selectedQthCanonical, canonical, StringComparison.Ordinal)
            && string.Equals(_parseResult.Qth.Source, "用户选择", StringComparison.Ordinal))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(canonical)
            || _parseResult.Qth.Candidates is not { } candidates
            || !candidates.Contains(canonical, StringComparer.Ordinal))
        {
            return;
        }

        CaptureSuggestionState(new SuggestionAction(SuggestionKind.QthCandidate, null));
        _selectedQthRevision = _draftService.Current.Revision;
        _selectedQthRaw = _parseResult.RawText;
        _selectedQthCanonical = canonical;
        // 同字段只保留最后一次显式选择，避免后台重解析把记忆值又盖回来。
        RemoveCallsignHintOverride(FieldKind.Qth);
        _parseResult = ApplySelectedQthCandidate(_parseResult, canonical);
        Qth = canonical;
        Unmatched = _parseResult.UnmatchedText;
        QthCandidates.Clear();
        OnPropertyChanged(nameof(HasQthCandidates));
        OnPropertyChanged(nameof(CurrentUnmatchedDisplay));
        RebuildCallsignHints();
        StatusMessage = $"已选择 QTH：{canonical}；原始输入未改写";
        if (SubmitCommand is AsyncRelayCommand command)
        {
            command.RaiseCanExecuteChanged();
        }
        ParseUpdated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 应用一条呼号记忆提示：只改该字段的解析结果，输入框原文、token、
    /// 未识别项与其它字段都不动；绝不自动触发，只有显式点击才会走到这里。
    /// </summary>
    public void ApplyCallsignHint(CallsignHintChip? hint)
    {
        if (hint is null
            || _callsignMemorySnapshot is null
            || !string.Equals(
                _callsignMemorySnapshot.Callsign,
                TextNormalizer.NormalizeCallsign(_parseResult.Callsign.Value),
                StringComparison.Ordinal))
        {
            return;
        }

        var current = FieldOf(_parseResult, hint.Field);
        if (string.Equals(current.Value, hint.Value, StringComparison.Ordinal))
        {
            return;
        }

        CaptureSuggestionState(new SuggestionAction(SuggestionKind.Hint, hint.Field));
        var existingIndex = _callsignHintOverrides.FindIndex(item => item.Field == hint.Field);
        if (hint.Field == FieldKind.Qth)
        {
            // QTH 候选与记忆覆盖只能留一个，先点的那次让位给后点的那次。
            ClearSelectedQthCandidate();
        }

        var applied = current with
        {
            Value = hint.Value,
            Source = CallsignMemorySource,
            Confidence = 1.0
        };
        if (existingIndex >= 0)
        {
            _callsignHintOverrides.RemoveAt(existingIndex);
        }

        _callsignHintOverrides.Add(new CallsignHintOverride(
            hint.Field,
            applied,
            _parsedInputRevision,
            _parseResult.RawText));
        _parseResult = WithField(_parseResult, hint.Field, applied);
        PublishParsedFields();
        if (hint.Field == FieldKind.Qth)
        {
            QthCandidates.Clear();
            OnPropertyChanged(nameof(HasQthCandidates));
        }

        RebuildCallsignHints();
        OnPropertyChanged(nameof(CanUndoCallsignHint));
        OnPropertyChanged(nameof(IsCallsignHintRowVisible));
        StatusMessage = $"已应用呼号记忆 {hint.FieldLabel}：{hint.Value}；输入框原文未改写";
        ParseUpdated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>兼容旧入口：仅当栈顶是呼号提示建议时执行通用撤销。</summary>
    public void UndoCallsignHint()
    {
        if (_suggestionUndoHistory.Count == 0
            || _suggestionUndoHistory[^1].Action.Kind != SuggestionKind.Hint)
        {
            return;
        }

        UndoSuggestion();
    }

    /// <summary>撤销最近一次显式建议，恢复完整预览/建议状态；不触碰草稿和记录。</summary>
    public void UndoSuggestion()
    {
        if (_suggestionUndoHistory.Count == 0)
        {
            return;
        }

        var draft = _draftService.Current;
        var snapshot = _suggestionUndoHistory[^1];
        if (snapshot.Draft != new DraftIdentity(draft.Revision, draft.Text))
        {
            InvalidateUndoForDraft(draft);
            return;
        }

        _suggestionUndoHistory.RemoveAt(_suggestionUndoHistory.Count - 1);
        RestoreSuggestionState(snapshot);
    }

    private DraftIdentity CurrentDraftIdentity()
    {
        var draft = _draftService.Current;
        return new DraftIdentity(draft.Revision, draft.Text);
    }

    private void CaptureSuggestionState(SuggestionAction action)
    {
        var identity = CurrentDraftIdentity();
        InvalidateUndoForDraft(identity);
        if (action.Kind == SuggestionKind.Hint
            && _suggestionUndoHistory.Count > 0
            && _suggestionUndoHistory[^1] is { } top
            && top.Action == action
            && top.Draft == identity)
        {
            // 同一草稿身份下连续同字段提示合并为一次撤销，保留第一次动作前的状态。
            return;
        }

        _suggestionUndoHistory.Add(new SuggestionUndoSnapshot(
            identity,
            action,
            CloneParseResult(_parseResult),
            _parsedInputRevision,
            QthCandidates.ToArray(),
            _selectedQthRevision,
            _selectedQthRaw,
            _selectedQthCanonical,
            _callsignHintOverrides
                .Select(item => item with { AppliedField = CloneParseField(item.AppliedField) })
                .ToArray(),
            StatusMessage));
        if (_suggestionUndoHistory.Count > MaxSuggestionUndoEntries)
        {
            _suggestionUndoHistory.RemoveAt(0);
        }

        NotifySuggestionUndoChanged();
    }

    private void InvalidateUndoForDraft(QuickInputDraftSnapshot current) =>
        InvalidateUndoForDraft(new DraftIdentity(current.Revision, current.Text));

    private void InvalidateUndoForDraft(DraftIdentity identity)
    {
        if (_suggestionUndoHistory.RemoveAll(item => item.Draft != identity) > 0)
        {
            NotifySuggestionUndoChanged();
        }
    }

    private void ConsumeUndoForSubmission(QuickInputDraftSnapshot submitted)
    {
        var identity = new DraftIdentity(submitted.Revision, submitted.Text);
        if (_suggestionUndoHistory.RemoveAll(item => item.Draft == identity) > 0)
        {
            NotifySuggestionUndoChanged();
        }
    }

    private void RestoreSuggestionState(SuggestionUndoSnapshot snapshot)
    {
        _parseResult = CloneParseResult(snapshot.Parsed);
        _parsedInputRevision = snapshot.ParsedRevision;
        QthCandidates.Clear();
        foreach (var candidate in snapshot.QthCandidates)
        {
            QthCandidates.Add(candidate);
        }

        _selectedQthRevision = snapshot.SelectedQthRevision;
        _selectedQthRaw = snapshot.SelectedQthRaw;
        _selectedQthCanonical = snapshot.SelectedQthCanonical;
        _callsignHintOverrides.Clear();
        _callsignHintOverrides.AddRange(snapshot.HintOverrides);
        StatusMessage = snapshot.StatusMessage;
        PublishParsedFields();
        OnPropertyChanged(nameof(HasQthCandidates));
        RebuildCallsignHints();
        OnPropertyChanged(nameof(CanUndoCallsignHint));
        NotifySuggestionUndoChanged();
        ParseUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void NotifySuggestionUndoChanged()
    {
        OnPropertyChanged(nameof(CanUndoSuggestion));
        OnPropertyChanged(nameof(CanUndoCallsignHint));
        OnPropertyChanged(nameof(IsCallsignHintRowVisible));
    }

    private static ParseResult CloneParseResult(ParseResult parsed) => parsed with
    {
        Tokens = parsed.Tokens.ToArray(),
        Callsign = CloneParseField(parsed.Callsign),
        Qth = CloneParseField(parsed.Qth),
        Device = CloneParseField(parsed.Device),
        Antenna = CloneParseField(parsed.Antenna),
        Power = CloneParseField(parsed.Power),
        Signal = CloneParseField(parsed.Signal),
        Unmatched = parsed.Unmatched.ToArray()
    };

    private static ParseField CloneParseField(ParseField field) =>
        field with { Candidates = field.Candidates?.ToArray() };

    public string ShortcutStatus { get; private set; } = "快捷键使用默认配置";

    public ShortcutSettingsState ShortcutLoadState
    {
        get => _shortcutLoadState;
        private set
        {
            if (_shortcutLoadState == value)
            {
                return;
            }

            _shortcutLoadState = value;
            OnPropertyChanged(nameof(ShortcutLoadState));
        }
    }

    public bool CanEditShortcuts
    {
        get => _canEditShortcuts;
        private set
        {
            if (_canEditShortcuts == value)
            {
                return;
            }

            _canEditShortcuts = value;
            OnPropertyChanged(nameof(CanEditShortcuts));
        }
    }

    public void SetShortcutStatus(string status)
    {
        ShortcutStatus = status;
        OnPropertyChanged(nameof(ShortcutStatus));
    }

    public ShortcutBinding? GetShortcut(string actionKey) =>
        ShortcutBindings.FirstOrDefault(item => item.ActionKey == actionKey);

    public string CatalogQuery
    {
        get => _catalogQuery;
        set => SetProperty(ref _catalogQuery, value);
    }

    public bool IsReady
    {
        get => _isReady;
        private set
        {
            if (SetProperty(ref _isReady, value))
            {
                OnPropertyChanged(nameof(IsSessionWritable));
                OnPropertyChanged(nameof(IsQuickInputAvailable));
                if (SubmitCommand is AsyncRelayCommand command)
                {
                    command.RaiseCanExecuteChanged();
                }
            }
        }
    }

    /// <summary>
    /// A closed session is a read-only view.  Keep this as a separate state
    /// instead of relying only on SubmitCommand.CanExecute: otherwise the
    /// user could still edit a TextBox or open a field editor and discover
    /// the read-only rule only after typing.
    /// </summary>
    public bool IsSessionWritable => IsReady && _session?.Status == "active";

    /// <summary>
    /// The editor may accept a draft while SQLite/session bootstrap is still
    /// running.  SubmitCommand remains disabled until IsReady is true, so a
    /// fast first keystroke cannot be lost and cannot be written without a
    /// resolved session.
    /// </summary>
    public bool IsQuickInputAvailable => _store is null || !_initializationComplete || IsSessionWritable;

    public bool AnimationsEnabled
    {
        get => _animationsEnabled;
        set => SetProperty(ref _animationsEnabled, value);
    }

    public async Task RefreshNativeBackupInventoryAsync(
        CancellationToken cancellationToken = default)
    {
        var backupService = _nativeBackupService
            ?? throw new InvalidOperationException("当前预览模式不能读取 Native 备份。");
        try
        {
            var packages = await backupService.ScanAsync(cancellationToken).ConfigureAwait(true);
            NativeBackupPackages.Clear();
            foreach (var package in packages)
            {
                NativeBackupPackages.Add(package);
            }

            SelectedNativeBackup = packages.FirstOrDefault(
                package => package.State == "已验证");
            NativeBackupInventoryStatus = backupService.InventoryStatus;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            NativeBackupInventoryStatus =
                $"备份状态读取失败：{exception.GetType().Name}: {exception.Message}";
            throw;
        }
    }

    public async Task CreateNativeBackupAsync(CancellationToken cancellationToken = default)
    {
        await RunNativeBackupOperationAsync<NativeBackupManifest>(
            "正在准备 Native 备份…",
            async progress =>
            {
                if (!_initializationComplete)
                {
                    throw new InvalidOperationException(
                        "Native 数据库尚未初始化完成，不能创建备份。");
                }

                var backupService = _nativeBackupService
                    ?? throw new InvalidOperationException(
                        "当前预览模式不能创建 Native 备份。");
                return await backupService.CreateBackupAsync(
                    Guid.NewGuid(), progress, cancellationToken).ConfigureAwait(true);
            },
            manifest => $"已验证并发布备份 #{manifest.Sequence}；原 Native 数据库未修改。")
            .ConfigureAwait(true);
        await RefreshNativeBackupInventoryAfterOperationAsync(
            cancellationToken).ConfigureAwait(true);
    }

    public async Task RestoreSelectedNativeBackupAsync(
        CancellationToken cancellationToken = default)
    {
        await RunNativeBackupOperationAsync<string>(
            "正在准备 Native 备份恢复…",
            async progress =>
            {
                if (!_initializationComplete)
                {
                    throw new InvalidOperationException(
                        "Native 数据库尚未初始化完成，不能恢复备份。");
                }

                var backupService = _nativeBackupService
                    ?? throw new InvalidOperationException(
                        "当前预览模式不能恢复 Native 备份。");
                var selected = SelectedNativeBackup;
                if (selected is null
                    || selected.State != "已验证"
                    || !Guid.TryParseExact(selected.BackupId, "N", out var backupId))
                {
                    throw new InvalidOperationException(
                        "请先选择一个已验证的 Native 备份包。");
                }

                return await backupService.RestoreBackupAsync(
                    backupId, progress, cancellationToken).ConfigureAwait(true);
            },
            restoredPath =>
                $"已生成未激活的独立副本；当前活动数据库未更改：{restoredPath}")
            .ConfigureAwait(true);
        await RefreshNativeBackupInventoryAfterOperationAsync(
            cancellationToken).ConfigureAwait(true);
    }

    private async Task RunNativeBackupOperationAsync<T>(
        string runningStatus,
        Func<IProgress<string>, Task<T>> operation,
        Func<T, string> succeededStatus)
    {
        NativeBackupOperationStatus = runningStatus;
        var isRunning = true;
        var progress = new Progress<string>(status =>
        {
            if (isRunning)
            {
                NativeBackupOperationStatus = status;
            }
        });

        try
        {
            var result = await operation(progress).ConfigureAwait(true);
            isRunning = false;
            NativeBackupOperationStatus = succeededStatus(result);
        }
        catch (Exception exception)
        {
            isRunning = false;
            SetNativeBackupFailure(exception);
            throw;
        }
    }

    private async Task RefreshNativeBackupInventoryAfterOperationAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await RefreshNativeBackupInventoryAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            NativeBackupInventoryStatus =
                $"操作结果已完成，但备份状态刷新失败：{exception.GetType().Name}: {exception.Message}";
        }
    }

    private void SetNativeBackupInitializationComplete(bool complete)
    {
        _initializationComplete = complete;
        OnPropertyChanged(nameof(IsQuickInputAvailable));
        if (CreateNativeBackupCommand is AsyncRelayCommand backupCommand)
        {
            backupCommand.RaiseCanExecuteChanged();
        }
        if (RestoreNativeBackupCommand is AsyncRelayCommand restoreCommand)
        {
            restoreCommand.RaiseCanExecuteChanged();
        }
    }

    private void SetNativeBackupFailure(Exception exception)
    {
        NativeBackupOperationStatus =
            $"备份/恢复失败或结果未确认；请刷新状态核验。恢复只写独立副本，不替换活动数据库。{Environment.NewLine}{exception.GetType().Name}: {exception.Message}";
        SetFailure(exception);
    }

    internal async Task<LegacyMigrationPreflight?> PreflightLegacyMigrationAsync(
        string selectedSourcePath,
        CancellationToken cancellationToken = default)
    {
        if (!CanStartLegacyMigration)
        {
            LegacyMigrationStatus = "当前测试配置已禁用旧库迁移入口。";
            return null;
        }

        LegacyMigrationStatus = "正在对所选旧库进行只读预检…";
        try
        {
            var preflight = await LegacyPythonMigration.PreflightAsync(
                selectedSourcePath, DatabasePath, cancellationToken).ConfigureAwait(true);
            var details = preflight.CanImport
                ? $"源：{preflight.SelectedSourcePath}{Environment.NewLine}版本：{preflight.UserVersion} · 场次：{preflight.SessionCount} · 签到：{preflight.CheckinCount}{Environment.NewLine}Schema：{preflight.SchemaFingerprint}{Environment.NewLine}SHA-256：{preflight.SnapshotSha256}{Environment.NewLine}冲突：{(preflight.Conflicts.Count == 0 ? "无" : string.Join("；", preflight.Conflicts))}"
                : $"""
                    所选源：{(string.IsNullOrWhiteSpace(preflight.SelectedSourcePath) ? "（未选择）" : preflight.SelectedSourcePath)}
                    迁移平台门：{preflight.MigrationState}
                    源存在性：未检查（{preflight.SourcePresence}；未访问源路径）
                    Schema：{preflight.SchemaRead}
                    迁移版本：{preflight.MigrationVersionRead}
                    只读指纹：{preflight.FingerprintRead}
                    SHA-256：{preflight.HashRead}
                    行数：{preflight.RowCountRead}
                    """;
            LegacyMigrationStatus = $"{details}{Environment.NewLine}{preflight.BlockReason}";
            return preflight;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LegacyMigrationStatus = "旧库预检已取消；未开始迁移。";
            return null;
        }
        catch (Exception exception)
        {
            LegacyMigrationStatus = $"旧库预检失败：{exception.GetType().Name}: {exception.Message}";
            SetFailure(exception);
            return null;
        }
    }

    internal async Task<LegacyImportResult> ImportLegacyMigrationAsync(
        LegacyMigrationPreflight preflight,
        CancellationToken cancellationToken = default)
    {
        var result = await LegacyPythonMigration.TryImportAsync(
            preflight.SelectedSourcePath, DatabasePath, preflight, AppPaths.BackupRoot, cancellationToken)
            .ConfigureAwait(true);
        LegacyMigrationStatus = result.Message;
        return result;
    }
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _initializationInProgress, 1, 0) != 0)
        {
            throw new InvalidOperationException("Native 数据库初始化已在进行中。");
        }

        try
        {
            EnsureShortcutSettingsLoaded();
            SetNativeBackupInitializationComplete(false);
            if (_store is null)
            {
                SetNativeBackupInitializationComplete(true);
                await Training.InitializeAsync(cancellationToken).ConfigureAwait(true);
                IsReady = true;
                return;
            }

            // Start the check for every real application launch before the
            // database/catalog work.  It is intentionally fire-and-forget and
            // isolated from the input path, so a slow/offline GitHub request can
            // never delay the first keystroke or SQLite submission.
            _updateCancellation?.Cancel();
            _updateCancellation?.Dispose();
            _updateCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            UpdateStatus = RuntimeOptions.DisableNetwork
                ? "测试模式：已跳过启动更新检查"
                : $"正在检查更新… 当前 {NativeVersion.Current}";
            StartupUpdateCheckTask = CheckForUpdatesInBackgroundAsync(_updateCancellation.Token);

            var timer = Stopwatch.StartNew();
            DatabasePath = _store.DatabasePath;
            // SQLite bootstrap is deliberately moved off
            // the WPF dispatcher.  The TextBox can accept a draft immediately;
            // only the submit command waits for the session to become ready.
            var bootstrap = await Task.Run(async () =>
            {
                await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
                // 上次崩溃留下的 uploading 行回退为 retry_wait；只在启动时调一次（契约 §5）。
                if (_trainingStore is not null)
                {
                    await _trainingStore.RecoverStaleUploadsAsync(null, cancellationToken).ConfigureAwait(false);
                }
                var session = await _store.GetOrCreateFirstSessionAsync(
                    RuntimeOptions.Today, cancellationToken).ConfigureAwait(false);
                var rows = await _store.LoadRecentAsync(
                    session.Id, RecentCheckinCacheLimit, cancellationToken).ConfigureAwait(false);
                // 首页与总数在 Store 的同一读事务内取得：两读之间若有提交，
                // Items 与 Total 仍描述同一快照，CanLoadMore 不会与首页脱节。
                var page = await _store.LoadCheckinsPageWithCountAsync(
                    session.Id, null, RecordPageSize, cancellationToken).ConfigureAwait(false);
                return (Session: session, Rows: rows, Page: page);
            }, cancellationToken).ConfigureAwait(true);

            ApplySession(bootstrap.Session);
            _recordsSessionId = bootstrap.Session.Id;
            _recordsLoadGeneration++;
            _recordsAtOldest = false;
            Checkins.Clear();
            foreach (var row in bootstrap.Rows)
            {
                Checkins.Add(row);
            }
            RecordEntries.Clear();
            foreach (var row in bootstrap.Page.Items)
            {
                RecordEntries.Add(row);
            }
            RecordTotal = bootstrap.Page.Total;
            OnPropertyChanged(nameof(RecentCheckins));
            NotifyRecordListChanged();

            SetNativeBackupInitializationComplete(true);
            await Training.InitializeAsync(cancellationToken).ConfigureAwait(true);
            await LoadUsageStatsSettingAsync(cancellationToken).ConfigureAwait(true);
            StartUsageHeartbeat();
            if (_trainingUpload is not null)
            {
                // 读入上次成功注册的署名签名：同一署名不再重复注册。
                await _trainingUpload.LoadRegisteredSignatureAsync(cancellationToken).ConfigureAwait(true);
            }

            if (Training.ContributionEnabled)
            {
                _trainingUpload?.Start();
                _trainingUpload?.Signal();
            }

            IsReady = true;
            timer.Stop();
            StatusMessage = "本地录入已就绪";
            TaskSummary = "资料库后台加载中 · 可继续点名";
            if (!IsCatalogBusy && _catalogCancellation is null)
            {
                _catalogCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                StartupCatalogLoadTask = LoadCatalogInBackgroundAsync(_catalogCancellation.Token);
            }
        }
        catch
        {
            SetNativeBackupInitializationComplete(false);
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _initializationInProgress, 0);
        }
    }

    /// <summary>
    /// 设置页开关：写库并按需触发/取消当日后台心跳，返回是否保存成功（失败时回滚状态）。
    /// 测试模式的网络禁用由调用方统一处理。
    /// </summary>
    public async Task<bool> ApplyUsageStatsAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (_trainingStore is null)
        {
            return false;
        }

        var previous = UsageStatsEnabled;
        try
        {
            await _trainingStore.SetSettingAsync(
                UsageHeartbeatService.AnalyticsEnabledKey,
                enabled ? "1" : "0",
                cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            UsageStatsEnabled = previous;
            Trace.TraceWarning($"匿名使用统计开关保存失败：{exception}");
            return false;
        }

        UsageStatsEnabled = enabled;
        if (enabled)
        {
            StartUsageHeartbeat();
        }
        else
        {
            // 关闭开关同时取消在途心跳：取消后不写 last_ping_day。
            StopUsageHeartbeat();
        }

        return true;
    }

    private async Task LoadUsageStatsSettingAsync(CancellationToken cancellationToken)
    {
        if (_trainingStore is null)
        {
            return;
        }

        try
        {
            var stored = await _trainingStore
                .GetSettingAsync(UsageHeartbeatService.AnalyticsEnabledKey, cancellationToken)
                .ConfigureAwait(true);
            UsageStatsEnabled = UsageHeartbeatService.IsAnalyticsEnabled(stored);
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"匿名使用统计设置读取失败：{exception}");
        }
    }

    /// <summary>fire-and-forget：不阻塞首键与 SQLite 提交，测试模式与关闭状态不联网。</summary>
    private void StartUsageHeartbeat()
    {
        if (_trainingStore is null || RuntimeOptions.DisableNetwork || !UsageStatsEnabled)
        {
            return;
        }

        var store = _trainingStore;
        CancellationTokenSource cancellation;
        lock (_usagePingGate)
        {
            // 已有心跳在途就不并发发第二次；CTS 由后台任务在 finally 释放，避免提前 Dispose。
            if (_usagePingCancellation is not null)
            {
                return;
            }

            cancellation = new CancellationTokenSource();
            _usagePingCancellation = cancellation;
        }

        _ = PingUsageInBackgroundAsync(store, cancellation);
    }

    private void StopUsageHeartbeat()
    {
        lock (_usagePingGate)
        {
            // 锁内取走字段再 Cancel：关闭后立刻重开时 StartUsageHeartbeat 不会看到旧 CTS 而跳过；
            // Cancel 仍在锁内、CTS 仍只由后台 finally Dispose，避免 Cancel 与 Dispose 并发。
            var pending = _usagePingCancellation;
            _usagePingCancellation = null;
            pending?.Cancel();
        }
    }

    private async Task PingUsageInBackgroundAsync(TrainingDataStore store, CancellationTokenSource cancellation)
    {
        try
        {
            _usageHeartbeat ??= new UsageHeartbeatService();
            await _usageHeartbeat.TryPingAsync(store, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 关闭应用或关闭开关时取消心跳，不算失败。
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"匿名使用统计心跳异常：{exception}");
        }
        finally
        {
            lock (_usagePingGate)
            {
                if (ReferenceEquals(_usagePingCancellation, cancellation))
                {
                    _usagePingCancellation = null;
                }
            }

            cancellation.Dispose();
        }
    }

    private async Task CheckForUpdatesInBackgroundAsync(CancellationToken cancellationToken)
    {
        if (RuntimeOptions.DisableNetwork)
        {
            UpdateStatus = "测试模式：已跳过启动更新检查";
            return;
        }

        try
        {
            var release = await _updates.FetchLatestAsync(cancellationToken).ConfigureAwait(true);
            UpdateStatus = NativeUpdateService.IsNewer(release.Version, NativeVersion.Current)
                ? $"发现新版本 {release.TagName} · 可在“关于 / 检查更新”下载"
                : $"已检查更新 · 当前 {NativeVersion.Current} 为最新";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing the application or an isolated test cancels the check;
            // this is not an input or data failure.
        }
        catch (Exception exception)
        {
            UpdateStatus = $"启动更新检查失败（不影响点名）：{exception.Message}";
        }
    }

    public async Task<SessionInfo?> GetSessionAsync(CancellationToken cancellationToken = default) =>
        _session is null || _store is null ? _session : await _store.GetSessionAsync(_session.Id, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(
        CancellationToken cancellationToken = default) =>
        _store is null ? Array.Empty<SessionInfo>() : await _store.ListSessionsAsync(cancellationToken).ConfigureAwait(false);

    public async Task SelectSessionAsync(long sessionId, CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            return;
        }

        // 切场开启新的页 revision（作废在途 LoadMore/Locate）和新的选择 revision
        //（作废在途切场）。手机审批刷新只推进页 revision，不得让本次选择失效。
        ++_recordsLoadGeneration;
        var selection = ++_sessionSelectionGeneration;
        var snapshotCommitRevision = _recordsCommitRevision;
        _pendingSubmittedCheckins.RemoveAll(pending => pending.SessionId != sessionId);
        IsRecordsLoading = true;
        try
        {
            var loaded = await Task.Run(async () =>
            {
                if (RecordsLoadGateForTesting is { } recordsLoadGate)
                {
                    await recordsLoadGate(sessionId, cancellationToken).ConfigureAwait(false);
                }
                var session = await _store.GetSessionAsync(sessionId, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException("选择的场次不存在。");
                var rows = await _store.LoadRecentAsync(
                    session.Id, RecentCheckinCacheLimit, cancellationToken).ConfigureAwait(false);
                // 首页与总数在 Store 的同一读事务内取得，提交落在调用前后时
                // Items 与 Total 仍描述同一快照。
                var page = await _store.LoadCheckinsPageWithCountAsync(
                    session.Id, null, RecordPageSize, cancellationToken).ConfigureAwait(false);
                return (Session: session, Rows: rows, Page: page);
            }, cancellationToken).ConfigureAwait(true);

            // 只有更新的切场可以取代本次选择；整页刷新不是切场，不得作废在途选择。
            if (selection != _sessionSelectionGeneration)
            {
                return;
            }
            if (RecordsApplyGateForTesting is { } recordsApplyGate)
            {
                await recordsApplyGate(loaded.Session.Id).ConfigureAwait(true);
            }

            ApplySession(loaded.Session);
            _recordsSessionId = loaded.Session.Id;
            Checkins.Clear();
            foreach (var row in loaded.Rows)
            {
                Checkins.Add(row);
            }
            ApplyRecordPage(loaded.Session.Id, loaded.Page, snapshotCommitRevision);
            OnPropertyChanged(nameof(RecentCheckins));
            SetInputText(string.Empty);
            CurrentPage = "Quick";
            StatusMessage = loaded.Session.Status == "ended"
                ? "已打开已结束场次，只读查看；点击重新打开后才能继续录入"
                : $"已切换到 {loaded.Session.Name}，继续序号 {loaded.Session.NextSequence}";
            CheckinsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            if (selection == _sessionSelectionGeneration)
            {
                IsRecordsLoading = false;
            }
        }
    }

    internal async Task LoadMoreRecordsAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null || _recordsSessionId is not long sessionId || !CanLoadMoreRecords)
        {
            return;
        }

        // 捕获“场次 + revision + 当前尾游标”；等待期间若发生整页替换，这一页必须丢弃，
        // 否则旧游标页会追加到已重置的首页后面（中间记录永久缺失）。
        var generation = _recordsLoadGeneration;
        long? beforeSequence = RecordEntries.Count == 0 ? null : RecordEntries[^1].SequenceNo;
        IsRecordsLoading = true;
        try
        {
            var rows = await Task.Run(async () =>
            {
                if (RecordsLoadGateForTesting is { } recordsLoadGate)
                {
                    await recordsLoadGate(sessionId, cancellationToken).ConfigureAwait(false);
                }
                return await _store.LoadCheckinsPageAsync(
                    sessionId, beforeSequence, RecordPageSize, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(true);
            if (generation != _recordsLoadGeneration
                || _recordsSessionId != sessionId
                || _session?.Id != sessionId)
            {
                return;
            }

            var knownIds = RecordEntries.Select(static row => row.Id).ToHashSet();
            foreach (var row in rows)
            {
                if (knownIds.Add(row.Id))
                {
                    RecordEntries.Add(row);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 切场/退出导致的取消不视为失败。
        }
        catch (Exception exception)
        {
            SetFailure(exception);
        }
        finally
        {
            if (generation == _recordsLoadGeneration)
            {
                IsRecordsLoading = false;
            }
        }
    }

    internal async Task LocateOldestRecordAsync(CancellationToken cancellationToken = default)
    {
        if (_store is null || _recordsSessionId is not long sessionId)
        {
            return;
        }

        var alreadyLoaded = RecordEntries.FirstOrDefault(static row => row.SequenceNo == 1);
        if (alreadyLoaded is not null)
        {
            RecordLocateRequested?.Invoke(alreadyLoaded);
            return;
        }

        // 定位会改变列表内容，属于新的整页 revision：在途 LoadMore 的旧游标页必须作废。
        var generation = ++_recordsLoadGeneration;
        IsRecordsLoading = true;
        try
        {
            var oldestAscending = await Task.Run(async () =>
            {
                if (RecordsLoadGateForTesting is { } recordsLoadGate)
                {
                    await recordsLoadGate(sessionId, cancellationToken).ConfigureAwait(false);
                }
                return await _store.LoadOldestCheckinsAsync(
                    sessionId, RecordPageSize, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(true);
            if (generation != _recordsLoadGeneration
                || _recordsSessionId != sessionId
                || _session?.Id != sessionId
                || oldestAscending.Count == 0)
            {
                return;
            }

            // 保留当前“新→旧”页，再把最早一页按新→旧追加到末尾（按 Id 去重）。这样定位后
            // 最新记录仍可见；两段之间可能不连续，切场或手机审批刷新会恢复连续首页。
            // 列表尾部已是 seq1，keyset 无法继续向下加载，因此禁用“加载更多”。
            var knownIds = RecordEntries.Select(static row => row.Id).ToHashSet();
            for (var index = oldestAscending.Count - 1; index >= 0; index--)
            {
                if (knownIds.Add(oldestAscending[index].Id))
                {
                    RecordEntries.Add(oldestAscending[index]);
                }
            }
            _recordsAtOldest = true;
            NotifyRecordListChanged();
            RecordLocateRequested?.Invoke(oldestAscending[0]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 切场/退出导致的取消不视为失败。
        }
        catch (Exception exception)
        {
            SetFailure(exception);
        }
        finally
        {
            if (generation == _recordsLoadGeneration)
            {
                IsRecordsLoading = false;
            }
        }
    }

    public async Task DeleteSessionAsync(long sessionId, CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            throw new InvalidOperationException("当前模式不能删除本地场次。");
        }
        lock (_exportGate)
        {
            if (_sessionDeleteInProgressId is not null)
            {
                throw new InvalidOperationException("已有场次删除操作正在进行。");
            }
        }
        if (LanPanel.IsRunning || LanPanel.IsBusy)
        {
            throw new InvalidOperationException("手机收件仍在运行或正在启停；请先停止并等待完成后再删除场次。");
        }
        if (LanPanel.HasPending)
        {
            throw new InvalidOperationException("仍有待确认的手机提交；请先处理队列后再删除场次。");
        }
        if (LanPanel.HasApprovalInFlight)
        {
            throw new InvalidOperationException("手机记录正在审批；请等待审批完成后再删除场次。");
        }
        lock (_exportGate)
        {
            if (_sessionDeleteInProgressId is not null)
            {
                throw new InvalidOperationException("已有场次删除操作正在进行。");
            }
            if (_exportsInFlight.ContainsKey(sessionId))
            {
                throw new InvalidOperationException("该场次正在导出 Excel；请等待导出完成后再删除。");
            }
            _sessionDeleteInProgressId = sessionId;
        }
        if (!LanPanel.TryReserveSessionDeletion())
        {
            lock (_exportGate)
            {
                _sessionDeleteInProgressId = null;
            }
            throw new InvalidOperationException("手机收件状态已变化；请确认服务已停止且没有待处理提交后重试。");
        }
        try
        {
            var deletedCheckins = await _store.DeleteSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(true);
            if (_session?.Id != sessionId)
            {
                StatusMessage = $"已删除场次及其 {deletedCheckins} 条本地签到；外部 Excel 工作簿未更改。";
                return;
            }

            try
            {
                var replacement = await _store.GetOrCreateFirstSessionAsync(
                    RuntimeOptions.Today, cancellationToken).ConfigureAwait(true);
                await SelectSessionAsync(replacement.Id, cancellationToken).ConfigureAwait(true);
                StatusMessage = $"已删除场次及其 {deletedCheckins} 条本地签到，并切换到 {replacement.Name}；外部 Excel 工作簿未更改。";
            }
            catch (Exception exception)
            {
                _session = null;
                SessionTitle = string.Empty;
                SessionDate = string.Empty;
                OperatorCallsign = string.Empty;
                RepeaterName = string.Empty;
                SessionStatus = "不可用";
                NextSequence = 1;
                Checkins.Clear();
                RecordEntries.Clear();
                RecordTotal = 0;
                _recordsSessionId = null;
                _pendingSubmittedCheckins.Clear();
                _recordsLoadGeneration++;
                // 选择状态已被清空：在途切场不得再把旧结果应用回来。
                _sessionSelectionGeneration++;
                _recordsAtOldest = false;
                NotifyRecordListChanged();
                OnPropertyChanged(nameof(RecentCheckins));
                OnPropertyChanged(nameof(SessionMeta));
                OnPropertyChanged(nameof(IsSessionWritable));
                OnPropertyChanged(nameof(IsQuickInputAvailable));
                SetInputText(string.Empty);
                CheckinsChanged?.Invoke(this, EventArgs.Empty);
                if (SubmitCommand is AsyncRelayCommand command)
                {
                    command.RaiseCanExecuteChanged();
                }

                var message = $"删除已提交、替代场次创建失败：{exception.Message}";
                StatusMessage = message;
                throw new InvalidOperationException(message, exception);
            }
        }
        finally
        {
            lock (_exportGate)
            {
                _sessionDeleteInProgressId = null;
            }
            LanPanel.ReleaseSessionDeletion();
        }
    }

    public async Task CreateSessionAsync(
        string name,
        string date,
        string operatorCallsign,
        string repeaterName,
        string workbookPath,
        string sheetName,
        CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            return;
        }

        var session = await _store.CreateSessionAsync(name, date, operatorCallsign,
            repeaterName, workbookPath, sheetName, cancellationToken).ConfigureAwait(true);
        await SelectSessionAsync(session.Id, cancellationToken).ConfigureAwait(true);
        StatusMessage = $"已创建并切换到 {session.Name}；Excel 仍未连接";
    }

    public async Task UpdateCurrentSessionInfoAsync(
        string operatorCallsign,
        string repeaterName,
        string workbookPath,
        string sheetName,
        CancellationToken cancellationToken = default)
    {
        if (_store is null || _session is null)
        {
            return;
        }

        var session = await _store.UpdateSessionInfoAsync(_session, operatorCallsign,
            repeaterName, workbookPath, sheetName, cancellationToken).ConfigureAwait(true);
        ApplySession(session);
        StatusMessage = "场次信息已保存；导出时使用本场日期、主控和中继信息";
    }

    public async Task SetCurrentSessionStatusAsync(
        bool reopen,
        CancellationToken cancellationToken = default)
    {
        if (_store is null || _session is null)
        {
            return;
        }

        var session = await _store.SetSessionStatusAsync(
            _session.Id, reopen ? "active" : "ended", cancellationToken).ConfigureAwait(true);
        ApplySession(session);
        if (!reopen)
        {
            SetInputText(string.Empty);
        }
        StatusMessage = reopen ? "场次已重新打开，可以继续录入" : "本场已结束；记录仍可查看和导出";
    }

    public FieldParseResult ParseField(FieldKind field, string text) => _fieldParser.Parse(field, text);

    public Task<FieldEditRequest?> CreateFieldEditRequestAsync(CheckinEntry row, FieldKind field,
        CancellationToken cancellationToken = default) => _store is null
        ? Task.FromResult<FieldEditRequest?>(new FieldEditRequest(row.Id, field, CurrentValue(row, field),
            row.RawInput, row.Unmatched, row.SessionId, row.SequenceNo, row.Callsign, row.UpdatedAt))
        : _store.CreateFieldEditRequestAsync(row.Id, field, cancellationToken);

    public async Task ApplyFieldEditAsync(FieldEditCommit commit, CancellationToken cancellationToken = default)
    {
        if (_session is not null && _session.Status != "active")
        {
            throw new InvalidOperationException("当前场次已结束，只能查看和导出；请先点击“结束/重开”后再修改。");
        }

        CheckinEntry updated;
        if (_store is null)
        {
            var current = Checkins.FirstOrDefault(item => item.Id == commit.CheckinId)
                ?? throw new InvalidOperationException("预览记录不存在。");
            updated = ApplyInMemory(current, commit);
        }
        else
        {
            updated = await _store.ApplyFieldEditAsync(commit, cancellationToken).ConfigureAwait(true);
        }

        ReplaceCheckin(Checkins, updated);
        ReplaceCheckin(RecordEntries, updated);
        // pending 副本必须跟随字段编辑，否则旧页应用会把编辑前内容并回列表。
        for (var index = 0; index < _pendingSubmittedCheckins.Count; index++)
        {
            if (_pendingSubmittedCheckins[index].Row.Id == updated.Id)
            {
                _pendingSubmittedCheckins[index] =
                    _pendingSubmittedCheckins[index] with { Row = updated };
            }
        }
        OnPropertyChanged(nameof(RecentCheckins));
        // 训练样本跟随字段修正（同一样本 id 覆盖并追加一条修正明细）；失败只记 Trace。
        await Training.RecordFieldEditAsync(updated, commit.Field, commit.OldValue, cancellationToken)
            .ConfigureAwait(true);
        StatusMessage = $"第 {updated.SequenceNo} 条已保存，仅修改 {FieldName(commit.Field)}；未识别其余内容保留";
        CheckinsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RequestExport()
    {
        if (_session is null || _store is null)
        {
            StatusMessage = "效果图模式不执行文件导出";
            return;
        }

        var snapshot = _session;
        ExportRequested?.Invoke(snapshot);
    }

    public async Task ExportSnapshotAsync(
        SessionInfo snapshot,
        ExcelExportTarget target,
        CancellationToken cancellationToken = default)
    {
        if (_store is null)
        {
            StatusMessage = "效果图模式不执行文件导出";
            return;
        }

        bool sessionDeletionInProgress;
        lock (_exportGate)
        {
            sessionDeletionInProgress = _sessionDeleteInProgressId == snapshot.Id;
            if (!sessionDeletionInProgress)
            {
                _exportsInFlight.TryGetValue(snapshot.Id, out var count);
                _exportsInFlight[snapshot.Id] = count + 1;
            }
        }
        if (sessionDeletionInProgress)
        {
            StatusMessage = "该场次正在删除，未启动 Excel 导出。";
            return;
        }

        StatusMessage = "正在后台生成 Excel，不会阻塞现场录入…";
        TaskSummary = "Excel 导出进行中 · SQLite 仍可继续提交";
        try
        {
            var rows = await Task.Run(
                () => _store.LoadAllForExportAsync(snapshot.Id, cancellationToken),
                cancellationToken).ConfigureAwait(true);
            if (!rows.All(row => row.SessionId == snapshot.Id))
            {
                throw new InvalidDataException("导出记录包含其他场次，已停止导出。");
            }
            var result = await _exporter.ExportAsync(snapshot, rows, target, cancellationToken).ConfigureAwait(true);
            StatusMessage = $"已导出 {result.RowCount} 条；Excel 不包含未识别列：{result.Path}";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Excel 导出已取消；SQLite 现场记录仍然保留";
        }
        catch (IOException exception)
        {
            StatusMessage = $"Excel 导出失败：{exception.Message}";
        }
        catch (Exception exception)
        {
            StatusMessage = $"Excel 导出失败：{exception.Message}";
        }
        finally
        {
            lock (_exportGate)
            {
                var count = _exportsInFlight[snapshot.Id] - 1;
                if (count == 0)
                {
                    _exportsInFlight.Remove(snapshot.Id);
                }
                else
                {
                    _exportsInFlight[snapshot.Id] = count;
                }
            }
            TaskSummary = "无后台任务";
        }
    }

    public void RequestQuickWindow() => QuickWindowRequested?.Invoke(this, EventArgs.Empty);

    internal void EnsureShortcutSettingsLoaded()
    {
        if (_shortcutSettingsLoaded)
        {
            return;
        }

        _shortcutSettingsLoaded = true;
        if (!_loadPersistedShortcuts)
        {
            CanEditShortcuts = true;
            return;
        }

        var result = AppSettingsStore.LoadShortcutGestures(CreateDefaultShortcuts());
        ShortcutLoadState = result.State;
        ApplyShortcutSnapshot(result.Bindings);
        CanEditShortcuts = result.State is ShortcutSettingsState.Missing or ShortcutSettingsState.Loaded;
        SetShortcutStatus(result.State switch
        {
            ShortcutSettingsState.Missing => "快捷键使用默认配置（尚未保存）",
            ShortcutSettingsState.Loaded => "已加载保存的快捷键配置",
            ShortcutSettingsState.Invalid => $"保存的快捷键配置无效，已回退默认值并禁止修改：{result.Error}",
            _ => $"无法读取快捷键配置，已回退默认值并禁止修改：{result.Error}"
        });
    }

    public bool UpdateShortcut(string actionKey, string gesture)
    {
        if (!CanEditShortcuts)
        {
            SetShortcutStatus("快捷键设置尚未加载或为只读默认值；修复配置后重启");
            return false;
        }

        var current = GetShortcut(actionKey);
        if (current is null)
        {
            SetShortcutStatus($"未知快捷键动作“{actionKey}”，未保存");
            return false;
        }

        if (string.IsNullOrWhiteSpace(gesture) || !ShortcutGesture.TryNormalize(gesture, out var canonical))
        {
            SetShortcutStatus($"“{gesture}”是无效快捷键，未保存");
            return false;
        }

        var candidate = ShortcutBindings.ToList();
        for (var index = 0; index < candidate.Count; index++)
        {
            if (!ShortcutGesture.TryNormalize(candidate[index].Gesture, out var normalized))
            {
                SetShortcutStatus($"现有快捷键“{candidate[index].DisplayName}”无效，未保存");
                return false;
            }

            candidate[index] = candidate[index] with { Gesture = normalized };
        }

        var targetIndex = candidate.FindIndex(item => item.ActionKey == actionKey);
        candidate[targetIndex] = candidate[targetIndex] with { Gesture = canonical };
        if (ShortcutGesture.HasConflict(candidate, actionKey, canonical))
        {
            SetShortcutStatus($"冲突：{canonical} 已分配给其他动作，未保存");
            return false;
        }

        var previous = ShortcutBindings.ToArray();
        ApplyShortcutSnapshot(candidate);
        SetShortcutStatus($"已更新“{current.DisplayName}”：{canonical}");
        ShortcutsChanged?.Invoke(this, new ShortcutChangedEventArgs(
            actionKey, current.Gesture, canonical, false, previous));
        return true;
    }

    public void RestoreShortcut(string actionKey, string gesture)
    {
        var current = GetShortcut(actionKey);
        if (current is null)
        {
            return;
        }

        if (!ShortcutGesture.TryNormalize(gesture, out var canonical))
        {
            SetShortcutStatus($"无法恢复“{current.DisplayName}”：{gesture} 无效");
            return;
        }

        var candidate = ShortcutBindings.ToList();
        var index = candidate.FindIndex(item => item.ActionKey == actionKey);
        candidate[index] = candidate[index] with { Gesture = canonical };
        ApplyShortcutSnapshot(candidate);
        SetShortcutStatus($"已恢复“{current.DisplayName}”：{canonical}");
    }

    public void RestoreShortcutSnapshot(IReadOnlyList<ShortcutBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ApplyShortcutSnapshot(bindings.ToArray());
        SetShortcutStatus("已恢复旧快捷键配置");
    }

    public void ResetShortcuts()
    {
        if (!CanEditShortcuts)
        {
            SetShortcutStatus("快捷键设置尚未加载或为只读默认值；修复配置后重启");
            return;
        }

        var previous = ShortcutBindings.ToArray();
        var defaults = CreateDefaultShortcuts();
        ApplyShortcutSnapshot(defaults);
        SetShortcutStatus("快捷键已恢复默认配置");
        ShortcutsChanged?.Invoke(this, new ShortcutChangedEventArgs(
            "*",
            previous.FirstOrDefault(item => item.ActionKey == "quick-window")?.Gesture,
            defaults.First(item => item.ActionKey == "quick-window").Gesture,
            true,
            previous));
    }

    internal static string[] DefaultActionKeys { get; } =
        CreateDefaultShortcuts().Select(item => item.ActionKey).ToArray();

    private static ShortcutBinding[] CreateDefaultShortcuts() =>
    [
        new("quick-window", "呼出/隐藏快速小窗", "Ctrl+Space", "全局", "主窗口、小窗共享当前场次", true),
        new("focus-input", "聚焦快速输入框", "Ctrl+L", "软件内", "选中当前输入"),
        new("submit", "提交当前录入", "Enter", "快速输入", "保存 SQLite 后清空并聚焦"),
        new("clear", "清空当前输入", "Escape", "快速输入", "失败时不自动清空"),
        new("undo", "撤销建议应用", "Ctrl+Shift+Z", "软件内", "撤销最近一次建议应用（含 QTH）"),
        new("edit-cell", "打开所选单元格编辑器", "F2", "本场记录", "Enter 也可打开"),
        new("copy-unmatched", "复制全部未识别内容", "Ctrl+Shift+C", "字段编辑器", "只复制，不消费片段"),
        new("export", "导出本场", "Ctrl+E", "软件内", "九列 Excel，不含未识别"),
        new("nav-quick", "打开快速点名", "Ctrl+1", "软件内", ""),
        new("nav-records", "打开本场记录", "Ctrl+2", "软件内", ""),
        new("nav-catalog", "打开资料库", "Ctrl+3", "软件内", ""),
        new("nav-settings", "打开设置", "Ctrl+4", "软件内", "")
    ];

    private void ApplyShortcutSnapshot(IEnumerable<ShortcutBinding> bindings)
    {
        ShortcutBindings.Clear();
        foreach (var binding in bindings)
        {
            ShortcutBindings.Add(binding);
        }
    }

    private long BeginCatalogOperation() => Interlocked.Increment(ref _catalogOperationGeneration);

    private bool IsCurrentCatalogOperation(long operation) =>
        Volatile.Read(ref _catalogOperationGeneration) == operation;

    private long BeginCatalogSyncOperation() => Interlocked.Increment(ref _catalogSyncGeneration);

    private bool IsCurrentCatalogSyncOperation(long operation) =>
        Volatile.Read(ref _catalogSyncGeneration) == operation;

    public async Task RefreshCatalogAsync(bool firstDownload)
    {
        if (IsCatalogBusy)
        {
            return;
        }

        var operation = BeginCatalogOperation();
        var syncOperation = BeginCatalogSyncOperation();
        IsCatalogBusy = true;
        IsCatalogCancelling = false;
        _catalogCancellation?.Cancel();
        _catalogCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        _catalogCancellation = cts;
        var syncCompleted = false;
        string? completedStatus = null;
        try
        {
            MiitStatus = firstDownload ? "正在连接工信部并准备完整同步…" : "正在检查工信部最新页面…";
            TaskSummary = "工信部资料库同步进行中 · 录入不受阻";
            var progress = new Progress<MiitSyncProgress>(value => UpdateMiitProgress(operation, syncOperation, value));
            var syncReport = MiitSyncForTesting is { } testSync
                ? await testSync(firstDownload, progress, cts.Token).ConfigureAwait(true)
                : await _miitSyncService.StartAsync(
                    full: firstDownload,
                    progress,
                    cts.Token).ConfigureAwait(true);
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            syncCompleted = true;
            completedStatus = $"{(firstDownload ? "完整同步" : "检查更新")}完成 · 扫描 {syncReport.ScannedCount:N0} · 保留 {syncReport.RetainedCount:N0} · 排除 {syncReport.ExcludedCount:N0}";
            MiitStatus = completedStatus;
            var report = await _catalogService.ReloadExistingDataAsync(
                _catalogDataRoot, cts.Token).ConfigureAwait(true);
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            if (!report.Published)
            {
                MiitStatus = $"{completedStatus}；本地快照未刷新";
                StatusMessage = report.Succeeded
                    ? "工信部同步完成；该资料快照请求已过期，当前目录未更改"
                    : $"工信部同步完成；本地资料快照载入失败：{report.Message}";
                return;
            }

            CatalogSummary = $"本地别名 {report.DeviceAliasCount:N0} 个；行政地点别名 {report.QthAliasCount:N0} 个；地点记录 {report.QthPlaceCount:N0} 条；工信部 {report.MiitModelCount:N0} 个";
            LocationStatus = report.QthPlaceCount > 0
                ? $"全国行政区已载入；详细地点 {report.QthPlaceCount:N0} 条；省市包可独立更新"
                : "全国省市行政区已载入；尚未安装道路/地标地点包";
            MiitStatus = $"{completedStatus}；本地快照刷新完成";
            StatusMessage = "资料库刷新完成；快速输入仍只查本地";
            ReparseCurrentInput();
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            if (syncCompleted)
            {
                MiitStatus = $"{completedStatus}；本地快照刷新已取消";
                StatusMessage = "工信部同步已完成，但本地资料快照刷新已取消";
            }
            else
            {
                MiitStatus = "已取消；上一份完整资料库继续使用，断点已保留";
                StatusMessage = "工信部同步已取消，快速录入不受影响";
            }
        }
        catch (Exception exception)
        {
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            if (syncCompleted)
            {
                MiitStatus = $"{completedStatus}；本地快照刷新失败";
                StatusMessage = $"工信部同步已完成，但本地资料快照刷新失败：{exception.Message}";
            }
            else
            {
                MiitStatus = "同步失败；上一份完整资料库继续使用";
                StatusMessage = $"工信部同步失败：{exception.Message}";
            }
        }
        finally
        {
            if (IsCurrentCatalogSyncOperation(syncOperation))
            {
                SettleCancellingMiitStatus(syncCompleted
                    ? $"{completedStatus ?? "同步完成"}；本地快照刷新未完成"
                    : "已取消；上一份完整资料库继续使用，断点已保留");
                IsCatalogCancelling = false;
                IsCatalogBusy = false;
            }
            if (IsCurrentCatalogOperation(operation) && IsCurrentCatalogSyncOperation(syncOperation))
            {
                TaskSummary = "无后台任务 · 快速录入只查本地资料";
            }
            if (ReferenceEquals(_catalogCancellation, cts))
            {
                _catalogCancellation = null;
            }
            cts.Dispose();
        }
    }

    public async Task ResumeMiitAsync()
    {
        if (IsCatalogBusy)
        {
            return;
        }

        var operation = BeginCatalogOperation();
        var syncOperation = BeginCatalogSyncOperation();
        IsCatalogBusy = true;
        IsCatalogCancelling = false;
        _catalogCancellation?.Cancel();
        _catalogCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        _catalogCancellation = cts;
        var syncCompleted = false;
        string? completedStatus = null;
        try
        {
            MiitStatus = "正在从上次成功页继续同步…";
            TaskSummary = "工信部断点续传进行中 · 录入不受阻";
            var progress = new Progress<MiitSyncProgress>(value => UpdateMiitProgress(operation, syncOperation, value));
            var syncReport = await _miitSyncService.ResumeAsync(progress, cts.Token).ConfigureAwait(true);
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            syncCompleted = true;
            completedStatus = $"断点续传完成 · 扫描 {syncReport.ScannedCount:N0} · 保留 {syncReport.RetainedCount:N0}";
            MiitStatus = completedStatus;
            var report = await _catalogService.ReloadExistingDataAsync(
                _catalogDataRoot, cts.Token).ConfigureAwait(true);
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            if (!report.Published)
            {
                MiitStatus = $"{completedStatus}；本地快照未刷新";
                StatusMessage = report.Succeeded
                    ? "工信部断点续传完成；该资料快照请求已过期，当前目录未更改"
                    : $"工信部断点续传完成；本地资料快照载入失败：{report.Message}";
                return;
            }

            CatalogSummary = $"本地别名 {report.DeviceAliasCount:N0} 个；行政地点 {report.QthPlaceCount:N0} 条；工信部 {report.MiitModelCount:N0} 个";
            MiitStatus = $"{completedStatus}；本地快照刷新完成";
            ReparseCurrentInput();
        }
        catch (OperationCanceledException)
        {
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            if (syncCompleted)
            {
                MiitStatus = $"{completedStatus}；本地快照刷新已取消";
                StatusMessage = "工信部断点续传已完成，但本地资料快照刷新已取消";
            }
            else
            {
                MiitStatus = "已取消；可继续上次断点";
            }
        }
        catch (Exception exception)
        {
            if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
            {
                return;
            }

            if (syncCompleted)
            {
                MiitStatus = $"{completedStatus}；本地快照刷新失败";
                StatusMessage = $"工信部断点续传已完成，但本地资料快照刷新失败：{exception.Message}";
            }
            else
            {
                MiitStatus = "没有可用断点或同步失败：" + exception.Message;
            }
        }
        finally
        {
            if (IsCurrentCatalogSyncOperation(syncOperation))
            {
                SettleCancellingMiitStatus(syncCompleted
                    ? $"{completedStatus ?? "断点续传完成"}；本地快照刷新未完成"
                    : "已取消；可继续上次断点");
                IsCatalogCancelling = false;
                IsCatalogBusy = false;
            }
            if (IsCurrentCatalogOperation(operation) && IsCurrentCatalogSyncOperation(syncOperation))
            {
                TaskSummary = "无后台任务 · 快速录入只查本地资料";
            }
            if (ReferenceEquals(_catalogCancellation, cts))
            {
                _catalogCancellation = null;
            }
            cts.Dispose();
        }
    }

    private void SettleCancellingMiitStatus(string fallback)
    {
        if (string.Equals(MiitStatus, "正在取消…", StringComparison.Ordinal))
        {
            MiitStatus = fallback;
        }
    }

    private void UpdateMiitProgress(long operation, long syncOperation, MiitSyncProgress progress)
    {
        if (!IsCurrentCatalogOperation(operation) || !IsCurrentCatalogSyncOperation(syncOperation))
        {
            return;
        }

        if (IsCatalogCancelling)
        {
            return;
        }

        var total = progress.TotalPages > 0 ? $"{progress.CurrentPage}/{progress.TotalPages} 页" : $"第 {progress.CurrentPage} 页";
        MiitStatus = $"{total} · 扫描 {progress.ScannedCount:N0}/{progress.TotalCount:N0} · 保留 {progress.RetainedCount:N0}";
        TaskSummary = $"工信部同步 · {progress.Message}";
    }

    public void CancelCatalog()
    {
        if (!IsCatalogBusy)
        {
            return;
        }

        IsCatalogCancelling = true;
        _catalogCancellation?.Cancel();
        MiitStatus = "正在取消…";
        TaskSummary = "资料库任务正在取消 · 等待当前请求返回";
        StatusMessage = "正在取消资料库任务；快速录入不受影响";
    }

    public async Task<bool> RefreshQthPackagesAsync(string? message = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var tree = await QthPackageService.LoadInstalledTreeAsync(_catalogDataRoot, cancellationToken).ConfigureAwait(true);
            ApplyQthPackageTree(tree, message);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            LocationStatus = $"全国行政区基础索引仍可用；地点包库读取失败，已保留旧树：{exception.Message}";
            StatusMessage = "地点包库读取失败，但快速录入仍可用";
            TaskSummary = "地点包树刷新失败 · 可重试";
            return false;
        }
    }

    private void ApplyQthPackageTree(IReadOnlyList<QthPackageNode> tree, string? message)
    {
        QthPackages.Clear();
        foreach (var node in tree)
        {
            QthPackages.Add(node);
        }
        var installedProvinces = tree.Count(static node => node.IsInstalled);
        LocationStatus = tree.Count > 0
            ? $"全国省市树 {tree.Count} 个省级节点；已安装 {installedProvinces} 个省级地点包"
            : "全国行政区基础索引仍可用";
        if (!string.IsNullOrWhiteSpace(message))
        {
            StatusMessage = message;
        }
    }

    internal async Task LoadCatalogInBackgroundAsync(CancellationToken cancellationToken)
    {
        var operation = BeginCatalogOperation();
        try
        {
            var report = await _catalogService.ReloadExistingDataAsync(_catalogDataRoot, cancellationToken).ConfigureAwait(true);
            if (!report.Published)
            {
                if (!IsCurrentCatalogOperation(operation))
                {
                    return;
                }

                if (!report.Succeeded)
                {
                    CatalogSummary = "内置现场词典继续可用；资料库加载失败：" + report.Message;
                    StatusMessage = "资料库加载失败，但 SQLite 录入仍可用";
                    TaskSummary = "资料库任务失败 · 可重试";
                }
                return;
            }

            if (!IsCurrentCatalogOperation(operation))
            {
                ReparseCurrentInput();
                return;
            }

            CatalogSummary = $"本地别名 {report.DeviceAliasCount:N0} 个；行政地点 {report.QthPlaceCount:N0} 条；工信部 {report.MiitModelCount:N0} 个";
            MiitStatus = report.MiitModelCount > 0 ? $"本地工信部电台型号 {report.MiitModelCount:N0} 个" : "工信部电台型号库尚未下载";
            LocationStatus = report.QthPlaceCount > 0
                ? $"全国行政区基础索引可用；详细地点 {report.QthPlaceCount:N0} 条已载入"
                : "全国行政区基础索引可用；详细地点包尚未安装";
            ReparseCurrentInput();
            if (!IsCurrentCatalogOperation(operation))
            {
                return;
            }

            TaskSummary = "本地资料库已更新 · 正在刷新地点包树";
            try
            {
                bool refreshed;
                if (QthPackageTreeRefreshForTesting is { } testRefresh)
                {
                    await testRefresh(cancellationToken).ConfigureAwait(true);
                    refreshed = true;
                }
                else
                {
                    refreshed = await RefreshQthPackagesAsync(cancellationToken: cancellationToken).ConfigureAwait(true);
                }

                if (!IsCurrentCatalogOperation(operation))
                {
                    return;
                }

                if (!refreshed)
                {
                    return;
                }

                TaskSummary = "无后台任务 · 本地资料库已就绪";
            }
            catch (OperationCanceledException)
            {
                if (!IsCurrentCatalogOperation(operation))
                {
                    return;
                }

                LocationStatus = "全国行政区基础索引可用；地点包树刷新已取消";
                StatusMessage = "资料库已更新；地点包树刷新已取消";
                TaskSummary = "地点包树刷新已取消 · 本地资料库已就绪";
            }
            catch (Exception exception)
            {
                if (!IsCurrentCatalogOperation(operation))
                {
                    return;
                }

                LocationStatus = "全国行政区基础索引可用；地点包树刷新失败";
                StatusMessage = $"资料库已更新；地点包树刷新失败：{exception.Message}";
                TaskSummary = "地点包树刷新失败 · 本地资料库已就绪";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!IsCurrentCatalogOperation(operation))
            {
                return;
            }

            CatalogSummary = "内置现场词典继续可用；资料库加载失败：" + exception.Message;
            StatusMessage = "资料库加载失败，但 SQLite 录入仍可用";
            TaskSummary = "资料库任务失败 · 可重试";
        }
    }

    private void DraftService_Changed(object? sender, QuickInputDraftChangedEventArgs e)
    {
        InvalidateUndoForDraft(e.Snapshot);
        OnPropertyChanged(nameof(InputText));
        OnPropertyChanged(nameof(InputRevision));
        OnPropertyChanged(nameof(InputDraft));
        // The parser only updates the preview and never writes back to the
        // focused TextBox.  Parsing every text revision is therefore safe and
        // important for native Unicode/IME paths where WPF can report a
        // TextChanged event before a matching TextInput completion event.  If
        // we suppress parsing while IsImeComposing is true and that completion
        // notification is absent, the raw text visibly changes while the
        // parsed fields stay stale/empty and submission remains disabled.
        ParseInput(e.Snapshot.Text, e.Snapshot.Revision);
        InputDraftChanged?.Invoke(this, e);
    }

    private void ReparseCurrentInput()
    {
        var snapshot = _draftService.Current;
        ParseInput(snapshot.Text, snapshot.Revision);
    }

    /// <summary>
    /// Isolated UI tests use the same reparse operation that a background
    /// catalog refresh uses, without reaching the network or production data.
    /// </summary>
    internal void ReparseCurrentInputForTesting() => ReparseCurrentInput();

    private void ParseInput(string value, long revision = -1)
    {
        var started = Stopwatch.GetTimestamp();
        var effectiveRevision = revision >= 0 ? revision : _draftService.Current.Revision;
        var parsed = _parser.Parse(value);
        if (revision >= 0
            && revision == _selectedQthRevision
            && string.Equals(parsed.RawText, _selectedQthRaw, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(_selectedQthCanonical))
        {
            parsed = ApplySelectedQthCandidate(parsed, _selectedQthCanonical);
        }
        else if (revision != _selectedQthRevision
                 || !string.Equals(parsed.RawText, _selectedQthRaw, StringComparison.Ordinal))
        {
            ClearSelectedQthCandidate();
        }

        if (_callsignHintOverrides.Count > 0
            && effectiveRevision == _callsignHintOverrides[0].Revision
            && string.Equals(parsed.RawText, _callsignHintOverrides[0].RawText, StringComparison.Ordinal))
        {
            // 同一修订的后台重解析必须保住已应用的记忆字段，直到原文或修订变化。
            foreach (var hintOverride in _callsignHintOverrides)
            {
                parsed = WithField(parsed, hintOverride.Field, hintOverride.AppliedField);
            }
        }
        else if (_callsignHintOverrides.Count > 0)
        {
            ClearCallsignHintOverrides();
        }

        _parseResult = parsed;
        _parsedInputRevision = effectiveRevision;
        LastParseMicroseconds = (long)(Stopwatch.GetElapsedTime(started).TotalMilliseconds * 1000);
        PublishParsedFields();
        QthCandidates.Clear();
        if (!string.Equals(_parseResult.Qth.Source, "用户选择", StringComparison.Ordinal))
        {
            foreach (var candidate in _parseResult.Qth.Candidates ?? Array.Empty<string>())
            {
                QthCandidates.Add(candidate);
            }
        }
        OnPropertyChanged(nameof(HasQthCandidates));
        ParseUpdated?.Invoke(this, EventArgs.Empty);
        ScheduleCallsignMemoryLookup();
    }

    private void PublishParsedFields()
    {
        Callsign = _parseResult.Callsign.Value;
        Qth = _parseResult.Qth.Value;
        Device = _parseResult.Device.Value;
        Antenna = _parseResult.Antenna.Value;
        Power = _parseResult.Power.Value;
        Signal = _parseResult.Signal.Value;
        Unmatched = _parseResult.UnmatchedText;
        OnPropertyChanged(nameof(CurrentUnmatchedDisplay));
        if (SubmitCommand is AsyncRelayCommand command)
        {
            command.RaiseCanExecuteChanged();
        }
    }

    private static ParseField FieldOf(ParseResult parsed, FieldKind field) => field switch
    {
        FieldKind.Qth => parsed.Qth,
        FieldKind.Device => parsed.Device,
        FieldKind.Antenna => parsed.Antenna,
        FieldKind.Power => parsed.Power,
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "呼号记忆只覆盖 QTH/设备/天线/功率")
    };

    private static ParseResult WithField(ParseResult parsed, FieldKind field, ParseField value) => field switch
    {
        FieldKind.Qth => parsed with { Qth = value },
        FieldKind.Device => parsed with { Device = value },
        FieldKind.Antenna => parsed with { Antenna = value },
        FieldKind.Power => parsed with { Power = value },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "呼号记忆只覆盖 QTH/设备/天线/功率")
    };

    private void ClearCallsignHintOverrides()
    {
        _callsignHintOverrides.Clear();
        OnPropertyChanged(nameof(CanUndoCallsignHint));
        OnPropertyChanged(nameof(IsCallsignHintRowVisible));
    }

    private void RemoveCallsignHintOverride(FieldKind field)
    {
        if (_callsignHintOverrides.RemoveAll(item => item.Field == field) == 0)
        {
            return;
        }

        OnPropertyChanged(nameof(CanUndoCallsignHint));
        OnPropertyChanged(nameof(IsCallsignHintRowVisible));
    }

    /// <summary>
    /// 每按键一次的入口：只在呼号变化时去抖查询；查询与聚合都在线程池里跑，
    /// 键盘输入路径只做一次字符串归一化和一次判断。
    /// </summary>
    private void ScheduleCallsignMemoryLookup()
    {
        var callsign = TextNormalizer.NormalizeCallsign(_parseResult.Callsign.Value);
        if (_callsignMemory is null || callsign.Length == 0)
        {
            ResetCallsignMemory();
            return;
        }

        if (string.Equals(callsign, _callsignMemoryCallsign, StringComparison.Ordinal))
        {
            // 同一呼号：字段值可能变了，只重算 chip 文本，不重复查询。
            RebuildCallsignHints();
            return;
        }

        if (string.Equals(callsign, _callsignMemoryPendingCallsign, StringComparison.Ordinal))
        {
            return;
        }

        _callsignMemoryPendingCallsign = callsign;
        ClearCallsignMemorySnapshot();

        _callsignMemoryCancellation?.Cancel();
        _callsignMemoryCancellation?.Dispose();
        _callsignMemoryCancellation = new CancellationTokenSource();
        _ = LoadCallsignMemoryAsync(callsign, _parsedInputRevision, _callsignMemoryCancellation.Token);
    }

    private async Task LoadCallsignMemoryAsync(string callsign, long revision, CancellationToken cancellationToken)
    {
        var service = _callsignMemory;
        if (service is null)
        {
            return;
        }

        try
        {
            await Task.Delay(CallsignMemoryDebounceMilliseconds, cancellationToken).ConfigureAwait(true);
            var snapshot = await Task.Run(
                    () => service.LoadAsync(callsign, cancellationToken), cancellationToken)
                .ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!string.Equals(
                    TextNormalizer.NormalizeCallsign(_parseResult.Callsign.Value),
                    callsign,
                    StringComparison.Ordinal))
            {
                return;
            }

            if (revision != _parsedInputRevision)
            {
                // 呼号没变但草稿已继续编辑：按当前修订重新去抖，停止输入后仍有提示。
                _callsignMemoryPendingCallsign = string.Empty;
                ScheduleCallsignMemoryLookup();
                return;
            }

            _callsignMemorySnapshot = snapshot;
            _callsignMemoryCallsign = callsign;
            _callsignMemoryPendingCallsign = string.Empty;
            _callsignMemoryLastTime = FormatLastCheckinTime(snapshot.LastCheckinTime);
            OnPropertyChanged(nameof(CallsignMemoryLastTimeDisplay));
            RebuildCallsignHints();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _callsignMemoryPendingCallsign = string.Empty;
            ClearCallsignMemorySnapshot();
            StatusMessage = "呼号记忆查询失败：" + exception.Message;
        }
    }

    private void ResetCallsignMemory()
    {
        _callsignMemoryCancellation?.Cancel();
        _callsignMemoryCancellation?.Dispose();
        _callsignMemoryCancellation = null;
        _callsignMemoryPendingCallsign = string.Empty;
        ClearCallsignMemorySnapshot();
    }

    private void ClearCallsignMemorySnapshot()
    {
        _callsignMemorySnapshot = null;
        _callsignMemoryCallsign = string.Empty;
        _callsignMemoryLastTime = string.Empty;
        OnPropertyChanged(nameof(CallsignMemoryLastTimeDisplay));
        RebuildCallsignHints();
    }

    private void RebuildCallsignHints()
    {
        var chips = new List<CallsignHintChip>();
        if (_callsignMemorySnapshot is { } snapshot)
        {
            foreach (var hint in snapshot.Fields)
            {
                var current = FieldOf(_parseResult, hint.Field).Value;
                if (string.Equals(current, hint.Value, StringComparison.Ordinal))
                {
                    continue;
                }

                chips.Add(new CallsignHintChip(hint, current.Length > 0));
            }
        }

        if (chips.Count == CallsignHints.Count
            && chips
                .Select((chip, index) => string.Equals(
                    chip.DisplayText, CallsignHints[index].DisplayText, StringComparison.Ordinal))
                .All(unchanged => unchanged))
        {
            // 每次按键都会走到这里：提示没变化就不重建集合，避免输入热路径上的布局抖动。
            return;
        }

        CallsignHints.Clear();
        foreach (var chip in chips)
        {
            CallsignHints.Add(chip);
        }

        OnPropertyChanged(nameof(HasCallsignMemoryHints));
        OnPropertyChanged(nameof(IsCallsignHintRowVisible));
    }

    private static string FormatLastCheckinTime(string checkinTime) =>
        string.IsNullOrWhiteSpace(checkinTime)
            ? string.Empty
            : "上次 " + (checkinTime.Length >= 5 ? checkinTime[..5] : checkinTime);

    private void ClearSelectedQthCandidate()
    {
        _selectedQthRevision = -1;
        _selectedQthRaw = string.Empty;
        _selectedQthCanonical = string.Empty;
    }

    private static ParseResult ApplySelectedQthCandidate(ParseResult parsed, string canonical)
    {
        var token = TextNormalizer.Tokenize(parsed.Qth.Raw).FirstOrDefault();
        var unmatched = parsed.Unmatched.ToList();
        if (!string.IsNullOrWhiteSpace(token))
        {
            var tokenIndex = unmatched.FindIndex(item =>
                string.Equals(TextNormalizer.NormalizeKey(item),
                    TextNormalizer.NormalizeKey(token), StringComparison.Ordinal));
            if (tokenIndex >= 0)
            {
                unmatched.RemoveAt(tokenIndex);
            }
        }

        return parsed with
        {
            Qth = new ParseField(
                canonical,
                "用户选择",
                1.0,
                token ?? canonical,
                parsed.Qth.Candidates),
            Unmatched = unmatched
        };
    }

    private async Task SubmitAsync()
    {
        if (_store is null || _session is null)
        {
            return;
        }

        // Capture the session before the first await.  A user may switch
        // sessions while SQLite is committing; the completed row must stay in
        // the captured session and must not be appended to the newly selected
        // session's ObservableCollection.
        var submissionSession = _session;
        var draft = _draftService.Current;
        var raw = draft.Text;
        var parsed = _parsedInputRevision == draft.Revision
            && string.Equals(_parseResult.RawText, raw, StringComparison.Ordinal)
            ? _parseResult
            : _parser.Parse(raw);
        if (!parsed.CanSubmit)
        {
            StatusMessage = "未识别到有效呼号，原文仍保留在输入框";
            return;
        }

        var row = await _store.AddCheckinAsync(
            submissionSession,
            parsed,
            Guid.NewGuid().ToString("N")).ConfigureAwait(true);
        // 提交已落库：若某次页快照在读这条之前开始、却在这之后应用，必须靠 pending
        // 把行并回列表，否则 RecordEntries.Clear() 会清掉它并把总数回退。
        if (_session?.Id == submissionSession.Id)
        {
            _recordsCommitRevision++;
            _pendingSubmittedCheckins.Add(new PendingSubmittedCheckin(
                submissionSession.Id, _recordsCommitRevision, row));
        }
        if (SubmitAfterSaveGateForTesting is { } submitGate)
        {
            await submitGate().ConfigureAwait(true);
        }
        // 只有 SQLite 写成功后才消费与该提交草稿身份完全相符的建议撤销项。
        ConsumeUndoForSubmission(draft);
        var isCurrentSession = _session?.Id == submissionSession.Id;

        // Clearing is guarded by the draft revision even when the user has
        // moved to another session.  A newer draft is never removed by an
        // older SQLite completion.
        var cleared = _draftService.TryClear(draft.Revision);
        if (!isCurrentSession)
        {
            TaskSummary = $"后台已保存 {submissionSession.Name} 第 {row.SequenceNo} 条";
        }
        else
        {
            if (Checkins.All(checkin => checkin.Id != row.Id))
            {
                Checkins.Insert(0, row);
            }
            TrimRecentCheckins();
            if (_recordsSessionId == submissionSession.Id)
            {
                // 并发整页刷新可能已经读回这条刚写入的记录：此时 RecordTotal 已包含它，
                // 再 +1 会让“全部加载完成”后 CanLoadMoreRecords 永远为真。
                if (RecordEntries.All(checkin => checkin.Id != row.Id))
                {
                    RecordEntries.Insert(0, row);
                    RecordTotal += 1;
                }
                NotifyRecordListChanged();
            }
            OnPropertyChanged(nameof(RecentCheckins));
            _session = submissionSession with { NextSequence = row.SequenceNo + 1 };
            NextSequence = row.SequenceNo + 1;
            OnPropertyChanged(nameof(SessionMeta));
        }

        // 训练样本采集放在输入框清空与列表合并之后：独立 SqliteConnection + 独立短事务，
        // 数据库忙时也不拖住输入框反馈；任何异常只记 Trace，绝不改读写成功的结果（契约 §5）。
        await Training.CaptureSubmittedAsync(submissionSession, row, raw, parsed).ConfigureAwait(true);
        if (!isCurrentSession)
        {
            return;
        }

        StatusMessage = cleared
            ? $"第 {row.SequenceNo} 条已保存；Excel 延后批量同步"
            : $"第 {row.SequenceNo} 条已保存；当前输入在保存期间有修改，已保留原文";
        TaskSummary = "SQLite 已保存 · 可继续录入";
        CheckinsChanged?.Invoke(this, EventArgs.Empty);
        SubmissionSucceeded?.Invoke(this, EventArgs.Empty);
    }

    // The UI command is intentionally async-void through ICommand.  Keep a
    // narrow awaitable seam for isolated integration tests so submission
    // races can be exercised without driving the user's desktop.
    internal Task SubmitForTestingAsync() => SubmitAsync();

    /// <summary>
    /// 手机提交写入 SQLite 后刷新本场列表。只刷新批准时的目标场次；用户已切换
    /// 场次时不把旧场次的记录混进当前列表。
    /// </summary>
    internal async Task RefreshAfterLanApprovalAsync(LanApprovalResult result)
    {
        if (_store is null || result.Checkin is null)
        {
            return;
        }

        var sessionId = result.Checkin.SessionId;
        if (_session?.Id != sessionId)
        {
            TaskSummary = "后台已保存手机记录到其他场次";
            return;
        }

        // 整页刷新也是新的 revision：在途 LoadMore/Locate 的旧游标结果必须作废。
        var generation = ++_recordsLoadGeneration;
        var snapshotCommitRevision = _recordsCommitRevision;
        IsRecordsLoading = true;
        try
        {
            var loaded = await Task.Run(async () =>
            {
                var rows = await _store.LoadRecentAsync(sessionId, RecentCheckinCacheLimit)
                    .ConfigureAwait(false);
                // 首页与总数在 Store 的同一读事务内取得，手机提交与刷新并发时
                // 也不会出现 Total 含新行、首页不含的错位。
                var page = await _store.LoadCheckinsPageWithCountAsync(
                    sessionId, null, RecordPageSize).ConfigureAwait(false);
                var session = await _store.GetSessionAsync(sessionId).ConfigureAwait(false);
                return (Rows: rows, Page: page, Session: session);
            }).ConfigureAwait(true);

            // await 期间操作员可能已切换场次：保持当前页面，不把列表与会话切回旧场次。
            if (_session?.Id != sessionId)
            {
                TaskSummary = "手机记录已保存到其他场次，本页未刷新";
                return;
            }
            if (generation != _recordsLoadGeneration)
            {
                // 已有更新的整页刷新或切场接管列表，本次结果整体作废。
                return;
            }
            if (RecordsApplyGateForTesting is { } recordsApplyGate)
            {
                await recordsApplyGate(sessionId).ConfigureAwait(true);
            }

            Checkins.Clear();
            foreach (var row in loaded.Rows)
            {
                Checkins.Add(row);
            }
            if (_recordsSessionId == sessionId)
            {
                ApplyRecordPage(sessionId, loaded.Page, snapshotCommitRevision);
            }
            OnPropertyChanged(nameof(RecentCheckins));
            if (loaded.Session is not null)
            {
                ApplySession(loaded.Session);
            }
            StatusMessage = result.Status switch
            {
                LanApprovalStatus.Approved => $"手机提交已确认入册：第 {result.Checkin.SequenceNo} 条",
                LanApprovalStatus.WriteCommitted =>
                    $"已写入第 {result.Checkin.SequenceNo} 条，但待确认状态未更新，请在“本场记录”中核对",
                _ => "手机提交状态未确认，请在“本场记录”中核对"
            };
        }
        finally
        {
            if (generation == _recordsLoadGeneration)
            {
                IsRecordsLoading = false;
            }
        }
    }

    private void SearchCatalog()
    {
        CatalogResults.Clear();
        foreach (var result in _catalogService.Current.SearchDevices(CatalogQuery, 30))
        {
            CatalogResults.Add(result);
        }
    }

    private void ApplySession(SessionInfo session)
    {
        _session = session;
        SessionTitle = session.Name;
        SessionDate = session.Date;
        OperatorCallsign = session.OperatorCallsign;
        RepeaterName = session.RepeaterName;
        SessionStatus = session.Status == "ended" ? "已结束" : "进行中";
        NextSequence = session.NextSequence;
        OnPropertyChanged(nameof(SessionMeta));
        OnPropertyChanged(nameof(IsSessionWritable));
        OnPropertyChanged(nameof(IsQuickInputAvailable));
        if (SubmitCommand is AsyncRelayCommand command)
        {
            command.RaiseCanExecuteChanged();
        }
    }

    private void NotifyRecordListChanged()
    {
        OnPropertyChanged(nameof(CanLoadMoreRecords));
        if (LoadMoreRecordsCommand is AsyncRelayCommand loadMore)
        {
            loadMore.RaiseCanExecuteChanged();
        }
        if (LocateOldestRecordCommand is AsyncRelayCommand locate)
        {
            locate.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 用一次页快照替换 RecordEntries/RecordTotal。快照开始读取后才提交的行不在页里，
    /// 必须并回顶部并按页总数补计；否则旧页应用会清掉刚提交的行、把总数回退。
    /// 快照读取前已提交（或页中已有）的行从 pending 移除，避免重复计数。
    /// </summary>
    private void ApplyRecordPage(long sessionId, CheckinPage page, long snapshotCommitRevision)
    {
        if (_recordsSessionId != sessionId)
        {
            return;
        }

        RecordEntries.Clear();
        foreach (var row in page.Items)
        {
            RecordEntries.Add(row);
        }

        var pageIds = page.Items.Select(static row => row.Id).ToHashSet();
        _pendingSubmittedCheckins.RemoveAll(pending =>
            pending.SessionId == sessionId
            && (pending.CommitRevision <= snapshotCommitRevision || pageIds.Contains(pending.Row.Id)));
        var merged = _pendingSubmittedCheckins
            .Where(pending => pending.SessionId == sessionId)
            .OrderByDescending(static pending => pending.Row.SequenceNo)
            .Select(static pending => pending.Row)
            .ToList();
        for (var index = merged.Count - 1; index >= 0; index--)
        {
            RecordEntries.Insert(0, merged[index]);
        }

        RecordTotal = page.Total + merged.Count;
        _recordsAtOldest = false;
        NotifyRecordListChanged();
    }

    private sealed record PendingSubmittedCheckin(long SessionId, long CommitRevision, CheckinEntry Row);

    private void TrimRecentCheckins()
    {
        while (Checkins.Count > RecentCheckinCacheLimit)
        {
            Checkins.RemoveAt(Checkins.Count - 1);
        }
    }

    private static void ReplaceCheckin(
        ObservableCollection<CheckinEntry> collection,
        CheckinEntry updated)
    {
        for (var index = 0; index < collection.Count; index++)
        {
            if (collection[index].Id == updated.Id)
            {
                collection[index] = updated;
                return;
            }
        }
    }

    private void SetFailure(Exception exception) =>
        StatusMessage = $"操作失败，现场数据未删除：{exception.Message}";

    private static string Display(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string CurrentValue(CheckinEntry row, FieldKind field) => field switch
    {
        FieldKind.Time => row.CheckinTime,
        FieldKind.Callsign => row.Callsign,
        FieldKind.Qth => row.Qth,
        FieldKind.Device => row.Device,
        FieldKind.Antenna => row.Antenna,
        FieldKind.Power => row.Power,
        FieldKind.Signal => row.Signal,
        _ => string.Empty
    };

    private static string FieldName(FieldKind field) => field switch
    {
        FieldKind.Time => "时间", FieldKind.Callsign => "呼号", FieldKind.Qth => "QTH",
        FieldKind.Device => "设备", FieldKind.Antenna => "天线", FieldKind.Power => "功率",
        FieldKind.Signal => "信号", _ => field.ToString()
    };

    private static CheckinEntry ApplyInMemory(CheckinEntry row, FieldEditCommit commit)
    {
        if (commit.ConsumedTokenIndexes is { Count: > 0 })
        {
            var indexes = commit.ConsumedTokenIndexes.ToHashSet();
            var indexedTokens = row.UnmatchedTokens
                .Select((token, index) => (token, index))
                .Where(item => !indexes.Contains(item.index))
                .Select(item => item.token);
            var indexedUnmatched = string.Join(' ', indexedTokens);
            return commit.Field switch
            {
                FieldKind.Time => row with { CheckinTime = commit.NewValue, Unmatched = indexedUnmatched },
                FieldKind.Callsign => row with { Callsign = commit.NewValue, Unmatched = indexedUnmatched },
                FieldKind.Qth => row with { Qth = commit.NewValue, Unmatched = indexedUnmatched },
                FieldKind.Device => row with { Device = commit.NewValue, Unmatched = indexedUnmatched },
                FieldKind.Antenna => row with { Antenna = commit.NewValue, Unmatched = indexedUnmatched },
                FieldKind.Power => row with { Power = commit.NewValue, Unmatched = indexedUnmatched },
                FieldKind.Signal => row with { Signal = commit.NewValue, Unmatched = indexedUnmatched },
                _ => row
            };
        }

        var toRemove = commit.ConsumedTokens.ToList();
        var remaining = new List<string>();
        foreach (var token in row.UnmatchedTokens)
        {
            var index = toRemove.FindIndex(item => string.Equals(item, token, StringComparison.Ordinal));
            if (index >= 0)
            {
                toRemove.RemoveAt(index);
            }
            else
            {
                remaining.Add(token);
            }
        }
        var unmatched = string.Join(' ', remaining);
        return commit.Field switch
        {
            FieldKind.Time => row with { CheckinTime = commit.NewValue, Unmatched = unmatched },
            FieldKind.Callsign => row with { Callsign = commit.NewValue, Unmatched = unmatched },
            FieldKind.Qth => row with { Qth = commit.NewValue, Unmatched = unmatched },
            FieldKind.Device => row with { Device = commit.NewValue, Unmatched = unmatched },
            FieldKind.Antenna => row with { Antenna = commit.NewValue, Unmatched = unmatched },
            FieldKind.Power => row with { Power = commit.NewValue, Unmatched = unmatched },
            FieldKind.Signal => row with { Signal = commit.NewValue, Unmatched = unmatched },
            _ => row
        };
    }

    public static MainViewModel CreatePreview()
    {
        var viewModel = new MainViewModel(new CatalogService(), null)
        {
            _sessionTitle = "第1场点名",
            _sessionDate = "2026-09-25",
            _operatorCallsign = "BA4THG",
            _repeaterName = "江苏省中继",
            _statusMessage = "已保存第 37 条 · 后台资料库可继续更新",
            _taskSummary = "无后台任务",
            _catalogSummary = "全国地点 2,521 条 · 工信部电台型号 7,704 个 · 本地别名优先",
            _miitStatus = "已安装快照 · 可检查更新 / 继续 / 取消 / 完整重下",
            _locationStatus = "全国省市树已载入 · 已安装江苏/安徽示例包 · 其余省市可选",
            _databasePath = Path.Combine(AppPaths.DataRoot, "ham_checkin_native.db"),
            _isReady = true,
            _nextSequence = 38,
            _lastParseMicroseconds = 37
        };
        viewModel.QthPackages.Add(new("江苏省", "省", "部分安装", "3 条本地点 · 可展开选择城市", true, true,
            new[] { new QthPackageNode("南京市", "城市", "已安装", "18.2 万条", true, false), new QthPackageNode("扬州市", "城市", "已安装", "7.4 万条", true, false), new QthPackageNode("苏州市", "城市", "有更新", "待更新", true, true) }));
        viewModel.QthPackages.Add(new("安徽省", "省", "未下载", "可选择城市或下载全省", false, false,
            new[] { new QthPackageNode("合肥市", "城市", "未下载", "", false, false), new QthPackageNode("芜湖市", "城市", "未下载", "", false, false) }));
        viewModel.QthPackages.Add(new("广东省", "省", "未下载", "可选择城市或下载全省", false, false,
            new[] { new QthPackageNode("广州市", "城市", "未下载", "可下载城市包", false, false), new QthPackageNode("深圳市", "城市", "未下载", "可下载城市包", false, false) }));
        viewModel.QthPackages.Add(new("新疆维吾尔自治区", "省", "未下载", "可选择城市或下载全省", false, false,
            new[] { new QthPackageNode("乌鲁木齐市", "城市", "未下载", "可下载城市包", false, false), new QthPackageNode("和田市", "城市", "未下载", "可下载城市包", false, false) }));
        viewModel._session = new SessionInfo(1, "第1场点名", "2026-09-25", "active", 38,
            "BA4THG", "江苏省中继");
        viewModel.Checkins.Add(new(37, 1, 37, "21:59", "BH6ERY", "安徽省芜湖市鸠江区", "泉盛 UV-K1", "1.8米GP", "低", "", "local", "BH6ERY K1 1.8MGP L AHWHWZ", "", "2026-09-25T21:59:00+08:00"));
        viewModel.Checkins.Add(new(36, 1, 36, "21:58", "BI4VLG", "龙蟠中路338号", "海能达 PD-780G", "橡胶天线", "4W", "", "local", "BI4VLG PD780G 4W 龙蟠中路338号", "hnd", "2026-09-25T21:58:00+08:00"));
        viewModel.Checkins.Add(new(35, 1, 35, "21:54", "BA4VWI", "南京市鼓楼区", "宝锋 UV-5RH", "原装天线", "8W", "", "local", "BA4VWI 5RH Y 8W NJGL", "", "2026-09-25T21:54:00+08:00"));
        viewModel.Checkins.Add(new(34, 1, 34, "21:50", "BA4VXR", "江苏省南京市江宁区", "摩托罗拉 R6", "原装天线", "5W", "", "local", "BA4VXR R6 Y 5W NJJN", "njbbxq", "2026-09-25T21:50:00+08:00"));
        foreach (var row in viewModel.Checkins)
        {
            viewModel.RecordEntries.Add(row);
        }
        viewModel._recordsSessionId = viewModel._session.Id;
        viewModel.RecordTotal = 37;
        viewModel.NotifyRecordListChanged();
        viewModel.SearchCatalog();
        return viewModel;
    }

    public async ValueTask DisposeAsync()
    {
        _draftService.Changed -= DraftService_Changed;
        _catalogCancellation?.Cancel();
        _catalogCancellation?.Dispose();
        _updateCancellation?.Cancel();
        _updateCancellation?.Dispose();
        StopUsageHeartbeat();
        _usageHeartbeat?.Dispose();
        _usageHeartbeat = null;
        _callsignMemoryCancellation?.Cancel();
        _callsignMemoryCancellation?.Dispose();
        _callsignMemoryCancellation = null;
        _trainingUpload?.Dispose();
        await LanPanel.DisposeAsync().ConfigureAwait(false);
        if (_store is not null)
        {
            await _store.DisposeAsync().ConfigureAwait(false);
        }
        await _miitSyncService.DisposeAsync().ConfigureAwait(false);
    }

    // SelectedQth* 是应用提示前用户显式选择的 QTH 标记；当时没有选择则为 -1/空。
    private sealed record CallsignHintOverride(
        FieldKind Field,
        ParseField AppliedField,
        long Revision,
        string RawText);

    private enum SuggestionKind
    {
        QthCandidate,
        Hint
    }

    private readonly record struct DraftIdentity(long Revision, string RawText);

    private readonly record struct SuggestionAction(SuggestionKind Kind, FieldKind? Field);

    private sealed record SuggestionUndoSnapshot(
        DraftIdentity Draft,
        SuggestionAction Action,
        ParseResult Parsed,
        long ParsedRevision,
        IReadOnlyList<string> QthCandidates,
        long SelectedQthRevision,
        string SelectedQthRaw,
        string SelectedQthCanonical,
        IReadOnlyList<CallsignHintOverride> HintOverrides,
        string StatusMessage);
}

public sealed class ShortcutChangedEventArgs(
    string actionKey,
    string? previousGesture,
    string currentGesture,
    bool isReset,
    IReadOnlyList<ShortcutBinding> previousBindings) : EventArgs
{
    public string ActionKey { get; } = actionKey;
    public string? PreviousGesture { get; } = previousGesture;
    public string CurrentGesture { get; } = currentGesture;
    public bool IsReset { get; } = isReset;
    public IReadOnlyList<ShortcutBinding> PreviousBindings { get; } = previousBindings;
}
