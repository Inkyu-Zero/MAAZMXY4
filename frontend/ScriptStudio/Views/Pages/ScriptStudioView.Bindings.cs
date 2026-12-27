using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace MFAAvalonia.Views.Pages;

// The list virtualizes rows. Selections belong to the task IDs, including
// invisible rows, rather than to transient CheckBox instances.
internal sealed class BindingChoices
{
    internal sealed record TaskRow(string Id, string Label, string Category, string[] Groups,
        string? BoundFile, string[] Modes, string InitialMode, string Entry, string SearchText);
    private readonly List<TaskRow> _tasks = new();
    private readonly Dictionary<string, string> _selection = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _modes = new(StringComparer.Ordinal);
    private readonly string _filename;
    public int Count => _selection.Count;
    public IEnumerable<string> Filters => _tasks.Select(t => t.Category)
        .Concat(_tasks.SelectMany(t => t.Groups)).Distinct(StringComparer.Ordinal);
    public JsonArray Ids => new(_tasks.Select(t => (JsonNode?)JsonValue.Create(t.Id)).ToArray());

    public BindingChoices(JsonArray tasks, string filename)
    {
        _filename = filename;
        foreach (var task in tasks.OfType<JsonObject>())
        {
            var id = task["id"]!.GetValue<string>();
            var label = task["label"]?.GetValue<string>() ?? task["name"]?.GetValue<string>() ?? id;
            var modes = task["modes"]!.AsArray().Select(m => m!.GetValue<string>()).ToArray();
            var file = task["binding"]?["file"]?.GetValue<string>();
            var savedMode = task["binding"]?["mode"]?.GetValue<string>();
            var mode = file == filename && savedMode != null ? savedMode : modes.First();
            var entry = task["entry"]?.GetValue<string>() ?? "";
            var category = entry.StartsWith("Mainline_", StringComparison.Ordinal) ? "主线关卡"
                : entry == "GenericScriptPlayback" ? "通用脚本"
                : modes.Contains("pipeline") ? "其他战斗" : "独立任务";
            var groups = task["groups"]?.AsArray().Select(g => g!.GetValue<string>()).ToArray() ?? [];
            var search = string.Join("\n", label, task["name"]?.GetValue<string>(), entry, category, string.Join("\n", groups));
            _tasks.Add(new(id, label, category, groups, file, modes, mode, entry, search));
            _modes[id] = mode;
            if (file == filename) _selection[id] = mode;
        }
    }

    public List<TaskRow> Filter(string keyword, string? group, bool onlyBound)
    {
        var query = keyword.Trim();
        return _tasks.Where(t => (group == null || t.Category == group || t.Groups.Contains(group))
            && (!onlyBound || t.BoundFile != null || Selected(t))
            && t.SearchText.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
    }

    public bool Selected(TaskRow task) => _selection.ContainsKey(task.Id);
    public string Mode(TaskRow task) => _modes[task.Id];
    public void Set(TaskRow task, bool selected, string mode)
    {
        if (selected && !task.Modes.Contains(mode)) throw new ArgumentException("任务不支持所选绑定方式。");
        _modes[task.Id] = mode;
        if (selected) _selection[task.Id] = mode;
        else _selection.Remove(task.Id);
    }

    public string Summary(ISet<string>? visible = null)
    {
        var added = new List<string>();
        var removed = new List<string>();
        var replaced = new List<string>();
        var changed = new List<string>();
        int hidden = 0;
        foreach (var task in _tasks)
        {
            bool selected = Selected(task);
            var mode = Mode(task) == "replace" ? "整任务替换" : "仅替换回放";
            string label = task.Label;
            if (task.BoundFile == _filename && !selected) removed.Add(label);
            else if (!selected) continue;
            else if (task.BoundFile == null) added.Add($"{label} · {mode}");
            else if (task.BoundFile != _filename) replaced.Add($"{label} · {task.BoundFile} → {mode}");
            else if (Mode(task) != task.InitialMode) changed.Add($"{label} → {mode}");
            else continue;
            if (visible != null && !visible.Contains(task.Id)) hidden++;
        }
        int whole = _selection.Values.Count(m => m == "replace");
        var lines = new List<string> { $"已选 {Count} 项 · 新增 {added.Count} · 解除 {removed.Count} · 替换 {replaced.Count} · 改模式 {changed.Count}" };
        if (hidden > 0) lines.Add($"有 {hidden} 项变更被筛选隐藏，仍会一并提交。");
        if (whole > 0) lines.Add($"{whole} 项仅执行脚本，跳过原流程。");
        if (_tasks.Any(t => t.Entry == "生存大冒险_入口" && Selected(t) && Mode(t) == "replace"))
            lines.Add("生存大冒险将跳过 DP 和强化学习答题。");
        foreach (var (prefix, items) in new[] { ("新增", added), ("解除", removed), ("替换", replaced), ("更改方式", changed) })
            lines.AddRange(items.Select(value => prefix + " · " + value));
        return string.Join("\n", lines);
    }

    public JsonObject Serialize()
    {
        var chosen = new JsonObject();
        foreach (var (id, mode) in _selection) chosen[id] = mode;
        return chosen;
    }
}

internal sealed class TaskBindingPicker : StackPanel
{
    public BindingChoices Choices { get; }
    internal event Action? SelectionChanged;
    private readonly TextBlock _summary = new() { Name = "BindingSummary", TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    // ListBoxItem draws its own selection checkmark in Suki. Only BindTask represents a binding.
    private readonly ItemsControl _tasks = new()
    {
        Name = "BindingTasks", ClipToBounds = true,
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
    };
    private readonly ScrollViewer _taskViewport;
    private readonly TextBox _search = new() { Name = "BindingSearch", Watermark = "搜索任务名、地图或入口" };
    private readonly ComboBox _filter = new() { Name = "BindingGroup", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _bound = new() { Name = "BindingOnlyBound", Content = "仅看已绑定" };
    private readonly TextBlock _empty = new() { Text = "没有符合条件的任务", Opacity = .75, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly bool _canBind;
    private readonly string _filename;
    private HashSet<string>? _visibleIds;

    public TaskBindingPicker(JsonArray tasks, string filename, bool canBind, double height, bool compactExample = false)
    {
        _filename = filename; _canBind = canBind;
        Choices = new(tasks, filename);
        Spacing = 8;
        Children.Add(new TextBlock { Text = "绑定任务", FontSize = 17, FontWeight = FontWeight.SemiBold });
        if (!compactExample) Children.Add(_search);
        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        _filter.ItemsSource = new[] { "全部地区与类型" }.Concat(Choices.Filters).ToList();
        _filter.SelectedIndex = 0;
        Grid.SetColumn(_bound, 1); filters.Children.Add(_filter); filters.Children.Add(_bound);
        if (!compactExample) Children.Add(filters);
        _tasks.ItemTemplate = new FuncDataTemplate<BindingChoices.TaskRow>((task, _) => task == null ? new TextBlock() : Row(task));
        _taskViewport = new ScrollViewer { Height = height, Content = _tasks,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Children.Add(_taskViewport);
        Children.Add(_empty);
        Children.Add(new ScrollViewer { Content = _summary, MaxHeight = 84,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _search.TextChanged += (_, _) => Refresh();
        _filter.SelectionChanged += (_, _) => Refresh();
        _bound.IsCheckedChanged += (_, _) => Refresh();
        Refresh();
    }

    public void FilterByTask(string entry)
    {
        _search.Text = entry;
        Refresh();
    }

    private void Refresh()
    {
        var matches = Choices.Filter(_search.Text ?? "", _filter.SelectedIndex <= 0 ? null : _filter.SelectedItem as string,
            _bound.IsChecked == true);
        _visibleIds = matches.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        _tasks.ItemsSource = matches;
        _taskViewport.Offset = default;
        _empty.IsVisible = matches.Count == 0;
        _summary.Text = Choices.Summary(_visibleIds);
    }

    private Control Row(BindingChoices.TaskRow task)
    {
        var caption = new StackPanel { Spacing = 2, Background = Brushes.Transparent };
        caption.Children.Add(new TextBlock { Text = task.Label, TextWrapping = TextWrapping.Wrap });
        var label = task.BoundFile == _filename ? "此脚本" : task.BoundFile;
        if (label != null)
            caption.Children.Add(new TextBlock { Text = "已绑定 · " + label, Opacity = .7, FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis });
        var check = new CheckBox { Name = "BindTask", Tag = task.Id, Content = caption,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = Choices.Selected(task), IsEnabled = _canBind || task.BoundFile == _filename };
        var panel = new StackPanel { Spacing = 2, Margin = new Thickness(6, 5) };
        panel.Children.Add(check);
        var mode = new ComboBox
        {
            Name = "BindingMode", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = task.Modes.Select(m => m == "pipeline" ? "仅替换回放，保留流程" : "替换整个任务").ToList(),
            SelectedIndex = Array.IndexOf(task.Modes, Choices.Mode(task)),
            IsVisible = check.IsChecked == true && task.Modes.Length > 1, IsEnabled = _canBind
        };
        if (task.Modes.Length > 1) panel.Children.Add(mode);
        else caption.Children.Add(new TextBlock { Text = task.Modes[0] == "replace" ? "仅执行脚本" : "保留流程",
            Opacity = .7, FontSize = 11 });
        void Update()
        {
            mode.IsVisible = check.IsChecked == true && task.Modes.Length > 1;
            if (mode.SelectedIndex < 0 && check.IsChecked == true) return;
            Choices.Set(task, check.IsChecked == true, mode.SelectedIndex < 0 ? Choices.Mode(task) : task.Modes[mode.SelectedIndex]);
            _summary.Text = Choices.Summary(_visibleIds);
            SelectionChanged?.Invoke();
        }
        mode.SelectionChanged += (_, _) => Update();
        check.IsCheckedChanged += (_, _) => Update();
        return panel;
    }
}
