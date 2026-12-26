using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HamCheckin.Native.App.Views.Pages;
using HamCheckin.Native.Core;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// #348 合同：Catalog 列表单元格允许视觉省略，但双击须经详情面板读到全文（不省略、不静默丢弃）；
/// 单击选中行为不变（不打开详情）。
/// </summary>
[Collection("Native WPF application")]
public sealed class CatalogFullTextEntryTests
{
    private const string LongApplicant =
        "江苏省南京市玄武区中继台运维申请单位（长文本用于验证全文路径不被省略）";

    private readonly WpfDispatcherFixture _fixture;

    public CatalogFullTextEntryTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public void DoubleClickOpensFullTextDetailsAndSingleClickOnlySelects()
    {
        _fixture.Run(() =>
        {
            var page = new CatalogPage();
            var context = new FakeCatalogContext();
            var candidate = new DeviceCandidate(
                "中继台", "RK-3000D", "中继设备", LongApplicant, "示例品牌", "工信部目录", 1.0);
            context.CatalogResults.Add(candidate);
            page.DataContext = context;
            ArrangeHeadless(page, 1120, 740);

            var grid = (DataGrid)page.FindName("CatalogResultsGrid")!;
            var details = (FrameworkElement)page.FindName("CatalogDetailsBorder")!;
            var cell = WaitForCell(grid);
            Assert.NotNull(cell);

            cell.RaiseEvent(new MouseButtonEventArgs(
                Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent
            });
            PumpDispatcher();
            Assert.Same(candidate, grid.SelectedItem);
            Assert.Equal(Visibility.Collapsed, details.Visibility);

            // headless 夹具中从 DataGridCell 隧穿 Raise 不沿可视树上行（WPF 路由限制）；
            // grid 级 Raise 覆盖「双击行」入口（用户裁定的入口形态），单击路径已单独证明不变。
            grid.RaiseEvent(new MouseButtonEventArgs(
                Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = DataGrid.PreviewMouseDoubleClickEvent
            });
            PumpDispatcher();
            Assert.Equal(Visibility.Visible, details.Visibility);
            Assert.Same(candidate, details.DataContext);

            var applicant = Descendants<TextBlock>(details).FirstOrDefault(t => t.Text == LongApplicant);
            Assert.NotNull(applicant);
            Assert.Equal(TextWrapping.Wrap, applicant!.TextWrapping);
            Assert.Equal(TextTrimming.None, applicant.TextTrimming);

            var close = Descendants<Button>(details).Single(b => Equals(b.Content, "收起"));
            close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, close));
            Assert.Equal(Visibility.Collapsed, details.Visibility);
        });
    }

    private static DataGridCell? WaitForCell(DataGrid grid)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            PumpDispatcher();
            grid.UpdateLayout();
            var cell = Descendants<DataGridCell>(grid)
                .FirstOrDefault(candidate => candidate.DataContext is DeviceCandidate);
            if (cell is not null)
            {
                return cell;
            }
        }

        return null;
    }

    private static void ArrangeHeadless(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    private static void PumpDispatcher(int frames = 2)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        for (var index = 0; index < frames; index++)
        {
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ApplicationIdle);
            Dispatcher.PushFrame(frame);
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var deeper in Descendants<T>(child))
            {
                yield return deeper;
            }
        }
    }

    private sealed class FakeCatalogContext
    {
        public ObservableCollection<DeviceCandidate> CatalogResults { get; } = new();
    }
}