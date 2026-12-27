using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.App.Views;
using HamCheckin.Native.App.Views.Pages;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Training;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// 训练数据 UI 切片：导航项 → 训练数据页与统计区、设置卡片开关与库内设置一致、
/// 采集钩子只在开启时落一条已确认样本。全部使用独立临时数据根，不碰生产库/网络/Excel。
/// </summary>
[Collection("Native WPF application")]
public sealed class TrainingUiTests
{
    private const string CaptureSetting = "training.capture.enabled";

    private readonly WpfDispatcherFixture _fixture;

    public TrainingUiTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public Task NavigationItemOpensTrainingPageAndShowsSampleTotal()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 1));
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);
                await training.AddSampleAsync(BuildSample("ui-sample-1", session.Id, "BA4AAA"));
                await training.AddSampleAsync(BuildSample("ui-sample-2", session.Id, "BA4BBB"));

                viewModel = CreateViewModel(root, store);
                await viewModel.InitializeAsync();
                await AwaitStartupAsync(viewModel);
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                await RefreshBindingsAsync(view);

                var navLabel = Assert.IsType<TextBlock>(view.FindName("TrainingNavLabel"));
                Assert.Equal("训练数据", navLabel.Text);
                var navItem = FindByAutomationId<RadioButton>(view, "nav-training");
                Assert.NotNull(navItem);
                Assert.Equal("训练数据", AutomationProperties.GetName(navItem!));

                navItem!.IsChecked = true;
                await RefreshBindingsAsync(view);

                var page = Assert.IsType<TrainingPage>(view.FindName("TrainingPage"));
                Assert.Equal(Visibility.Visible, page.Visibility);
                Assert.Equal("Training", viewModel.CurrentPage);

                var total = FindByAutomationId<TextBlock>(page, "training-stat-total");
                var confirmed = FindByAutomationId<TextBlock>(page, "training-stat-confirmed");
                Assert.NotNull(total);
                Assert.NotNull(confirmed);
                Assert.Equal("样本总数 2", total!.Text);
                Assert.Equal("已确认 2", confirmed!.Text);
                Assert.Equal(2, viewModel.Training.Samples.Count);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }

                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task SettingsCaptureToggleDefaultsOffAndPersistsAcrossRestart()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);

                viewModel = CreateViewModel(root, store);
                await viewModel.InitializeAsync();
                await AwaitStartupAsync(viewModel);
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                view.ShowPage("Settings");
                await RefreshBindingsAsync(view);

                Assert.False(viewModel.Training.CaptureEnabled);
                Assert.Equal("false", await training.GetSettingAsync(CaptureSetting));
                Assert.Equal(TrainingServiceDefaults.DefaultEndpoint, viewModel.Training.Endpoint);
                Assert.Equal(string.Empty, viewModel.Training.EndpointError);

                var toggle = FindByAutomationId<CheckBox>(view, "training-capture-toggle");
                Assert.NotNull(toggle);
                Assert.False(toggle!.IsChecked == true);

                toggle.IsChecked = true;
                var dialogFailure = ClickToggleExpectingPrivacyDialog(toggle, window, agree: true);
                Assert.Null(dialogFailure);
                await WaitForSettingAsync(training, CaptureSetting, "1");

                Assert.True(viewModel.Training.CaptureEnabled);
                Assert.False(viewModel.Training.RequiresConsent);
                Assert.Equal(TrainingConsentPolicy.CurrentVersion, await training.GetSettingAsync("training.privacy.consent_version"));
                Assert.False(string.IsNullOrWhiteSpace(
                    await training.GetSettingAsync("training.privacy.consented_at")));
                await RefreshBindingsAsync(view);
                Assert.True(toggle.IsChecked == true);

                var reopenedOn = await ReopenAsync();
                Assert.True(reopenedOn.CaptureEnabled);

                toggle.IsChecked = false;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitForSettingAsync(training, CaptureSetting, "0");

                Assert.False(viewModel.Training.CaptureEnabled);
                var reopenedOff = await ReopenAsync();
                Assert.False(reopenedOff.CaptureEnabled);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }

                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public void PrivacyAgreementWindowEnablesAgreeButtonOnlyAfterScrollingToEnd()
    {
        _fixture.Run(() =>
        {
            var window = new PrivacyAgreementWindow();
            Exception? failure = null;
            var enabledBeforeScroll = true;
            var enabledAfterScroll = false;
            window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    try
                    {
                        var scroll = Assert.IsType<ScrollViewer>(window.FindName("AgreementScroll"));
                        var agree = Assert.IsType<Button>(window.FindName("AgreeButton"));
                        if (scroll.ExtentHeight <= scroll.ViewportHeight + 2)
                        {
                            throw new InvalidOperationException("协议正文应超出视口以要求滚动阅读。");
                        }

                        enabledBeforeScroll = agree.IsEnabled;
                        scroll.ScrollToEnd();
                        window.UpdateLayout();
                        enabledAfterScroll = agree.IsEnabled;
                        agree.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, agree));
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                        window.Close();
                    }
                }));
            var result = window.ShowDialog();
            Assert.Null(failure);
            Assert.False(enabledBeforeScroll, "未滚动到底前「我已阅读并同意」应保持禁用。");
            Assert.True(enabledAfterScroll, "滚动到底后「我已阅读并同意」应启用。");
            Assert.True(result == true);
            Assert.True(window.Accepted);
        });
    }

    [Fact]
    public void PrivacyAgreementWindowCancelDoesNotAccept()
    {
        _fixture.Run(() =>
        {
            var window = new PrivacyAgreementWindow();
            Exception? failure = null;
            window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    try
                    {
                        var cancel = Assert.IsType<Button>(window.FindName("CancelButton"));
                        cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cancel));
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                        window.Close();
                    }
                }));
            var result = window.ShowDialog();
            Assert.Null(failure);
            Assert.False(result == true);
            Assert.False(window.Accepted);
        });
    }

    [Fact]
    public Task CancellingPrivacyAgreementKeepsCaptureOffAndWritesNoConsent()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);

                viewModel = CreateViewModel(root, store);
                await viewModel.InitializeAsync();
                await AwaitStartupAsync(viewModel);
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                view.ShowPage("Settings");
                await RefreshBindingsAsync(view);

                var toggle = FindByAutomationId<CheckBox>(view, "training-capture-toggle");
                Assert.NotNull(toggle);
                toggle!.IsChecked = true;
                var dialogFailure = ClickToggleExpectingPrivacyDialog(toggle, window, agree: false);
                await RefreshBindingsAsync(view);

                Assert.Null(dialogFailure);
                Assert.False(viewModel.Training.CaptureEnabled);
                Assert.False(toggle.IsChecked == true);
                Assert.True(viewModel.Training.RequiresConsent);
                Assert.Equal("false", await training.GetSettingAsync(CaptureSetting));
                Assert.Equal(string.Empty, await training.GetSettingAsync("training.privacy.consent_version") ?? string.Empty);
                // 首次运行没有旧同意：应提示阅读并同意隐私协议，而不是「协议已更新」。
                Assert.Contains("请阅读并同意《用户隐私协议》", viewModel.Training.PageStatus);
                Assert.DoesNotContain("隐私协议已更新", viewModel.Training.PageStatus);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }

                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task FreshRootShowsDefaultEndpointWithoutError()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();

                viewModel = CreateViewModel(root, store);
                await viewModel.InitializeAsync();
                await AwaitStartupAsync(viewModel);
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                view.ShowPage("Settings");
                await RefreshBindingsAsync(view);

                Assert.Equal(TrainingServiceDefaults.DefaultEndpoint, viewModel.Training.Endpoint);
                Assert.Equal(string.Empty, viewModel.Training.EndpointError);
                var endpointBox = FindByAutomationId<TextBox>(view, "training-endpoint");
                Assert.NotNull(endpointBox);
                Assert.Equal(TrainingServiceDefaults.DefaultEndpoint, endpointBox!.Text);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }

                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task ExplicitlyClearedEndpointStaysEmptyAfterReopen()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);

                var first = new TrainingViewModel(training, null, static () => null);
                await first.InitializeAsync();
                Assert.Equal(TrainingServiceDefaults.DefaultEndpoint, first.Endpoint);
                Assert.Equal(string.Empty, first.EndpointError);

                first.Endpoint = string.Empty;
                await first.ApplyEndpointAsync();
                Assert.Equal("1", await training.GetSettingAsync("training.contribution.endpoint_touched"));

                var reopened = await ReopenAsync();
                Assert.Equal(string.Empty, reopened.Endpoint);
                Assert.NotEqual(string.Empty, reopened.EndpointError);
            }
            finally
            {
                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task LegacyConsentVersionOneRequiresReconfirmation()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);
                await training.SetSettingAsync("training.privacy.consent_version", "1");
                await training.SetSettingAsync("training.capture.enabled", "1");
                await training.SetSettingAsync("training.contribution.enabled", "1");
                await training.AddSampleAsync(BuildSample("legacy-v1-sample", 1, "BA4V1X"));
                Assert.True(await training.EnqueueForUploadAsync("legacy-v1-sample"));

                var viewModel = new TrainingViewModel(training, null, static () => null);
                await viewModel.InitializeAsync();

                // 旧版本同意在启动时失效：采集关闭、贡献暂停、待上传队列清空。
                Assert.True(viewModel.RequiresConsent);
                Assert.False(viewModel.CaptureEnabled);
                Assert.False(viewModel.ContributionEnabled);
                Assert.Equal("0", await training.GetSettingAsync("training.capture.enabled"));
                Assert.Equal("0", await training.GetSettingAsync("training.contribution.enabled"));
                Assert.False((await training.GetStatisticsAsync()).ByUploadState
                    .ContainsKey(TrainingUploadState.Queued));
                Assert.Contains("隐私协议已更新", viewModel.PageStatus);

                Assert.True(await viewModel.AcceptConsentAsync());
                Assert.False(viewModel.RequiresConsent);
                Assert.Equal(TrainingConsentPolicy.CurrentVersion, await training.GetSettingAsync("training.privacy.consent_version"));
                Assert.False(string.IsNullOrWhiteSpace(
                    await training.GetSettingAsync("training.privacy.consented_at")));
            }
            finally
            {
                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task ApplyCaptureWithoutConsentIsRefusedAndLeavesSettingsOff()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);

                var viewModel = new TrainingViewModel(training, null, static () => null);
                await viewModel.InitializeAsync();
                Assert.True(viewModel.RequiresConsent);

                await viewModel.ApplyCaptureAsync(true);

                Assert.False(viewModel.CaptureEnabled);
                Assert.Equal("false", await training.GetSettingAsync("training.capture.enabled"));
                Assert.True(viewModel.RequiresConsent);
                Assert.Contains("请先同意隐私协议", viewModel.PageStatus);
            }
            finally
            {
                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task SettingsUsageStatsToggleDefaultsOnAndPersists()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);

                viewModel = CreateViewModel(root, store);
                await viewModel.InitializeAsync();
                await AwaitStartupAsync(viewModel);
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                view.ShowPage("Settings");
                await RefreshBindingsAsync(view);

                Assert.True(viewModel.UsageStatsEnabled);
                var toggle = FindByAutomationId<CheckBox>(view, "usage-stats-toggle");
                Assert.NotNull(toggle);
                Assert.True(toggle!.IsChecked == true);
                var hint = FindByAutomationId<TextBlock>(view, "usage-stats-hint");
                Assert.NotNull(hint);
                Assert.Contains("可随时关闭", hint!.Text);

                toggle.IsChecked = false;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitForSettingAsync(training, "usage.analytics.enabled", "0");
                Assert.False(viewModel.UsageStatsEnabled);

                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitForSettingAsync(training, "usage.analytics.enabled", "1");
                Assert.True(viewModel.UsageStatsEnabled);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }

                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task SubmitCapturesConfirmedSampleOnlyWhileCaptureIsOn()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            MainViewModel? viewModel = null;
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();
                var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 1));
                var training = new TrainingDataStore(AppPaths.NativeDatabasePath);

                viewModel = CreateViewModel(root, store);
                await viewModel.InitializeAsync();
                await AwaitStartupAsync(viewModel);

                Assert.True(await viewModel.Training.AcceptConsentAsync());
                Assert.False(viewModel.Training.RequiresConsent);
                await viewModel.Training.ApplyCaptureAsync(true);
                Assert.True(viewModel.Training.CaptureEnabled);
                viewModel.SetInputText("BA4ZZZ NJXW R6 5W");
                await viewModel.SubmitForTestingAsync();

                var submitted = viewModel.Checkins[0];
                var captured = await training.QuerySamplesAsync(
                    new TrainingSampleFilter { IncludeUnconfirmed = true });
                Assert.Single(captured);
                var sample = captured[0];
                Assert.True(sample.Confirmed);
                Assert.Equal(submitted.Callsign, sample.Final[TrainingFieldNames.Callsign]);
                Assert.Equal(submitted.Callsign, sample.Parsed[TrainingFieldNames.Callsign].Value);
                Assert.Equal(submitted.Id, sample.CheckinId);
                Assert.Equal(session.Id, sample.SessionId);
                Assert.Equal(TrainingOrigin.Rule, sample.Origin);
                Assert.True(sample.RawInputAvailable);
                Assert.Equal("BA4ZZZ NJXW R6 5W", sample.RawInput);
                Assert.Equal(1, (await training.GetStatisticsAsync()).TotalSamples);

                await viewModel.Training.ApplyCaptureAsync(false);
                viewModel.SetInputText("BA4YYY NJXW R6 5W");
                await viewModel.SubmitForTestingAsync();

                Assert.Equal(2, await store.CountCheckinsAsync(session.Id));
                Assert.Equal(1, (await training.GetStatisticsAsync()).TotalSamples);
                Assert.Single(await training.QuerySamplesAsync(
                    new TrainingSampleFilter { IncludeUnconfirmed = true }));
            }
            finally
            {
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }

                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task TrainingPageExposesLoadingOverlayAndShowsEmptyStateOnlyWhenIdle()
    {
        var root = CreateRoot();
        var previousRootWasOverridden = AppPaths.IsOverridden;
        var previousRoot = AppPaths.Root;
        var previousNetworkMode = RuntimeOptions.DisableNetwork;

        return RunOnUiThreadAsync(async () =>
        {
            MainViewModel? viewModel = null;
            MainView? view = null;
            Window? window = null;
            try
            {
                AppPaths.ConfigureDataRoot(root);
                RuntimeOptions.Configure(disableNetwork: true, storeDelayMilliseconds: 0);
                var store = new NativeStore(AppPaths.NativeDatabasePath);
                await store.InitializeAsync();

                viewModel = CreateViewModel(root, store);
                await viewModel.InitializeAsync();
                await AwaitStartupAsync(viewModel);
                view = new MainView { DataContext = viewModel };
                window = new Window
                {
                    Width = 1_440,
                    Height = 900,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = view
                };
                window.Show();
                window.UpdateLayout();
                view.ShowPage("Training");
                await RefreshBindingsAsync(view);
                await viewModel.Training.ReloadAsync();
                await WaitUntilAsync(() => !viewModel!.Training.IsLoading);
                await RefreshBindingsAsync(view);

                var page = Assert.IsType<TrainingPage>(view.FindName("TrainingPage"));
                Assert.Equal(Visibility.Visible, page.Visibility);

                var loadingOverlay = FindByAutomationId<Border>(page, "training-loading");
                Assert.NotNull(loadingOverlay);
                Assert.Equal(Visibility.Collapsed, loadingOverlay!.Visibility);

                var emptyState = FindByAutomationId<TextBlock>(page, "training-empty-state");
                Assert.NotNull(emptyState);
                Assert.True(emptyState!.IsVisible, "空库且非加载时，空态提示应可见。");
                Assert.True(viewModel.Training.IsEmpty);
                Assert.False(viewModel.Training.IsLoading);
            }
            finally
            {
                window?.Close();
                view?.Dispose();
                if (viewModel is not null)
                {
                    await viewModel.DisposeAsync();
                }

                ResetRuntime(previousNetworkMode, previousRootWasOverridden, previousRoot);
                Cleanup(root);
            }
        });
    }

    /// <summary>
    /// 点击开关并自动操作随后的模态隐私协议弹窗：回调在嵌套消息泵里运行，
    /// 断言失败会先关窗把异常带回调用方，避免模态循环卡死。
    /// </summary>
    private static Exception? ClickToggleExpectingPrivacyDialog(CheckBox toggle, Window owner, bool agree)
    {
        Exception? failure = null;
        owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                PrivacyAgreementWindow? dialog = null;
                foreach (Window candidate in Application.Current.Windows)
                {
                    if (candidate is PrivacyAgreementWindow privacy)
                    {
                        dialog = privacy;
                    }
                }

                if (dialog is null)
                {
                    throw new InvalidOperationException("未找到隐私协议弹窗。");
                }

                if (!agree)
                {
                    var cancel = Assert.IsType<Button>(dialog.FindName("CancelButton"));
                    cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cancel));
                    return;
                }

                var scroll = Assert.IsType<ScrollViewer>(dialog.FindName("AgreementScroll"));
                scroll.ScrollToEnd();
                dialog.UpdateLayout();
                var agreeButton = Assert.IsType<Button>(dialog.FindName("AgreeButton"));
                if (!agreeButton.IsEnabled)
                {
                    throw new InvalidOperationException("滚动到底后「我已阅读并同意」仍禁用。");
                }

                agreeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, agreeButton));
            }
            catch (Exception exception)
            {
                failure = exception;
                foreach (Window candidate in Application.Current.Windows)
                {
                    if (candidate is PrivacyAgreementWindow)
                    {
                        candidate.Close();
                    }
                }
            }
        }));
        toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
        return failure;
    }

    private static TrainingSample BuildSample(string sampleId, long sessionId, string callsign)
    {
        var fields = new[] { "callsign", "qth", "device", "antenna", "power", "signal", "note" };
        var final = new Dictionary<string, string>(StringComparer.Ordinal);
        var parsed = new Dictionary<string, ParseField>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            final[field] = string.Equals(field, "callsign", StringComparison.Ordinal) ? callsign : string.Empty;
            parsed[field] = string.Equals(field, "callsign", StringComparison.Ordinal)
                ? new ParseField(callsign, "输入", 1.0, callsign)
                : ParseField.Empty;
        }

        return new TrainingSample(
            sampleId,
            sessionId,
            null,
            "2026-12-02T08:00:00Z",
            TrainingOrigin.Rule,
            confirmed: true,
            rawInputAvailable: true,
            rawInput: callsign + " NJXW R6 5W",
            TrainingInputChannel.Keyboard,
            [callsign, "NJXW", "R6", "5W"],
            Array.Empty<string>(),
            "test-parser-1",
            TrainingNoteOrigin.None,
            parsed,
            final,
            confirmedAt: "2026-12-02T08:00:00Z");
    }

    private static async Task<TrainingViewModel> ReopenAsync()
    {
        var reopened = new TrainingViewModel(
            new TrainingDataStore(AppPaths.NativeDatabasePath), null, static () => null);
        await reopened.InitializeAsync();
        return reopened;
    }

    private static MainViewModel CreateViewModel(string root, NativeStore store) =>
        new(new CatalogService(), store,
            catalogDataRoot: Path.Combine(root, "data"), importLegacyDatabase: false);

    private static async Task AwaitStartupAsync(MainViewModel viewModel)
    {
        if (viewModel.StartupUpdateCheckTask is not null)
        {
            await viewModel.StartupUpdateCheckTask.WaitAsync(TimeSpan.FromSeconds(30));
        }

        if (viewModel.StartupCatalogLoadTask is not null)
        {
            await viewModel.StartupCatalogLoadTask.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static async Task RefreshBindingsAsync(MainView view) =>
        await view.Dispatcher.InvokeAsync(view.UpdateLayout, DispatcherPriority.ApplicationIdle);

    /// <summary>有界等待：每次让出一次调度器再复查条件，绝不 sleep 死等。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Dispatcher.Yield(DispatcherPriority.Background);
        }

        Assert.Fail("条件未在 10 秒内满足。");
    }

    /// <summary>有界等待：每次让出一次调度器再读库，绝不 sleep 死等。</summary>
    private static async Task WaitForSettingAsync(
        TrainingDataStore training,
        string key,
        string expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (string.Equals(await training.GetSettingAsync(key), expected, StringComparison.Ordinal))
            {
                return;
            }

            await Dispatcher.Yield(DispatcherPriority.Background);
        }

        Assert.Fail($"设置 {key} 未在 10 秒内变为 {expected}。");
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "HAMCheckin.Native.UiTests", $"training-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void ResetRuntime(
        bool previousNetworkMode,
        bool previousRootWasOverridden,
        string previousRoot)
    {
        RuntimeOptions.Configure(fixedNow: null, disableNetwork: previousNetworkMode, storeDelayMilliseconds: 0);
        AppPaths.ConfigureDataRoot(previousRootWasOverridden ? previousRoot : null);
        SqliteConnection.ClearAllPools();
    }

    private static void Cleanup(string root)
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
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T typed
                && string.Equals(
                    AutomationProperties.GetAutomationId(typed), automationId, StringComparison.Ordinal))
            {
                return typed;
            }

            var found = FindByAutomationId<T>(child, automationId);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private Task<bool> RunOnUiThreadAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.Run(async () =>
        {
            try
            {
                await action();
                completion.TrySetResult(true);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        });
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }
}
