using System.IO;
using System.Reflection;
using System.Windows.Input;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Catalogs;
using HamCheckin.Native.Core.Parsing;
using HamCheckin.Native.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HamCheckin.Native.UiTests;

public sealed class SuggestionUndoTests
{
    [Fact]
    public Task QthCandidateUndoRestoresPreviewWithoutTouchingDraftOrStore() =>
        WithHarnessAsync(async harness =>
        {
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4aaa bj");
            var candidates = viewModel.QthCandidates.ToArray();
            Assert.Contains("北京市", candidates);
            var text = viewModel.InputText;
            var revision = viewModel.InputRevision;
            var qth = viewModel.Qth;
            var unmatched = viewModel.Unmatched;
            var status = viewModel.StatusMessage;
            var rowsBefore = (await harness.Store.LoadRecentAsync(harness.Session.Id, 100)).Count;

            viewModel.SelectQthCandidate("北京市");

            Assert.True(viewModel.CanUndoSuggestion);
            Assert.Equal("北京市", viewModel.Qth);
            viewModel.UndoSuggestion();

            Assert.False(viewModel.CanUndoSuggestion);
            Assert.Equal(text, viewModel.InputText);
            Assert.Equal(revision, viewModel.InputRevision);
            Assert.Equal(candidates, viewModel.QthCandidates.ToArray());
            Assert.True(viewModel.HasQthCandidates);
            Assert.Equal(qth, viewModel.Qth);
            Assert.Equal(unmatched, viewModel.Unmatched);
            Assert.Equal(status, viewModel.StatusMessage);
            var rowsAfter = (await harness.Store.LoadRecentAsync(harness.Session.Id, 100)).Count;
            Assert.Equal(rowsBefore, rowsAfter);

            viewModel.UndoSuggestion();
            Assert.Equal(text, viewModel.InputText);
            Assert.Equal(candidates, viewModel.QthCandidates.ToArray());
        });

    [Fact]
    public Task QthAndMemoryHintUndoReturnsThroughTheSelectedCandidateState() =>
        WithHarnessAsync(async harness =>
        {
            await harness.SeedCallsignHistoryAsync();
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4rll bj");
            await WaitUntilAsync(
                () => viewModel.CallsignHints.Any(static chip => chip.Field == FieldKind.Qth),
                TimeSpan.FromSeconds(5));
            var candidatesBeforeSelection = viewModel.QthCandidates.ToArray();
            var qthBeforeSelection = viewModel.Qth;
            var text = viewModel.InputText;
            var revision = viewModel.InputRevision;
            var rowsBefore = (await harness.Store.LoadRecentAsync(harness.Session.Id, 100)).Count;

            viewModel.SelectQthCandidate("北京市");
            var hint = viewModel.CallsignHints.First(static chip => chip.Field == FieldKind.Qth);
            viewModel.ApplyCallsignHint(hint);

            Assert.True(viewModel.CanUndoSuggestion);
            viewModel.UndoSuggestion();

            Assert.Equal("北京市", viewModel.Qth);
            Assert.Equal("用户选择", ParsedField(viewModel, FieldKind.Qth).Source);
            Assert.True(viewModel.CanUndoSuggestion);
            Assert.False(viewModel.CanUndoCallsignHint);
            Assert.Equal(text, viewModel.InputText);
            Assert.Equal(revision, viewModel.InputRevision);
            Assert.Contains(viewModel.CallsignHints, static chip => chip.Field == FieldKind.Qth);

            viewModel.ReparseCurrentInputForTesting();
            Assert.Equal("用户选择", ParsedField(viewModel, FieldKind.Qth).Source);
            Assert.Equal("北京市", viewModel.Qth);

            viewModel.UndoSuggestion();

            Assert.False(viewModel.CanUndoSuggestion);
            Assert.Equal(qthBeforeSelection, viewModel.Qth);
            Assert.Equal(candidatesBeforeSelection, viewModel.QthCandidates.ToArray());
            Assert.True(viewModel.HasQthCandidates);
            Assert.Equal(text, viewModel.InputText);
            Assert.Equal(revision, viewModel.InputRevision);
            var rowsAfter = (await harness.Store.LoadRecentAsync(harness.Session.Id, 100)).Count;
            Assert.Equal(rowsBefore, rowsAfter);
        });

    [Fact]
    public Task ConsecutiveQthCandidateSelectionsCreateIndependentUndoEntries() =>
        WithHarnessAsync(async harness =>
        {
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4aaa bj");
            var candidates = viewModel.QthCandidates.ToArray();
            Assert.True(candidates.Length >= 2);
            var first = "北京市";
            var second = candidates.First(candidate => candidate != first);
            var originalQth = viewModel.Qth;

            viewModel.SelectQthCandidate(first);
            Assert.Equal(first, viewModel.Qth);
            viewModel.SelectQthCandidate(second);
            Assert.Equal(second, viewModel.Qth);

            viewModel.UndoSuggestion();
            Assert.Equal(first, viewModel.Qth);
            Assert.True(viewModel.CanUndoSuggestion);

            viewModel.UndoSuggestion();
            Assert.Equal(originalQth, viewModel.Qth);
            Assert.Equal(candidates, viewModel.QthCandidates.ToArray());
            Assert.False(viewModel.CanUndoSuggestion);
        });

    [Fact]
    public Task RepeatedSameQthCandidateDoesNotAddAnUndoEntry() =>
        WithHarnessAsync(async harness =>
        {
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4aaa bj");
            var candidates = viewModel.QthCandidates.ToArray();
            var originalQth = viewModel.Qth;

            viewModel.SelectQthCandidate("北京市");
            viewModel.SelectQthCandidate("北京市");

            Assert.True(viewModel.CanUndoSuggestion);
            viewModel.UndoSuggestion();
            Assert.False(viewModel.CanUndoSuggestion);
            Assert.Equal(originalQth, viewModel.Qth);
            Assert.Equal(candidates, viewModel.QthCandidates.ToArray());
        });

    [Fact]
    public Task CanUndoCallsignHintIsFalseWhenQthCandidateIsOnTop() =>
        WithHarnessAsync(async harness =>
        {
            await harness.SeedCallsignHistoryAsync();
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4rll bj");
            await WaitUntilAsync(
                () => viewModel.CallsignHints.Any(static chip => chip.Field == FieldKind.Device),
                TimeSpan.FromSeconds(5));
            var hint = viewModel.CallsignHints.First(static chip => chip.Field == FieldKind.Device);
            viewModel.ApplyCallsignHint(hint);
            Assert.True(viewModel.CanUndoCallsignHint);
            Assert.Contains("北京市", viewModel.QthCandidates);

            viewModel.SelectQthCandidate("北京市");

            Assert.False(viewModel.CanUndoCallsignHint);
            Assert.True(viewModel.CanUndoSuggestion);
            var selectedQth = viewModel.Qth;
            viewModel.UndoCallsignHint();
            Assert.Equal(selectedQth, viewModel.Qth);
            Assert.True(viewModel.CanUndoSuggestion);

            viewModel.UndoSuggestion();
            Assert.True(viewModel.CanUndoCallsignHint);
        });

    [Fact]
    public Task DraftEditOrClearInvalidatesSuggestionUndoWithoutRestoring() =>
        WithHarnessAsync(async harness =>
        {
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4aaa bj");
            viewModel.SelectQthCandidate("北京市");
            Assert.True(viewModel.CanUndoSuggestion);

            viewModel.ApplyInputEdit("test-editor", viewModel.InputRevision, "ba4aaa bj 5w");

            Assert.False(viewModel.CanUndoSuggestion);
            Assert.Equal("ba4aaa bj 5w", viewModel.InputText);
            var editedQth = viewModel.Qth;
            var editedCandidates = viewModel.QthCandidates.ToArray();
            viewModel.UndoSuggestion();
            Assert.Equal("ba4aaa bj 5w", viewModel.InputText);
            Assert.Equal(editedQth, viewModel.Qth);
            Assert.Equal(editedCandidates, viewModel.QthCandidates.ToArray());

            viewModel.SetInputText(string.Empty);
            Assert.False(viewModel.CanUndoSuggestion);
            viewModel.UndoSuggestion();
            Assert.Equal(string.Empty, viewModel.InputText);
        });

    [Fact]
    public Task SuccessfulSubmitConsumesOnlyMatchingSuggestionUndo() =>
        WithHarnessAsync(async harness =>
        {
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4aaa bj");
            viewModel.SelectQthCandidate("北京市");
            Assert.True(viewModel.CanUndoSuggestion);

            await viewModel.SubmitForTestingAsync();

            Assert.False(viewModel.CanUndoSuggestion);
            Assert.Single(viewModel.Checkins);
            Assert.Single(await harness.Store.LoadRecentAsync(harness.Session.Id, 100));
            Assert.Equal(string.Empty, viewModel.InputText);

            viewModel.UndoSuggestion();
            Assert.Single(await harness.Store.LoadRecentAsync(harness.Session.Id, 100));
            Assert.Equal(string.Empty, viewModel.InputText);
        });

    [Fact]
    public Task FailedSubmitKeepsSuggestionUndoAndWritesNothing() =>
        WithHarnessAsync(async harness =>
        {
            await InstallInsertBlockingTriggerAsync(harness.Store.DatabasePath);
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4aaa bj");
            viewModel.SelectQthCandidate("北京市");
            var text = viewModel.InputText;
            Assert.True(viewModel.CanUndoSuggestion);

            await Assert.ThrowsAnyAsync<Exception>(() => viewModel.SubmitForTestingAsync());

            Assert.True(viewModel.CanUndoSuggestion);
            Assert.Empty(await harness.Store.LoadRecentAsync(harness.Session.Id, 100));
            Assert.Empty(viewModel.Checkins);

            viewModel.UndoSuggestion();
            Assert.False(viewModel.CanUndoSuggestion);
            Assert.Equal(text, viewModel.InputText);
        });

    [Fact]
    public Task OldSubmissionCompletionDoesNotConsumeNewDraftSuggestionUndo() =>
        WithHarnessAsync(async harness =>
        {
            var viewModel = harness.ViewModel;
            viewModel.SetInputText("ba4aaa bj");
            viewModel.SelectQthCandidate("北京市");
            var submitTask = viewModel.SubmitForTestingAsync();

            viewModel.SetInputText("ba4aaa bj 5w");
            var newText = viewModel.InputText;
            var newRevision = viewModel.InputRevision;
            var newCandidates = viewModel.QthCandidates.ToArray();
            var newQth = viewModel.Qth;
            Assert.Contains("北京市", newCandidates);
            viewModel.SelectQthCandidate("北京市");
            Assert.True(viewModel.CanUndoSuggestion);

            await submitTask;

            var rows = await harness.Store.LoadRecentAsync(harness.Session.Id, 100);
            var savedRow = Assert.Single(rows);
            Assert.Equal("ba4aaa bj", savedRow.RawInput);
            Assert.Equal("北京市", savedRow.Qth);
            Assert.Equal(newText, viewModel.InputText);
            Assert.Equal(newRevision, viewModel.InputRevision);
            Assert.True(viewModel.CanUndoSuggestion);

            viewModel.UndoSuggestion();
            Assert.Equal(newQth, viewModel.Qth);
            Assert.Equal(newCandidates, viewModel.QthCandidates.ToArray());
            Assert.Equal(newText, viewModel.InputText);
        }, storeDelayMilliseconds: 250);

    [Fact]
    public Task UndoShortcutStillTargetsCtrlShiftZWithoutSideEffects() =>
        WithHarnessAsync(harness =>
        {
            var viewModel = harness.ViewModel;
            var undo = viewModel.GetShortcut("undo");
            Assert.NotNull(undo);
            Assert.Equal("Ctrl+Shift+Z", undo.Gesture);
            Assert.True(ShortcutGesture.Matches(
                undo.Gesture, Key.Z, ModifierKeys.Control | ModifierKeys.Shift));
            Assert.False(ShortcutGesture.Matches(
                undo.Gesture, Key.Z, ModifierKeys.Control));

            Assert.False(viewModel.CanUndoSuggestion);
            var text = viewModel.InputText;
            viewModel.UndoSuggestion();
            Assert.Equal(text, viewModel.InputText);
            Assert.False(viewModel.CanUndoSuggestion);
            return Task.CompletedTask;
        });

    private static ParseField ParsedField(MainViewModel viewModel, FieldKind field)
    {
        var parsed = typeof(MainViewModel)
            .GetField("_parseResult", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(viewModel) as ParseResult
            ?? throw new InvalidOperationException("MainViewModel 未持有解析快照。");

        return field switch
        {
            FieldKind.Qth => parsed.Qth,
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "仅验证 QTH 来源")
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), $"条件在 {timeout} 内未满足。");
    }

    private static async Task InstallInsertBlockingTriggerAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "CREATE TRIGGER block_checkin_insert BEFORE INSERT ON checkins BEGIN SELECT RAISE(ABORT, 'test-block'); END;";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WithHarnessAsync(
        Func<Harness, Task> action,
        int storeDelayMilliseconds = 0)
    {
        var previousNetworkMode = RuntimeOptions.DisableNetwork;
        RuntimeOptions.Configure(
            fixedNow: new DateTimeOffset(2026, 11, 22, 21, 0, 0, TimeSpan.FromHours(8)),
            disableNetwork: true);
        Harness? harness = null;
        try
        {
            harness = await Harness.CreateAsync(storeDelayMilliseconds);
            await action(harness);
        }
        finally
        {
            if (harness is not null)
            {
                await harness.DisposeAsync();
            }

            RuntimeOptions.Configure(fixedNow: null, disableNetwork: previousNetworkMode);
        }
    }

    private sealed class Harness(string root, NativeStore store, SessionInfo session, MainViewModel viewModel)
        : IAsyncDisposable
    {
        public NativeStore Store { get; } = store;
        public SessionInfo Session { get; } = session;
        public MainViewModel ViewModel { get; } = viewModel;

        public static async Task<Harness> CreateAsync(int storeDelayMilliseconds)
        {
            var root = Path.Combine(Path.GetTempPath(), "HAMCheckin.Native.UiTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var store = new NativeStore(
                Path.Combine(root, "data", "ham_checkin_native.db"), storeDelayMilliseconds);
            await store.InitializeAsync();
            var session = await store.GetOrCreateFirstSessionAsync(new DateOnly(2026, 11, 22));
            var viewModel = new MainViewModel(
                new CatalogService(),
                store,
                catalogDataRoot: Path.Combine(root, "data"),
                importLegacyDatabase: false);
            await viewModel.InitializeAsync();
            if (viewModel.StartupUpdateCheckTask is not null)
            {
                await viewModel.StartupUpdateCheckTask;
            }
            if (viewModel.StartupCatalogLoadTask is not null)
            {
                await viewModel.StartupCatalogLoadTask;
            }

            return new Harness(root, store, session, viewModel);
        }

        public async Task SeedCallsignHistoryAsync()
        {
            await Store.AddCheckinAsync(Session,
                MemoryParse("BA4RLL", "江苏省南京市玄武区", "海能达 PD-780", "4.2米玻璃钢", "5W"));
            await Store.AddCheckinAsync(Session,
                MemoryParse("BA4RLL", "江苏省南京市玄武区", "海能达 PD-780", "4.2米玻璃钢", "5W"));
            await Store.AddCheckinAsync(Session,
                MemoryParse("BA4RLL", "江苏省苏州市姑苏区", "宝锋 UV-5RH", "原装天线", "8W"));
        }

        public async ValueTask DisposeAsync()
        {
            await ViewModel.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private static ParseResult MemoryParse(
            string callsign,
            string qth,
            string device,
            string antenna,
            string power) => new(
            $"{callsign} {qth} {device} {antenna} {power}".Trim(),
            new[] { callsign },
            MemoryField(callsign),
            MemoryField(qth),
            MemoryField(device),
            MemoryField(antenna),
            MemoryField(power),
            ParseField.Empty,
            Array.Empty<string>());

        private static ParseField MemoryField(string value) =>
            string.IsNullOrWhiteSpace(value)
                ? ParseField.Empty
                : new ParseField(value, "测试", 1.0, value);
    }
}
