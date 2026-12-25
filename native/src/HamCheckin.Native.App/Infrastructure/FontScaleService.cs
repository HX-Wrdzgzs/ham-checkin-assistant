using System.Diagnostics;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HamCheckin.Native.App.Infrastructure;

/// <summary>
/// 跟随 Windows「文本缩放」（设置 → 辅助功能 → 文本大小）在运行时缩放字号与文本相关高度。
/// 100% 时系数为 1.0，写回值与 App.xaml 基准值逐一相同，视觉零差异。
/// </summary>
public sealed class FontScaleService : IDisposable
{
    private const string AccessibilityKey = @"Software\Microsoft\Accessibility";
    private const string TextScaleValueName = "TextScaleFactor";
    private const int MinimumPercent = 100;
    private const int MaximumPercent = 225;

    // 与 App.xaml 的 <sys:Double> 令牌一一对应；滚动条/进度条/复选框图标等非文本度量不在此列。
    private static readonly string[] ScaledTokens =
    [
        "FontSizeBody",
        "FontSizeSmall",
        "FontSizeInput",
        "FontSizeCaption",
        "FontSizeLabel",
        "FontSizeBodyLarge",
        "FontSizeEmphasis",
        "FontSizeSectionTitle",
        "FontSizeTitle",
        "FontSizeDisplay",
        "FontSizeHero",
        "LineHeightCaption",
        "ControlMinHeight",
        "CheckBoxMinHeight",
        "DataGridRowHeight",
        "DataGridHeaderHeight",
        "SessionInputHeight"
    ];

    private Application? _application;
    private Dictionary<string, double>? _baseValues;
    private double? _appliedScale;
    private bool _initialized;

    /// <summary>
    /// 注册表百分数 → 缩放系数；缺失/非法/越界一律夹到 100%–225%（100→1.0，150→1.5，225→2.25）。
    /// </summary>
    public static double ResolveScale(int? percent)
    {
        var clamped = Math.Clamp(percent ?? MinimumPercent, MinimumPercent, MaximumPercent);
        return clamped / 100.0;
    }

    /// <summary>
    /// 以 0.25 点为粒度四舍五入，避免放大后小数累积造成亚像素抖动；
    /// 基准值均为整数，scale=1.0 时结果与基准值完全相同（零漂移）。
    /// </summary>
    public static double ScaleValue(double baseValue, double scale) =>
        Math.Round(baseValue * scale * 4.0, MidpointRounding.AwayFromZero) / 4.0;

    public void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        var application = Application.Current
            ?? throw new InvalidOperationException("WPF application must be created before initializing font scaling.");
        // 基准值只在首次初始化时从 App.xaml 固化；Dispose 后重新初始化也复用这份基准，
        // 避免把已缩放值误当基准导致二次缩放。
        if (_baseValues is null)
        {
            var baseValues = new Dictionary<string, double>(ScaledTokens.Length, StringComparer.Ordinal);
            foreach (var token in ScaledTokens)
            {
                if (application.Resources[token] is not double baseValue)
                {
                    throw new InvalidOperationException($"App.xaml 缺少字号/度量令牌：{token}。");
                }

                baseValues.Add(token, baseValue);
            }

            _baseValues = baseValues;
        }

        _application = application;
        _initialized = true;
        try
        {
            SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
            ApplyIfChanged();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_initialized)
        {
            SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
            if (_application is { } application && _baseValues is { } baseValues && _appliedScale is not null)
            {
                foreach (var (token, baseValue) in baseValues)
                {
                    application.Resources[token] = baseValue;
                }
            }
        }

        _initialized = false;
        _appliedScale = null;
        _application = null;
        GC.SuppressFinalize(this);
    }

    private void SystemEvents_UserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.Accessibility or UserPreferenceCategory.General))
        {
            return;
        }

        QueueRefresh();
    }

    private void QueueRefresh()
    {
        var dispatcher = _application?.Dispatcher;
        if (!_initialized || dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            ApplyIfChanged();
        }
        else
        {
            _ = dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(ApplyIfChanged));
        }
    }

    private void ApplyIfChanged()
    {
        var application = _application;
        var baseValues = _baseValues;
        if (!_initialized || application is null || baseValues is null)
        {
            return;
        }

        var scale = ResolveScale(ReadTextScalePercent());
        if (scale == _appliedScale)
        {
            return;
        }

        foreach (var (token, baseValue) in baseValues)
        {
            application.Resources[token] = ScaleValue(baseValue, scale);
        }

        _appliedScale = scale;
    }

    private static int? ReadTextScalePercent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AccessibilityKey, writable: false);
            return key?.GetValue(TextScaleValueName) switch
            {
                int value => value,
                long value => (int)Math.Clamp(value, int.MinValue, int.MaxValue),
                _ => null
            };
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or SecurityException)
        {
            Trace.TraceWarning("Unable to read the Windows text scale factor: {0}", exception.Message);
            return null;
        }
    }
}
