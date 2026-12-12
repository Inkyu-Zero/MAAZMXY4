using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MFAAvalonia.Views.Pages;

// A display-only snapshot for one window. The execution plan always rechecks the live binding.
internal sealed class StudioBindingIndex
{
    internal sealed record Status(string Label, string? File, string? Mode, bool Invalid);
    private static readonly ConditionalWeakTable<TopLevel, StudioBindingIndex> Windows = new();
    internal static StudioBindingIndex For(TopLevel window) => Windows.GetValue(window, _ => new());
    private readonly Dictionary<(string, string), Status> _rows = new();
    internal event Action? Changed;

    internal Status? Find(string name, string entry) => _rows.GetValueOrDefault((name, entry));

    internal void Refresh(JsonArray tasks, IReadOnlyDictionary<string, JsonNode> files, bool available)
    {
        _rows.Clear();
        if (available)
        {
            foreach (var task in tasks.OfType<JsonObject>())
            {
                if (task["name"]?.GetValue<string>() is not { } name || task["entry"]?.GetValue<string>() is not { } entry)
                    continue;
                var file = task["binding"]?["file"]?.GetValue<string>();
                var mode = task["binding"]?["mode"]?.GetValue<string>();
                bool invalid = task["binding_error"] != null || file != null &&
                    (!files.TryGetValue(file, out var row) || row["can_bind"]?.GetValue<bool>() == false
                     || task["modes"]?.AsArray().Any(m => m?.GetValue<string>() == mode) != true);
                var label = invalid ? "绑定异常" : mode switch
                {
                    "replace" => "整任务替换",
                    "pipeline" => entry == "GenericScriptPlayback" ? "已绑定" : "替换回放",
                    _ => task["requires_binding"]?.GetValue<bool>() switch
                    {
                        true => "需绑定", false => "原流程", _ => "查看绑定"
                    }
                };
                _rows[(name, entry)] = new(label, file, mode, invalid);
            }
        }
        Changed?.Invoke();
    }
}

public sealed partial class ScriptStudioView
{
    private readonly TextBlock _bindingTargetText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _bindingTarget = new() { IsVisible = false, ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 4 };
    private readonly Button _currentBinding = new() { Content = "查看绑定", Padding = new Thickness(8, 4), MinHeight = 30 };
    private (string Name, string Entry)? _focusedTask;

    private void BuildBindingTarget()
    {
        _bindingTarget.Children.Add(_bindingTargetText);
        _currentBinding.Click += async (_, _) =>
        {
            if (_focusedTask is not { } task || TopLevel.GetTopLevel(this) is not { } top) return;
            var file = StudioBindingIndex.For(top).Find(task.Name, task.Entry)?.File;
            if (file != null && _byFile.TryGetValue(file, out var row))
                await Run(() => ShowBindingFlyoutAsync(row, _currentBinding));
        };
        Grid.SetColumn(_currentBinding, 1);
        _bindingTarget.Children.Add(_currentBinding);
        var clear = new Button { Content = "取消定位", Padding = new Thickness(8, 4), MinHeight = 30 };
        clear.Click += (_, _) => ClearBindingTarget();
        Grid.SetColumn(clear, 2);
        _bindingTarget.Children.Add(clear);
    }

    private void ClearBindingTarget()
    {
        _focusedTask = null;
        _bindingTarget.IsVisible = false;
    }

    internal bool FocusBinding(string name, string entry)
    {
        if (_vm.Capturing || _busy) return false;
        _focusedTask = (name, entry);
        _tabs.SelectedIndex = 0;
        UpdateBindingTarget();
        return true;
    }

    private void UpdateBindingTarget()
    {
        if (_focusedTask is not { } task) return;
        var top = TopLevel.GetTopLevel(this);
        var current = top == null ? null : StudioBindingIndex.For(top).Find(task.Name, task.Entry);
        _currentBinding.IsVisible = current?.File != null && _byFile.ContainsKey(current.File);
        _bindingTargetText.Text = "定位到「" + task.Name + "」" + (_currentBinding.IsVisible
            ? " · " + current!.Label : "，请选择脚本行中的绑定按钮。");
        _bindingTarget.IsVisible = true;
    }
}
