using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Option = MFAAvalonia.Extensions.MaaFW.MaaInterface.MaaInterfaceSelectOption;

namespace MFAAvalonia.Services;

/// <summary>Keep invalid edits out of the saved task. Validation and execution share the effective options.</summary>
internal static class TaskRunInputs
{
    private sealed record Draft(WeakReference<TextBox> Field, string Message);
    private static readonly ConditionalWeakTable<Option, Draft> Drafts = new();
    private const string CountHint = "完成轮数请输入 1 至 4294967294 的整数，无限刷取请开启挂机。";
    private const string RetryHint = "每轮重试次数请输入 1 至 20 的整数，无需重试请关闭自动重试。";

    private static string? LimitError(Option option, string? value)
    {
        if (option.Name is not ("刷取次数" or "失败重试设置")) return null;
        // UINT_MAX is the native unlimited sentinel, never a finite count.
        bool valid = uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            && limit is > 0 and < uint.MaxValue && value![0] != '0';
        return option.Name == "刷取次数" ? (valid ? null : CountHint) : (valid && limit <= 20 ? null : RetryHint);
    }

    internal static bool HoldInvalid(Option option, TextBox field, string value)
    {
        if (option.Name is not ("刷取次数" or "失败重试设置")) return false;
        Drafts.Remove(option);
        var error = LimitError(option, value);
        ToolTip.SetTip(field, error);
        if (error == null) return false;
        Drafts.Add(option, new(new(field), error));
        return true;
    }

    internal static string? Error(Option option)
    {
        if (Drafts.TryGetValue(option, out var draft)) return draft.Message;
        return option.Name switch
        {
            "刷取次数" => LimitError(option, option.Data?.GetValueOrDefault("刷取次数")),
            "失败重试设置" => LimitError(option, option.Data?.GetValueOrDefault("失败重试次数")),
            _ => null
        };
    }

    internal static void RestoreFiniteDrafts(IEnumerable<Option> options)
    {
        foreach (var option in options)
        {
            if (option.Name == "失败自动重试" && option.SubOptions != null) RestoreFiniteDrafts(option.SubOptions);
            if (!Drafts.TryGetValue(option, out var draft)) continue;
            Drafts.Remove(option);
            if (draft.Field.TryGetTarget(out var box))
            {
                var key = option.Name == "刷取次数" ? "刷取次数" : "失败重试次数";
                box.Text = option.Data?.GetValueOrDefault(key) ?? "";
            }
        }
    }

    internal static bool IsLegacyUnlimited(string? value) => value is "-1" or "4294967295";

    internal static List<Option> Effective(IEnumerable<Option> source)
    {
        var options = source as List<Option> ?? source.ToList();
        var mode = options.Find(o => o.Name == "挂机模式");
        if (mode == null || (mode.Index != 1 &&
            !options.Exists(o => o.Name == "刷取次数" && IsLegacyUnlimited(o.Data?.GetValueOrDefault("刷取次数")))))
            return options;

        var effective = new List<Option>(options.Count);
        foreach (var option in options)
        {
            // Leave a valid repeat-node override for NormalizeRepeatLimits. Never write it back to the instance.
            if (option.Name == "刷取次数") effective.Add(new() { Name = option.Name, Data = new() { ["刷取次数"] = "1" } });
            else if (option == mode) effective.Add(new() { Name = option.Name, Index = 1 });
            else if (option.Name is not ("失败自动重试" or "失败重试设置")) effective.Add(option);
        }
        return effective;
    }
}
