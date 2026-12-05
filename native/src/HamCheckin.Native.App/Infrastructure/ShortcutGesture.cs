using System.Windows.Input;
using HamCheckin.Native.Core;

namespace HamCheckin.Native.App.Infrastructure;

internal static class ShortcutGesture
{
    private const string GlobalScope = "全局";
    private const string SoftwareScope = "软件内";
    private static readonly string[] SoftwareChildScopes = ["快速输入", "本场记录", "字段编辑器"];

    public static bool Matches(string gesture, KeyEventArgs e) =>
        Matches(gesture, e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers);

    public static bool Matches(string gesture, Key key, ModifierKeys modifiers)
    {
        if (!TryParse(gesture, out var expectedModifiers, out var expectedKey))
        {
            return false;
        }

        return expectedModifiers == modifiers && expectedKey == key;
    }

    public static bool TryParse(string gesture, out ModifierKeys modifiers, out Key key)
    {
        modifiers = ModifierKeys.None;
        key = Key.None;
        if (string.IsNullOrWhiteSpace(gesture))
        {
            return false;
        }

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var keyName = parts[^1];
        foreach (var part in parts[..^1])
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModifierKeys.Control;
                    break;
                case "SHIFT":
                    modifiers |= ModifierKeys.Shift;
                    break;
                case "ALT":
                    modifiers |= ModifierKeys.Alt;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModifierKeys.Windows;
                    break;
                default:
                    return false;
            }
        }

        key = keyName.ToUpperInvariant() switch
        {
            "ESC" or "ESCAPE" => Key.Escape,
            "RETURN" => Key.Enter,
            "SPACE" => Key.Space,
            "PLUS" or "OEMPLUS" => Key.OemPlus,
            "MINUS" or "OEMMINUS" => Key.OemMinus,
            "ADD" => Key.Add,
            "SUBTRACT" => Key.Subtract,
            "0" => Key.D0,
            "1" => Key.D1,
            "2" => Key.D2,
            "3" => Key.D3,
            "4" => Key.D4,
            "5" => Key.D5,
            "6" => Key.D6,
            "7" => Key.D7,
            "8" => Key.D8,
            "9" => Key.D9,
            _ when Enum.TryParse<Key>(keyName, true, out var parsed) => parsed,
            _ => Key.None
        };

        return key != Key.None;
    }

    /// <summary>
    /// 规范化手势：修饰键按 Ctrl、Shift、Alt、Win 固定顺序输出，键名使用 <see cref="TryParse"/>
    /// 可再次解析的规范写法；解析失败返回 false，不抛异常。
    /// </summary>
    public static bool TryNormalize(string? text, out string canonical)
    {
        canonical = string.Empty;
        if (!TryParse(text ?? string.Empty, out var modifiers, out var key)
            || !Enum.IsDefined(key))
        {
            return false;
        }

        var parts = new List<string>(5);
        if ((modifiers & ModifierKeys.Control) != 0)
        {
            parts.Add("Ctrl");
        }

        if ((modifiers & ModifierKeys.Shift) != 0)
        {
            parts.Add("Shift");
        }

        if ((modifiers & ModifierKeys.Alt) != 0)
        {
            parts.Add("Alt");
        }

        if ((modifiers & ModifierKeys.Windows) != 0)
        {
            parts.Add("Win");
        }

        parts.Add(CanonicalKeyName(key));
        canonical = string.Join('+', parts);
        return true;
    }

    /// <summary>
    /// 规范化后比较手势，并按作用域判断是否冲突：Global 与所有范围相交，软件内与其子范围相交，
    /// 同一叶范围相交，不同叶范围不相交，未知范围按相交处理。无效手势与未知动作按冲突处理。
    /// </summary>
    public static bool HasConflict(IEnumerable<ShortcutBinding> bindings, string actionKey, string gesture)
    {
        var list = bindings.ToList();
        var target = list.FirstOrDefault(item => item.ActionKey == actionKey);
        if (target is null || !TryNormalize(gesture, out var canonical))
        {
            return true;
        }

        return list.Any(item => item.ActionKey != actionKey
            && TryNormalize(item.Gesture, out var existing)
            && existing == canonical
            && ScopesIntersect(target.Scope, target.IsGlobal, item.Scope, item.IsGlobal));
    }

    private static bool ScopesIntersect(string? leftScope, bool leftGlobal, string? rightScope, bool rightGlobal)
    {
        if (leftGlobal || rightGlobal)
        {
            return true;
        }

        if (string.Equals(leftScope, GlobalScope, StringComparison.Ordinal)
            || string.Equals(rightScope, GlobalScope, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(leftScope, rightScope, StringComparison.Ordinal))
        {
            return true;
        }

        if (!IsKnownScope(leftScope) || !IsKnownScope(rightScope))
        {
            return true;
        }

        if (string.Equals(leftScope, SoftwareScope, StringComparison.Ordinal))
        {
            return IsSoftwareChildScope(rightScope);
        }

        if (string.Equals(rightScope, SoftwareScope, StringComparison.Ordinal))
        {
            return IsSoftwareChildScope(leftScope);
        }

        return false;
    }

    private static bool IsKnownScope(string? scope) =>
        string.Equals(scope, GlobalScope, StringComparison.Ordinal)
        || string.Equals(scope, SoftwareScope, StringComparison.Ordinal)
        || IsSoftwareChildScope(scope);

    private static bool IsSoftwareChildScope(string? scope) =>
        scope is not null && SoftwareChildScopes.Contains(scope, StringComparer.Ordinal);

    private static string CanonicalKeyName(Key key) => key switch
    {
        Key.D0 => "0",
        Key.D1 => "1",
        Key.D2 => "2",
        Key.D3 => "3",
        Key.D4 => "4",
        Key.D5 => "5",
        Key.D6 => "6",
        Key.D7 => "7",
        Key.D8 => "8",
        Key.D9 => "9",
        Key.Enter => "Enter",
        _ => key.ToString()
    };
}
