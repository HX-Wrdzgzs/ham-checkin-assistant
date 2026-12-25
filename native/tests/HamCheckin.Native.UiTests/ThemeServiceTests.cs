using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Storage;
using Xunit;

namespace HamCheckin.Native.UiTests;

[CollectionDefinition("Theme preference persistence", DisableParallelization = true)]
public sealed class ThemePreferencePersistenceCollection
{
}

[Collection("Native WPF application")]
public sealed class ThemeServiceTests
{
    private static readonly string[] PaletteKeys =
    [
        "AppBackgroundBrush",
        "SurfaceBrush",
        "SurfaceAltBrush",
        "FieldBackgroundBrush",
        "SidebarBrush",
        "HeaderBrush",
        "BorderBrush",
        "TextBrush",
        "MutedBrush",
        "AccentBrush",
        "AccentOnSoftBrush",
        "AccentSoftBrush",
        "AccentTextBrush",
        "SuccessBrush",
        "SuccessSoftBrush",
        "WarningSoftBrush",
        "WarningTextBrush",
        "ErrorBrush",
        "FocusBrush",
        "SelectionBrush",
        "SelectionTextBrush",
        "TableGridBrush",
        "TableHeaderBrush",
        "ButtonHoverBrush",
        "ButtonPressedBrush",
        "DisabledTextBrush",
        "DisabledBackgroundBrush",
        "EmptyBrush",
        "OverlayScrimBrush",
        "BusyTrackBrush",
        "OfflineBrush"
    ];

    // Fixed in every theme (including high contrast): a QR code needs a light
    // card with dark modules, so these intentionally do not vary per theme.
    private static readonly string[] FixedPaletteKeys =
    [
        "QrCardSurfaceBrush",
        "QrCardTextBrush"
    ];

    private readonly WpfDispatcherFixture _fixture;

    public ThemeServiceTests(WpfDispatcherFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(ThemePreference.FollowSystem, true, false, EffectiveTheme.Light)]
    [InlineData(ThemePreference.FollowSystem, false, false, EffectiveTheme.Dark)]
    [InlineData(ThemePreference.Light, false, false, EffectiveTheme.Light)]
    [InlineData(ThemePreference.Dark, true, false, EffectiveTheme.Dark)]
    [InlineData(ThemePreference.Light, true, true, EffectiveTheme.HighContrast)]
    [InlineData(ThemePreference.Dark, false, true, EffectiveTheme.HighContrast)]
    [InlineData((ThemePreference)99, false, false, EffectiveTheme.Dark)]
    public void ResolveAppliesPreferenceAndHighContrastPrecedence(
        ThemePreference preference,
        bool appsUseLightTheme,
        bool highContrast,
        EffectiveTheme expected)
    {
        var actual = new ThemeService().Resolve(preference, appsUseLightTheme, highContrast);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ThemePalettesProvideEverySemanticResourceAndHighContrastUsesSystemRoles()
    {
        _fixture.Run(() =>
        {
            foreach (var theme in new[] { EffectiveTheme.Light, EffectiveTheme.Dark, EffectiveTheme.HighContrast })
            {
                var palette = ThemeService.CreateThemeDictionary(theme);
                foreach (var key in PaletteKeys.Concat(FixedPaletteKeys))
                {
                    Assert.IsAssignableFrom<Brush>(palette[key]);
                }

                var expectedStringKeys = PaletteKeys
                    .Concat(FixedPaletteKeys)
                    .OrderBy(key => key, StringComparer.Ordinal)
                    .ToArray();
                var actualStringKeys = palette.Keys
                    .OfType<string>()
                    .OrderBy(key => key, StringComparer.Ordinal)
                    .ToArray();
                Assert.Equal(expectedStringKeys, actualStringKeys);
            }

            var highContrast = ThemeService.CreateThemeDictionary(EffectiveTheme.HighContrast);
            Assert.Same(SystemColors.WindowBrush, highContrast["AppBackgroundBrush"]);
            Assert.Same(SystemColors.WindowBrush, highContrast[SystemColors.WindowBrushKey]);
            Assert.Same(SystemColors.WindowTextBrush, highContrast["TextBrush"]);
            Assert.Same(SystemColors.HighlightBrush, highContrast["SelectionBrush"]);
            Assert.Same(SystemColors.HighlightTextBrush, highContrast["SelectionTextBrush"]);
        });
    }

    [Fact]
    public void LightAndDarkPalettesUseDistinctSemanticValues()
    {
        _fixture.Run(() =>
        {
            var light = ThemeService.CreateThemeDictionary(EffectiveTheme.Light);
            var dark = ThemeService.CreateThemeDictionary(EffectiveTheme.Dark);
            foreach (var key in PaletteKeys)
            {
                var lightColor = Assert.IsType<SolidColorBrush>(light[key]).Color;
                var darkColor = Assert.IsType<SolidColorBrush>(dark[key]).Color;

                Assert.NotEqual(lightColor, darkColor);
            }
        });
    }

    [Fact]
    public void HighContrastPaletteKeepsSemanticTextReadableAndUsesSystemRoles()
    {
        _fixture.Run(() =>
        {
            var palette = ThemeService.CreateThemeDictionary(EffectiveTheme.HighContrast);
            var background = Assert.IsType<SolidColorBrush>(palette["AppBackgroundBrush"]);
            var text = Assert.IsType<SolidColorBrush>(palette["TextBrush"]);

            Assert.True(ContrastRatio(background.Color, text.Color) >= 4.5);
            Assert.Same(SystemColors.ControlBrush, palette["BusyTrackBrush"]);
            Assert.Same(SystemColors.GrayTextBrush, palette["OfflineBrush"]);

            var selection = Assert.IsType<SolidColorBrush>(palette["SelectionBrush"]);
            var selectionText = Assert.IsType<SolidColorBrush>(palette["SelectionTextBrush"]);
            Assert.True(ContrastRatio(selection.Color, selectionText.Color) >= 4.5);

            var windowColor = Assert.IsType<SolidColorBrush>(SystemColors.WindowBrush).Color;
            var scrim = Assert.IsType<SolidColorBrush>(palette["OverlayScrimBrush"]);
            Assert.Equal(windowColor.R, scrim.Color.R);
            Assert.Equal(windowColor.G, scrim.Color.G);
            Assert.Equal(windowColor.B, scrim.Color.B);
            Assert.True(scrim.Color.A > 0);
        });
    }

    [Fact]
    public void QrCardColorsStayFixedAndReadableAcrossThemes()
    {
        _fixture.Run(() =>
        {
            Color? expectedSurface = null;
            Color? expectedText = null;
            foreach (var theme in new[] { EffectiveTheme.Light, EffectiveTheme.Dark, EffectiveTheme.HighContrast })
            {
                var palette = ThemeService.CreateThemeDictionary(theme);
                var surface = Assert.IsType<SolidColorBrush>(palette["QrCardSurfaceBrush"]);
                var text = Assert.IsType<SolidColorBrush>(palette["QrCardTextBrush"]);

                Assert.True(ContrastRatio(surface.Color, text.Color) >= 4.5);
                expectedSurface ??= surface.Color;
                expectedText ??= text.Color;
                Assert.Equal(expectedSurface.Value, surface.Color);
                Assert.Equal(expectedText.Value, text.Color);
            }
        });
    }

    [Fact]
    public void ApplyingThemeReplacesSharedApplicationResourcesWithoutAccumulatingDictionaries()
    {
        _fixture.Run(() =>
        {
            var application = Application.Current!;
            var initialDictionaryCount = application.Resources.MergedDictionaries.Count;
            using var service = new ThemeService();

            service.ApplyEffectiveTheme(EffectiveTheme.Light);
            var lightDictionary = application.Resources.MergedDictionaries[0];
            var lightBackground = lightDictionary["AppBackgroundBrush"];

            service.ApplyEffectiveTheme(EffectiveTheme.Dark);
            var darkDictionary = application.Resources.MergedDictionaries[0];

            Assert.Equal(initialDictionaryCount + 1, application.Resources.MergedDictionaries.Count);
            Assert.NotSame(lightDictionary, darkDictionary);
            Assert.NotSame(lightBackground, darkDictionary["AppBackgroundBrush"]);
            Assert.Equal(EffectiveTheme.Dark, service.CurrentTheme);
        });
    }

    private static double ContrastRatio(Color first, Color second)
    {
        var firstLuminance = RelativeLuminance(first);
        var secondLuminance = RelativeLuminance(second);
        return (Math.Max(firstLuminance, secondLuminance) + 0.05)
            / (Math.Min(firstLuminance, secondLuminance) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linearize(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R)
            + 0.7152 * Linearize(color.G)
            + 0.0722 * Linearize(color.B);
    }
}

[Collection("Theme preference persistence")]
public sealed class AppSettingsStoreTests
{
    private static readonly ShortcutBinding[] DefaultShortcuts =
    [
        new("quick-window", "呼出/隐藏快速小窗", "Ctrl+Space", "全局", "主窗口、小窗共享当前场次", true),
        new("focus-input", "聚焦快速输入框", "Ctrl+L", "软件内", "选中当前输入"),
        new("submit", "提交当前录入", "Enter", "快速输入", "保存 SQLite 后清空并聚焦"),
        new("clear", "清空当前输入", "Esc", "快速输入", "失败时不自动清空"),
        new("undo", "撤销建议应用", "Ctrl+Shift+Z", "软件内", "撤销最近一次建议应用（含 QTH）")
    ];

    private static readonly string[] KnownActionKeys =
        DefaultShortcuts.Select(item => item.ActionKey).ToArray();

    [Fact]
    public void ThemePreferenceRoundTripsAndPreservesUnknownConfigurationFields()
    {
        InIsolatedConfigRoot(root =>
        {
            Assert.Equal(ThemePreference.FollowSystem, AppSettingsStore.LoadThemePreference());
            Assert.False(File.Exists(Path.Combine(root, "config.json")));

            File.WriteAllText(AppPaths.ConfigPath, """{"themePreference":"FuturePreference"}""");
            Assert.Equal(ThemePreference.FollowSystem, AppSettingsStore.LoadThemePreference());

            File.WriteAllText(
                AppPaths.ConfigPath,
                """{"otherSetting":{"keep":42},"themePreference":"Dark"}""");
            Assert.Equal(ThemePreference.Dark, AppSettingsStore.LoadThemePreference());
            Assert.True(AppSettingsStore.TrySaveThemePreference(ThemePreference.Light, out var error), error);

            using var document = JsonDocument.Parse(File.ReadAllText(AppPaths.ConfigPath));
            Assert.Equal(42, document.RootElement.GetProperty("otherSetting").GetProperty("keep").GetInt32());
            Assert.Equal("Light", document.RootElement.GetProperty("themePreference").GetString());
        });
    }

    [Fact]
    public void InvalidConfigurationFallsBackAndIsNotOverwrittenWhenSaving()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string invalidJson = "{not valid JSON";
            File.WriteAllText(AppPaths.ConfigPath, invalidJson);

            Assert.Equal(ThemePreference.FollowSystem, AppSettingsStore.LoadThemePreference());
            Assert.False(AppSettingsStore.TrySaveThemePreference(ThemePreference.Dark, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Equal(invalidJson, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void ShortcutGesturesAreMissingWithoutCreatingAConfigurationFile()
    {
        InIsolatedConfigRoot(root =>
        {
            var result = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);

            Assert.Equal(ShortcutSettingsState.Missing, result.State);
            Assert.Equal(DefaultShortcuts, result.Bindings.ToArray());
            Assert.NotSame(DefaultShortcuts, result.Bindings);
            Assert.Null(result.Error);
            Assert.False(File.Exists(Path.Combine(root, "config.json")));
        });
    }

    [Fact]
    public void ShortcutGestureSaveNormalizesAndPreservesThemeAndUnknownFields()
    {
        InIsolatedConfigRoot(_ =>
        {
            File.WriteAllText(
                AppPaths.ConfigPath,
                """{"otherSetting":{"keep":42},"themePreference":"Dark"}""");
            var updated = DefaultShortcuts
                .Select(item => item.ActionKey == "focus-input"
                    ? item with { Gesture = "control + shift + k" }
                    : item)
                .ToList();

            Assert.True(AppSettingsStore.TrySaveShortcutGestures(updated, KnownActionKeys, out var error), error);

            using var document = JsonDocument.Parse(File.ReadAllText(AppPaths.ConfigPath));
            var rootElement = document.RootElement;
            Assert.Equal(42, rootElement.GetProperty("otherSetting").GetProperty("keep").GetInt32());
            Assert.Equal("Dark", rootElement.GetProperty("themePreference").GetString());
            var shortcuts = rootElement.GetProperty("shortcutGestures");
            Assert.Equal(DefaultShortcuts.Length, shortcuts.EnumerateObject().Count());
            Assert.Equal("Ctrl+Shift+K", shortcuts.GetProperty("focus-input").GetString());
            Assert.Equal("Ctrl+Space", shortcuts.GetProperty("quick-window").GetString());

            var loaded = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);
            Assert.Equal(ShortcutSettingsState.Loaded, loaded.State);
            Assert.Equal("Ctrl+Shift+K", loaded.Bindings.Single(item => item.ActionKey == "focus-input").Gesture);
            Assert.Equal("Ctrl+Space", loaded.Bindings.Single(item => item.ActionKey == "quick-window").Gesture);
        });
    }

    [Fact]
    public void UnknownSavedActionKeysAreIgnored()
    {
        InIsolatedConfigRoot(_ =>
        {
            File.WriteAllText(
                AppPaths.ConfigPath,
                """{"shortcutGestures":{"future-action":"Ctrl+Shift+F12","focus-input":"Control+Shift+K"}}""");

            var loaded = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);

            Assert.Equal(ShortcutSettingsState.Loaded, loaded.State);
            Assert.Equal("Ctrl+Shift+K", loaded.Bindings.Single(item => item.ActionKey == "focus-input").Gesture);
            Assert.DoesNotContain(loaded.Bindings, item => item.ActionKey == "future-action");
        });
    }

    [Fact]
    public void SwappedSavedGesturesAreValidatedAgainstFinalCollection()
    {
        InIsolatedConfigRoot(_ =>
        {
            File.WriteAllText(
                AppPaths.ConfigPath,
                """{"shortcutGestures":{"focus-input":"Ctrl+Shift+Z","undo":"Ctrl+Shift+Q"}}""");

            var loaded = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);

            Assert.Equal(ShortcutSettingsState.Loaded, loaded.State);
            Assert.Equal("Ctrl+Shift+Z", loaded.Bindings.Single(item => item.ActionKey == "focus-input").Gesture);
            Assert.Equal("Ctrl+Shift+Q", loaded.Bindings.Single(item => item.ActionKey == "undo").Gesture);
        });
    }

    [Fact]
    public void FinalCollectionConflictIsStillInvalid()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string conflicting =
                """{"shortcutGestures":{"focus-input":"Ctrl+Shift+Q","undo":"Ctrl+Shift+Q"}}""";
            File.WriteAllText(AppPaths.ConfigPath, conflicting);

            var loaded = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);

            Assert.Equal(ShortcutSettingsState.Invalid, loaded.State);
            Assert.Equal(DefaultShortcuts, loaded.Bindings.ToArray());
            Assert.NotSame(DefaultShortcuts, loaded.Bindings);
            Assert.Contains("冲突", loaded.Error);
            Assert.Equal(conflicting, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void InvalidOrConflictingSavedGesturesFallBackToDefaultsWithoutRewritingFile()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string invalidGesture = """{"shortcutGestures":{"submit":"Ctrl+NotAKey"}}""";
            File.WriteAllText(AppPaths.ConfigPath, invalidGesture);

            var invalid = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);

            Assert.Equal(ShortcutSettingsState.Invalid, invalid.State);
            Assert.Equal(DefaultShortcuts, invalid.Bindings.ToArray());
            Assert.NotSame(DefaultShortcuts, invalid.Bindings);
            Assert.False(string.IsNullOrWhiteSpace(invalid.Error));
            Assert.Equal(invalidGesture, File.ReadAllText(AppPaths.ConfigPath));

            const string conflicting = """{"shortcutGestures":{"focus-input":"Ctrl+Space"}}""";
            File.WriteAllText(AppPaths.ConfigPath, conflicting);

            var conflict = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);

            Assert.Equal(ShortcutSettingsState.Invalid, conflict.State);
            Assert.Equal(DefaultShortcuts, conflict.Bindings.ToArray());
            Assert.Contains("冲突", conflict.Error);
            Assert.Equal(conflicting, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void MalformedJsonIsInvalidAndSaveDoesNotReplaceIt()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string invalidJson = "{not valid JSON";
            File.WriteAllText(AppPaths.ConfigPath, invalidJson);

            var result = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);
            Assert.Equal(ShortcutSettingsState.Invalid, result.State);
            Assert.Equal(DefaultShortcuts, result.Bindings.ToArray());
            Assert.False(string.IsNullOrWhiteSpace(result.Error));

            Assert.False(AppSettingsStore.TrySaveShortcutGestures(DefaultShortcuts, KnownActionKeys, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Equal(invalidJson, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void UnreadableConfigurationIsReportedAndSaveKeepsItIntact()
    {
        InIsolatedConfigRoot(_ =>
        {
            Directory.CreateDirectory(AppPaths.ConfigPath);

            var result = AppSettingsStore.LoadShortcutGestures(DefaultShortcuts);
            Assert.Equal(ShortcutSettingsState.Unreadable, result.State);
            Assert.Equal(DefaultShortcuts, result.Bindings.ToArray());
            Assert.NotSame(DefaultShortcuts, result.Bindings);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));

            Assert.False(AppSettingsStore.TrySaveShortcutGestures(DefaultShortcuts, KnownActionKeys, out var saveError));
            Assert.False(string.IsNullOrWhiteSpace(saveError));
            Assert.True(Directory.Exists(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void ShortcutSaveFailureLeavesExistingConfigurationUntouched()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string original = """{"themePreference":"Dark"}""";
            File.WriteAllText(AppPaths.ConfigPath, original);

            using (new FileStream(AppPaths.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(AppSettingsStore.TrySaveShortcutGestures(DefaultShortcuts, KnownActionKeys, out var error));
                Assert.False(string.IsNullOrWhiteSpace(error));
            }

            Assert.Equal(original, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void InvalidShortcutGestureIsRejectedWithoutCreatingAConfigurationFile()
    {
        InIsolatedConfigRoot(root =>
        {
            var invalid = new[] { DefaultShortcuts[0] with { Gesture = "Ctrl+9999" } };

            Assert.False(AppSettingsStore.TrySaveShortcutGestures(invalid, KnownActionKeys, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.False(File.Exists(Path.Combine(root, "config.json")));
        });
    }

    [Fact]
    public void EmptyBindingListIsRejectedWithoutRewritingTheFile()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string original = """{"themePreference":"Dark"}""";
            File.WriteAllText(AppPaths.ConfigPath, original);

            Assert.False(AppSettingsStore.TrySaveShortcutGestures(
                Array.Empty<ShortcutBinding>(), KnownActionKeys, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Equal(original, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void IncompleteBindingListIsRejectedWithoutRewritingTheFile()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string original = """{"themePreference":"Dark"}""";
            File.WriteAllText(AppPaths.ConfigPath, original);
            var incomplete = DefaultShortcuts.Take(DefaultShortcuts.Length - 1).ToArray();

            Assert.False(AppSettingsStore.TrySaveShortcutGestures(incomplete, KnownActionKeys, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Equal(original, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    [Fact]
    public void EmptyActionKeyIsRejectedWithoutCreatingAConfigurationFile()
    {
        InIsolatedConfigRoot(root =>
        {
            var emptyKey = new[] { DefaultShortcuts[0] with { ActionKey = "  " } };

            Assert.False(AppSettingsStore.TrySaveShortcutGestures(emptyKey, KnownActionKeys, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.False(File.Exists(Path.Combine(root, "config.json")));
        });
    }

    [Fact]
    public void UnknownOrDuplicateActionKeysAreRejectedWithoutRewritingTheFile()
    {
        InIsolatedConfigRoot(_ =>
        {
            const string original = """{"themePreference":"Dark"}""";
            File.WriteAllText(AppPaths.ConfigPath, original);

            var unknown = DefaultShortcuts
                .Append(new ShortcutBinding("future-action", "未来动作", "Ctrl+Shift+F12", "软件内", string.Empty))
                .ToArray();
            Assert.False(AppSettingsStore.TrySaveShortcutGestures(unknown, KnownActionKeys, out var unknownError));
            Assert.False(string.IsNullOrWhiteSpace(unknownError));
            Assert.Equal(original, File.ReadAllText(AppPaths.ConfigPath));

            var duplicate = DefaultShortcuts.Append(DefaultShortcuts[0]).ToArray();
            Assert.False(AppSettingsStore.TrySaveShortcutGestures(duplicate, KnownActionKeys, out var duplicateError));
            Assert.False(string.IsNullOrWhiteSpace(duplicateError));
            Assert.Equal(original, File.ReadAllText(AppPaths.ConfigPath));
        });
    }

    private static void InIsolatedConfigRoot(Action<string> action)
    {
        var previousRoot = AppPaths.IsOverridden ? AppPaths.Root : null;
        var temporaryRoot = Path.Combine(Path.GetTempPath(), $"ham-theme-settings-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(temporaryRoot);
            AppPaths.ConfigureDataRoot(temporaryRoot);
            action(temporaryRoot);
        }
        finally
        {
            AppPaths.ConfigureDataRoot(previousRoot);
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, recursive: true);
            }
        }
    }
}
