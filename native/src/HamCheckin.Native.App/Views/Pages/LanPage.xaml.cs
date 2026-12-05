using System.Windows;
using System.Windows.Controls;
using HamCheckin.Native.App.ViewModels;

namespace HamCheckin.Native.App.Views.Pages;

public partial class LanPage : Grid
{
    private MainViewModel? _viewModel;

    public LanPage()
    {
        InitializeComponent();
    }

    private void Page_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        _viewModel = e.NewValue as MainViewModel;

    private async void LanServiceToggle_Click(object sender, RoutedEventArgs e)
    {
        var panel = _viewModel?.LanPanel;
        if (panel is null)
        {
            return;
        }

        if (panel.IsRunning)
        {
            await panel.StopAsync();
        }
        else
        {
            await panel.StartAsync();
        }
    }

    private void LanRotatePin_Click(object sender, RoutedEventArgs e) =>
        _viewModel?.LanPanel.RotatePin();

    private void LanRevokePhone_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LanPhoneRowViewModel phone })
        {
            _viewModel?.LanPanel.RevokePhone(phone);
        }
    }

    private async void LanApprove_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is FrameworkElement { Tag: LanPendingRowViewModel item })
        {
            await _viewModel.LanPanel.ApproveAsync(item);
        }
    }

    private void LanReject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LanPendingRowViewModel item })
        {
            _viewModel?.LanPanel.Reject(item);
        }
    }
}
