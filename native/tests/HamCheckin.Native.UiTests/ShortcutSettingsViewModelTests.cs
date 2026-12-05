using System.IO;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Storage;
using Xunit;

namespace HamCheckin.Native.UiTests;

[CollectionDefinition("Shortcut settings view model", DisableParallelization = true)]
public sealed class ShortcutSettingsViewModelGroup
{
}

[Collection("Shortcut settings view model")]
public sealed class ShortcutSettingsViewModelTests
{
    private const int DefaultActionCount = 12;

    [Fact]
    public Task MissingConfigurationLoadsDefaultsWithoutCreatingFile() =>
        WithIsolatedRootAsync(async _ =>
        {
            await using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();

            Assert.Equal(ShortcutSettingsState.Missing, viewModel.ShortcutLoadState);
            Assert.Equal(DefaultActionCount, viewModel.ShortcutBindings.Count);
            Assert.Equal("Ctrl+Space", viewModel.GetShortcut("quick-window")!.Gesture);
            Assert.Equal("Escape", viewModel.GetShortcut("clear")!.Gesture);
            Assert.True(viewModel.CanEditShortcuts);
            Assert.Equal("快捷键使用默认配置（尚未保存）", viewModel.ShortcutStatus);
            Assert.False(File.Exists(AppPaths.ConfigPath));
        });

    [Fact]
    public Task EditsAreRejectedBeforeShortcutSettingsAreLoaded() =>
        WithIsolatedRootAsync(async _ =>
        {
            await using var viewModel = CreateViewModel();
            var defaults = Snapshot(viewModel);

            Assert.False(viewModel.CanEditShortcuts);
            Assert.False(viewModel.UpdateShortcut("focus-input", "Ctrl+Shift+K"));
            viewModel.ResetShortcuts();
            Assert.Equal(defaults, Snapshot(viewModel));

            await viewModel.InitializeAsync();

            Assert.True(viewModel.CanEditShortcuts);
        });

    [Fact]
    public Task LoadedConfigurationMergesKnownGesturesAndKeepsMetadata() =>
        WithIsolatedRootAsync(async _ =>
        {
            const string config =
                """{"shortcutGestures":{"focus-input":"Control+Shift+K","future-action":"Ctrl+Shift+F12"}}""";
            File.WriteAllText(AppPaths.ConfigPath, config);
            await using var viewModel = CreateViewModel();

            await viewModel.InitializeAsync();

            Assert.Equal(ShortcutSettingsState.Loaded, viewModel.ShortcutLoadState);
            Assert.Equal(DefaultActionCount, viewModel.ShortcutBindings.Count);
            Assert.Equal("Ctrl+Shift+K", viewModel.GetShortcut("focus-input")!.Gesture);
            Assert.Null(viewModel.GetShortcut("future-action"));
            var quickWindow = viewModel.GetShortcut("quick-window")!;
            Assert.Equal("呼出/隐藏快速小窗", quickWindow.DisplayName);
            Assert.Equal("全局", quickWindow.Scope);
            Assert.Equal("主窗口、小窗共享当前场次", quickWindow.Description);
            Assert.True(quickWindow.IsGlobal);
            Assert.True(viewModel.CanEditShortcuts);
            Assert.Contains("已加载", viewModel.ShortcutStatus);
            Assert.Equal(config, File.ReadAllText(AppPaths.ConfigPath));

            File.WriteAllText(
                AppPaths.ConfigPath,
                """{"shortcutGestures":{"focus-input":"Ctrl+Shift+Q"}}""");
            await viewModel.InitializeAsync();

            Assert.Equal("Ctrl+Shift+K", viewModel.GetShortcut("focus-input")!.Gesture);
        });

    [Fact]
    public Task InvalidConfigurationFallsBackToReadOnlyDefaultsWithoutWriting() =>
        WithIsolatedRootAsync(async _ =>
        {
            const string config = """{"shortcutGestures":{"focus-input":"Ctrl+Space"}}""";
            File.WriteAllText(AppPaths.ConfigPath, config);
            await using var viewModel = CreateViewModel();

            await viewModel.InitializeAsync();

            Assert.Equal(ShortcutSettingsState.Invalid, viewModel.ShortcutLoadState);
            Assert.Equal(DefaultActionCount, viewModel.ShortcutBindings.Count);
            Assert.Equal("Ctrl+L", viewModel.GetShortcut("focus-input")!.Gesture);
            Assert.False(viewModel.CanEditShortcuts);
            Assert.Contains("无效", viewModel.ShortcutStatus);
            Assert.Equal(config, File.ReadAllText(AppPaths.ConfigPath));

            var defaults = Snapshot(viewModel);
            Assert.False(viewModel.UpdateShortcut("focus-input", "Ctrl+Shift+K"));
            Assert.Contains("只读", viewModel.ShortcutStatus);
            viewModel.ResetShortcuts();
            Assert.Equal(defaults, Snapshot(viewModel));
            Assert.Equal(config, File.ReadAllText(AppPaths.ConfigPath));
        });

    [Fact]
    public Task UnreadableConfigurationFallsBackToReadOnlyDefaults() =>
        WithIsolatedRootAsync(async _ =>
        {
            Directory.CreateDirectory(AppPaths.ConfigPath);
            await using var viewModel = CreateViewModel();

            await viewModel.InitializeAsync();

            Assert.Equal(ShortcutSettingsState.Unreadable, viewModel.ShortcutLoadState);
            Assert.Equal(DefaultActionCount, viewModel.ShortcutBindings.Count);
            Assert.False(viewModel.CanEditShortcuts);
            Assert.Contains("无法读取", viewModel.ShortcutStatus);
            Assert.True(Directory.Exists(AppPaths.ConfigPath));
        });

    [Fact]
    public Task UpdateNormalizesCandidateAndRejectsConflictsInvalidAndUnknownActions() =>
        WithIsolatedRootAsync(async _ =>
        {
            await using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            ShortcutChangedEventArgs? change = null;
            viewModel.ShortcutsChanged += (_, args) => change = args;

            Assert.True(viewModel.UpdateShortcut("focus-input", "control + shift + k"));

            Assert.Equal("Ctrl+Shift+K", viewModel.GetShortcut("focus-input")!.Gesture);
            Assert.NotNull(change);
            Assert.Equal("focus-input", change.ActionKey);
            Assert.Equal("Ctrl+L", change.PreviousGesture);
            Assert.Equal("Ctrl+Shift+K", change.CurrentGesture);
            Assert.Equal(DefaultActionCount, change.PreviousBindings.Count);
            Assert.Equal("Ctrl+L", change.PreviousBindings.Single(item => item.ActionKey == "focus-input").Gesture);

            var current = Snapshot(viewModel);
            Assert.False(viewModel.UpdateShortcut("focus-input", "Ctrl+Space"));
            Assert.Contains("冲突", viewModel.ShortcutStatus);
            Assert.Equal(current, Snapshot(viewModel));

            Assert.False(viewModel.UpdateShortcut("focus-input", "Ctrl+9999"));
            Assert.Contains("无效", viewModel.ShortcutStatus);
            Assert.Equal(current, Snapshot(viewModel));

            Assert.False(viewModel.UpdateShortcut("future-action", "Ctrl+Shift+Q"));
            Assert.Contains("未知", viewModel.ShortcutStatus);
            Assert.Equal(current, Snapshot(viewModel));
        });

    [Fact]
    public Task RestoreShortcutSnapshotAcceptsTheLiveCollection() =>
        WithIsolatedRootAsync(async _ =>
        {
            await using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var before = Snapshot(viewModel);

            viewModel.RestoreShortcutSnapshot(viewModel.ShortcutBindings);

            Assert.Equal(before, Snapshot(viewModel));
        });

    [Fact]
    public Task RestoreShortcutSnapshotRollsBackTheWholePreviousCollection() =>
        WithIsolatedRootAsync(async _ =>
        {
            await using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            ShortcutChangedEventArgs? change = null;
            viewModel.ShortcutsChanged += (_, args) => change = args;

            var original = Snapshot(viewModel);
            Assert.True(viewModel.UpdateShortcut("focus-input", "Ctrl+Shift+K"));
            Assert.NotNull(change);

            viewModel.RestoreShortcutSnapshot(change.PreviousBindings);

            Assert.Equal(original, Snapshot(viewModel));
        });

    [Fact]
    public Task ResetCapturesFullSnapshotAndCanBeRolledBack() =>
        WithIsolatedRootAsync(async _ =>
        {
            await using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            Assert.True(viewModel.UpdateShortcut("focus-input", "Ctrl+Shift+K"));
            ShortcutChangedEventArgs? reset = null;
            viewModel.ShortcutsChanged += (_, args) => reset = args;
            var beforeReset = Snapshot(viewModel);

            viewModel.ResetShortcuts();

            Assert.NotNull(reset);
            Assert.True(reset.IsReset);
            Assert.Equal("*", reset.ActionKey);
            Assert.Equal(DefaultActionCount, reset.PreviousBindings.Count);
            Assert.Equal("Ctrl+Shift+K", reset.PreviousBindings.Single(item => item.ActionKey == "focus-input").Gesture);
            Assert.Equal("Ctrl+L", viewModel.GetShortcut("focus-input")!.Gesture);

            viewModel.RestoreShortcutSnapshot(reset.PreviousBindings);
            Assert.Equal(beforeReset, Snapshot(viewModel));
        });

    private static MainViewModel CreateViewModel() =>
        new(
            new CatalogService(),
            null,
            catalogDataRoot: Path.Combine(AppPaths.Root, "data"),
            importLegacyDatabase: false,
            loadPersistedShortcuts: true);

    private static ShortcutBinding[] Snapshot(MainViewModel viewModel) =>
        viewModel.ShortcutBindings.ToArray();

    private static async Task WithIsolatedRootAsync(Func<string, Task> action)
    {
        var previousRoot = AppPaths.IsOverridden ? AppPaths.Root : null;
        var temporaryRoot = Path.Combine(Path.GetTempPath(), $"ham-shortcut-vm-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(temporaryRoot);
            AppPaths.ConfigureDataRoot(temporaryRoot);
            await action(temporaryRoot);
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
