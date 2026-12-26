using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core;

namespace HamCheckin.Native.App.Views.Pages;

public partial class CatalogPage : Grid
{
    private MainViewModel? _viewModel;

    public CatalogPage()
    {
        InitializeComponent();
    }

    private void Page_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel is not null)
        {
            EmptyGridScrollExtent.Wire(CatalogResultsGrid, _viewModel.CatalogResults);
        }
    }

    private async void DownloadProvince_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            await _viewModel.RefreshQthPackagesAsync(
                "已刷新本地地点包省市树；详细地点下载源尚未配置，不会阻塞快速录入");
        }
    }

    private async void UpdatePlaces_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            await _viewModel.RefreshQthPackagesAsync(
                "已检查本地地点包；远程省市包源需配置后才会联网更新");
        }
    }

    private void CatalogResultsGrid_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid)
        {
            return;
        }

        var cell = CheckinGridEditing.FindParent<DataGridCell>(e.OriginalSource as DependencyObject);
        if ((cell?.DataContext ?? grid.SelectedItem) is not DeviceCandidate candidate)
        {
            return;
        }

        CatalogDetailsBorder.DataContext = candidate;
        CatalogDetailsBorder.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void CatalogDetailsClose_Click(object sender, RoutedEventArgs e)
    {
        CatalogDetailsBorder.Visibility = Visibility.Collapsed;
    }
}
