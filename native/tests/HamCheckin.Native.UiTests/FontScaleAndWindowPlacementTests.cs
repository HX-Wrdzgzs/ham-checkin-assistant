using System.Windows;
using HamCheckin.Native.App.Infrastructure;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// P3a/P3b 纯函数契约：系统文本缩放系数解析/取整与多屏工作区钳制。
/// 只做确定性计算断言，不读写注册表、不创建窗口、不碰生产数据。
/// </summary>
public sealed class FontScaleAndWindowPlacementTests
{
    private const double ScaleOne = 1.0;

    [Theory]
    [InlineData(null, 1.0)]
    [InlineData(0, 1.0)]
    [InlineData(-50, 1.0)]
    [InlineData(99, 1.0)]
    [InlineData(100, 1.0)]
    [InlineData(125, 1.25)]
    [InlineData(150, 1.5)]
    [InlineData(175, 1.75)]
    [InlineData(225, 2.25)]
    [InlineData(999, 2.25)]
    public void ResolveScaleMapsPercentIntoSupportedRange(int? percent, double expected)
    {
        Assert.Equal(expected, FontScaleService.ResolveScale(percent));
    }

    [Theory]
    [InlineData(13, 1.0, 13.0)]
    [InlineData(10, 1.0, 10.0)]
    [InlineData(22, 1.0, 22.0)]
    [InlineData(13, 1.25, 16.25)]
    [InlineData(10, 1.5, 15.0)]
    [InlineData(11, 1.25, 13.75)]
    [InlineData(38, 1.5, 57.0)]
    [InlineData(13, 1.75, 22.75)]
    [InlineData(10, 2.25, 22.5)]
    [InlineData(13, 1.1, 14.25)]
    public void ScaleValueRoundsProductToQuarterPoint(double baseValue, double scale, double expected)
    {
        Assert.Equal(expected, FontScaleService.ScaleValue(baseValue, scale));
    }

    [Fact]
    public void ScaleValueAtUnitScaleLeavesEveryIntegerBaseUnchanged()
    {
        foreach (var baseValue in new double[] { 10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24, 32, 36, 38, 40 })
        {
            Assert.Equal(baseValue, FontScaleService.ScaleValue(baseValue, ScaleOne));
        }
    }

    [Fact]
    public void ClampWithinWorkAreaReturnsBoundsUnchanged()
    {
        var result = WindowPlacement.ClampToWorkArea(
            new Rect(100, 100, 800, 600),
            new Rect(0, 0, 1920, 1040),
            new Size(400, 300));
        Assert.Equal(new Rect(100, 100, 800, 600), result);
    }

    [Fact]
    public void ClampOverflowingBottomRightIsShiftedBackInsideWorkArea()
    {
        var result = WindowPlacement.ClampToWorkArea(
            new Rect(1500, 900, 800, 600),
            new Rect(0, 0, 1920, 1040),
            new Size(400, 300));
        Assert.Equal(new Rect(1120, 440, 800, 600), result);
    }

    [Fact]
    public void ClampOnNegativeCoordinateMonitorIsShiftedInsideWorkArea()
    {
        var result = WindowPlacement.ClampToWorkArea(
            new Rect(-300, 50, 800, 600),
            new Rect(-1920, -200, 1920, 1040),
            new Size(400, 300));
        Assert.Equal(new Rect(-800, 50, 800, 600), result);
    }

    [Fact]
    public void ClampInsideNegativeCoordinateMonitorRemainsUnchanged()
    {
        var result = WindowPlacement.ClampToWorkArea(
            new Rect(-1500, -100, 800, 600),
            new Rect(-1920, -200, 1920, 1040),
            new Size(400, 300));
        Assert.Equal(new Rect(-1500, -100, 800, 600), result);
    }

    [Fact]
    public void ClampWindowLargerThanWorkAreaIsShrunkToWorkArea()
    {
        var result = WindowPlacement.ClampToWorkArea(
            new Rect(0, 0, 1440, 900),
            new Rect(0, 0, 1366, 728),
            new Size(800, 600));
        Assert.Equal(new Rect(0, 0, 1366, 728), result);
    }

    [Fact]
    public void ClampMinSizeLargerThanWorkAreaIsCappedToWorkArea()
    {
        var result = WindowPlacement.ClampToWorkArea(
            new Rect(10, 10, 800, 600),
            new Rect(0, 0, 700, 500),
            new Size(800, 600));
        Assert.Equal(new Rect(0, 0, 700, 500), result);
    }

    [Fact]
    public void ClampWindowSmallerThanMinSizeIsRaisedToMinSize()
    {
        var result = WindowPlacement.ClampToWorkArea(
            new Rect(0, 0, 300, 200),
            new Rect(0, 0, 1920, 1040),
            new Size(400, 300));
        Assert.Equal(new Rect(0, 0, 400, 300), result);
    }
}
