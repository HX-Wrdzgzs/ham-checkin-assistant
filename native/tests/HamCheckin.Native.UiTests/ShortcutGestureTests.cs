using System.Windows.Input;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.Core;
using Xunit;

namespace HamCheckin.Native.UiTests;

public sealed class ShortcutGestureTests
{
    [Theory]
    [InlineData("ctrl+l", "Ctrl+L")]
    [InlineData("  CONTROL +  shift + z  ", "Ctrl+Shift+Z")]
    [InlineData("windows+alt+esc", "Alt+Win+Escape")]
    [InlineData("win+Esc", "Win+Escape")]
    [InlineData("return", "Enter")]
    [InlineData("ctrl+return", "Ctrl+Enter")]
    [InlineData("ctrl+1", "Ctrl+1")]
    [InlineData("f2", "F2")]
    [InlineData("shift+left", "Shift+Left")]
    [InlineData("alt+up", "Alt+Up")]
    [InlineData("Shift+Plus", "Shift+OemPlus")]
    [InlineData("ctrl+control+l", "Ctrl+L")]
    public void NormalizeSortsModifiersAndAliasesInput(string text, string expected)
    {
        Assert.True(ShortcutGesture.TryNormalize(text, out var canonical));
        Assert.Equal(expected, canonical);
        Assert.True(ShortcutGesture.TryNormalize(canonical, out var roundTripped));
        Assert.Equal(expected, roundTripped);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Hyper+L")]
    [InlineData("Ctrl+Nope")]
    [InlineData("Ctrl+9999")]
    [InlineData("Ctrl+-1")]
    public void NormalizeRejectsUnsupportedInputWithoutThrowing(string? text)
    {
        Assert.False(ShortcutGesture.TryNormalize(text, out var canonical));
        Assert.Equal(string.Empty, canonical);
    }

    [Theory]
    [InlineData("快速输入", "快速输入", true)]
    [InlineData("快速输入", "本场记录", false)]
    [InlineData("本场记录", "字段编辑器", false)]
    [InlineData("软件内", "快速输入", true)]
    [InlineData("快速输入", "软件内", true)]
    [InlineData("全局", "快速输入", true)]
    [InlineData("扩展范围", "快速输入", true)]
    public void ConflictFollowsScopeOverlap(string leftScope, string rightScope, bool expected)
    {
        var bindings = new[]
        {
            new ShortcutBinding("left", "左动作", "Ctrl+K", leftScope, string.Empty, leftScope == "全局"),
            new ShortcutBinding("right", "右动作", "Ctrl+L", rightScope, string.Empty, rightScope == "全局")
        };

        Assert.Equal(expected, ShortcutGesture.HasConflict(bindings, "left", "Ctrl+L"));
    }

    [Fact]
    public void GlobalFlagIntersectsDisjointLeafScopes()
    {
        var bindings = new[]
        {
            new ShortcutBinding("global", "全局动作", "Ctrl+K", "本场记录", string.Empty, true),
            new ShortcutBinding("leaf", "叶动作", "Ctrl+L", "字段编辑器", string.Empty)
        };

        Assert.True(ShortcutGesture.HasConflict(bindings, "global", "Ctrl+L"));
    }

    [Fact]
    public void ConflictComparesNormalizedGesturesAndExcludesOwnAction()
    {
        var bindings = new[]
        {
            new ShortcutBinding("first", "第一", "Ctrl+Escape", "本场记录", string.Empty),
            new ShortcutBinding("second", "第二", "Control+ESC", "本场记录", string.Empty)
        };

        Assert.True(ShortcutGesture.HasConflict(bindings, "first", "ctrl+esc"));
        Assert.False(ShortcutGesture.HasConflict(bindings, "first", "Ctrl+Shift+Escape"));

        var single = new[]
        {
            new ShortcutBinding("only", "唯一", "Ctrl+Escape", "本场记录", string.Empty)
        };
        Assert.False(ShortcutGesture.HasConflict(single, "only", "Ctrl+Escape"));
    }

    [Fact]
    public void InvalidGestureOrUnknownActionIsTreatedAsConflict()
    {
        var bindings = new[]
        {
            new ShortcutBinding("known", "已知", "Ctrl+K", "快速输入", string.Empty)
        };

        Assert.True(ShortcutGesture.HasConflict(bindings, "known", "Ctrl+Nope"));
        Assert.True(ShortcutGesture.HasConflict(bindings, "unknown", "Ctrl+K"));
        Assert.True(ShortcutGesture.HasConflict(bindings, "unknown", "Ctrl+Shift+F12"));
    }

    [Fact]
    public void BindingsWithInvalidGesturesCannotConflict()
    {
        var bindings = new[]
        {
            new ShortcutBinding("known", "已知", "Ctrl+K", "快速输入", string.Empty),
            new ShortcutBinding("broken", "坏手势", "Ctrl+Nope", "快速输入", string.Empty)
        };

        Assert.False(ShortcutGesture.HasConflict(bindings, "known", "Ctrl+K"));
    }

    [Fact]
    public void MatchesKeepsExistingParserSemantics()
    {
        Assert.True(ShortcutGesture.Matches("Ctrl+L", Key.L, ModifierKeys.Control));
        Assert.True(ShortcutGesture.Matches("control+l", Key.L, ModifierKeys.Control));
        Assert.True(ShortcutGesture.Matches("Esc", Key.Escape, ModifierKeys.None));
        Assert.True(ShortcutGesture.Matches("Return", Key.Enter, ModifierKeys.None));
        Assert.True(ShortcutGesture.Matches("Ctrl+Space", Key.Space, ModifierKeys.Control));
        Assert.False(ShortcutGesture.Matches("Ctrl+L", Key.L, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.False(ShortcutGesture.Matches("Ctrl+L", Key.L, ModifierKeys.None));
        Assert.False(ShortcutGesture.Matches("Ctrl+Nope", Key.L, ModifierKeys.Control));
    }
}
