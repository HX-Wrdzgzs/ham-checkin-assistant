using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using HamCheckin.Native.App.Infrastructure;
using Xunit;

namespace HamCheckin.Native.UiTests;

/// <summary>
/// P1/P2/P3a 守护契约：XAML 不得回退到数字字号/圆角/字体字面量；字号与高度度量令牌必须走
/// DynamicResource、且是 double 而非 Brush；侧栏导航保留矢量图标与可见文字标签。
/// 只做源码静态扫描与只读资源检查，不启动真实用户窗口。
/// </summary>
[Collection("Native WPF application")]
public sealed class UiPhaseGuardContractTests
{
    private const string XamlPresentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string[] MetricKeys =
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

    private static readonly EffectiveTheme[] Themes =
    [
        EffectiveTheme.Light,
        EffectiveTheme.Dark,
        EffectiveTheme.HighContrast
    ];

    private static readonly string[] NavLabelNames =
    [
        "QuickNavLabel",
        "RecordsNavLabel",
        "CatalogNavLabel",
        "RecordingNavLabel",
        "LanNavLabel",
        "TrainingNavLabel",
        "SettingsNavLabel"
    ];

    private static readonly string[] NavIconResourceKeys =
    [
        "NavIconQuickGeometry",
        "NavIconRecordsGeometry",
        "NavIconCatalogGeometry",
        "NavIconRecordingGeometry",
        "NavIconLanGeometry",
        "NavIconTrainingGeometry",
        "NavIconSettingsGeometry",
        "NavIcon"
    ];

    private static readonly string[] LegacyNavGlyphs = ["⌨", "▤", "◫", "◈", "⚙", "☎"];

    private static readonly Regex LiteralFontSize = new(
        @"\bFontSize\s*=\s*""\s*-?\d", RegexOptions.Compiled);
    private static readonly Regex LiteralCornerRadius = new(
        @"\bCornerRadius\s*=\s*""\s*-?\d", RegexOptions.Compiled);
    private static readonly Regex LiteralFontFamily = new(
        @"\bFontFamily\s*=\s*""(?!\{)", RegexOptions.Compiled);
    private static readonly Regex LiteralMetricSetter = new(
        @"<Setter\b(?=[^>]*\bProperty\s*=\s""(?:[A-Za-z]+\.)?(?:FontSize|CornerRadius|FontFamily)"")(?=[^>]*\bValue\s*=\s""(?!\{))[^>]*>",
        RegexOptions.Compiled);
    private static readonly Regex StaticResourceFontOrMetric = new(
        @"StaticResource\s+(?:FontSize[A-Za-z]*|LineHeightCaption|ControlMinHeight|CheckBoxMinHeight|DataGridRowHeight|DataGridHeaderHeight|SessionInputHeight)\b",
        RegexOptions.Compiled);

    private readonly WpfDispatcherFixture _fixture;

    public UiPhaseGuardContractTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Fact]
    public void XamlSourcesContainNoLiteralFontSizeCornerRadiusOrFontFamily()
    {
        var files = ReadXamlFiles();
        Assert.True(files.Length >= 10, $"应扫描至少 10 个 XAML 文件，实际 {files.Length} 个。");

        var offenders = new List<string>();
        var patterns = new (string Name, Regex Regex)[]
        {
            ("FontSize 属性字面量", LiteralFontSize),
            ("CornerRadius 属性字面量", LiteralCornerRadius),
            ("FontFamily 属性字面量", LiteralFontFamily),
            ("Setter 字面量", LiteralMetricSetter)
        };
        foreach (var file in files)
        {
            var content = File.ReadAllText(file);
            var relative = Path.GetRelativePath(AppSourceDirectory(), file);
            foreach (var (name, regex) in patterns)
            {
                foreach (Match match in regex.Matches(content))
                {
                    offenders.Add($"{relative}:{LineOf(content, match.Index)} ({name}): {match.Value}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "XAML 出现字号/圆角/字体字面量，必须改回资源令牌：\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void FontAndHeightTokensAreAlwaysDynamicResource()
    {
        var files = ReadXamlFiles();
        Assert.True(files.Length >= 10, $"应扫描至少 10 个 XAML 文件，实际 {files.Length} 个。");

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var content = File.ReadAllText(file);
            var relative = Path.GetRelativePath(AppSourceDirectory(), file);
            foreach (Match match in StaticResourceFontOrMetric.Matches(content))
            {
                offenders.Add($"{relative}:{LineOf(content, match.Index)}: {match.Value}");
            }
        }

        Assert.True(offenders.Count == 0,
            "字号/高度令牌必须用 DynamicResource 引用（否则跟随系统文本缩放失效）：\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    public void MetricTokensAreDoubleInAppResourcesAndNeverBrushes()
    {
        _fixture.Run(() =>
        {
            var resources = Application.Current!.Resources;
            foreach (var key in MetricKeys)
            {
                Assert.True(resources.Contains(key), $"App.xaml 缺少度量令牌：{key}");
                Assert.IsType<double>(resources[key]);
                Assert.False(resources[key] is Brush, $"度量令牌 {key} 不应是 Brush。");
            }

            foreach (var theme in Themes)
            {
                var palette = ThemeService.CreateThemeDictionary(theme);
                foreach (var key in MetricKeys)
                {
                    Assert.False(palette.Contains(key) && palette[key] is Brush,
                        $"{theme} 调色板把度量令牌 {key} 定义成了 Brush。");
                }
            }
        });
    }

    [Fact]
    public void MainViewNavigationItemsUseVectorIconsAndKeepVisibleTextLabels()
    {
        var document = ParseMainView(out _);
        var navItems = document.Descendants(XName.Get("RadioButton", XamlPresentationNs))
            .Where(element => string.Equals((string?)element.Attribute("GroupName"), "Navigation", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(7, navItems.Length);

        var actualLabelNames = new List<string>();
        foreach (var item in navItems)
        {
            var tag = (string?)item.Attribute("Tag") ?? "(no Tag)";
            var labels = item.Descendants(XName.Get("TextBlock", XamlPresentationNs))
                .Select(textBlock => new
                {
                    Name = (string?)textBlock.Attribute(XName.Get("Name", XamlNamespace)) ?? string.Empty,
                    Text = (string?)textBlock.Attribute("Text")
                })
                .Where(candidate => candidate.Name.EndsWith("NavLabel", StringComparison.Ordinal))
                .ToArray();
            Assert.True(labels.Length == 1,
                $"导航项 {tag} 应有且仅有 1 个 x:Name=\"…NavLabel\" 的 TextBlock，实际 {labels.Length} 个。");
            Assert.False(string.IsNullOrWhiteSpace(labels[0].Text),
                $"导航项 {tag} 的文字标签 {labels[0].Name} 不得为空。");
            actualLabelNames.Add(labels[0].Name);

            var icons = item.Descendants(XName.Get("Path", XamlPresentationNs)).ToArray();
            Assert.True(icons.Length == 1, $"导航项 {tag} 应有且仅有 1 个矢量 Path 图标，实际 {icons.Length} 个。");
            var iconData = (string?)icons[0].Attribute("Data");
            Assert.True(!string.IsNullOrWhiteSpace(iconData) && iconData!.StartsWith("{StaticResource", StringComparison.Ordinal),
                $"导航项 {tag} 的 Path.Data 应引用共享的 PathGeometry 资源，实际：{iconData ?? "(null)"}");
        }

        Assert.Equal(
            NavLabelNames.OrderBy(name => name, StringComparer.Ordinal),
            actualLabelNames.OrderBy(name => name, StringComparer.Ordinal));

        var resourceKeys = document.Descendants()
            .Select(element => (string?)element.Attribute(XName.Get("Key", XamlNamespace)))
            .Where(key => key is not null)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var key in NavIconResourceKeys)
        {
            Assert.True(resourceKeys.Contains(key), $"MainView.xaml 缺少导航图标资源键：{key}");
        }
    }

    [Fact]
    public void MainViewContainsNoLegacyNavigationGlyphCharacters()
    {
        var document = ParseMainView(out var content);
        foreach (var glyph in LegacyNavGlyphs)
        {
            Assert.False(content.Contains(glyph[0]),
                $"MainView.xaml 仍出现旧导航符号：{glyph}");
        }

        var localStatusTitle = document.Descendants(XName.Get("TextBlock", XamlPresentationNs))
            .SingleOrDefault(element =>
                string.Equals((string?)element.Attribute(XName.Get("Name", XamlNamespace)), "LocalStatusTitle", StringComparison.Ordinal));
        Assert.NotNull(localStatusTitle);
        Assert.True(((string?)localStatusTitle!.Attribute("Text") ?? string.Empty).Contains('●'),
            "LocalStatusTitle 的本地状态圆点「●」应保留。");
    }

    private static XDocument ParseMainView(out string content)
    {
        content = File.ReadAllText(Path.Combine(AppSourceDirectory(), "Views", "MainView.xaml"));
        return XDocument.Parse(content);
    }

    private static int LineOf(string content, int index)
    {
        var line = 1;
        for (var position = 0; position < index && position < content.Length; position++)
        {
            if (content[position] == '\n')
            {
                line++;
            }
        }

        return line;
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
}
