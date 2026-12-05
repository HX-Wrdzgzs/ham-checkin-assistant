using HamCheckin.Native.App.Infrastructure;
using Xunit;

namespace HamCheckin.Native.UiTests;

public sealed class ShortcutUpdateCoordinatorTests
{
    [Fact]
    public void NonGlobalChangeOnlySaves()
    {
        var calls = new List<string>();
        var restored = 0;

        var outcome = ShortcutUpdateCoordinator.Apply(
            changesGlobalHotkey: false,
            () => { calls.Add("register"); return true; },
            () => { calls.Add("commit"); return true; },
            () => { calls.Add("cancel"); return true; },
            () => { calls.Add("save"); return true; },
            () => restored++);

        Assert.Equal(ShortcutUpdateOutcome.Saved, outcome);
        Assert.Equal(["save"], calls);
        Assert.Equal(0, restored);
    }

    [Fact]
    public void GlobalChangeRegistersThenSavesThenCommits()
    {
        var calls = new List<string>();

        var outcome = ShortcutUpdateCoordinator.Apply(
            changesGlobalHotkey: true,
            () => { calls.Add("register"); return true; },
            () => { calls.Add("commit"); return true; },
            () => { calls.Add("cancel"); return true; },
            () => { calls.Add("save"); return true; },
            () => calls.Add("restore"));

        Assert.Equal(ShortcutUpdateOutcome.Saved, outcome);
        Assert.Equal(["register", "save", "commit"], calls);
    }

    [Fact]
    public void RegistrationFailureRestoresVmWithoutSaving()
    {
        var calls = new List<string>();

        var outcome = ShortcutUpdateCoordinator.Apply(
            changesGlobalHotkey: true,
            () => { calls.Add("register"); return false; },
            () => { calls.Add("commit"); return true; },
            () => { calls.Add("cancel"); return true; },
            () => { calls.Add("save"); return true; },
            () => calls.Add("restore"));

        Assert.Equal(ShortcutUpdateOutcome.RegisterFailed, outcome);
        Assert.Equal(["register", "restore"], calls);
    }

    [Fact]
    public void SaveFailureCancelsCandidateAndRestoresVm()
    {
        var calls = new List<string>();

        var outcome = ShortcutUpdateCoordinator.Apply(
            changesGlobalHotkey: true,
            () => { calls.Add("register"); return true; },
            () => { calls.Add("commit"); return true; },
            () => { calls.Add("cancel"); return true; },
            () => { calls.Add("save"); return false; },
            () => calls.Add("restore"));

        Assert.Equal(ShortcutUpdateOutcome.SaveFailed, outcome);
        Assert.Equal(["register", "save", "cancel", "restore"], calls);
    }

    [Fact]
    public void SaveAndCancelFailureReportsUnknownState()
    {
        var calls = new List<string>();

        var outcome = ShortcutUpdateCoordinator.Apply(
            changesGlobalHotkey: true,
            () => { calls.Add("register"); return true; },
            () => { calls.Add("commit"); return true; },
            () => { calls.Add("cancel"); return false; },
            () => { calls.Add("save"); return false; },
            () => calls.Add("restore"));

        Assert.Equal(ShortcutUpdateOutcome.SaveAndCancelFailed, outcome);
        Assert.Equal(["register", "save", "cancel", "restore"], calls);
    }

    [Fact]
    public void CommitFailureKeepsNewSavedStateWithoutRestoringVm()
    {
        var calls = new List<string>();

        var outcome = ShortcutUpdateCoordinator.Apply(
            changesGlobalHotkey: true,
            () => { calls.Add("register"); return true; },
            () => { calls.Add("commit"); return false; },
            () => { calls.Add("cancel"); return true; },
            () => { calls.Add("save"); return true; },
            () => calls.Add("restore"));

        Assert.Equal(ShortcutUpdateOutcome.UnregisterPreviousFailed, outcome);
        Assert.Equal(["register", "save", "commit"], calls);
    }
}
