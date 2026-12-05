using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;

namespace HamCheckin.Native.App.Infrastructure;

internal enum HotkeyStatus
{
    Success,
    Failed,
    Unknown
}

/// <summary>
/// 只负责默认的全局快速小窗热键。更新时先注册候选键（旧键保持生效），
/// 保存成功后再提交并注销旧键；所有注册/注销失败都返回明确状态，不吞错。
/// 注销失败的注册进入 orphan 集合，由 UnregisterAll/Dispose 重试，避免 OS 热键残留。
/// </summary>
internal sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int FirstHotkeyId = 0x48414D;
    private sealed record Registration(
        IntPtr Handle,
        int Id,
        Action OnPressed,
        ModifierKeys Modifiers,
        Key Key);

    // 注销失败的注册：OS 可能仍持有该热键，保留 handle/id 供 UnregisterAll/Dispose 重试。
    private readonly List<(IntPtr Handle, int Id)> _orphaned = [];
    private Registration? _active;
    private Registration? _candidate;
    private HwndSource? _hookedSource;
    private int _nextId = FirstHotkeyId;

    /// <summary>注册候选键，不注销当前活动键；用于“注册→保存→提交”。</summary>
    public HotkeyStatus TryRegisterCandidate(
        Window window,
        ModifierKeys modifiers,
        Key key,
        Action onPressed)
    {
        if (_candidate is not null)
        {
            return HotkeyStatus.Failed;
        }

        if (_active is { } active
            && active.Modifiers == modifiers
            && active.Key == key)
        {
            // 同手势无需重新注册；提交时没有候选可切换。
            return HotkeyStatus.Success;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return HotkeyStatus.Failed;
        }

        var source = HwndSource.FromHwnd(handle);
        if (source is null)
        {
            return HotkeyStatus.Failed;
        }

        AttachHook(source);
        var id = _nextId++;
        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (!RegisterHotKey(handle, id, ToNativeModifiers(modifiers), virtualKey))
        {
            DetachHookIfUnused();
            return HotkeyStatus.Failed;
        }

        _candidate = new Registration(handle, id, onPressed, modifiers, key);
        return HotkeyStatus.Success;
    }

    /// <summary>提交候选键：注销旧键；旧键注销失败时转入 orphan 并返回未知，不谎报成功。</summary>
    public HotkeyStatus CommitCandidate()
    {
        if (_candidate is null)
        {
            return HotkeyStatus.Success;
        }

        var previous = _active;
        _active = _candidate;
        _candidate = null;
        if (previous is not null && !Unregister(previous))
        {
            return HotkeyStatus.Unknown;
        }

        return HotkeyStatus.Success;
    }

    /// <summary>撤销候选键并保留旧键；候选键注销失败时转入 orphan 并返回未知。</summary>
    public HotkeyStatus CancelCandidate()
    {
        if (_candidate is null)
        {
            return HotkeyStatus.Success;
        }

        var cancelled = _candidate;
        _candidate = null;
        var unregistered = Unregister(cancelled);
        DetachHookIfUnused();
        return unregistered ? HotkeyStatus.Success : HotkeyStatus.Unknown;
    }

    /// <summary>注销全部注册（先重试 orphan）；仍失败的保留并返回未知。</summary>
    public HotkeyStatus UnregisterAll()
    {
        var status = RetryOrphaned() ? HotkeyStatus.Success : HotkeyStatus.Unknown;
        if (_candidate is { } candidate && !Unregister(candidate))
        {
            status = HotkeyStatus.Unknown;
        }

        if (_active is { } active && !Unregister(active))
        {
            status = HotkeyStatus.Unknown;
        }

        _candidate = null;
        _active = null;
        DetachHookIfUnused();
        return _orphaned.Count == 0 ? status : HotkeyStatus.Unknown;
    }

    /// <summary>注销注册；失败时保留到 orphan 集合等待重试。</summary>
    private bool Unregister(Registration registration)
    {
        if (UnregisterHotKey(registration.Handle, registration.Id))
        {
            return true;
        }

        Orphan(registration.Handle, registration.Id);
        return false;
    }

    private void Orphan(IntPtr handle, int id)
    {
        if (!_orphaned.Contains((handle, id)))
        {
            _orphaned.Add((handle, id));
        }
    }

    /// <summary>重试注销 orphan 集合：成功的移除，失败的保留。</summary>
    private bool RetryOrphaned()
    {
        var cleared = true;
        for (var index = _orphaned.Count - 1; index >= 0; index--)
        {
            var (handle, id) = _orphaned[index];
            if (UnregisterHotKey(handle, id))
            {
                _orphaned.RemoveAt(index);
            }
            else
            {
                cleared = false;
            }
        }

        return cleared;
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey)
        {
            var id = wParam.ToInt32();
            var registration = _active?.Id == id
                ? _active
                : _candidate?.Id == id
                    ? _candidate
                    : null;
            if (registration is not null)
            {
                registration.OnPressed();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void AttachHook(HwndSource source)
    {
        if (_hookedSource == source)
        {
            return;
        }

        DetachHook();
        _hookedSource = source;
        source.AddHook(WndProc);
    }

    private void DetachHook()
    {
        _hookedSource?.RemoveHook(WndProc);
        _hookedSource = null;
    }

    private void DetachHookIfUnused()
    {
        if (_active is null && _candidate is null)
        {
            DetachHook();
        }
    }

    public void Dispose()
    {
        if (UnregisterAll() == HotkeyStatus.Unknown)
        {
            Trace.TraceWarning("Global hotkey cleanup failed; registration state is unknown.");
        }

        GC.SuppressFinalize(this);
    }

    private static uint ToNativeModifiers(ModifierKeys modifiers)
    {
        var result = 0u;
        if (modifiers.HasFlag(ModifierKeys.Alt)) result |= 0x0001;
        if (modifiers.HasFlag(ModifierKeys.Control)) result |= 0x0002;
        if (modifiers.HasFlag(ModifierKeys.Shift)) result |= 0x0004;
        if (modifiers.HasFlag(ModifierKeys.Windows)) result |= 0x0008;
        return result;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
