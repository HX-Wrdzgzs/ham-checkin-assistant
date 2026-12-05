using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core.Updates;
using Microsoft.Win32;

namespace HamCheckin.Native.App.Views.Pages;

public partial class SettingsPage : Grid
{
    private MainViewModel? _viewModel;
    private bool _changingThemePreference;

    public SettingsPage()
    {
        InitializeComponent();
        ThemePreferenceComboBox.SelectedValue =
            (Application.Current as HamCheckin.Native.App.App)?.Themes?.Preference.ToString()
            ?? ThemePreference.FollowSystem.ToString();
        ThemePreferenceComboBox.SelectionChanged += ThemePreferenceComboBox_SelectionChanged;
    }

    private void Page_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        _viewModel = e.NewValue as MainViewModel;

    internal void ClearLegacyDiagnostic()
    {
        LegacyImportDiagnosticText.Text = string.Empty;
        LegacyImportDiagnosticCard.Visibility = Visibility.Collapsed;
    }

    internal void ShowLegacyDiagnostic(string status)
    {
        LegacyImportDiagnosticText.Text = status;
        LegacyImportDiagnosticCard.Visibility = Visibility.Visible;
    }

    private async void LegacyMigrationSelect_Click(object sender, RoutedEventArgs e)
    {
        var viewModel = _viewModel;
        if (viewModel is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择旧版 SQLite 数据库",
            Filter = "SQLite 数据库 (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        try
        {
            var preflight = await viewModel.PreflightLegacyMigrationAsync(dialog.FileName);
            if (preflight is null || !preflight.CanImport)
            {
                return;
            }

            const string confirmation = "将所选旧库中的场次/签到复制到 Native 库；源库不会删除/改写；取消/未确认不会导入。";
            var conflictSummary = preflight.Conflicts.Count == 0
                ? "无"
                : string.Join("；", preflight.Conflicts);
            var summary = $"源：{preflight.SelectedSourcePath}{Environment.NewLine}目标 Native：{viewModel.DatabasePath} · {NativeVersion.Current}{Environment.NewLine}版本：{preflight.UserVersion} · 场次：{preflight.SessionCount} · 签到：{preflight.CheckinCount}{Environment.NewLine}Schema：{preflight.SchemaFingerprint}{Environment.NewLine}SHA-256：{preflight.SnapshotSha256}{Environment.NewLine}冲突：{conflictSummary}{Environment.NewLine}{confirmation}";
            if (MessageBox.Show(
                    Window.GetWindow(this), summary, "确认旧库迁移",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes)
            {
                return;
            }

            await viewModel.ImportLegacyMigrationAsync(preflight);
        }
        catch (Exception exception)
        {
            MessageBox.Show(Window.GetWindow(this),
                $"旧库迁移失败：{exception.GetType().Name}: {exception.Message}",
                "旧库迁移失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ThemePreferenceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingThemePreference
            || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string value } }
            || !Enum.TryParse(value, ignoreCase: true, out ThemePreference preference)
            || !Enum.IsDefined(typeof(ThemePreference), preference))
        {
            return;
        }

        if (Application.Current is not HamCheckin.Native.App.App app || app.Themes is not { } themes)
        {
            _changingThemePreference = true;
            try
            {
                ThemePreferenceComboBox.SelectedValue = ThemePreference.FollowSystem.ToString();
            }
            finally
            {
                _changingThemePreference = false;
            }

            ThemePreferenceStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
            ThemePreferenceStatusText.Text = "主题服务尚不可用，未保存更改。";
            return;
        }

        if (themes.TrySetPreference(preference, out var error))
        {
            ThemePreferenceStatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
            ThemePreferenceStatusText.Text = themes.CurrentTheme == EffectiveTheme.HighContrast
                ? "主题偏好已保存；Windows 高对比配色优先。"
                : "主题偏好已保存。";
            return;
        }

        _changingThemePreference = true;
        try
        {
            ThemePreferenceComboBox.SelectedValue = themes.Preference.ToString();
        }
        finally
        {
            _changingThemePreference = false;
        }

        ThemePreferenceStatusText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        ThemePreferenceStatusText.Text = error ?? "主题设置未保存。";
    }

    private void OpenAbout_Click(object sender, RoutedEventArgs e)
    {
        var window = new AboutWindow { Owner = Window.GetWindow(this) };
        WindowMotion.Attach(window, () => _viewModel?.AnimationsEnabled ?? true);
        window.ShowDialog();
    }

    private void OpenSponsor_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(NativeVersion.SponsorUrl) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"无法打开赞助页面：{exception.Message}",
                "赞助开发",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void CaptureShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not Button { Tag: string actionKey }) return;
        var capture = new ShortcutCaptureWindow { Owner = Window.GetWindow(this) };
        if (capture.ShowDialog() == true)
        {
            _viewModel.UpdateShortcut(actionKey, capture.GestureText);
        }
    }

    private void ResetShortcuts_Click(object sender, RoutedEventArgs e) => _viewModel?.ResetShortcuts();
}

internal sealed class ShortcutCaptureWindow : Window
{
    private readonly TextBlock _display;
    public string GestureText { get; private set; } = string.Empty;

    public ShortcutCaptureWindow()
    {
        Title = "设置快捷键"; Width = 360; Height = 150; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SourceInitialized += (_, _) => WindowsBackdrop.Apply(this);
        SetResourceReference(Window.BackgroundProperty, "AppBackgroundBrush");
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "请直接按下新的快捷键组合（Esc 取消）", Margin = new Thickness(0, 0, 0, 12) });
        _display = new TextBlock { Text = "等待按键…", FontSize = 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        _display.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        panel.Children.Add(_display);
        Content = panel;
        PreviewKeyDown += CaptureKeyDown;
        Loaded += (_, _) => Focus();
    }

    private void CaptureKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { DialogResult = false; return; }
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
        var pieces = new List<string>();
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) pieces.Add("Ctrl");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) pieces.Add("Shift");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) pieces.Add("Alt");
        pieces.Add(key switch
        {
            Key.Add => "Add",
            Key.Subtract => "Subtract",
            Key.OemPlus => "OemPlus",
            Key.OemMinus => "OemMinus",
            Key.Space => "Space",
            _ => key.ToString()
        });
        GestureText = string.Join("+", pieces);
        _display.Text = GestureText;
        DialogResult = true;
        e.Handled = true;
    }
}
