using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MFAAvalonia.Controls;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.Services;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using Option = MFAAvalonia.Extensions.MaaFW.MaaInterface.MaaInterfaceSelectOption;

namespace MFAAvalonia.Helper;

public partial class TaskOptionGenerator
{
    private static void AddResponsiveBehavior(Grid grid, Control label, Control input)
    {
        bool? stacked = null;
        grid.SizeChanged += (_, e) =>
        {
            // Label panels reserve 180 px. A 5:6 star split can put the combo
            // box on top of the text even when both minimums fit in the row.
            var field = Math.Max(input is ComboBox ? 190 : 130, input.MinWidth);
            bool vertical = e.NewSize.Width < Math.Max(132, label.MinWidth) + field + 10;
            if (stacked == vertical) return;
            stacked = vertical;
            grid.ColumnDefinitions = new ColumnDefinitions(vertical ? "*" : "Auto,*");
            grid.RowDefinitions = new RowDefinitions(vertical ? "Auto,Auto" : "Auto");
            grid.ColumnSpacing = vertical ? 0 : 10;
            Grid.SetRow(input, vertical ? 1 : 0);
            Grid.SetColumn(input, vertical ? 0 : 1);
        };
    }

    private enum Section { Execution, Preparation, Recording, Defeat }

    private static Section SectionOf(Option option) => option.Name switch
    {
        "战前心法" or "目标心法" => Section.Preparation,
        "战斗录制内容" or "录制内容" => Section.Recording,
        "失败自动重试" or "失败重试设置" => Section.Defeat,
        _ => Section.Execution
    };

    private bool GenerateRunOptions(StackPanel panel, DragItemViewModel source)
    {
        var task = source.InterfaceItem;
        if (!string.IsNullOrEmpty(task?.Entry) && AddTaskDialogViewModel.SpecialActionNames.Contains(task.Entry))
        {
            GenerateSpecialTaskPanelContent(panel, source);
            return false;
        }
        panel.SetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty, PlayerUi.Font);
        panel.SetValue(Avalonia.Controls.Documents.TextElement.FontSizeProperty, PlayerUi.BodySize);
        // Only the display order changes. Keep instance order and unknown options untouched.
        var options = task?.Option?.ToList() ?? new List<Option>();
        var mode = options.FirstOrDefault(o => o.Name is "挂机模式" or "持续播放");
        var retry = options.FirstOrDefault(o => o.Name == "失败自动重试");
        var mind = options.FirstOrDefault(o => o.Name == "战前心法");
        var recording = options.FirstOrDefault(o => o.Name is "战斗录制内容" or "录制内容");
        var speed = options.FirstOrDefault(o => o.Name == "盒子与脚本倍速");
        var opponent = options.FirstOrDefault(o => o.Name == "竞技场对手");
        var count = options.FirstOrDefault(o => o.Name == "刷取次数");
        if (mode != null && !viewModel.Processor.IsTaskRunActive)
            MigrateCountSettings(source, mode, count, retry);
        var rows = new AfkOptionControls();
        rows.SetEnabled(mode?.Index == 1);
        var grouped = mode != null || retry != null || mind != null || recording != null;

        string Summary(Section part)
        {
            if (part == Section.Preparation)
            {
                if (mind?.Index is not (1 or 2)) return "不检查";
                var slot = mind.SubOptions?.FirstOrDefault(o => o.Name == "目标心法")?.Index == 1 ? "第二心法" : "第一心法";
                return (mind.Index == 1 ? "任务开始时" : "每次进关前") + " · " + slot;
            }
            if (part == Section.Defeat)
            {
                if (rows.Enabled) return "挂机中 · 不限次重试";
                if (retry?.Index != 1) return "关闭重试";
                var value = retry.SubOptions?.FirstOrDefault(o => o.Name == "失败重试设置")?.Data?.GetValueOrDefault("失败重试次数");
                return $"每轮重试 {value ?? "3"} 次";
            }
            if (part == Section.Recording)
                return CaseName(recording) switch { "是" => "录制包含返回地图", "否" => "仅录制战斗", _ => "" };
            var summary = new List<string>();
            var playback = mode?.Name == "持续播放";
            var limit = count?.Data?.GetValueOrDefault("刷取次数") ?? task?.RepeatCount?.ToString();
            if (rows.Enabled) summary.Add(playback ? "持续播放" : "持续运行至手动停止");
            else if (count != null && TaskRunInputs.Error(count) != null) summary.Add("轮数待修正");
            else if (limit != null) summary.Add((playback ? "播放 " : "运行 ") + limit + " 次");
            if (CaseName(speed) is { } factor) summary.Add(factor.Replace("（默认）", ""));
            if (CaseName(opponent) is { } target) summary.Add(target);
            return string.Join(" · ", summary);
        }

        var refresh = new List<Action>();
        foreach (var part in Enum.GetValues<Section>())
        {
            var content = grouped ? new StackPanel() : panel;
            if (part == Section.Execution)
            {
                if (mode != null)
                {
                    AddMode(content, mode, rows, () =>
                    {
                        if (rows.Enabled) TaskRunInputs.RestoreFiniteDrafts(options);
                        foreach (var update in refresh) update();
                    });
                    if (task?.Repeatable == true) AddFiniteCount(content, source, rows);
                }
                else AddRepeatOption(content, source);
            }
            foreach (var option in options)
            {
                if (option.Name is "挂机模式" or "持续播放" || SectionOf(option) != part) continue;
                if (mode != null && option.Name is ("刷取次数" or "失败自动重试" or "失败重试设置"))
                {
                    var row = new StackPanel();
                    AddOption(row, option, source);
                    if (row.Children.Count == 0) continue;
                    rows.Add(row);
                    content.Children.Add(row);
                }
                else
                {
                    var before = content.Children.Count;
                    AddOption(content, option, source);
                    if (option.Name == "生存大冒险答题策略" && content.Children.Count > before
                        && MaaProcessor.Interface?.Option?.TryGetValue(option.Name, out var definition) == true
                        && !string.IsNullOrWhiteSpace(definition.Description))
                        content.Children.Add(new TextBlock
                        {
                            Name = "AdventureStrategyHint", Text = definition.Description,
                            Margin = new Thickness(10, 2, 10, 8), TextWrapping = TextWrapping.Wrap,
                            FontSize = 13, Opacity = .83
                        });
                }
            }
            if (!grouped || content.Children.Count == 0) continue;
            var title = part switch
            {
                Section.Preparation => "战前准备", Section.Recording => "战斗录制",
                Section.Defeat => "战败处理", _ => "执行方式"
            };
            var header = new StackPanel { Spacing = 2 };
            var summary = new TextBlock { FontSize = 12, Opacity = .8, TextWrapping = TextWrapping.Wrap };
            header.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold });
            header.Children.Add(summary);
            var section = new Expander
            {
                Name = "Task" + part, Header = header, Content = content, IsExpanded = true,
                Margin = new Thickness(2, 2, 2, 6), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            void Update()
            {
                summary.Text = section.IsExpanded ? "" : Summary(part);
                summary.IsVisible = !string.IsNullOrEmpty(summary.Text);
            }
            section.Collapsed += (_, _) => Update();
            section.Expanded += (_, _) => Update();
            refresh.Add(Update);
            Update();
            panel.Children.Add(section);
        }
        return true;
    }

    private static string? CaseName(Option? choice)
    {
        if (choice?.Name == null || MaaProcessor.Interface?.Option?.TryGetValue(choice.Name, out var definition) != true)
            return null;
        return choice.Index is { } index && definition.Cases != null && index >= 0 && index < definition.Cases.Count
            ? definition.Cases[index].Name : definition.DefaultCase;
    }

    private void MigrateCountSettings(DragItemViewModel source, Option mode, Option? count, Option? retry)
    {
        var task = source.InterfaceItem!;
        var changed = false;
        if (task.Repeatable == true && task.RepeatCount == -1
            || TaskRunInputs.IsLegacyUnlimited(count?.Data?.GetValueOrDefault("刷取次数")))
        {
            mode.Index = 1;
            if (task.Repeatable == true && task.RepeatCount == -1) task.RepeatCount = 1;
            if (count?.Data != null)
            {
                count.Data["刷取次数"] = "1";
                if (MaaProcessor.Interface?.Option?.TryGetValue("刷取次数", out var definition) == true)
                    UpdatePipeline(count, definition);
            }
            changed = true;
        }
        var settings = retry?.SubOptions?.FirstOrDefault(o => o.Name == "失败重试设置");
        if (settings?.Data?.GetValueOrDefault("失败重试次数") == "0")
        {
            retry!.Index = 0;
            settings.Data["失败重试次数"] = "3";
            if (MaaProcessor.Interface?.Option?.TryGetValue("失败重试设置", out var definition) == true)
                UpdatePipeline(settings, definition);
            changed = true;
        }
        if (changed) saveConfigurationAction();
    }

    private void AddMode(Panel panel, Option option, AfkOptionControls rows, Action refresh)
    {
        var caption = new StackPanel { Spacing = 3 };
        caption.Children.Add(new TextBlock { Text = option.Name, FontSize = 14, FontWeight = FontWeight.SemiBold });
        var hint = new TextBlock { FontSize = 12, Opacity = .8, TextWrapping = TextWrapping.Wrap };
        caption.Children.Add(hint);
        var playback = option.Name == "持续播放";
        void Explain() => hint.Text = playback
            ? rows.Enabled ? "反复播放，直到手动停止。" : "按播放次数停止，请准备好起始界面。"
            : rows.Enabled ? "不限轮数，战败不限次重试，直到手动停止。" : "按完成轮数停止，重试次数在战败处理中设置。";
        var check = new CheckBox { Content = caption, IsChecked = rows.Enabled, Margin = new Thickness(10, 4) };
        BindIdleEnabled(check);
        ToolTip.SetTip(check, playback ? "持续播放只使用绑定脚本，关闭后恢复保存的次数。"
            : "关闭后恢复保存的次数和重试策略。盒子重启由游戏管理独立设置。");
        check.IsCheckedChanged += (_, _) =>
        {
            option.Index = check.IsChecked == true ? 1 : 0;
            rows.SetEnabled(option.Index == 1);
            Explain();
            refresh();
            saveConfigurationAction();
        };
        Explain();
        panel.Children.Add(check);
    }

    private void AddFiniteCount(Panel panel, DragItemViewModel source, AfkOptionControls rows)
    {
        var task = source.InterfaceItem!;
        var grid = CreateBaseGrid();
        var label = new TextBlock { Text = task.Entry == GenericScriptPlayback.Entry ? "播放次数" : "完成轮数",
            VerticalAlignment = VerticalAlignment.Center };
        var count = new NumericUpDown
        {
            Value = task.RepeatCount ?? 1, Minimum = 1, Maximum = int.MaxValue, Increment = 1, FormatString = "0", MinWidth = 120,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 2), Classes = { "TaskOptionLikeCombo" }
        };
        BindIdleEnabled(count);
        count.ValueChanged += (_, _) =>
        {
            if (count.Value is not { } value || value < 1 || value > int.MaxValue || value != decimal.Truncate(value)) return;
            task.RepeatCount = (int)value;
            saveConfigurationAction();
        };
        Grid.SetColumn(count, 1);
        AddResponsiveBehavior(grid, label, count);
        grid.Children.Add(label);
        grid.Children.Add(count);
        count.LostFocus += (_, _) => count.Value = task.RepeatCount ?? 1;
        rows.Add(grid);
        panel.Children.Add(grid);
    }
}
