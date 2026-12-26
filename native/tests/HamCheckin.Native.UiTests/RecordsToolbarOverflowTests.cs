using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.Views.Pages;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// #354/#359 合同：compact 窄窗下工具栏独占页头第二行并在需要时换行，任何按钮右缘
/// 不得越过列表列/详情面板边界；200% 字号 + 收起详情时标题/提示/记录区仍可读可显；
/// 100% 宽态横排单行合同不回归。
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
            // #359 起 compact 态工具栏独占页头第二行，900px 展开态全宽可单行容纳 4 按钮；
            // #354 真正要守的合同是任何按钮都不得横向越过工具栏/列表列边界（被详情面板半裁）。
            Assert.Equal(Visibility.Visible, export.Visibility);
            var toolbarRight = RightEdge(page, toolbar);
            foreach (var button in Descendants<Button>(toolbar).Where(button => button.Visibility == Visibility.Visible))
            {
                Assert.True(RightEdge(page, button) <= toolbarRight + 1.0,
                    $"按钮「{button.Content}」右缘 {RightEdge(page, button):0} 越过工具栏/列表列边界 {toolbarRight:0}。");
            }

            // 更窄（696px 窗宽 → 页面内宽约 592px）时全宽也容不下 4 按钮，WrapPanel 必须换行而非横向溢出。
            page.UpdateDetailsLayout(696);
            ArrangeHeadless(page, 592, 700);
            PumpDispatcher();
            Assert.True(RightEdge(page, export) <= RightEdge(page, toolbar) + 1.0,
                "696px compact 展开态「导出」右缘越过工具栏/列表列边界。");
            Assert.True(wrap.ActualHeight > export.ActualHeight * 1.5,
                $"696px compact 展开态按钮区未换行（高度 {wrap.ActualHeight:0}），按钮会横向溢出。");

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
            // 100% 宽态合同：工具栏在标题右侧同一行，而非跳到第二行。
            var title = Descendants<TextBlock>(toolbar).Single(text => text.Text == "本场记录");
            Assert.Equal(0, Grid.GetRow(wrap));
            Assert.Equal(1, Grid.GetColumn(wrap));
            Assert.True(LeftEdge(page, wrap) >= RightEdge(page, title),
                "100% 宽态工具栏应位于标题右侧，不得压叠标题。");
        });
    }

    [Fact]
    public void CollapsedDetailsCompactAt200PercentKeepsHeaderTextAndGridReadable()
    {
        _fixture.Run(() =>
        {
            var originals = ScaleAllFontTokens(Application.Current!.Resources, 2.0);
            try
            {
                var page = new RecordsPage();
                // 实机复现：853px 窗宽触发 compact；收起详情是进入 compact 的默认态。
                page.UpdateDetailsLayout(853);
                // 853 窗宽减 72px 图标侧栏与页面内外边距后，记录页实际宽度约 749。
                ArrangeHeadless(page, 749, 520);
                PumpDispatcher();

                AssertCompactHeaderReadable(page, 749, expectFullWidthColumn: 500);
            }
            finally
            {
                RestoreResources(originals);
            }
        });
    }

    // 200% 字号下按旧固定阈值（1_180）判为宽态的窗宽：阈值随字号等比放大后应落入 compact，
    // 标题/计数不再被按钮列压扁、记录区仍有可读高度、按钮不越界。
    [Theory]
    [InlineData(1_180, 958)]
    [InlineData(1_440, 1_218)]
    public void WideShellAt200PercentUsesCompactHeaderWithoutSqueezingHeaderOrGrid(double shellWidth, double pageWidth)
    {
        _fixture.Run(() =>
        {
            var originals = ScaleAllFontTokens(Application.Current!.Resources, 2.0);
            try
            {
                var page = new RecordsPage();
                page.UpdateDetailsLayout(shellWidth);
                // 窗宽减宽态 190px 侧栏与页面内外边距 32px 后即记录页实际宽度。
                ArrangeHeadless(page, pageWidth, 520);
                PumpDispatcher();

                AssertCompactHeaderReadable(page, pageWidth, expectFullWidthColumn: pageWidth - 40);
            }
            finally
            {
                RestoreResources(originals);
            }
        });
    }

    private static void AssertCompactHeaderReadable(RecordsPage page, double pageWidth, double expectFullWidthColumn)
    {
        var hint = (TextBlock)page.FindName("RecordHintText")!;
        var grid = (DataGrid)page.FindName("RecordsGrid")!;
        var wrap = (WrapPanel)page.FindName("RecordsToolbarButtons")!;
        var header = (Grid)wrap.Parent;
        var title = Descendants<TextBlock>(header).Single(text => text.Text == "本场记录");
        var count = Descendants<TextBlock>(header).Single(text => AutomationProperties.GetAutomationId(text) == "records-total");

        // 工具栏独占页头第二行，标题列获得全宽：标题/计数不越出标题列，提示文本不逐字换行。
        Assert.Equal(1, Grid.GetRow(wrap));
        Assert.Equal(0, Grid.GetColumn(wrap));
        Assert.Equal(Visibility.Visible, hint.Visibility);
        var columnWidth = header.ColumnDefinitions[0].ActualWidth;
        Assert.True(columnWidth >= expectFullWidthColumn,
            $"{pageWidth:0}px 宽 200% 页头标题列仅 {columnWidth:0}，被按钮列挤压。");
        Assert.True(hint.ActualHeight <= hint.FontSize * 3.0,
            $"{pageWidth:0}px 宽 200% 提示文本高 {hint.ActualHeight:0}（字号 {hint.FontSize:0}），已逐字换行成竖条。");
        Assert.True(RightEdge(page, title) <= RightEdge(page, hint) + 1.0,
            $"{pageWidth:0}px 宽 200% 标题右缘 {RightEdge(page, title):0} 超出标题列右缘 {RightEdge(page, hint):0} 被裁切。");
        Assert.True(RightEdge(page, count) <= RightEdge(page, hint) + 1.0,
            $"{pageWidth:0}px 宽 200% 计数右缘 {RightEdge(page, count):0} 超出标题列右缘 {RightEdge(page, hint):0} 被裁切。");

        // 页头行高受控后记录区仍有可读高度。
        Assert.True(grid.ActualHeight >= 150,
            $"{pageWidth:0}px 宽 200% 记录列表高 {grid.ActualHeight:0}，被页头挤成零高或不可读。");

        // 工具栏内全部可见按钮不得越出页头标题列/工具栏边界。
        var toolbarRight = RightEdge(page, wrap);
        foreach (var button in Descendants<Button>(wrap).Where(button => button.Visibility == Visibility.Visible))
        {
            Assert.True(RightEdge(page, button) <= toolbarRight + 1.0,
                $"{pageWidth:0}px 宽 200% 按钮「{button.Content}」右缘 {RightEdge(page, button):0} 越过工具栏边界 {toolbarRight:0}。");
            Assert.True(RightEdge(page, button) <= RightEdge(page, hint) + 1.0,
                $"{pageWidth:0}px 宽 200% 按钮「{button.Content}」右缘 {RightEdge(page, button):0} 越过标题列右缘 {RightEdge(page, hint):0}。");
        }
    }

    // 复用 FontScaleService 的字号/度量令牌全集模拟放大，避免手抄子集与产品缩放漂移。
    private static Dictionary<string, double> ScaleAllFontTokens(ResourceDictionary resources, double scale)
    {
        var tokens = (string[])typeof(FontScaleService)
            .GetField("ScaledTokens", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var originals = tokens.ToDictionary(token => token, token => (double)resources[token]);
        foreach (var token in tokens)
        {
            resources[token] = FontScaleService.ScaleValue(originals[token], scale);
        }

        return originals;
    }

    private static void RestoreResources(Dictionary<string, double> originals)
    {
        var resources = Application.Current!.Resources;
        foreach (var (key, value) in originals)
        {
            resources[key] = value;
        }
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

    private static double LeftEdge(FrameworkElement root, FrameworkElement element)
    {
        var transform = element.TransformToVisual(root);
        Assert.NotNull(transform);
        return transform!.Transform(new Point(0, 0)).X;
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