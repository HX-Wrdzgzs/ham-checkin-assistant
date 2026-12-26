using System.Collections;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace HamCheckin.Native.App.Views.Pages;

/// <summary>
/// DataGrid 的水平 ScrollViewer extent 只来自已实现的行容器：ItemsSource 为空时 extent 为 0，
/// HorizontalScrollBarVisibility=Auto 永不介入，而列宿主仍按列 MinWidth 合计排布并被卡片
/// ClipToBounds 硬裁（末列不可达）。给内容加 Width/MinWidth 只会让 ScrollViewer 视口随内容
/// 增长，extent 依旧为 0（探针已证伪该机制）。只有物理（像素）滚动才跟随内容的像素宽度：
/// 绑定集合为空且列合计溢出视口时，切 CanContentScroll=false 并给内容等于列合计的显式宽度，
/// 让滚动条真正可拖；一旦出现行或列放得下即恢复逻辑滚动并清除宽度。
/// </summary>
internal static class EmptyGridScrollExtent
{
    private static readonly ConditionalWeakTable<DataGrid, Subscription> Subscriptions = new();

    internal static void Wire(DataGrid grid, INotifyCollectionChanged items)
    {
        if (Subscriptions.TryGetValue(grid, out var existing))
        {
            existing.Detach();
            Subscriptions.Remove(grid);
        }

        var subscription = new Subscription(grid, items);
        Subscriptions.Add(grid, subscription);
        subscription.Attach();
        subscription.Refresh();
    }

    // TrainingPage/CatalogPage 无 IDisposable 面，不调用本方法：其页面由 XAML 单例托管、
    // 与 MainViewModel 同生命周期；生产默认 OnLastWindowClose（关主窗即进程结束），
    // 测试/渲染分支显式 Shutdown，订阅不超出进程寿命，无现实泄漏，明示接受。
    internal static void Unwire(DataGrid grid)
    {
        if (Subscriptions.TryGetValue(grid, out var existing))
        {
            existing.Detach();
            Subscriptions.Remove(grid);
        }
    }

    private sealed class Subscription
    {
        private readonly DataGrid _grid;
        private readonly INotifyCollectionChanged _items;
        private readonly SizeChangedEventHandler _sizeChanged;
        private readonly NotifyCollectionChangedEventHandler _collectionChanged;

        public Subscription(DataGrid grid, INotifyCollectionChanged items)
        {
            _grid = grid;
            _items = items;
            _sizeChanged = (_, _) => DeferRefresh();
            _collectionChanged = (_, _) => DeferRefresh();
        }

        public void Attach()
        {
            _grid.SizeChanged += _sizeChanged;
            _items.CollectionChanged += _collectionChanged;
        }

        public void Detach()
        {
            _grid.SizeChanged -= _sizeChanged;
            _items.CollectionChanged -= _collectionChanged;
            Apply(null);
        }

        public void Refresh()
        {
            if (_items is ICollection { Count: > 0 })
            {
                Apply(null);
                return;
            }

            // 列宽要先按当前视口量出来，才能判断空态是否溢出。
            _grid.UpdateLayout();
            var scrollViewer = FindScrollViewer(_grid);
            var columnTotal = _grid.Columns.Sum(column => column.ActualWidth);
            Apply(
                scrollViewer is not null && columnTotal > scrollViewer.ViewportWidth
                    ? (scrollViewer, columnTotal)
                    : null);
        }

        private void DeferRefresh() =>
            _grid.Dispatcher.BeginInvoke(Refresh, DispatcherPriority.Loaded);

        private void Apply((ScrollViewer Viewer, double ColumnTotal)? plan)
        {
            if (FindScrollViewer(_grid) is not ScrollViewer scrollViewer
                || scrollViewer.Content is not FrameworkElement content)
            {
                return;
            }

            if (plan is not { } current)
            {
                scrollViewer.CanContentScroll = true;
                content.Width = double.NaN;
                return;
            }

            // 依赖属性同值赋值不触发变更通知，重复执行不会形成循环。
            scrollViewer.CanContentScroll = false;
            content.Width = current.ColumnTotal;
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ScrollViewer match)
            {
                return match;
            }

            if (FindScrollViewer(child) is ScrollViewer nested)
            {
                return nested;
            }
        }

        return null;
    }
}