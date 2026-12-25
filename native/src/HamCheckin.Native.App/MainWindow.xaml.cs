using System.Windows;
using System.Windows.Input;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.ViewModels;

namespace HamCheckin.Native.App;

public partial class MainWindow : Window, IDisposable
{
    private readonly GlobalHotkeyService _globalHotkey = new();
    private MainViewModel? _viewModel;
    private bool _sourceReady;
    private string? _activeGesture;

    public MainWindow()
    {
        InitializeComponent();
        WindowPlacement.Attach(this);
        DataContextChanged += MainWindow_DataContextChanged;
        SourceInitialized += (_, _) => WindowsBackdrop.Apply(this);
        SourceInitialized += MainWindow_SourceInitialized;
        Closed += (_, _) =>
        {
            ContentView.Dispose();
            _globalHotkey.Dispose();
        };
    }

    public void Dispose()
    {
        ContentView.Dispose();
        _globalHotkey.Dispose();
        GC.SuppressFinalize(this);
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _sourceReady = true;
        RegisterConfiguredGlobalHotkey();
    }

    private void MainWindow_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.ShortcutsChanged -= ViewModel_ShortcutsChanged;
        }
        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.ShortcutsChanged += ViewModel_ShortcutsChanged;
            if (_sourceReady)
            {
                RegisterConfiguredGlobalHotkey();
            }
        }
    }

    private void ViewModel_ShortcutsChanged(object? sender, ShortcutChangedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (!_viewModel.CanEditShortcuts)
        {
            // RestoreShortcutSnapshot 会改写状态，先保留加载错误原因供前缀复用。
            var loadStatus = _viewModel.ShortcutStatus;
            _viewModel.RestoreShortcutSnapshot(e.PreviousBindings);
            SetStartupHotkeyStatus("快捷键配置为只读，未保存", loadStatus);
            return;
        }

        var previousGlobal = e.PreviousBindings
            .FirstOrDefault(item => item.ActionKey == "quick-window")
            ?.Gesture
            ?? e.PreviousGesture;
        var currentGlobal = _viewModel.GetShortcut("quick-window")?.Gesture;
        var changesGlobalHotkey = (e.ActionKey == "*" || e.ActionKey == "quick-window")
            && !string.Equals(previousGlobal, currentGlobal, StringComparison.Ordinal);
        string? saveError = null;

        var outcome = ShortcutUpdateCoordinator.Apply(
            changesGlobalHotkey,
            () => TryRegisterGlobalCandidate(currentGlobal),
            () => _globalHotkey.CommitCandidate() == HotkeyStatus.Success,
            () => _globalHotkey.CancelCandidate() == HotkeyStatus.Success,
            () => AppSettingsStore.TrySaveShortcutGestures(
                _viewModel.ShortcutBindings,
                MainViewModel.DefaultActionKeys,
                out saveError),
            () =>
            {
                _viewModel.RestoreShortcutSnapshot(e.PreviousBindings);
                _activeGesture = previousGlobal;
            });

        switch (outcome)
        {
            case ShortcutUpdateOutcome.Saved when e.IsReset:
                if (changesGlobalHotkey)
                {
                    _activeGesture = currentGlobal;
                    _viewModel.SetShortcutStatus(
                        $"快捷键已恢复默认配置；全局小窗热键已生效：{currentGlobal}");
                }
                else
                {
                    _viewModel.SetShortcutStatus("快捷键已恢复默认配置");
                }
                break;
            case ShortcutUpdateOutcome.Saved:
                if (changesGlobalHotkey)
                {
                    _activeGesture = currentGlobal;
                    _viewModel.SetShortcutStatus($"全局小窗热键已生效：{currentGlobal}");
                }
                else
                {
                    var displayName = _viewModel.GetShortcut(e.ActionKey)?.DisplayName ?? e.ActionKey;
                    _viewModel.SetShortcutStatus($"已保存“{displayName}”：{e.CurrentGesture}");
                }
                break;
            case ShortcutUpdateOutcome.RegisterFailed:
                _viewModel.SetShortcutStatus(
                    $"全局热键注册失败，已恢复旧设置：{previousGlobal}；软件内快捷键仍可用");
                break;
            case ShortcutUpdateOutcome.SaveFailed:
                _viewModel.SetShortcutStatus($"保存快捷键失败，已恢复旧设置：{saveError}");
                break;
            case ShortcutUpdateOutcome.SaveAndCancelFailed:
                _viewModel.SetShortcutStatus(
                    "保存快捷键失败且新全局键注销失败，全局状态未知；软件内快捷键仍可用");
                break;
            case ShortcutUpdateOutcome.UnregisterPreviousFailed:
                _activeGesture = currentGlobal;
                _viewModel.SetShortcutStatus(e.IsReset
                    ? $"快捷键已恢复默认配置；全局热键已切换为 {currentGlobal}，但旧键注销失败，全局状态未知；软件内快捷键仍可用"
                    : $"全局热键已切换为 {currentGlobal}，但旧键注销失败，全局状态未知；软件内快捷键仍可用");
                break;
        }
    }

    private bool RegisterConfiguredGlobalHotkey()
    {
        if (_viewModel is null)
        {
            return false;
        }

        var gesture = _viewModel.GetShortcut("quick-window")?.Gesture;
        if (gesture is null || !ShortcutGesture.TryParse(gesture, out _, out _))
        {
            var unregister = _globalHotkey.UnregisterAll();
            _activeGesture = null;
            SetStartupHotkeyStatus(unregister == HotkeyStatus.Unknown
                ? "全局小窗热键格式无效且旧注册注销失败，全局状态未知；软件内快捷键仍可用"
                : "全局小窗热键格式无效；软件内快捷键仍可用");
            return false;
        }

        if (string.Equals(_activeGesture, gesture, StringComparison.Ordinal))
        {
            return true;
        }

        if (!TryRegisterGlobalCandidate(gesture))
        {
            SetStartupHotkeyStatus($"{gesture} 无法注册为全局热键；软件内快捷键仍可用");
            return false;
        }

        var commit = _globalHotkey.CommitCandidate();
        _activeGesture = gesture;
        if (commit != HotkeyStatus.Success)
        {
            SetStartupHotkeyStatus("全局小窗热键已注册，但旧键注销失败，全局状态未知；软件内快捷键仍可用");
            return false;
        }

        SetStartupHotkeyStatus($"全局小窗热键已生效：{gesture}");
        return true;
    }

    private bool TryRegisterGlobalCandidate(string? gesture)
    {
        if (gesture is null || !ShortcutGesture.TryParse(gesture, out var modifiers, out var key))
        {
            return false;
        }

        return _globalHotkey.TryRegisterCandidate(
            this, modifiers, key, ContentView.ToggleQuickWindowFromHotkey) == HotkeyStatus.Success;
    }

    private void SetStartupHotkeyStatus(string message, string? statusBeforeCall = null)
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.SetShortcutStatus(
            _viewModel.ShortcutLoadState is ShortcutSettingsState.Invalid or ShortcutSettingsState.Unreadable
                ? $"{statusBeforeCall ?? _viewModel.ShortcutStatus}；{message}"
                : message);
    }
}
