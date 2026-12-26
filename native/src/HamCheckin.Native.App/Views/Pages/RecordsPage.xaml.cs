using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Export;
using HamCheckin.Native.Core.Parsing;
using Microsoft.Win32;

namespace HamCheckin.Native.App.Views.Pages;

public partial class RecordsPage : Grid, IDisposable
{
    private MainViewModel? _viewModel;
    private MainViewModel? _subscribedViewModel;
    private bool? _recordLayoutCompact;
    private bool _showRecordDetails = true;
    private double _shellWidth;
    private DependencyPropertyDescriptor? _currentCellDescriptor;
    private EventHandler? _currentCellValueChanged;

    public RecordsPage()
    {
        InitializeComponent();
        // FullRow 选中模式下，同一已选行内移动 CurrentCell（点击别的单元格/左右方向键）不触发 SelectionChanged，
        // 「编辑所选字段」启用态必须由 CurrentCell 依赖属性变化直接驱动。
        _currentCellDescriptor = DependencyPropertyDescriptor.FromProperty(DataGrid.CurrentCellProperty, typeof(DataGrid));
        _currentCellValueChanged = (_, _) => UpdateRecordEditButtonState();
        _currentCellDescriptor.AddValueChanged(RecordsGrid, _currentCellValueChanged);
    }

    private void Page_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.ExportRequested -= ViewModel_ExportRequested;
            _subscribedViewModel.RecordLocateRequested -= ViewModel_RecordLocateRequested;
        }

        _viewModel = e.NewValue as MainViewModel;
        _subscribedViewModel = _viewModel;
        if (_viewModel is not null)
        {
            _viewModel.ExportRequested += ViewModel_ExportRequested;
            _viewModel.RecordLocateRequested += ViewModel_RecordLocateRequested;
            UpdateRecordEditButtonState();
            EmptyGridScrollExtent.Wire(RecordsGrid, _viewModel.RecordEntries);
        }
    }

    internal void UpdateDetailsLayout(double shellWidth)
    {
        if (RecordsListColumn is null || RecordDetailsColumn is null)
        {
            return;
        }

        _shellWidth = shellWidth;
        var compact = shellWidth < 1_180;
        if (_recordLayoutCompact != compact)
        {
            _recordLayoutCompact = compact;
            _showRecordDetails = !compact;
        }

        var showDetails = !compact || _showRecordDetails;
        RecordsListColumn.Width = showDetails
            ? new GridLength(compact ? 1.45 : 1.8, GridUnitType.Star)
            : new GridLength(1, GridUnitType.Star);
        RecordDetailsColumn.Width = showDetails
            ? new GridLength(compact ? 1.0 : 1, GridUnitType.Star)
            : new GridLength(0);
        RecordDetailsBorder.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
        // compact 态展开详情时列表列被压窄，换行提示文本会把 Auto 行高撑成竖条（实机约 490px）；
        // 仅此状态收起提示；同状态按钮列切星宽让 WrapPanel 换行防裁切（见下），
        // 宽态与 compact 收起详情态工具栏保持横排单行。
        RecordHintText.Visibility = compact && showDetails ? Visibility.Collapsed : Visibility.Visible;
        // 同状态下列宽不足以容纳固定宽按钮行，尾部「导出」会被详情面板盖住半裁（#354）；
        // 切星宽让 WrapPanel 换行，保证尾部按钮完整可见可点（宽态仍 Auto 单行）。
        RecordsToolbarButtonColumn.Width = compact && showDetails
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(1, GridUnitType.Auto);
        ToggleRecordDetailsButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        ToggleRecordDetailsButton.Content = _showRecordDetails ? "收起详情" : "显示详情";
    }

    private void ToggleRecordDetails_Click(object sender, RoutedEventArgs e)
    {
        _showRecordDetails = !_showRecordDetails;
        UpdateDetailsLayout(_shellWidth);
    }

    private async void ViewModel_ExportRequested(SessionInfo snapshot)
    {
        var viewModel = _viewModel;
        if (viewModel is null) return;
        var owner = Window.GetWindow(this);
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "导出当前场次",
                Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                DefaultExt = ".xlsx",
                AddExtension = true,
                OverwritePrompt = false,
                CheckPathExists = true,
                FileName = ExcelExportService.CreateDefaultFileName(snapshot)
            };
            if (dialog.ShowDialog(owner) != true) return;
            var directory = Path.GetDirectoryName(dialog.FileName)
                ?? throw new InvalidOperationException("无法确定导出目录。");
            var fileName = Path.GetFileName(dialog.FileName);
            var overwriteConfirmed = File.Exists(Path.Combine(directory, fileName));
            if (overwriteConfirmed &&
                MessageBox.Show(owner,
                    "目标文件已存在。\n确认后，导出会替换此路径在实际提交时的当前文件；即便确认后被其他程序修改或替换，变化也可能被覆盖。\n是否继续？",
                    "确认覆盖", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            await viewModel.ExportSnapshotAsync(
                snapshot, new ExcelExportTarget(directory, fileName, overwriteConfirmed));
        }
        catch (Exception exception)
        {
            MessageBox.Show(owner, exception.Message, "无法导出");
        }
    }

    private void ViewModel_RecordLocateRequested(CheckinEntry row)
    {
        if (RecordsGrid is null)
        {
            return;
        }
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ViewModel_RecordLocateRequested(row));
            return;
        }

        RecordsGrid.SelectedItem = row;
        RecordsGrid.ScrollIntoView(row);
        if (RecordsGrid.Columns.Count > 0)
        {
            RecordsGrid.CurrentCell = new DataGridCellInfo(row, RecordsGrid.Columns[0]);
        }
        RecordsGrid.Focus();
    }

    private void RecordsGrid_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid)
        {
            CheckinGridEditing.HandleDoubleClick(this, _viewModel, grid, quickGrid: false, e);
        }
    }

    private void RecordsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is DataGrid grid)
        {
            CheckinGridEditing.HandleKeyDown(this, _viewModel, grid, quickGrid: false, e);
        }
    }

    private void RecordsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not DataGrid grid)
        {
            return;
        }

        var selected = grid.SelectedItem as CheckinEntry;
        RecordDetailsBorder.DataContext = selected;
        RecordEmptyState.Visibility = selected is null ? Visibility.Visible : Visibility.Collapsed;
        RecordSelectedState.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateRecordEditButtonState();
    }

    internal void UpdateRecordEditButtonState()
    {
        if (RecordsGrid is null || EditSelectedFieldButton is null)
        {
            return;
        }

        var selected = RecordsGrid.SelectedItem as CheckinEntry;
        var columnIndex = RecordsGrid.CurrentCell.Column is { } currentColumn ? currentColumn.DisplayIndex : -1;
        EditSelectedFieldButton.IsEnabled = selected is not null
            && _viewModel?.IsSessionWritable == true
            && CheckinGridEditing.FieldFromColumn(columnIndex, false) is not null;
    }

    private void EditSelectedField_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.IsSessionWritable != true
            || RecordsGrid.SelectedItem is not CheckinEntry row
            || RecordsGrid.CurrentCell.Column is not { } column)
        {
            return;
        }

        var field = CheckinGridEditing.FieldFromColumn(column.DisplayIndex, false);
        if (field is not null)
        {
            _ = CheckinGridEditing.OpenEditorAsync(this, _viewModel, row, field.Value, RecordsGrid);
        }
    }

    public void Dispose()
    {
        if (_currentCellDescriptor is not null && _currentCellValueChanged is not null)
        {
            _currentCellDescriptor.RemoveValueChanged(RecordsGrid, _currentCellValueChanged);
            _currentCellDescriptor = null;
            _currentCellValueChanged = null;
        }

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.ExportRequested -= ViewModel_ExportRequested;
            _subscribedViewModel.RecordLocateRequested -= ViewModel_RecordLocateRequested;
            _subscribedViewModel = null;
        }
        EmptyGridScrollExtent.Unwire(RecordsGrid);
        GC.SuppressFinalize(this);
    }
}

internal static class CheckinGridEditing
{
    internal static void HandleDoubleClick(
        FrameworkElement owner, MainViewModel? viewModel, DataGrid grid, bool quickGrid, MouseButtonEventArgs e)
    {
        if (viewModel is null || !viewModel.IsSessionWritable)
        {
            return;
        }
        var cell = FindParent<DataGridCell>(e.OriginalSource as DependencyObject);
        if (cell?.DataContext is CheckinEntry row)
        {
            var field = FieldFromColumn(cell.Column?.DisplayIndex ?? -1, quickGrid);
            if (field is not null)
            {
                _ = OpenEditorAsync(owner, viewModel, row, field.Value, grid);
                e.Handled = true;
            }
        }
    }

    internal static void HandleKeyDown(
        FrameworkElement owner, MainViewModel? viewModel, DataGrid grid, bool quickGrid, KeyEventArgs e)
    {
        if (viewModel is null || !viewModel.IsSessionWritable || grid.SelectedItem is not CheckinEntry row)
        {
            return;
        }
        if (e.Key is not (Key.Enter or Key.F2))
        {
            return;
        }
        // FullRow 选中会选中整行全部单元格，SelectedCells[0] 不再代表用户操作的列；字段以焦点单元格 CurrentCell 为准。
        var index = grid.CurrentCell.Column is { } column ? column.DisplayIndex : -1;
        var field = FieldFromColumn(index, quickGrid);
        if (field is not null)
        {
            _ = OpenEditorAsync(owner, viewModel, row, field.Value, grid);
            e.Handled = true;
        }
    }

    internal static async Task OpenEditorAsync(
        FrameworkElement owner, MainViewModel viewModel, CheckinEntry row, FieldKind field, DataGrid grid)
    {
        try
        {
            var request = await viewModel.CreateFieldEditRequestAsync(row, field);
            if (request is null)
            {
                return;
            }
            var window = new FieldEditWindow(viewModel, request)
            {
                Owner = Window.GetWindow(owner)
            };
            WindowMotion.Attach(window, () => viewModel.AnimationsEnabled);
            if (window.ShowDialog() == true && window.Commit is not null)
            {
                await viewModel.ApplyFieldEditAsync(window.Commit);
                RestoreSelection(grid, row.Id);
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "字段修改未保存", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ReplaceCheckin 换入新实例，旧选中项随容器移出集合；保存后按 Id 重选并恢复 CurrentCell，
    // 详情面板原位刷新新值，无需用户重选行。
    private static void RestoreSelection(DataGrid grid, long editedId)
    {
        if (grid.ItemsSource is not IEnumerable<CheckinEntry> rows)
        {
            return;
        }

        var updated = rows.FirstOrDefault(checkin => checkin.Id == editedId);
        if (updated is null)
        {
            return;
        }

        var column = grid.CurrentCell.Column;
        grid.SelectedItem = updated;
        if (column is not null)
        {
            grid.CurrentCell = new DataGridCellInfo(updated, column);
        }
    }

    internal static FieldKind? FieldFromColumn(int column, bool quickGrid) => column switch
    {
        1 => FieldKind.Time,
        2 => FieldKind.Callsign,
        3 => FieldKind.Qth,
        4 => FieldKind.Device,
        5 => FieldKind.Antenna,
        6 => FieldKind.Power,
        7 when !quickGrid => FieldKind.Signal,
        _ => null
    };

    internal static T? FindParent<T>(DependencyObject? value) where T : DependencyObject
    {
        while (value is not null)
        {
            if (value is T result) return result;
            value = VisualTreeHelper.GetParent(value);
        }
        return null;
    }
}
