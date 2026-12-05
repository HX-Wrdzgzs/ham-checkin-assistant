using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HamCheckin.Native.App.Media;
using Microsoft.Win32;

namespace HamCheckin.Native.App.Views.Pages;

public partial class RecordingPage : Grid, IDisposable
{
    private readonly ScreenRecordingService _recordingService = new();
    private readonly DispatcherTimer _recordingTimer;
    private MicrophoneCapture? _microphoneTest;
    private bool _recordingDevicesLoaded;

    public RecordingPage()
    {
        InitializeComponent();
        _recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _recordingTimer.Tick += RecordingTimer_Tick;
        _recordingService.StateChanged += RecordingService_StateChanged;
        _recordingService.LevelChanged += RecordingService_LevelChanged;
    }

    internal void EnsureDevicesLoaded()
    {
        if (!_recordingDevicesLoaded)
        {
            RefreshRecordingDevices();
            _recordingDevicesLoaded = true;
        }
    }

    internal void SetPreviewRecordingData()
    {
        RecordingTargetText.Text = "HAM 点名助手窗口 · 1180×760 · 仅录制软件窗口";
        MicrophoneComboBox.ItemsSource = new[]
        {
            new MicrophoneDevice(0, "麦克风阵列（预览设备）"),
            new MicrophoneDevice(1, "USB 无线电台麦克风（预览设备）")
        };
        MicrophoneComboBox.SelectedIndex = 0;
        IncludeMicrophoneCheckBox.IsChecked = false;
        IncludeMicrophoneCheckBox.IsEnabled = true;
        MicrophoneComboBox.IsEnabled = false;
        TestMicrophoneButton.IsEnabled = true;
        RecordingPathBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "HAM点名助手录屏", "点名现场_20260925_213000.mp4");
        MicrophoneLevelBar.Value = 0;
        MicrophoneStatusText.Text = "默认关闭 · 勾选后测试输入设备";
        RecordingStatusText.Text = "已准备";
        RecordingStatsText.Text = "软件窗口 1180×760 · 10 FPS · 仅视频 · MP4";
        StartRecordingButton.IsEnabled = true;
        PauseRecordingButton.IsEnabled = false;
        StopRecordingButton.IsEnabled = false;
    }

    private void RefreshRecordingDevices_Click(object sender, RoutedEventArgs e) => RefreshRecordingDevices();

    private void RefreshRecordingDevices()
    {
        if (_recordingService.IsActive)
        {
            return;
        }

        try
        {
            var window = Window.GetWindow(this);
            if (window is null)
            {
                throw new InvalidOperationException("HAM 点名助手主窗口尚未创建。");
            }

            var target = ScreenCapture.CreateTarget(window);
            RecordingTargetText.Text = target.DisplayName;

            var microphones = MicrophoneCapture.EnumerateDevices();
            MicrophoneComboBox.ItemsSource = microphones;
            if (microphones.Count > 0 && MicrophoneComboBox.SelectedIndex < 0)
            {
                MicrophoneComboBox.SelectedIndex = 0;
            }

            var hasMicrophone = microphones.Count > 0;
            if (!hasMicrophone)
            {
                // Recording the application window is the safe baseline. Do
                // not leave a checked microphone option pointing at a missing
                // device, because that turns a harmless screen recording into
                // a confusing start failure.
                IncludeMicrophoneCheckBox.IsChecked = false;
                IncludeMicrophoneCheckBox.IsEnabled = false;
                MicrophoneComboBox.IsEnabled = false;
                TestMicrophoneButton.IsEnabled = false;
                MicrophoneStatusText.Text = "未发现 Windows 麦克风设备；当前仅录制软件窗口，可稍后刷新。";
            }
            else
            {
                IncludeMicrophoneCheckBox.IsEnabled = true;
                TestMicrophoneButton.IsEnabled = true;
                IncludeMicrophoneChanged(this, new RoutedEventArgs());
                MicrophoneStatusText.Text =
                    $"已发现 {microphones.Count} 个输入设备；默认不录音，勾选后可测试并选择输入。";
            }
        }
        catch (Exception exception)
        {
            IncludeMicrophoneCheckBox.IsChecked = false;
            IncludeMicrophoneCheckBox.IsEnabled = false;
            MicrophoneComboBox.IsEnabled = false;
            TestMicrophoneButton.IsEnabled = false;
            MicrophoneStatusText.Text = $"设备枚举失败：{exception.Message}";
        }

        if (string.IsNullOrWhiteSpace(RecordingPathBox.Text))
        {
            RecordingPathBox.Text = GetDefaultRecordingPath();
        }
    }

    private void IncludeMicrophoneChanged(object sender, RoutedEventArgs e)
    {
        if (MicrophoneComboBox is not null)
        {
            MicrophoneComboBox.IsEnabled = IncludeMicrophoneCheckBox.IsChecked == true && !_recordingService.IsActive;
        }
    }

    private void TestMicrophone_Click(object sender, RoutedEventArgs e)
    {
        if (_microphoneTest is not null)
        {
            StopMicrophoneTest();
            return;
        }

        if (MicrophoneComboBox.SelectedItem is not MicrophoneDevice microphone)
        {
            MicrophoneStatusText.Text = "请先选择一个麦克风输入设备。";
            return;
        }

        try
        {
            _microphoneTest = new MicrophoneCapture(microphone.Id);
            _microphoneTest.LevelChanged += MicrophoneTest_LevelChanged;
            _microphoneTest.Start();
            TestMicrophoneButton.Content = "停止测试";
            MicrophoneStatusText.Text = $"测试中：{microphone.Name} · 请对着麦克风说话或轻敲设备。";
        }
        catch (Exception exception)
        {
            StopMicrophoneTest();
            MicrophoneStatusText.Text = $"麦克风测试失败：{exception.Message}";
        }
    }

    private void MicrophoneTest_LevelChanged(object? sender, MicrophoneLevelEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            MicrophoneLevelBar.Value = e.Level;
            MicrophoneStatusText.Text = $"测试中 · 峰值 {(int)(e.Level * 100)}%";
        }));
    }

    private void StopMicrophoneTest()
    {
        if (_microphoneTest is null)
        {
            return;
        }

        try
        {
            _microphoneTest.LevelChanged -= MicrophoneTest_LevelChanged;
            _microphoneTest.Dispose();
        }
        catch (Exception exception)
        {
            MicrophoneStatusText.Text = $"麦克风已停止，但清理时出现提示：{exception.Message}";
        }
        finally
        {
            _microphoneTest = null;
            TestMicrophoneButton.Content = "测试麦克风";
            MicrophoneLevelBar.Value = 0;
        }
    }

    private void BrowseRecordingPath_Click(object sender, RoutedEventArgs e)
    {
        if (_recordingService.IsActive)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "选择录屏输出文件",
            Filter = "MP4 录屏文件 (*.mp4)|*.mp4|所有文件 (*.*)|*.*",
            DefaultExt = ".mp4",
            AddExtension = true,
            FileName = Path.GetFileName(string.IsNullOrWhiteSpace(RecordingPathBox.Text)
                ? GetDefaultRecordingPath()
                : RecordingPathBox.Text)
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            RecordingPathBox.Text = dialog.FileName;
        }
    }

    private void StartRecording_Click(object sender, RoutedEventArgs e)
    {
        RecordingTarget target;
        try
        {
            target = ScreenCapture.CreateTarget(Window.GetWindow(this)
                ?? throw new InvalidOperationException("HAM 点名助手主窗口尚未创建。"));
            RecordingTargetText.Text = target.DisplayName;
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "无法开始录制", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        StopMicrophoneTest();
        var outputPath = string.IsNullOrWhiteSpace(RecordingPathBox.Text)
            ? GetDefaultRecordingPath()
            : RecordingPathBox.Text.Trim();
        if (outputPath.EndsWith(".avi", StringComparison.OrdinalIgnoreCase))
        {
            outputPath = Path.ChangeExtension(outputPath, ".mp4");
        }
        else if (!outputPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            outputPath += ".mp4";
        }

        var includeMicrophone = IncludeMicrophoneCheckBox.IsChecked == true;
        var microphoneId = (MicrophoneComboBox.SelectedItem as MicrophoneDevice)?.Id;
        try
        {
            _recordingService.Start(new RecordingOptions(
                target, outputPath, includeMicrophone, microphoneId));
            RecordingPathBox.Text = outputPath;
            _recordingTimer.Start();
            UpdateRecordingControls();
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "无法开始录屏", MessageBoxButton.OK, MessageBoxImage.Warning);
            UpdateRecordingControls();
        }
    }

    private void PauseRecording_Click(object sender, RoutedEventArgs e)
    {
        _recordingService.TogglePause();
        UpdateRecordingControls();
    }

    private async void StopRecording_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _recordingService.StopAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "录屏收尾失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _recordingTimer.Stop();
            UpdateRecordingControls();
        }
    }

    private void RecordingService_StateChanged(object? sender, RecordingStateChangedEventArgs e)
    {
        void Apply()
        {
            RecordingStatusText.Text = e.Message;
            if (e.Result is not null)
            {
                RecordingPathBox.Text = e.Result.OutputPath;
                RecordingStatsText.Text = $"时长 {e.Result.Duration:hh\\:mm\\:ss} · 视频帧 {e.Result.VideoFrames} · 音频 {e.Result.AudioBytes / 1024d:0.0} KB";
            }
            UpdateRecordingControls();
            if (e.State is RecordingState.Completed or RecordingState.Failed)
            {
                _recordingTimer.Stop();
            }
        }

        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(Apply));
    }

    private void RecordingService_LevelChanged(object? sender, MicrophoneLevelEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() => RecordingService_LevelChanged(sender, e)));
            return;
        }

        MicrophoneLevelBar.Value = e.Level;
        MicrophoneStatusText.Text = $"录制中 · 峰值 {(int)(e.Level * 100)}%";
    }

    private void RecordingTimer_Tick(object? sender, EventArgs e)
    {
        if (!_recordingService.IsActive)
        {
            return;
        }

        RecordingStatsText.Text = $"时长 {_recordingService.Elapsed:hh\\:mm\\:ss} · 视频帧 {_recordingService.VideoFrames} · 音频 {_recordingService.AudioBytes / 1024d:0.0} KB";
    }

    private void UpdateRecordingControls()
    {
        var active = _recordingService.IsActive;
        var paused = _recordingService.State == RecordingState.Paused;
        StartRecordingButton.IsEnabled = !active;
        PauseRecordingButton.IsEnabled = active && _recordingService.State is RecordingState.Recording or RecordingState.Paused;
        StopRecordingButton.IsEnabled = active;
        PauseRecordingButton.Content = paused ? "继续" : "暂停";
        var hasMicrophone = MicrophoneComboBox.Items.Count > 0;
        IncludeMicrophoneCheckBox.IsEnabled = !active && hasMicrophone;
        MicrophoneComboBox.IsEnabled = IncludeMicrophoneCheckBox.IsChecked == true && !active;
        TestMicrophoneButton.IsEnabled = !active && hasMicrophone;
    }

    private static string GetDefaultRecordingPath()
    {
        // The test-only override keeps published black-box recordings inside
        // their isolated artifact directory. Normal users always retain the
        // Downloads default and never see this environment variable.
        var testRoot = Environment.GetEnvironmentVariable("HAM_TEST_RECORDING_ROOT");
        var directory = string.IsNullOrWhiteSpace(testRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "HAM点名助手录屏")
            : Path.Combine(Path.GetFullPath(testRoot), "recordings");
        return Path.Combine(directory, $"点名现场_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
    }

    public void Dispose()
    {
        StopMicrophoneTest();
        _recordingTimer.Stop();
        _recordingService.StateChanged -= RecordingService_StateChanged;
        _recordingService.LevelChanged -= RecordingService_LevelChanged;
        _recordingService.Dispose();
        GC.SuppressFinalize(this);
    }
}
