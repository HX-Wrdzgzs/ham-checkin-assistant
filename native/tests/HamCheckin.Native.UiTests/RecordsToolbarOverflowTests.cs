using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HamCheckin.Native.App.Views.Pages;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// #354 合同：详情展开态（compact 窄窗）列表列被压窄时，工具栏按钮区换行，
/// 尾部「导出」按钮右缘不得越过列表列/详情面板边界；100% 宽态横排单行合同不回归。
/// </summary>
[Collection("Native WPF application")]
public sealed class RecordsToolbarOverflowTests
{
    private readonly WpfDispatcherFixture _fixture;

    public RecordsToolbarOverflowTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public void ExpandedDetailsNarrowStateWrapsToolbarAndKeepsExportButtonInsideListColumn()
    {
        _fixture.Run(() =>
        {
            var page = new RecordsPage();
            page.UpdateDetailsLayout(900);
            // 首次进入 compact 默认收起详情（既有行为）；模拟用户点「显示详情」展开。
            var toggle = (Button)page.FindName("ToggleRecordDetailsButton")!;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
            ArrangeHeadless(page, 900, 700);
            PumpDispatcher();

            var wrap = (WrapPanel)page.FindName("RecordsToolbarButtons")!;
            var toolbar = (Grid)wrap.Parent;
            var export = Descendants<Button>(toolbar)
                .Single(button => (button.Content as string)?.StartsWith("导出", StringComparison.Ordinal) == true);

            // headless 页未挂 PresentationSource，IsVisible 不可靠；用 Visibility 链 + 几何断言。
            Assert.Equal(Visibility.Visible, export.Visibility);
            var exportRight = RightEdge(page, export);
            var toolbarRight = RightEdge(page, toolbar);
            Assert.True(exportRight <= toolbarRight + 1.0,
                $"尾部「导出」右缘 {exportRight:0} 越过工具栏/列表列边界 {toolbarRight:0}（详情展开态应换行防裁切）。");
            Assert.True(wrap.ActualHeight > export.ActualHeight * 1.5,
                $"窄态按钮区未换行（高度 {wrap.ActualHeight:0}），固定宽行仍会溢出被详情面板半裁。");

            page.UpdateDetailsLayout(1600);
            ArrangeHeadless(page, 1600, 700);
            PumpDispatcher();

            // 宽态下「显示/收起详情」按钮按既有设计隐藏（compact 专属），余 3 按钮横排单行。
            var visibleButtons = Descendants<Button>(toolbar)
                .Where(button => button.Visibility == Visibility.Visible)
                .ToArray();
            Assert.Equal(3, visibleButtons.Length);
            var rowTops = visibleButtons
                .Select(button => TopEdge(page, button))
                .Distinct()
                .Count();
            Assert.Equal(1, rowTops);
            Assert.True(RightEdge(page, export) <= RightEdge(page, toolbar) + 1.0,
                "100% 宽态「导出」按钮右缘不得越过工具栏边界。");
        });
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

    private static double RightEdge(FrameworkElement root, FrameworkElement element)
    {
        var transform = element.TransformToVisual(root);
        Assert.NotNull(transform);
        return transform!.Transform(new Point(element.ActualWidth, 0)).X;
    }

    private static double TopEdge(FrameworkElement root, FrameworkElement element)
    {
        var transform = element.TransformToVisual(root);
        Assert.NotNull(transform);
        return transform!.Transform(new Point(0, 0)).Y;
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
}