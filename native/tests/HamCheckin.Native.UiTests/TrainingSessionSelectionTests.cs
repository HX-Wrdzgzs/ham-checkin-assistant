using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.App.Views.Pages;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Storage;
using HamCheckin.Native.Core.Training;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// #355 回归：TrainingViewModel 重建场次筛选项（Clear→重赋值）后，ComboBox 选择不得
/// 因 record-equal 赋值被 SetProperty 等值判定吞掉通知而保持空白。使用真实 TrainingPage
/// （shim DataContext）与独立临时库，不碰生产库/网络/Excel。
/// </summary>
[Collection("Native WPF application")]
public sealed class TrainingSessionSelectionTests
{
    private readonly WpfDispatcherFixture _fixture;

    public TrainingSessionSelectionTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    /// <summary>TrainingPage 绑定一律走 Training.* 路径；shim 上下文让页面代码隐藏出 null 分支，刷新完全由测试驱动。</summary>
    private sealed class TrainingSurfaceContext
    {
        public TrainingViewModel Training { get; init; } = null!;
    }

    [Fact]
    public Task ReloadKeepsAllSessionsOptionSelectedAndVisible()
    {
        var root = CreateRoot();
        return RunOnUiThread(async () =>
        {
            try
            {
                var (training, _) = await CreateTrainingAsync(root);
                var (page, window) = CreateSurface(training);
                try
                {
                    var combo = FindSessionCombo(page);
                    Assert.NotNull(combo);

                    await training.ReloadAsync();
                    await SettleAsync(page);
                    await WaitForComboSelectionAsync(combo, training);

                    Assert.NotNull(training.SelectedSessionOption);
                    Assert.Null(training.SelectedSessionOption!.SessionId);
                    Assert.Same(training.SelectedSessionOption, combo!.SelectedItem);
                    Assert.Equal("全部场次", SelectionBoxText(combo));

                    // 第二次重建：Clear 抹除选择后必须恢复可见，而不是空白（#355 主场景）。
                    await training.ReloadAsync();
                    await SettleAsync(page);
                    await WaitForComboSelectionAsync(combo, training);

                    Assert.NotNull(training.SelectedSessionOption);
                    Assert.Same(training.SelectedSessionOption, combo!.SelectedItem);
                    Assert.Equal("全部场次", SelectionBoxText(combo));
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                Cleanup(root);
            }
        });
    }

    [Fact]
    public Task ReloadPreservesChosenSessionSelection()
    {
        var root = CreateRoot();
        return RunOnUiThread(async () =>
        {
            try
            {
                var (training, sessionId) = await CreateTrainingAsync(root);
                var (page, window) = CreateSurface(training);
                try
                {
                    var combo = FindSessionCombo(page);
                    Assert.NotNull(combo);

                    await training.ReloadAsync();
                    await SettleAsync(page);
                    await WaitForComboSelectionAsync(combo, training);

                    var sessionOption = training.SessionOptions.FirstOrDefault(
                        option => option.SessionId == sessionId);
                    Assert.NotNull(sessionOption);
                    training.SelectedSessionOption = sessionOption;
                    await WaitForComboSelectionAsync(combo, training);
                    Assert.Same(sessionOption, combo!.SelectedItem);

                    // 重建后新实例与旧值 record-equal（同场次同样本数）也必须恢复选择。
                    await training.ReloadAsync();
                    await SettleAsync(page);
                    await WaitForComboSelectionAsync(combo, training);

                    Assert.NotNull(training.SelectedSessionOption);
                    Assert.Equal(sessionId, training.SelectedSessionOption!.SessionId);
                    Assert.Same(training.SelectedSessionOption, combo!.SelectedItem);
                    var text = SelectionBoxText(combo);
                    Assert.StartsWith($"场次 #{sessionId}", text);
                    Assert.Contains("条样本", text);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                Cleanup(root);
            }
        });
    }

    private static async Task<(TrainingViewModel Training, long SessionId)> CreateTrainingAsync(string root)
    {
        var databasePath = Path.Combine(root, "native.db");
        var store = new NativeStore(databasePath);
        await store.InitializeAsync();
        var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 12, 1));
        var trainingStore = new TrainingDataStore(databasePath);
        await trainingStore.AddSampleAsync(
            BuildSample("session-selection-sample", session.Id, "BA4AAA"));
        return (new TrainingViewModel(trainingStore, null, static () => null), session.Id);
    }

    private static (TrainingPage Page, Window Window) CreateSurface(TrainingViewModel training)
    {
        var page = new TrainingPage { DataContext = new TrainingSurfaceContext { Training = training } };
        var window = new Window { Content = page };
        window.Show();
        window.UpdateLayout();
        return (page, window);
    }

    private Task<bool> RunOnUiThread(Func<Task> action)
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

    private static async Task SettleAsync(FrameworkElement element) =>
        await element.Dispatcher.InvokeAsync(element.UpdateLayout, DispatcherPriority.ApplicationIdle);

    /// <summary>有界等待绑定同步；超时不抛错，交给后续断言报告真实差异。</summary>
    private static async Task WaitForComboSelectionAsync(ComboBox combo, TrainingViewModel training)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (ReferenceEquals(combo.SelectedItem, training.SelectedSessionOption))
            {
                return;
            }

            await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    private static ComboBox FindSessionCombo(TrainingPage page) =>
        FindByAutomationId<ComboBox>(page, "training-filter-session")!;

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

    /// <summary>选择框文本：全局 ComboBox 模板的 ContentSite 即选择区，空选择时无任何 TextBlock。</summary>
    private static string SelectionBoxText(ComboBox combo)
    {
        if (combo.Template?.FindName("ContentSite", combo) is not DependencyObject site)
        {
            return string.Empty;
        }

        var texts = new List<string>();
        CollectTextBlocks(site, texts);
        return string.Join(string.Empty, texts);
    }

    private static void CollectTextBlocks(DependencyObject root, List<string> texts)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is TextBlock { Text.Length: > 0 } textBlock)
            {
                texts.Add(textBlock.Text);
            }

            CollectTextBlocks(child, texts);
        }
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

    private static string CreateRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "HAMCheckin.Native.UiTests", $"training-session-selection-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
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
}