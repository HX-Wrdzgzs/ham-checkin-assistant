namespace HamCheckin.Native.App.Infrastructure;

internal enum ShortcutUpdateOutcome
{
    Saved,
    RegisterFailed,
    SaveFailed,
    SaveAndCancelFailed,
    UnregisterPreviousFailed
}

/// <summary>
/// 快捷键更新的纯事务编排：全局动作先注册候选键，写盘成功后提交（注销旧键）；
/// 任一步失败按顺序回滚 VM/注册状态。原生注册由调用方通过委托注入，便于隔离测试。
/// </summary>
internal static class ShortcutUpdateCoordinator
{
    public static ShortcutUpdateOutcome Apply(
        bool changesGlobalHotkey,
        Func<bool> registerCandidate,
        Func<bool> commitRegistration,
        Func<bool> cancelCandidate,
        Func<bool> save,
        Action restoreViewModel)
    {
        if (changesGlobalHotkey && !registerCandidate())
        {
            restoreViewModel();
            return ShortcutUpdateOutcome.RegisterFailed;
        }

        if (!save())
        {
            var candidateCancelled = !changesGlobalHotkey || cancelCandidate();
            restoreViewModel();
            return candidateCancelled
                ? ShortcutUpdateOutcome.SaveFailed
                : ShortcutUpdateOutcome.SaveAndCancelFailed;
        }

        if (changesGlobalHotkey && !commitRegistration())
        {
            return ShortcutUpdateOutcome.UnregisterPreviousFailed;
        }

        return ShortcutUpdateOutcome.Saved;
    }
}
