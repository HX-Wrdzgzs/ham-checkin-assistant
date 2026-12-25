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

                var toggle = FindByAutomationId<CheckBox>(view, "training-capture-toggle");
                Assert.NotNull(toggle);
                Assert.False(toggle!.IsChecked == true);

                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await WaitForSettingAsync(training, CaptureSetting, "1");

                Assert.True(viewModel.Training.CaptureEnabled);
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

                await viewModel.Training.ApplyCaptureAsync(true);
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
