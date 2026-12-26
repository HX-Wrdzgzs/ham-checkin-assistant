using System;
using System.Globalization;
using System.Windows.Data;

namespace HamCheckin.Native.App.Views.Pages;

/// <summary>
/// #352/F5：Training 页面包裹页面级 ScrollViewer 后，* 行在无限高测量下退化为内容 desired 高
/// （DataGrid=全部行，页面高度爆炸）。网格区高度 = 视口 − 三个 Auto 行高合计 − 行距合计，
/// 并以 240 保底：100% 宽窗时等于原 * 行高（零回归；另留 0.01 浮点余量，防合计舍入差出
/// 幽灵滚动条），150% 窄窗时保底撑起、页面滚动使网格可达。Auto 行高变化经绑定自动重算。
/// </summary>
public sealed class TrainingPageGridHeightConverter : IMultiValueConverter
{
    private const double MinGridHeight = 240.0;

    // TrainingPage 行0/行1 下边距 10 + 行3 上边距 10（改行距须同步此值）。
    private const double AutoRowMarginsTotal = 30.0;

    private const double FloatingPointSlack = 0.01;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        double viewport = values.Length > 0 ? AsDouble(values[0]) : 0.0;
        double autoRows = AsDouble(values[1]) + AsDouble(values[2]) + AsDouble(values[3]);
        return Math.Max(viewport - autoRows - AutoRowMarginsTotal - FloatingPointSlack, MinGridHeight);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static double AsDouble(object value) => value is double number ? number : 0.0;
}
