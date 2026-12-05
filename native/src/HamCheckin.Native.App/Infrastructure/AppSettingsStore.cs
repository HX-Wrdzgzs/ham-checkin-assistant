using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HamCheckin.Native.Core;
using HamCheckin.Native.Core.Storage;

namespace HamCheckin.Native.App.Infrastructure;

public enum ShortcutSettingsState
{
    Missing,
    Loaded,
    Invalid,
    Unreadable
}

public sealed record ShortcutSettingsLoadResult(
    ShortcutSettingsState State,
    IReadOnlyList<ShortcutBinding> Bindings,
    string? Error = null);

public static class AppSettingsStore
{
    private const string ShortcutGesturesProperty = "shortcutGestures";
    private static readonly object WriteLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static ThemePreference LoadThemePreference()
    {
        try
        {
            using var stream = File.OpenRead(AppPaths.ConfigPath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("themePreference", out var value)
                && value.ValueKind == JsonValueKind.String
                && Enum.TryParse(value.GetString(), ignoreCase: true, out ThemePreference preference)
                && Enum.IsDefined(typeof(ThemePreference), preference))
            {
                return preference;
            }

            return ThemePreference.FollowSystem;
        }
        catch (FileNotFoundException)
        {
            return ThemePreference.FollowSystem;
        }
        catch (DirectoryNotFoundException)
        {
            return ThemePreference.FollowSystem;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or ArgumentException
            or NotSupportedException
            or SecurityException)
        {
            Trace.TraceWarning("Unable to load the theme preference: {0}", exception.Message);
            return ThemePreference.FollowSystem;
        }
    }

    public static bool TrySaveThemePreference(ThemePreference preference, out string? error)
    {
        if (!Enum.IsDefined(typeof(ThemePreference), preference))
        {
            error = "主题选项无效。";
            return false;
        }

        return TryUpdateSettings(
            settings => settings["themePreference"] = preference.ToString(),
            "无法保存主题设置",
            out error);
    }

    /// <summary>
    /// 读取已保存的快捷键手势并合并到默认动作列表。只应用默认列表中存在的动作键；
    /// 先在最终合并集合上完成全部赋值，再统一做冲突校验，避免中间状态误判。
    /// 手势非法、最终集合冲突或读取失败时整体回退到默认值的独立副本，文件保持原样。
    /// </summary>
    public static ShortcutSettingsLoadResult LoadShortcutGestures(IReadOnlyList<ShortcutBinding> defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        var fallback = defaults.ToList();
        try
        {
            using var stream = File.OpenRead(AppPaths.ConfigPath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Invalid(fallback, "配置文件根节点不是 JSON 对象。");
            }

            if (!document.RootElement.TryGetProperty(ShortcutGesturesProperty, out var section))
            {
                return new ShortcutSettingsLoadResult(ShortcutSettingsState.Missing, defaults.ToList());
            }

            if (section.ValueKind != JsonValueKind.Object)
            {
                return Invalid(fallback, "快捷键设置不是 JSON 对象。");
            }

            var knownActionKeys = defaults.Select(item => item.ActionKey).ToHashSet(StringComparer.Ordinal);
            var saved = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in section.EnumerateObject())
            {
                if (!knownActionKeys.Contains(property.Name))
                {
                    continue;
                }

                if (property.Value.ValueKind != JsonValueKind.String
                    || !ShortcutGesture.TryNormalize(property.Value.GetString(), out var canonical))
                {
                    return Invalid(fallback, $"快捷键“{property.Name}”的值无效。");
                }

                // 重复键后者覆盖前者；所有赋值完成后再统一校验冲突。
                saved[property.Name] = canonical;
            }

            var merged = defaults.ToList();
            foreach (var pair in saved)
            {
                var index = merged.FindIndex(item => item.ActionKey == pair.Key);
                merged[index] = merged[index] with { Gesture = pair.Value };
            }

            foreach (var pair in saved)
            {
                if (ShortcutGesture.HasConflict(merged, pair.Key, pair.Value))
                {
                    return Invalid(fallback, $"快捷键“{pair.Key}”与现有动作冲突：{pair.Value}。");
                }
            }

            return new ShortcutSettingsLoadResult(ShortcutSettingsState.Loaded, merged);
        }
        catch (FileNotFoundException)
        {
            return new ShortcutSettingsLoadResult(ShortcutSettingsState.Missing, defaults.ToList());
        }
        catch (DirectoryNotFoundException)
        {
            return new ShortcutSettingsLoadResult(ShortcutSettingsState.Missing, defaults.ToList());
        }
        catch (Exception exception) when (exception is JsonException
            or ArgumentException
            or NotSupportedException)
        {
            Trace.TraceWarning("Unable to load shortcut gestures: {0}", exception.Message);
            return Invalid(fallback, $"快捷键配置无法解析：{exception.Message}");
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or SecurityException)
        {
            Trace.TraceWarning("Unable to read shortcut gestures: {0}", exception.Message);
            return new ShortcutSettingsLoadResult(
                ShortcutSettingsState.Unreadable,
                defaults.ToList(),
                $"无法读取快捷键配置：{exception.Message}");
        }
    }

    /// <summary>
    /// 将动作列表的当前手势规范化后写入独立的快捷键节，保留配置文件中的其他字段。
    /// 动作必须属于调用方给出的已知动作集合且不重复，并覆盖全部已知动作；任一标识、
    /// 手势或覆盖范围非法时不写文件；写入失败返回 false 和明确错误，旧文件保持不变。
    /// </summary>
    public static bool TrySaveShortcutGestures(
        IEnumerable<ShortcutBinding> bindings,
        IReadOnlyList<string> knownActionKeys,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(knownActionKeys);
        var known = knownActionKeys.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var gestures = new JsonObject();
        foreach (var binding in bindings)
        {
            if (string.IsNullOrWhiteSpace(binding.ActionKey))
            {
                error = "快捷键动作标识为空，未保存。";
                return false;
            }

            if (!known.Contains(binding.ActionKey))
            {
                error = $"未知快捷键动作“{binding.ActionKey}”，未保存。";
                return false;
            }

            if (!seen.Add(binding.ActionKey))
            {
                error = $"快捷键动作“{binding.ActionKey}”重复，未保存。";
                return false;
            }

            if (!ShortcutGesture.TryNormalize(binding.Gesture, out var canonical))
            {
                error = $"“{binding.DisplayName}”的快捷键“{binding.Gesture}”无效，未保存。";
                return false;
            }

            gestures[binding.ActionKey] = canonical;
        }

        if (known.Count > 0 && seen.Count != known.Count)
        {
            var missing = known.Except(seen, StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal);
            error = $"快捷键动作列表不完整，缺少：{string.Join("、", missing)}，未保存。";
            return false;
        }

        return TryUpdateSettings(
            settings => settings[ShortcutGesturesProperty] = gestures,
            "无法保存快捷键设置",
            out error);
    }

    private static ShortcutSettingsLoadResult Invalid(IReadOnlyList<ShortcutBinding> fallback, string error) =>
        new(ShortcutSettingsState.Invalid, fallback, error);

    private static bool TryUpdateSettings(Action<JsonObject> update, string failureMessagePrefix, out string? error)
    {
        error = null;
        try
        {
            var configPath = AppPaths.ConfigPath;
            var directory = Path.GetDirectoryName(configPath);
            if (string.IsNullOrWhiteSpace(directory))
            {
                error = "配置文件路径无效。";
                return false;
            }

            Directory.CreateDirectory(directory);
            lock (WriteLock)
            {
                JsonObject settings;
                try
                {
                    using var stream = File.OpenRead(configPath);
                    if (JsonNode.Parse(stream) is not JsonObject existingSettings)
                    {
                        error = "配置文件根节点不是 JSON 对象，未修改现有文件。";
                        return false;
                    }

                    settings = existingSettings;
                }
                catch (FileNotFoundException)
                {
                    settings = new JsonObject();
                }

                update(settings);
                var temporaryPath = Path.Combine(directory, $"config.{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllText(temporaryPath, settings.ToJsonString(JsonOptions), new UTF8Encoding(false));
                    File.Move(temporaryPath, configPath, overwrite: true);
                    return true;
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or ArgumentException
            or NotSupportedException
            or SecurityException)
        {
            error = $"{failureMessagePrefix}：{exception.Message}";
            return false;
        }
    }
}
