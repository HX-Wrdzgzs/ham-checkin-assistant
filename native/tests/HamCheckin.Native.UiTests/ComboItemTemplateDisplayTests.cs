using System.Net;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HamCheckin.Native.App.Media;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.App.Views.Pages;
using HamCheckin.Native.Core.Storage.NativeBackups;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// #353 回归：麦克风、局域网监听地址、Native 备份包三个下拉曾以 DisplayMemberPath 绑定对象项，
/// 但全局 ComboBox 模板不读取 DMP，选择框与列表项回退裸 ToString。逐页 ItemTemplate 后，
/// 两者都必须显示项的显示属性（DisplayName / Display），选择绑定行为不变。
/// </summary>
[Collection("Native WPF application")]
public sealed class ComboItemTemplateDisplayTests
{
    private readonly WpfDispatcherFixture _fixture;

    public ComboItemTemplateDisplayTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public void RecordingMicrophoneComboShowsDisplayNameNotBareToString()
    {
        RunOnUi(() =>
        {
            var device = new MicrophoneDevice(0, "麦克风阵列（预览设备）");
            var page = new RecordingPage();
            var combo = (ComboBox)page.FindName("MicrophoneComboBox")!;
            combo.ItemsSource = new[] { device };
            combo.SelectedIndex = 0;
            var window = new Window { Content = page };
            window.Show();
            window.UpdateLayout();
            try
            {
                Assert.True(string.IsNullOrEmpty(combo.DisplayMemberPath),
                    "DisplayMemberPath 必须移除（全局 ComboBox 模板不读取 DMP）。");
                Assert.NotNull(combo.ItemTemplate);
                Assert.Equal(device.DisplayName, SelectionBoxText(combo));
                AssertDropdownItemText(combo, device.DisplayName);
            }
            finally
            {
                window.Close();
                page.Dispose();
            }
        });
    }

    [Fact]
    public void LanAddressComboShowsDisplayNotBareToString()
    {
        RunOnUi(() =>
        {
            var viewModel = MainViewModel.CreatePreview();
            var panel = viewModel.LanPanel;
            if (panel.AddressOptions.Count == 0)
            {
                // 无网卡的宿主上保持用例确定性；显示断言只依赖选中项的 Display。
                panel.AddressOptions.Add(new LanAddressOption(IPAddress.Loopback, "127.0.0.1 · 环回（测试）"));
            }

            var selected = panel.AddressOptions[0];
            panel.SelectedAddress = selected;
            var page = new LanPage { DataContext = viewModel };
            var window = new Window { Content = page };
            window.Show();
            window.UpdateLayout();
            try
            {
                var combo = FindByAutomationId<ComboBox>(page, "lan-address");
                Assert.NotNull(combo);
                Assert.True(string.IsNullOrEmpty(combo!.DisplayMemberPath),
                    "DisplayMemberPath 必须移除（全局 ComboBox 模板不读取 DMP）。");
                Assert.NotNull(combo.ItemTemplate);

                // 选择绑定不变：TwoWay 仍把 VM 选中项同步进选择框。
                Assert.Same(selected, combo.SelectedItem);
                Assert.Equal(selected.Display, SelectionBoxText(combo));
                AssertDropdownItemText(combo, selected.Display);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NativeBackupComboShowsDisplayNameNotBareToString()
    {
        RunOnUi(() =>
        {
            var viewModel = MainViewModel.CreatePreview();
            var manifest = new NativeBackupManifest
            {
                Sequence = 7,
                CreatedAtUtc = new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero),
                State = "已验证"
            };
            viewModel.NativeBackupPackages.Add(manifest);
            viewModel.SelectedNativeBackup = manifest;
            var page = new SettingsPage { DataContext = viewModel };
            var window = new Window { Content = page };
            window.Show();
            window.UpdateLayout();
            try
            {
                var combo = FindByAutomationId<ComboBox>(page, "native-backup-package-selector");
                Assert.NotNull(combo);
                Assert.True(string.IsNullOrEmpty(combo!.DisplayMemberPath),
                    "DisplayMemberPath 必须移除（全局 ComboBox 模板不读取 DMP）。");
                Assert.NotNull(combo.ItemTemplate);
                Assert.Same(manifest, combo.SelectedItem);

                var expected = manifest.DisplayName;
                Assert.DoesNotContain("NativeBackupManifest", expected);
                Assert.Equal(expected, SelectionBoxText(combo));
                AssertDropdownItemText(combo, expected);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>断言在 UI 线程抛出时回传调用线程，避免未处理异常崩溃测试宿主。</summary>
    private void RunOnUi(Action action)
    {
        Exception? failure = null;
        _fixture.Run(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>打开下拉并等待首项容器生成；容器文本必须与选择框一致地走 ItemTemplate。</summary>
    private static void AssertDropdownItemText(ComboBox combo, string expected)
    {
        combo.IsDropDownOpen = true;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        ComboBoxItem? container = null;
        while (DateTime.UtcNow < deadline && container is null)
        {
            var pump = Dispatcher.CurrentDispatcher.InvokeAsync(
                new Action(() => { }), DispatcherPriority.ApplicationIdle);
            if (pump.Wait(TimeSpan.FromSeconds(2)) != DispatcherOperationStatus.Completed)
            {
                throw new TimeoutException("下拉容器等待未在 2 秒内让出调度器。");
            }

            container = combo.ItemContainerGenerator.ContainerFromIndex(0) as ComboBoxItem;
        }

        Assert.NotNull(container);
        var texts = new List<string>();
        CollectTextBlocks(container!, texts);
        Assert.Equal(expected, string.Join(string.Empty, texts));
        combo.IsDropDownOpen = false;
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
}