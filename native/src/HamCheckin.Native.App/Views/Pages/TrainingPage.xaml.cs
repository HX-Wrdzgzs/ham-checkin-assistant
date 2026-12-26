using System.Windows;
using System.Windows.Controls;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core.Training;
using Microsoft.Win32;

namespace HamCheckin.Native.App.Views.Pages;

public partial class TrainingPage : ScrollViewer
{
    private MainViewModel? _viewModel;

    public TrainingPage() => InitializeComponent();

    private TrainingViewModel? Training => _viewModel?.Training;

    private void Page_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel is { Training: { } training })
        {
            EmptyGridScrollExtent.Wire(TrainingSampleGrid, training.Samples);
        }
    }

    // 页面可见时才读库：训练数据不占录入热路径的时间，也不需要后台轮询。
    private async void Page_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && Training is { } training)
        {
            await training.ReloadAsync();
        }
    }

    private async void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Training is { } training)
        {
            await training.ReloadAsync();
        }
    }

    private async void Filter_Toggled(object sender, RoutedEventArgs e)
    {
        if (Training is { } training)
        {
            await training.ReloadAsync();
        }
    }

    private async void EditSample_Click(object sender, RoutedEventArgs e)
    {
        if (Training is not { SelectedSample: { } row } training)
        {
            return;
        }

        var dialog = new TrainingSampleEditWindow(row) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
        {
            await training.ApplySampleEditAsync(dialog.Result);
        }
    }

    private async void DeleteSample_Click(object sender, RoutedEventArgs e)
    {
        if (Training is not { SelectedSample: { } row } training)
        {
            return;
        }

        var confirmed = MessageBox.Show(
            Window.GetWindow(this),
            $"将删除本地训练样本（{row.Time} {row.Callsign}）。此操作只删训练数据，不动点名记录，且不可撤销。",
            "删除训练样本",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (confirmed != MessageBoxResult.OK)
        {
            return;
        }

        await training.DeleteSelectedAsync();
    }

    private async void Withdraw_Click(object sender, RoutedEventArgs e)
    {
        if (Training is not { } training)
        {
            return;
        }

        if (!training.CanWithdrawSelected)
        {
            MessageBox.Show(
                Window.GetWindow(this),
                "只有上传状态为「已通过」「重复」，且众包贡献与服务地址仍有效的样本才能撤回。",
                "无法撤回",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var confirmed = MessageBox.Show(
            Window.GetWindow(this),
            "服务端会把该样本标记为撤回（不再用于训练），不会真正删除记录；操作不可撤销。本地状态会同步为「已撤回」。",
            "撤回训练样本",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (confirmed != MessageBoxResult.OK)
        {
            return;
        }

        await training.WithdrawSelectedAsync();
    }

    private async void ClearAll_Click(object sender, RoutedEventArgs e)    {
        if (Training is not { } training)
        {
            return;
        }

        var confirmed = MessageBox.Show(
            Window.GetWindow(this),
            "将清空全部训练样本与上传队列。此操作只删训练数据，不动点名记录，且不可撤销。",
            "清空训练数据",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (confirmed != MessageBoxResult.OK)
        {
            return;
        }

        await training.ClearAllAsync();
    }

    private async void Export_Click(object sender, RoutedEventArgs e) => await ExportAsync(currentSessionOnly: false);

    private async void ExportSession_Click(object sender, RoutedEventArgs e) => await ExportAsync(currentSessionOnly: true);

    private async void PauseContribution_Click(object sender, RoutedEventArgs e)
    {
        if (Training is { } training)
        {
            await training.PauseContributionAsync();
        }
    }

    private async Task ExportAsync(bool currentSessionOnly)
    {
        if (Training is not { } training)
        {
            return;
        }

        var window = Window.GetWindow(this);
        var confirmed = MessageBox.Show(
            window,
            "导出文件可能包含呼号与原始输入，请确认你有权使用。",
            "导出训练数据",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (confirmed != MessageBoxResult.OK)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出训练样本 JSONL",
            FileName = TrainingJsonlExporter.CreateFileName(DateTime.Now),
            DefaultExt = ".jsonl",
            Filter = "JSONL 训练样本 (*.jsonl)|*.jsonl|所有文件 (*.*)|*.*",
            AddExtension = true
        };
        if (dialog.ShowDialog(window) != true)
        {
            return;
        }

        await training.ExportAsync(dialog.FileName, currentSessionOnly);
    }
}
