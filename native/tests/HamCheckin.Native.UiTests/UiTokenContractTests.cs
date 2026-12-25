using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using HamCheckin.Native.App.Infrastructure;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// P5 状态契约：钉住主题 token、11 态样式/模板和 XAML 颜色纪律。
/// 只做 headless/STA 资源与源码检查，不启动真实用户 WPF、不读写生产配置或数据库。
/// </summary>
[Collection("Native WPF application")]
public sealed class UiTokenContractTests
{
    private static readonly EffectiveTheme[] Themes =
    [
        EffectiveTheme.Light,
        EffectiveTheme.Dark,
        EffectiveTheme.HighContrast
    ];

    // 11 态合同里 XAML 可能尚未引用的语义键，单独钉住。
    private static readonly string[] StateContractTokens =
    [
        "EmptyBrush",
        "OverlayScrimBrush",
        "BusyTrackBrush",
        "OfflineBrush"
    ];

    private static readonly string[] ThemeDependentKeys =
    [
        "AppBackgroundBrush",
        "SurfaceBrush",
        "TextBrush",
        "MutedBrush",
        "AccentBrush",
        "BorderBrush",
        "SelectionBrush",
        "ErrorBrush",
        "OfflineBrush",
        "OverlayScrimBrush"
    ];

    private static readonly string[] QrCardKeys =
    [
        "QrCardSurfaceBrush",
        "QrCardTextBrush"
    ];

    private static readonly string[] StateBannerVariantKeys =
    [
        "StateBanner.Success",
        "StateBanner.Warning",
        "StateBanner.Error",
        "StateBanner.Offline"
    ];

    private static readonly Regex HexColor = new(@"#[0-9A-Fa-f]{6}\b", RegexOptions.Compiled);
    private static readonly Regex DynamicResourceReference = new(
        @"\{DynamicResource\s+([A-Za-z_][A-Za-z0-9_.]*)\s*\}", RegexOptions.Compiled);

    private readonly WpfDispatcherFixture _fixture;

    public UiTokenContractTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(ThemePreference.FollowSystem, true, false, EffectiveTheme.Light)]
    [InlineData(ThemePreference.FollowSystem, false, false, EffectiveTheme.Dark)]
    [InlineData(ThemePreference.Light, false, false, EffectiveTheme.Light)]
    [InlineData(ThemePreference.Dark, true, false, EffectiveTheme.Dark)]
    [InlineData(ThemePreference.Light, true, true, EffectiveTheme.HighContrast)]
    [InlineData(ThemePreference.Dark, false, true, EffectiveTheme.HighContrast)]
    public void ThreeThemeModesAndHighContrastResolveToTheExpectedPalette(
        ThemePreference preference,
        bool appsUseLightTheme,
        bool highContrast,
        EffectiveTheme expected)
    {
        Assert.Equal(expected, new ThemeService().Resolve(preference, appsUseLightTheme, highContrast));
    }

    [Fact]
    public void EveryTokenUsedByXamlOrTheStateContractExistsInAllThemes()
    {
        // 字号/文本度量令牌住在 App.xaml（随 Windows 文本缩放），不进主题色板；其余引用键必须是主题 Brush。
        string[] metricKeys =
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

        var referenced = ReadXamlFiles()
            .SelectMany(path => DynamicResourceReference.Matches(File.ReadAllText(path)))
            .Select(match => match.Groups[1].Value)
            .Concat(StateContractTokens)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();

        var metricReferenced = referenced.Where(metricKeys.Contains).ToArray();
        var brushReferenced = referenced.Where(key => !metricKeys.Contains(key)).ToArray();

        Assert.True(brushReferenced.Length >= 25,
            $"XAML/状态合同应至少引用 25 个 Brush 语义 token，实际 {brushReferenced.Length} 个。");
        Assert.True(metricReferenced.Length >= 10,
            $"XAML 应至少引用 10 个字号/度量 token（DynamicResource），实际 {metricReferenced.Length} 个。");

        _fixture.Run(() =>
        {
            var resources = Application.Current!.Resources;
            foreach (var key in metricKeys)
            {
                Assert.True(resources.Contains(key), $"App.xaml 缺少字号/度量 token：{key}");
                Assert.IsType<double>(resources[key]);
            }

            foreach (var theme in Themes)
            {
                var palette = ThemeService.CreateThemeDictionary(theme);
                foreach (var key in metricKeys)
                {
                    Assert.False(palette.Contains(key), $"{theme} 调色板不应包含字号/度量 token：{key}");
                }
                foreach (var key in brushReferenced)
                {
                    Assert.True(palette.Contains(key), $"{theme} 调色板缺少 XAML/状态合同引用的 token：{key}");
                    Assert.IsAssignableFrom<Brush>(palette[key]);
                }
            }
        });
    }

    [Fact]
    public void LightAndDarkPalettesDifferAndQrCardTokensStayFixed()
    {
        _fixture.Run(() =>
        {
            var light = ThemeService.CreateThemeDictionary(EffectiveTheme.Light);
            var dark = ThemeService.CreateThemeDictionary(EffectiveTheme.Dark);
            var highContrast = ThemeService.CreateThemeDictionary(EffectiveTheme.HighContrast);

            foreach (var key in ThemeDependentKeys)
            {
                Assert.NotEqual(ColorOf(light[key]), ColorOf(dark[key]));
            }

            foreach (var key in QrCardKeys)
            {
                var fixedColor = ColorOf(light[key]);
                Assert.Equal(fixedColor, ColorOf(dark[key]));
                Assert.Equal(fixedColor, ColorOf(highContrast[key]));
            }

            Assert.NotEqual(ColorOf(light["QrCardSurfaceBrush"]), ColorOf(light["QrCardTextBrush"]));
        });
    }

    [Fact]
    public void StateBannerStylesExistForInfoSuccessWarningErrorAndOffline()
    {
        _fixture.Run(() =>
        {
            var resources = Application.Current!.Resources;
            var info = RequireStyle(resources, "StateBanner.Info");
            Assert.Equal(typeof(Border), info.TargetType);
            Assert.Null(info.BasedOn);
            Assert.NotEmpty(info.Setters);

            foreach (var key in StateBannerVariantKeys)
            {
                var style = RequireStyle(resources, key);
                Assert.Equal(typeof(Border), style.TargetType);
                Assert.Same(info, style.BasedOn);
                Assert.NotEmpty(style.Setters);
            }
        });
    }

    [Fact]
    public void ImplicitTemplatesCoverComboBoxCheckBoxScrollBarAndProgressBar()
    {
        _fixture.Run(() =>
        {
            var resources = Application.Current!.Resources;
            RequireTemplate(RequireImplicitStyle<ComboBox>(resources), "ComboBox");
            RequireTemplate(RequireImplicitStyle<CheckBox>(resources), "CheckBox");
            RequireTemplate(RequireImplicitStyle<ScrollBar>(resources), "ScrollBar");

            var progressTemplate = RequireTemplate(RequireImplicitStyle<ProgressBar>(resources), "ProgressBar");
            Assert.Contains(progressTemplate.Triggers.OfType<Trigger>(),
                trigger => trigger.Property == ProgressBar.IsIndeterminateProperty && Equals(trigger.Value, true));
        });
    }

    [Fact]
    public void ElevenUiStatesAreBackedByStylesOrControlTemplates()
    {
        _fixture.Run(() =>
        {
            var resources = Application.Current!.Resources;

            // Default：基础样式与隐式模板存在；可解析性由 App.xaml 成功加载保证。
            var baseButton = RequireStyle(resources, "BaseButton");
            Assert.Same(baseButton, RequireStyle(resources, "PrimaryButton").BasedOn);
            var navRadio = RequireStyle(resources, "NavRadio");
            var input = RequireStyle(resources, "InputTextBox");
            RequireStyle(resources, "CardBorder");
            RequireTemplate(input, "InputTextBox");

            // Hover
            AssertTrigger(baseButton, UIElement.IsMouseOverProperty, true, "Button Hover");
            AssertTrigger(navRadio, UIElement.IsMouseOverProperty, true, "NavRadio Hover");

            // Pressed
            AssertTrigger(baseButton, ButtonBase.IsPressedProperty, true, "Button Pressed");
            AssertTrigger(navRadio, ButtonBase.IsPressedProperty, true, "NavRadio Pressed");

            // Focus
            AssertTrigger(baseButton, UIElement.IsKeyboardFocusedProperty, true, "Button Focus");
            AssertTrigger(navRadio, UIElement.IsKeyboardFocusedProperty, true, "NavRadio Focus");
            AssertTrigger(input, UIElement.IsKeyboardFocusedProperty, true, "Input Focus");

            // Selected
            var dataGrid = RequireImplicitStyle<DataGrid>(resources);
            var rowStyle = RequireNestedStyle(dataGrid, DataGrid.RowStyleProperty, "DataGrid.RowStyle");
            AssertTrigger(rowStyle, DataGridRow.IsSelectedProperty, true, "DataGrid Selected");
            var listBox = RequireImplicitStyle<ListBox>(resources);
            var itemStyle = RequireNestedStyle(listBox, ListBox.ItemContainerStyleProperty, "ListBox.ItemContainerStyle");
            AssertTrigger(itemStyle, ListBoxItem.IsSelectedProperty, true, "ListBox Selected");

            // Disabled
            AssertTrigger(baseButton, UIElement.IsEnabledProperty, false, "Button Disabled");
            AssertTrigger(rowStyle, UIElement.IsEnabledProperty, false, "DataGrid Disabled");
            AssertTrigger(input, UIElement.IsEnabledProperty, false, "Input Disabled");

            // Loading：不定态 ProgressBar + 半透明遮罩/轨道 token（当前 BusyOverlay 的冻结实现）。
            var progressTemplate = RequireTemplate(RequireImplicitStyle<ProgressBar>(resources), "ProgressBar");
            Assert.Contains(progressTemplate.Triggers.OfType<Trigger>(),
                trigger => trigger.Property == ProgressBar.IsIndeterminateProperty && Equals(trigger.Value, true));
            var lightPalette = ThemeService.CreateThemeDictionary(EffectiveTheme.Light);
            Assert.True(lightPalette.Contains("OverlayScrimBrush"), "Loading 状态缺少 OverlayScrimBrush。");
            Assert.True(lightPalette.Contains("BusyTrackBrush"), "Loading 状态缺少 BusyTrackBrush。");

            // Success / Warning / Error / Offline
            foreach (var key in StateBannerVariantKeys)
            {
                Assert.NotEmpty(RequireStyle(resources, key).Setters);
            }

            // Empty：P0 未定义独立 EmptyStatePanel 键，冻结合同是中性 Info 横幅 + EmptyBrush。
            Assert.NotNull(RequireStyle(resources, "StateBanner.Info"));
            Assert.True(ThemeService.CreateThemeDictionary(EffectiveTheme.Dark).Contains("EmptyBrush"),
                "Empty 状态缺少 EmptyBrush。");
        });
    }

    [Fact]
    public void ImplicitTextBlockStyleDoesNotSetForegroundAndWindowInheritsTextBrush()
    {
        _fixture.Run(() =>
        {
            var resources = Application.Current!.Resources;
            var textBlockStyle = RequireImplicitStyle<TextBlock>(resources);
            Assert.DoesNotContain(textBlockStyle.Setters.OfType<Setter>(),
                setter => setter.Property == TextBlock.ForegroundProperty);
            Assert.DoesNotContain(
                textBlockStyle.Triggers.OfType<Trigger>().SelectMany(trigger => trigger.Setters.OfType<Setter>()),
                setter => setter.Property == TextBlock.ForegroundProperty);

            var windowStyle = RequireImplicitStyle<Window>(resources);
            var foreground = windowStyle.Setters.OfType<Setter>()
                .SingleOrDefault(setter => setter.Property == TextElement.ForegroundProperty);
            Assert.NotNull(foreground);
            var resource = Assert.IsType<DynamicResourceExtension>(foreground!.Value);
            Assert.Equal("TextBrush", resource.ResourceKey);
        });
    }

    [Fact]
    public void XamlSourcesContainNoHexColorLiterals()
    {
        var files = ReadXamlFiles();
        Assert.True(files.Length >= 10, $"应扫描至少 10 个 XAML 文件，实际 {files.Length} 个。");

        var offenders = new List<string>();
        foreach (var file in files)
        {
            foreach (Match match in HexColor.Matches(File.ReadAllText(file)))
            {
                offenders.Add($"{Path.GetRelativePath(AppSourceDirectory(), file)}@{match.Index}: {match.Value}");
            }
        }

        Assert.True(offenders.Count == 0,
            "XAML 出现十六进制颜色字面量：\n" + string.Join("\n", offenders));
    }

    private static string AppSourceDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(directory.FullName, "native", "src", "HamCheckin.Native.App"),
                         Path.Combine(directory.FullName, "src", "HamCheckin.Native.App")
                     })
            {
                if (File.Exists(Path.Combine(candidate, "App.xaml")))
                {
                    return candidate;
                }
            }
        }

        throw new InvalidOperationException("无法从测试输出目录定位 native/src/HamCheckin.Native.App/App.xaml。");
    }

    private static string[] ReadXamlFiles() =>
        Directory.GetFiles(AppSourceDirectory(), "*.xaml", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static Style RequireStyle(ResourceDictionary resources, object key)
    {
        Assert.True(resources.Contains(key), $"缺少样式资源键：{key}。");
        return Assert.IsType<Style>(resources[key]);
    }

    private static Style RequireImplicitStyle<T>(ResourceDictionary resources) where T : FrameworkElement =>
        RequireStyle(resources, typeof(T));

    private static ControlTemplate RequireTemplate(Style style, string description)
    {
        var setter = style.Setters.OfType<Setter>()
            .FirstOrDefault(candidate => candidate.Property == Control.TemplateProperty);
        Assert.True(setter?.Value is ControlTemplate, $"{description} 缺少可解析的 ControlTemplate。");
        return (ControlTemplate)setter!.Value;
    }

    private static Style RequireNestedStyle(Style style, DependencyProperty property, string description)
    {
        var setter = style.Setters.OfType<Setter>()
            .FirstOrDefault(candidate => candidate.Property == property);
        Assert.True(setter is not null, $"{description} 缺少样式 Setter。");
        return Assert.IsType<Style>(setter!.Value);
    }

    private static void AssertTrigger(Style style, DependencyProperty property, object value, string description)
    {
        var triggers = style.Triggers.OfType<Trigger>();
        var template = style.Setters.OfType<Setter>()
            .FirstOrDefault(setter => setter.Property == Control.TemplateProperty)?.Value as ControlTemplate;
        if (template is not null)
        {
            triggers = triggers.Concat(template.Triggers.OfType<Trigger>());
        }

        Assert.True(triggers.Any(trigger => trigger.Property == property && Equals(trigger.Value, value)),
            $"缺少交互状态触发器：{description}（{property.Name} = {value}）。");
    }

    private static Color ColorOf(object brush) => Assert.IsType<SolidColorBrush>(brush).Color;
}
