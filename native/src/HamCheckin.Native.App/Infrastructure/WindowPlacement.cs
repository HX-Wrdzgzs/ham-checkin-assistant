using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace HamCheckin.Native.App.Infrastructure;

public static class WindowPlacement
{
    private static readonly ConditionalWeakTable<Window, object> AttachedWindows = new();
    private static readonly object AttachedMarker = new();

    /// <summary>
    /// 把窗口钳制到指定工作区内：优先平移；尺寸超过工作区时缩小，但不低于 minSize
    /// （minSize 本身超过工作区时以工作区为准）。全部为 DIP 坐标。
    /// </summary>
    public static Rect ClampToWorkArea(Rect bounds, Rect workArea, Size minSize)
    {
        var minWidth = Math.Min(minSize.Width, workArea.Width);
        var minHeight = Math.Min(minSize.Height, workArea.Height);
        var width = Math.Min(workArea.Width, Math.Max(bounds.Width, minWidth));
        var height = Math.Min(workArea.Height, Math.Max(bounds.Height, minHeight));
        var left = Math.Clamp(bounds.Left, workArea.Left, workArea.Right - width);
        var top = Math.Clamp(bounds.Top, workArea.Top, workArea.Bottom - height);
        return new Rect(left, top, width, height);
    }

    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!AttachedWindows.TryAdd(window, AttachedMarker))
        {
            return;
        }

        window.SourceInitialized += Window_SourceInitialized;
        window.DpiChanged += Window_DpiChanged;
    }

    private static void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            ClampToCurrentMonitor(window, dpi: null);
        }
    }

    private static void Window_DpiChanged(object sender, DpiChangedEventArgs e)
    {
        if (sender is Window window)
        {
            ClampToCurrentMonitor(window, e.NewDpi);
        }
    }

    private static void ClampToCurrentMonitor(Window window, DpiScale? dpi)
    {
        if (window.WindowState != WindowState.Normal)
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var width = double.IsNaN(window.Width) ? window.ActualWidth : window.Width;
        var height = double.IsNaN(window.Height) ? window.ActualHeight : window.Height;
        if (double.IsNaN(window.Left) || double.IsNaN(window.Top) || width <= 0 || height <= 0)
        {
            return;
        }

        // Screen.WorkingArea 是物理像素，而 WPF 的 Left/Top/Width/Height 是 DIP，需按当前屏 DPI 换算。
        var scale = dpi ?? VisualTreeHelper.GetDpi(window);
        var pixelArea = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var workArea = new Rect(
            pixelArea.Left / scale.DpiScaleX,
            pixelArea.Top / scale.DpiScaleY,
            pixelArea.Width / scale.DpiScaleX,
            pixelArea.Height / scale.DpiScaleY);
        var clamped = ClampToWorkArea(
            new Rect(window.Left, window.Top, width, height),
            workArea,
            new Size(window.MinWidth, window.MinHeight));

        window.Left = clamped.Left;
        window.Top = clamped.Top;
        if (!double.IsNaN(window.Width) && clamped.Width != width)
        {
            window.Width = clamped.Width;
        }
        if (!double.IsNaN(window.Height) && clamped.Height != height)
        {
            window.Height = clamped.Height;
        }
    }
}
