using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.App.Views.Pages;

namespace HamCheckin.Native.App.Views;

public partial class MainView : UserControl, IDisposable
{
    private MainViewModel? _viewModel;
    private QuickWindow? _quickWindow;
    private string? _lastShownPage;
    private bool _isVisualReady;
    private DispatcherTimer? _attributionTimer;
    private bool _attributionDismissed;

    public MainView()
    {
        InitializeComponent();
        QuickPage.NavigateRequested = ShowPage;
    }

    // Page bodies live in their own XAML namescopes.  Existing UI tests look
    // elements up by name on the shell, so keep that lookup contract working
    // by falling back to the hosted pages.
    public new object? FindName(string name)
    {
        var local = base.FindName(name);
        if (local is not null)
        {
            return local;
        }

        foreach (var page in GetHostedPages())
        {
            var found = page?.FindName(name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    // Pages are initialized by InitializeComponent; FindName and ShowPage must
    // share the same ordered page set after that point. TrainingPage 根为 ScrollViewer
    // （#352/F5 页面级垂直滚动），其余页根为 Grid，统一按 FrameworkElement 托管。
    private FrameworkElement[] GetHostedPages() =>
        new FrameworkElement[] { QuickPage, RecordsPage, CatalogPage, RecordingPage, LanPage, TrainingPage, SettingsPage };

    private void Root_Loaded(object sender, RoutedEventArgs e)
    {
        if (!DesignerProperties.GetIsInDesignMode(this))
        {
            _isVisualReady = true;
            QuickPage.SyncDraftFromViewModel();
            RecordingPage.EnsureDevicesLoaded();
            QuickPage.FocusInput(selectAll: false);
            ScheduleAttributionDismiss();
        }
    }

    private void ScheduleAttributionDismiss()
    {
        if (_attributionDismissed || _attributionTimer is not null || AttributionBanner is null)
        {
            return;
        }

        _attributionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _attributionTimer.Tick += (_, _) =>
        {
            _attributionTimer?.Stop();
            _attributionTimer = null;
            _attributionDismissed = true;
            // 用户关闭动画或系统要求减动效时直接收起，不播 600ms 淡出。
            if (!ShouldAnimate())
            {
                AttributionBanner.Visibility = Visibility.Collapsed;
                AttributionBanner.Opacity = 0;
                return;
            }

            var fade = new DoubleAnimation(1d, 0d, TimeSpan.FromMilliseconds(600));
            fade.Completed += (_, _) =>
            {
                AttributionBanner.BeginAnimation(OpacityProperty, null);
                AttributionBanner.Opacity = 0;
                AttributionBanner.Visibility = Visibility.Collapsed;
            };
            AttributionBanner.BeginAnimation(OpacityProperty, fade);
        };
        _attributionTimer.Start();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SidebarColumn is null || BrandTextPanel is null || SidebarAttributionText is null)
        {
            return;
        }

        // Keep the navigation inside the client area when the user narrows
        // the window.  The icon rail preserves every destination while the
        // content area gets the space that the fixed-width labels used to
        // consume.
        var compact = ActualWidth < 1_080;
        var compactHeader = ActualWidth < 1_100;
        SidebarColumn.Width = new GridLength(compact ? 72 : 190);
        Grid.SetRow(HeaderActionsPanel, compactHeader ? 1 : 0);
        Grid.SetColumn(HeaderActionsPanel, compactHeader ? 0 : 1);
        Grid.SetColumnSpan(HeaderActionsPanel, compactHeader ? 2 : 1);
        HeaderActionsPanel.HorizontalAlignment = compactHeader
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Right;
        HeaderActionsPanel.MaxWidth = compactHeader ? double.PositiveInfinity : 520;
        HeaderActionsPanel.Margin = compactHeader
            ? new Thickness(0, 8, 0, 0)
            : new Thickness(0);
        BrandTextPanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        // 侧栏收窄到图标栏后放不下三行署名文字，随品牌文字一起隐藏。
        SidebarAttributionText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        QuickNavLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RecordsNavLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CatalogNavLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RecordingNavLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        LanNavLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        TrainingNavLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SettingsNavLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        LocalStatusTitle.Text = compact ? "●" : "●  本地录入";
        LocalStatusCard.Padding = compact ? new Thickness(8, 10, 8, 10) : new Thickness(11);
        foreach (var radio in NavigationPanel.Children.OfType<RadioButton>())
        {
            radio.HorizontalContentAlignment = compact
                ? HorizontalAlignment.Center
                : HorizontalAlignment.Left;
        }

        RecordsPage.UpdateDetailsLayout(ActualWidth);
    }

    private void Root_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.SubmissionSucceeded -= ViewModel_SubmissionSucceeded;
            _viewModel.QuickWindowRequested -= ViewModel_QuickWindowRequested;
        }
        _viewModel = e.NewValue as MainViewModel;
        SettingsPage.ClearLegacyDiagnostic();
        if (MainStatusText is not null)
        {
            MainStatusText.Text = string.Empty;
        }
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            _viewModel.SubmissionSucceeded += ViewModel_SubmissionSucceeded;
            _viewModel.QuickWindowRequested += ViewModel_QuickWindowRequested;
            UpdateMainStatusMessage();
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(MainViewModel.StatusMessage), StringComparison.Ordinal))
        {
            UpdateMainStatusMessage();
        }

        if (string.Equals(e.PropertyName, nameof(MainViewModel.IsSessionWritable), StringComparison.Ordinal))
        {
            RecordsPage.UpdateRecordEditButtonState();
        }
    }

    private void ViewModel_SubmissionSucceeded(object? sender, EventArgs e)
    {
        if (!ShouldAnimate()) return;
        SuccessFlash.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            From = 0.08, To = 0, Duration = TimeSpan.FromMilliseconds(80),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void ViewModel_QuickWindowRequested(object? sender, EventArgs e) => ToggleQuickWindow();

    private void UpdateMainStatusMessage()
    {
        if (MainStatusText is null)
        {
            return;
        }

        var status = _viewModel?.StatusMessage ?? string.Empty;
        if (status.Contains("旧版数据库", StringComparison.Ordinal)
            || status.Contains("旧数据库", StringComparison.Ordinal)
            || status.Contains("旧库", StringComparison.Ordinal))
        {
            SettingsPage.ShowLegacyDiagnostic(status);
            MainStatusText.Text = string.Empty;
            return;
        }

        MainStatusText.Text = status;
    }

    private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }
        if (MatchesShortcut(_viewModel, e, "quick-window"))
        {
            ToggleQuickWindow(); e.Handled = true; return;
        }
        if (MatchesShortcut(_viewModel, e, "focus-input"))
        {
            QuickNav.IsChecked = true; QuickPage.FocusInput(selectAll: true); e.Handled = true; return;
        }
        if (MatchesShortcut(_viewModel, e, "export"))
        {
            _viewModel.ExportCommand.Execute(null); e.Handled = true; return;
        }
        if (_viewModel.CanUndoSuggestion && MatchesShortcut(_viewModel, e, "undo"))
        {
            _viewModel.UndoSuggestion(); e.Handled = true; return;
        }
        if (MatchesShortcut(_viewModel, e, "submit") && QuickPage.IsInputKeyboardFocusWithin)
        {
            if (_viewModel.SubmitCommand.CanExecute(null)) _viewModel.SubmitCommand.Execute(null);
            e.Handled = true; return;
        }
        if (MatchesShortcut(_viewModel, e, "clear") && QuickPage.IsInputKeyboardFocusWithin)
        {
            _viewModel.ClearCommand.Execute(null); e.Handled = true; return;
        }
        if (MatchesShortcut(_viewModel, e, "nav-quick")) { QuickNav.IsChecked = true; e.Handled = true; return; }
        if (MatchesShortcut(_viewModel, e, "nav-records")) { SelectNav("Records"); e.Handled = true; return; }
        if (MatchesShortcut(_viewModel, e, "nav-catalog")) { SelectNav("Catalog"); e.Handled = true; return; }
        if (MatchesShortcut(_viewModel, e, "nav-settings")) { SelectNav("Settings"); e.Handled = true; return; }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string pageName } && QuickPage is not null)
        {
            ShowPage(pageName);
        }
    }

    public void ShowPage(string pageName)
    {
        var pages = GetHostedPages();
        if (NavigationPanel is not null && QuickPage is not null)
        {
            var navigation = NavigationPanel.Children
                .OfType<RadioButton>()
                .FirstOrDefault(radio => string.Equals(
                    radio.Tag as string, pageName, StringComparison.Ordinal));
            if (navigation is not null && navigation.IsChecked != true)
            {
                // Keep keyboard navigation, preview rendering and direct page
                // selection consistent with the visible sidebar state. Setting
                // IsChecked raises Nav_Checked once; the recursive call then
                // reaches the actual page switch below.
                navigation.IsChecked = true;
                return;
            }
        }

        var pageChanged = !string.Equals(_lastShownPage, pageName, StringComparison.Ordinal);
        _lastShownPage = pageName;
        foreach (var page in pages)
        {
            page.Visibility = string.Equals(page.Tag as string, pageName, StringComparison.Ordinal)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_viewModel is not null)
        {
            _viewModel.CurrentPage = pageName;
        }
        var selected = pages.FirstOrDefault(page => page.Visibility == Visibility.Visible);
        if (selected is not null && pageChanged)
        {
            AnimatePage(selected);
        }
    }

    private void SelectNav(string page)
    {
        ShowPage(page);
    }

    private async void NewSession_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        var dialog = new SessionEditorWindow(null) { Owner = Window.GetWindow(this) };
        WindowMotion.Attach(dialog, () => _viewModel?.AnimationsEnabled ?? true);
        if (dialog.ShowDialog() == true && dialog.Result is { } result)
        {
            try
            {
                await _viewModel.CreateSessionAsync(result.Name, result.Date, result.OperatorCallsign,
                    result.RepeaterName, result.WorkbookPath, result.SheetName);
            }
            catch (Exception exception)
            {
                MessageBox.Show(exception.Message, "场次创建失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private async void SelectSession_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = _viewModel;
        if (viewModel is null)
        {
            return;
        }

        var owner = Window.GetWindow(this);
        try
        {
            var sessions = await viewModel.ListSessionsAsync();
            while (true)
            {
                var dialog = new SessionPickerWindow(sessions) { Owner = owner };
                WindowMotion.Attach(dialog, () => _viewModel?.AnimationsEnabled ?? true);
                if (dialog.ShowDialog() != true)
                {
                    return;
                }

                if (dialog.DeleteRequestedSessionId is { } deleteSessionId)
                {
                    var sessionName = dialog.SelectedSession?.Name ?? $"场次 {deleteSessionId}";
                    var confirmation = MessageBox.Show(
                        owner,
                        $"确定永久删除场次“{sessionName}”及其所有本地记录吗？此操作不可撤销，删除后无法通过应用恢复。",
                        "永久删除场次？",
                        MessageBoxButton.OKCancel,
                        MessageBoxImage.Warning,
                        MessageBoxResult.Cancel);
                    bool deleted;
                    try
                    {
                        deleted = await DeleteSessionIfConfirmedAsync(viewModel, deleteSessionId, confirmation);
                    }
                    catch (Exception exception)
                    {
                        MessageBox.Show(
                            owner,
                            $"删除操作未确认完成。请重新打开场次列表核对“{sessionName}”及其记录。{Environment.NewLine}{exception.Message}",
                            "场次删除失败",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                        return;
                    }

                    if (!deleted)
                    {
                        MessageBox.Show(
                            owner,
                            $"已取消删除“{sessionName}”；场次及其记录未作更改。",
                            "删除已取消",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                        return;
                    }

                    try
                    {
                        sessions = await viewModel.ListSessionsAsync();
                    }
                    catch (Exception exception)
                    {
                        MessageBox.Show(
                            owner,
                            $"场次“{sessionName}”及其记录已删除，但无法重新加载场次列表。{Environment.NewLine}{exception.Message}",
                            "场次已删除，列表刷新失败",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                        return;
                    }

                    MessageBox.Show(
                        owner,
                        $"已永久删除场次“{sessionName}”及其全部本地记录。",
                        "场次删除完成",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    continue;
                }

                if (dialog.SelectedSession is { } selected)
                {
                    await viewModel.SelectSessionAsync(selected.Id);
                }

                return;
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(owner, exception.Message, "场次操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal static async Task<bool> DeleteSessionIfConfirmedAsync(
        MainViewModel viewModel,
        long sessionId,
        MessageBoxResult confirmation)
    {
        if (confirmation != MessageBoxResult.OK)
        {
            return false;
        }

        await viewModel.DeleteSessionAsync(sessionId);
        return true;
    }

    private async void EditSession_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            var session = await _viewModel.GetSessionAsync();
            if (session is null)
            {
                return;
            }
            var dialog = new SessionEditorWindow(session) { Owner = Window.GetWindow(this) };
            WindowMotion.Attach(dialog, () => _viewModel?.AnimationsEnabled ?? true);
            if (dialog.ShowDialog() == true && dialog.Result is { } result)
            {
                await _viewModel.UpdateCurrentSessionInfoAsync(result.OperatorCallsign,
                    result.RepeaterName, result.WorkbookPath, result.SheetName);
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "场次信息未保存", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ToggleSessionStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        var reopen = string.Equals(_viewModel.SessionStatus, "已结束", StringComparison.Ordinal);
        if (!reopen)
        {
            var answer = MessageBox.Show(
                "结束当前场次后将停止继续录入，但记录仍可查看和导出；之后可以再次点击此按钮重新打开。",
                "结束本场？", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK)
            {
                return;
            }
        }

        try
        {
            await _viewModel.SetCurrentSessionStatusAsync(reopen);
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "场次状态未保存", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenQuickWindow_Click(object sender, RoutedEventArgs e) => ToggleQuickWindow();

    internal void ToggleQuickWindowFromHotkey() => ToggleQuickWindow();

    private void ToggleQuickWindow()
    {
        if (_viewModel is null) return;
        if (_quickWindow is null)
        {
            _quickWindow = new QuickWindow
            {
                DataContext = _viewModel,
                Owner = Window.GetWindow(this)
            };
            WindowMotion.Attach(_quickWindow, () => _viewModel?.AnimationsEnabled ?? true);
            _quickWindow.Closed += (_, _) => _quickWindow = null;
        }
        if (_quickWindow.IsVisible)
        {
            _quickWindow.Hide();
        }
        else
        {
            _quickWindow.Show();
            _quickWindow.Activate();
        }
    }

    internal static bool MatchesShortcut(MainViewModel? viewModel, KeyEventArgs e, string actionKey)
    {
        var gesture = viewModel?.GetShortcut(actionKey)?.Gesture;
        return gesture is not null && ShortcutGesture.Matches(gesture, e);
    }

    private void AnimatePage(FrameworkElement page) =>
        WindowMotion.PlayPageEntrance(page, ShouldAnimate());

    private bool ShouldAnimate() => _isVisualReady
        && WindowMotion.IsMotionEnabled(_viewModel?.AnimationsEnabled ?? true);

    internal void SetPreviewInputText() => QuickPage.SetPreviewInputText();

    internal void SetPreviewRecordingData() => RecordingPage.SetPreviewRecordingData();

    public void Dispose()
    {
        _attributionTimer?.Stop();
        _attributionTimer = null;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.SubmissionSucceeded -= ViewModel_SubmissionSucceeded;
            _viewModel.QuickWindowRequested -= ViewModel_QuickWindowRequested;
            _viewModel = null;
        }
        QuickPage.Dispose();
        RecordsPage.Dispose();
        RecordingPage.Dispose();
        GC.SuppressFinalize(this);
    }
}
