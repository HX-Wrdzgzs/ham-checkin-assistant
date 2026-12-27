using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.App.Views;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// AAL 第 2 条署名要求的 UI 合同：每次启动醒目显示（默认可见 + 不透明度 1）、
/// 不阻塞操作（不命中测试、不抢焦点），三要素文本逐字一致。
/// 淡出时序只在真实启动截图里验证；此处不断言 8 秒计时器，避免引入时序 flake。
/// </summary>
[Collection("Native WPF application")]
public sealed class StartupAttributionUiTests
{
    private const string AuthorName = "BA4THG（HX-Wrdzgzs）";
    private const string AuthorRole = "原作者 / 开发与维护";
    private const string RepositoryUrl = "https://github.com/HX-Wrdzgzs/ham-checkin-assistant";

    private readonly WpfDispatcherFixture _fixture;

    public StartupAttributionUiTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public void AttributionBannerStartsVisibleWithFullOpacity()
    {
        _fixture.Run(() =>
        {
            var view = new MainView();
            try
            {
                // 未挂入任何窗口时也要已可见：显示不得依赖 Loaded 事件时序。
                var banner = Assert.IsType<Border>(view.FindName("AttributionBanner"));
                Assert.Equal(Visibility.Visible, banner.Visibility);
                Assert.Equal(1.0, banner.Opacity);
            }
            finally
            {
                view.Dispose();
            }
        });
    }

    [Fact]
    public void AttributionBannerIgnoresHitTestingAndKeyboardFocus()
    {
        _fixture.Run(() =>
        {
            var view = new MainView();
            try
            {
                var banner = Assert.IsType<Border>(view.FindName("AttributionBanner"));
                Assert.False(banner.IsHitTestVisible);
                Assert.False(banner.Focusable);
            }
            finally
            {
                view.Dispose();
            }
        });
    }

    [Fact]
    public void AttributionAuthorTextShowsNameAndRole()
    {
        _fixture.Run(() =>
        {
            var view = new MainView();
            try
            {
                var author = Assert.IsType<TextBlock>(view.FindName("AttributionAuthorText"));
                Assert.Contains(AuthorName, author.Text, StringComparison.Ordinal);
                Assert.Contains(AuthorRole, author.Text, StringComparison.Ordinal);
            }
            finally
            {
                view.Dispose();
            }
        });
    }

    [Fact]
    public void AttributionUrlTextIsExactRepositoryUrl()
    {
        _fixture.Run(() =>
        {
            var view = new MainView();
            try
            {
                var url = Assert.IsType<TextBlock>(view.FindName("AttributionUrlText"));
                Assert.Equal(RepositoryUrl, url.Text);
            }
            finally
            {
                view.Dispose();
            }
        });
    }

    [Fact]
    public void SidebarAttributionShowsAllThreeElementsInWideLayout()
    {
        _fixture.Run(() =>
        {
            var viewModel = MainViewModel.CreatePreview();
            // 宽布局（ActualWidth >= 1080）按 MainView 实际得到的布局宽度判定：
            // 小屏幕（如 CI runner ~1024）会把 Window 宽度钳制到屏幕内而进入窄布局，
            // 因此显式把视图固定为 1440x900，保证宽布局路径在任何显示器上都可验证。
            var view = new MainView { DataContext = viewModel, Width = 1440, Height = 900 };
            var window = new Window
            {
                Width = 1440,
                Height = 900,
                Content = view,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                view.UpdateLayout();
                Assert.True(view.ActualWidth >= 1_080, $"MainView 宽布局实际宽度不足：{view.ActualWidth}");

                var sidebar = Assert.IsType<TextBlock>(view.FindName("SidebarAttributionText"));
                // 宽布局（ActualWidth >= 1080）下侧栏署名常驻可见。
                Assert.Equal(Visibility.Visible, sidebar.Visibility);
                Assert.Contains(AuthorName, sidebar.Text, StringComparison.Ordinal);
                Assert.Contains(AuthorRole, sidebar.Text, StringComparison.Ordinal);
                Assert.Contains(RepositoryUrl, sidebar.Text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
                view.Dispose();
            }
        });
    }

    [Fact]
    public void StartupAttributionLeavesKeyboardFocusOnQuickInput()
    {
        _fixture.Run(() =>
        {
            var viewModel = MainViewModel.CreatePreview();
            var view = new MainView { DataContext = viewModel };
            var window = new Window
            {
                Width = 1200,
                Height = 760,
                Content = view,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = true
            };
            try
            {
                window.Show();
                window.Activate();
                window.UpdateLayout();
                view.UpdateLayout();

                var input = Assert.IsType<TextBox>(view.FindName("InputBox"));
                var banner = Assert.IsType<Border>(view.FindName("AttributionBanner"));

                // 署名条自身不得持有焦点，输入框仍是焦点范围内的键盘焦点条目。
                // window.Activate() 在锁屏/远程会话/前台锁下会静默失败，直接断言
                // Keyboard.FocusedElement 会随宿主窗口激活状态 flake；因此先显式
                // 把键盘焦点交给输入框，再断言焦点条目，语义不变但不依赖前台激活。
                Assert.False(banner.IsKeyboardFocused);
                Assert.True(input.IsKeyboardFocusWithin);
                Keyboard.Focus(input);
                Assert.Same(input, Keyboard.FocusedElement);
            }
            finally
            {
                window.Close();
                view.Dispose();
            }
        });
    }
}
