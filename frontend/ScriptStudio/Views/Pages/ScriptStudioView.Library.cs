using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MFAAvalonia.Extensions.MaaFW;

namespace MFAAvalonia.Views.Pages;

public sealed partial class ScriptStudioView
{
    private readonly TextBlock _documentTitle = new(), _libraryCount = new();
    private readonly ListBox _editorLibrary = new() { ClipToBounds = true };
    private readonly TextBox _editorSearch = new() { Watermark = "搜索脚本" };
    private readonly ComboBox _editorPicker = new() { MinWidth = 160, MaxWidth = 330, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly List<Button> _documentActions = new(), _operationActions = new();
    private JsonArray _availableTasks = new();
    private string? _bindingRevision;
    private Button _deleteFile = null!;
    private Expander? _recordingExpander;
    private bool _libraryNarrow;
    private JsonNode? CurrentLibraryItem => _vm.File is { } name ? _byFile.GetValueOrDefault(name) : null;

    private Control BuildLibraryTab()
    {
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,300"), Margin = new Thickness(0, 8, 0, 0) };
        var library = Card(BuildLibraryPane(_library, _search, false));
        library.Name = "TourScriptLibrary";
        library.Padding = new Thickness(12); layout.Children.Add(library);
        var recording = new StackPanel { Spacing = 10 };
        recording.Children.Add(new TextBlock { Text = "倒计时结束前切回游戏，失焦会自动暂停。", TextWrapping = TextWrapping.Wrap, Opacity = .65, FontSize = 12 });
        var target = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        _windows.MinWidth = 0; target.Children.Add(_windows);
        _refreshWindows = Button("刷新", async () => { RefreshWindows(); await Task.CompletedTask; }, allowDuringTask: true);
        _refreshWindows.Padding = new Thickness(8, 6); Grid.SetColumn(_refreshWindows, 1); target.Children.Add(_refreshWindows);
        recording.Children.Add(Field("游戏窗口", target));
        var countdown = new Grid { ColumnDefinitions = new ColumnDefinitions("*,85"), ColumnSpacing = 8 };
        countdown.Children.Add(new TextBlock { Text = "开始前倒计时（秒）", VerticalAlignment = VerticalAlignment.Center, Opacity = .75 });
        _countdown.MinWidth = 70; Grid.SetColumn(_countdown, 1); countdown.Children.Add(_countdown); recording.Children.Add(countdown);
        _captureState.FontSize = 19; _captureState.FontWeight = FontWeight.SemiBold;
        _captureState.TextWrapping = TextWrapping.Wrap; _captureState.Text = "准备就绪";
        recording.Children.Add(_captureState);
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 8, RowSpacing = 8 };
        foreach (var button in new[] { _record, _stop, _pause, _discardRecording })
        {
            button.Height = button.MinHeight = 40; button.MinWidth = 0; button.Padding = new Thickness(4, 4);
            button.FontSize = 12; button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center; button.VerticalContentAlignment = VerticalAlignment.Center;
        }
        _discardRecording.Background = new SolidColorBrush(Color.Parse("#B83232"));
        _discardRecording.Foreground = Brushes.White;
        _discardRecording.BorderBrush = new SolidColorBrush(Color.Parse("#B83232"));
        actions.Children.Add(_record);
        Grid.SetColumn(_stop, 1); actions.Children.Add(_stop);
        Grid.SetRow(_pause, 1); actions.Children.Add(_pause);
        Grid.SetRow(_discardRecording, 1); Grid.SetColumn(_discardRecording, 1); actions.Children.Add(_discardRecording);
        recording.Children.Add(actions);
        ToolTip.SetTip(_doubleClickDiscard, "勾选后，录制区的放弃按钮需要双击；时间轴上的放弃按钮和快捷键不受影响。本选项在当前页面有效。");
        recording.Children.Add(_doubleClickDiscard);
        _mark = Button("添加标记", async () => await _vm.Client.CallAsync("capture_mark", new JsonObject { ["label"] = "阶段标记" }));
        recording.Children.Add(_mark); recording.Children.Add(_captureHint);
        recording.Children.Add(new Separator());
        recording.Children.Add(new TextBlock { Text = "F8  暂停 / 继续\nF9  停止录制\nF10  停止并保存\n\n单击继续后有3秒切回游戏。停止后可在时间轴编辑，首次保存时再命名。放弃本次录制会直接丢弃，不保存草稿。", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .65 });
        _recordingExpander = new Expander { Header = "录制脚本", Content = recording, IsExpanded = true,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var captureCard = Card(_recordingExpander); captureCard.Padding = new Thickness(12); captureCard.VerticalAlignment = VerticalAlignment.Top;
        var captureScroll = new ScrollViewer { Content = captureCard, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(captureScroll, 2); layout.Children.Add(captureScroll);
        if (_exampleOnly)
        {
            SetUpExampleLayout(layout, library, captureScroll);
            return layout;
        }
        var narrow = false;
        layout.SizeChanged += (_, _) =>
        {
            var next = layout.Bounds.Width < 900;
            captureScroll.MaxHeight = next ? Math.Max(120, layout.Bounds.Height - 54) : double.PositiveInfinity;
            if (next == narrow) return;
            narrow = next;
            _libraryNarrow = narrow;
            layout.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,12,300");
            layout.RowDefinitions = new RowDefinitions(narrow ? "Auto,*" : "*");
            layout.RowSpacing = narrow ? 8 : 0;
            Grid.SetRow(library, narrow ? 1 : 0); Grid.SetColumn(captureScroll, narrow ? 0 : 2);
            _recordingExpander.IsExpanded = !narrow || _vm.Capturing;
        };
        return layout;
    }

    private Control BuildLibraryPane(ListBox list, TextBox search, bool compact)
    {
        var pane = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 8 };
        if (compact)
            pane.Children.Add(new TextBlock { Text = "脚本库", FontWeight = FontWeight.SemiBold, FontSize = 15 });
        else
        {
            _deleteFile = Button("删除", async () =>
            {
                if (_library.SelectedItem is JsonNode group && IsLibraryGroup(group)) { if (group["kind"]!.GetValue<string>() == "folder") await DeleteFolderAsync(group); }
                else if (CurrentLibraryItem is JsonNode item) await DeleteLibraryFileAsync(item);
            });
            var rename = Button("重命名…", async () =>
            {
                if (_library.SelectedItem is JsonNode group && IsLibraryGroup(group)) { if (group["kind"]!.GetValue<string>() == "folder") await RenameFolderAsync(group); }
                else if (CurrentLibraryItem is JsonNode item) await RenameLibraryFileAsync(item);
            });
            _documentActions.Add(rename);
            var tools = Wrap(Button("新建", NewScriptAsync), Button("新建文件夹", CreateFolderAsync, allowDuringTask: true), Button("导入…", ImportAsync), rename, _deleteFile, Button("刷新", RefreshLibraryAsync, allowDuringTask: true), _libraryCount);
            foreach (var button in tools.Children.OfType<Button>()) { button.Padding = new Thickness(10, 6); button.MinHeight = 32; }
            if (_exampleOnly) tools.SizeChanged += (_, _) =>
            {
                foreach (var button in tools.Children.OfType<Button>())
                {
                    button.Padding = tools.Bounds.Width < 320 ? new Thickness(4) : new Thickness(10, 6);
                    button.FontSize = tools.Bounds.Width < 320 ? 12 : 14;
                }
            };
            _libraryCount.VerticalAlignment = VerticalAlignment.Center; _libraryCount.Opacity = .6; _libraryCount.FontSize = 12;
            BuildBindingTarget();
            var commands = new StackPanel { Spacing = 5 };
            if (_exampleOnly) commands.IsHitTestVisible = false;
            commands.Children.Add(tools);
            commands.Children.Add(_bindingTarget);
            pane.Children.Add(commands);
        }
        Grid.SetRow(search, 1); pane.Children.Add(search);
        list.MinHeight = 0; list.ClipToBounds = true;
        list.ItemTemplate = new FuncDataTemplate<JsonNode>((item, _) => item == null ? new TextBlock() :
            IsLibraryGroup(item) ? BuildFolderRow(item, compact) : BuildLibraryRow(item, compact));
        Grid.SetRow(list, 2); pane.Children.Add(list);
        list.DoubleTapped += async (_, _) => { if (list.SelectedItem is JsonNode item && !IsLibraryGroup(item)) await Run(async () => await OpenLibraryFileAsync(item, true)); };
        return pane;
    }

    private Control BuildLibraryRow(JsonNode item, bool compact)
    {
        var row = new Grid { Name = "LibraryScriptRow", Background = Brushes.Transparent,
            ColumnDefinitions = new ColumnDefinitions(compact ? "*" : "*,160,Auto,Auto"), ColumnSpacing = 8,
            Margin = new Thickness(item["folder_id"] != null ? 25 : 5, 6, 5, 6), MinHeight = 42 };
        var info = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = item["name"]?.GetValue<string>(), FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var duration = (item["duration_ms"]?.GetValue<double>() ?? 0) / 1000;
        var example = item["default_id"]?.GetValue<string>() == "00000000-0000-4000-8000-000000000001"
                      && item["name"]?.GetValue<string>() == "示例-移动与攻击";
        var detail = _exampleOnly ? "仅供演示，不能刷关" : example ? "教学示例 · 仅供演示" : $"{duration:0.#} 秒 · {item["event_count"]} 个事件"
            + (item["is_default"]?.GetValue<bool>() == true ? " · 默认脚本" : "");
        info.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = example ? .85 : .6,
            TextTrimming = TextTrimming.CharacterEllipsis });
        var error = item["error"]?.GetValue<string>();
        ToolTip.SetTip(info, string.IsNullOrEmpty(error) ? item["description"]?.GetValue<string>() : error);
        row.Children.Add(info);
        if (!_exampleOnly) WireScriptDrag(row, item, compact);
        if (compact) return row;
        var associations = item["bindings"]?.AsArray() ?? new JsonArray();
        var bind = Button(associations.Count == 0 ? "绑定任务…" : associations.Count == 1 ? associations[0]!["label"]!.GetValue<string>() : $"已绑定 {associations.Count} 个任务", () => Task.CompletedTask);
        bind.Name = "ScriptTaskBinding";
        bind.Content = new TextBlock { Text = bind.Content?.ToString(), TextTrimming = TextTrimming.CharacterEllipsis };
        if (_exampleOnly) bind.Click += (_, _) => OpenExampleBinding(bind);
        else bind.Click += async (_, _) => await Run(async () => await ShowBindingFlyoutAsync(item, bind));
        ToolTip.SetTip(bind, associations.Count == 0 ? "选择使用这份脚本的任务" : string.Join("\n", associations.Select(value => value?["label"]?.GetValue<string>())) + "\n单击修改绑定");
        bind.Padding = new Thickness(8, 5); bind.MinHeight = 30; bind.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(bind, 1); row.Children.Add(bind);
        var edit = Button("编辑", async () => await OpenLibraryFileAsync(item, true));
        edit.Padding = new Thickness(8, 5); edit.MinHeight = 30; edit.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(edit, 2); row.Children.Add(edit);
        var more = new Button { Content = "⋯", Padding = new Thickness(7, 4), MinHeight = 30, VerticalAlignment = VerticalAlignment.Center };
        if (_exampleOnly)
        {
            Grid.SetColumn(more, 3); row.Children.Add(more);
            ConfigureExampleRow(row, info, bind, edit, more);
            return row;
        }
        ToolTip.SetTip(more, "更多操作");
        var menu = new MenuFlyout();
        foreach (var action in new (string Label, Func<Task> Run)[] {
            ("重命名…", () => RenameLibraryFileAsync(item)),
            ("复制脚本…", () => DuplicateLibraryFileAsync(item)),
            ("导出…", async () => { if (await OpenLibraryFileAsync(item, false)) await ExportAsync(); }),
            ("删除…", () => DeleteLibraryFileAsync(item)) })
        {
            var menuItem = new MenuItem { Header = action.Label };
            menuItem.Click += async (_, _) => await Run(action.Run); menu.Items.Add(menuItem);
        }
        more.Flyout = menu; Grid.SetColumn(more, 3); row.Children.Add(more);
        return row;
    }

    private void WireLibrarySelection(ListBox list) => list.SelectionChanged += async (_, _) =>
    {
        if (!_sync && list.SelectedItem is JsonNode item && !IsLibraryGroup(item))
            await Run(async () => await OpenLibraryFileAsync(item, ReferenceEquals(list, _editorLibrary)));
    };

    private async Task<bool> OpenLibraryFileAsync(JsonNode item, bool edit)
    {
        _selectedLibraryGroup = null;
        if (item["folder_id"]?.GetValue<string>() is { } folder) _expandedFolders.Add(folder);
        var file = item["file"]!.GetValue<string>();
        if (file != _vm.File)
        {
            if (!await EnsureSavedAsync()) { FilterLibrary(); return false; }
            await _vm.ChangeAsync("load", new JsonObject { ["file"] = file });
        }
        if (edit) _tabs.SelectedIndex = 1;
        FilterLibrary();
        _status.Text = "已打开“" + _vm.Name + "”。修改后按 Ctrl+S 保存。";
        return true;
    }

    private async Task RefreshLibraryAsync()
    {
        var result = await _vm.Client.CallAsync("list", new JsonObject { ["view"] = "editor" });
        _files = result["items"]!.AsArray(); _availableTasks = result["tasks"]?.AsArray() ?? new JsonArray();
        _folders = result["folders"]?.AsArray() ?? new JsonArray();
        _folderRevision = result["folder_revision"]?.GetValue<string>();
        _bindingRevision = result["binding_revision"]?.GetValue<string>();
        if (result["binding_errors"] is JsonObject errors && errors.Count > 0)
            _status.Text = string.Join("；", errors.Select(error => error.Value?.GetValue<string>()).Where(error => !string.IsNullOrEmpty(error)).Distinct());
        else if (MaaProcessor.Processors.Any(p => p.IsTaskRunActive)) _status.Text = RunningHint;
        RefreshLibraryRows();
    }

    private bool UpdateSavedRow(string? originalFile)
    {
        if (_vm.File is not { } file || file != originalFile || !_byFile.TryGetValue(file, out var previous)
            || _vm.Document?["saved_item"] is not JsonObject saved || saved["file"]?.GetValue<string>() != file)
            return false;

        // Keep folder, default-template and binding metadata from the last consistent catalog.
        var updated = previous.DeepClone().AsObject();
        foreach (var (key, value) in saved) updated[key] = value?.DeepClone();
        _files.Remove(previous);
        _files.Insert(0, updated);
        RefreshLibraryRows();
        return true;
    }

    private void RefreshLibraryRows()
    {
        IndexLibrary();
        if (TopLevel.GetTopLevel(this) is { } top)
            StudioBindingIndex.For(top).Refresh(_availableTasks, _byFile, _bindingRevision != null);
        UpdateBindingTarget();
        var old = _sync;
        _sync = true;
        try
        {
            _editorPicker.ItemsSource = _files.Where(item => item != null).ToList();
            _libraryCount.Text = $"{_files.Count} 个脚本";
        }
        finally { _sync = old; }
        FilterLibrary();
    }

    private readonly DispatcherTimer _libraryDelay = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly DispatcherTimer _editorDelay = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private bool _attached;

    private void WireFilter(TextBox query, ListBox list, DispatcherTimer delay)
    {
        query.TextChanged += (_, _) =>
        {
            delay.Stop();
            if (_attached) delay.Start();
        };
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (_attached) PopulateLibrary(list, query.Text?.Trim() ?? "");
        };
    }

    private void PopulateLibrary(ListBox list, string query)
    {
        var old = _sync;
        _sync = true;
        try
        {
            var rows = LibraryRows(query);
            list.ItemsSource = rows;
            list.SelectedItem = _selectedLibraryGroup == null
                ? rows.FirstOrDefault(item => item?["file"]?.GetValue<string>() == _vm.File && !IsLibraryGroup(item!))
                : rows.FirstOrDefault(item => item != null && IsLibraryGroup(item)
                    && (item["id"]?.GetValue<string>() ?? "") == _selectedLibraryGroup);
        }
        finally { _sync = old; }
    }

    private void FilterLibrary()
    {
        _libraryDelay.Stop(); _editorDelay.Stop();
        PopulateLibrary(_library, _search.Text?.Trim() ?? "");
        PopulateLibrary(_editorLibrary, _editorSearch.Text?.Trim() ?? "");
        var old = _sync;
        _sync = true;
        try { _editorPicker.SelectedItem = CurrentLibraryItem; }
        finally { _sync = old; }
    }

    private async Task ShowBindingFlyoutAsync(JsonNode item, Button anchor)
    {
        var filename = item["file"]!.GetValue<string>();
        if (_vm.File == filename && !await EnsureSavedAsync()) return;
        var file = _files.FirstOrDefault(value => value?["file"]?.GetValue<string>() == filename);
        if (file == null || _bindingRevision == null || file["revision"] == null)
        {
            _status.Text = "无法读取脚本或绑定版本，请检查文件并刷新脚本库。";
            return;
        }
        var revision = _bindingRevision;
        var (content, popup) = CreateBindingFlyout(anchor, _availableTasks, filename, file["can_bind"]?.GetValue<bool>() == true);
        if (_focusedTask is { } task) content.FilterByTask(task.Entry);
        var apply = Button("确定", async () =>
        {
            await _vm.Client.CallAsync("set_file_bindings", new JsonObject { ["file"] = filename,
                ["revision"] = file["revision"]!.DeepClone(), ["binding_revision"] = revision,
                ["catalog_ids"] = content.Choices.Ids, ["tasks"] = content.Choices.Serialize() });
            popup.Hide();
            ClearBindingTarget();
            await RefreshLibraryAsync();
            _status.Text = "已更新“" + file["name"] + "”的任务绑定。";
        }, true);
        content.Children.Add(Wrap(apply, Button("取消", async () => { popup.Hide(); await Task.CompletedTask; })));
        popup.ShowAt(TopLevel.GetTopLevel(anchor) != null ? anchor : _library);
    }

    private static (TaskBindingPicker Picker, Flyout Popup) CreateBindingFlyout(Control anchor, JsonArray tasks,
        string filename, bool canBind, bool exampleOnly = false)
    {
        var size = TopLevel.GetTopLevel(anchor)?.ClientSize ?? new Size(450, 740);
        var picker = new TaskBindingPicker(tasks, filename, canBind, exampleOnly ? 66 : Math.Clamp(size.Height - 360, 106, 300),
            compactExample: exampleOnly && (size.Height < 540 || size.Width < 420))
        {
            Width = Math.Clamp(size.Width - 84, 220, 376)
        };
        var popup = new Flyout { Content = Card(new ScrollViewer { Content = picker,
            MaxHeight = Math.Max(218, size.Height - 84),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }),
            Placement = PlacementMode.RightEdgeAlignedTop };
        return (picker, popup);
    }

    private async Task NewScriptAsync()
    {
        if (!await EnsureSavedAsync()) return;
        await _vm.ChangeAsync("new"); _tabs.SelectedIndex = 1; BeginInsert();
        _status.Text = "已新建脚本。添加操作后保存，保存时输入名称。";
    }

    private async Task DuplicateLibraryFileAsync(JsonNode item)
    {
        if (_vm.File == item["file"]!.GetValue<string>() && !await EnsureSavedAsync()) return;
        var name = await AskNameAsync("复制脚本", item["name"]!.GetValue<string>() + "-副本");
        if (name == null) return;
        var fresh = _files.First(value => value?["file"]?.GetValue<string>() == item["file"]!.GetValue<string>())!;
        await _vm.Client.CallAsync("duplicate_file", new JsonObject { ["file"] = fresh["file"]!.DeepClone(), ["revision"] = fresh["revision"]!.DeepClone(), ["name"] = name });
        await RefreshLibraryAsync(); _status.Text = "已创建“" + name + "”的独立副本。";
    }

    private async Task RenameLibraryFileAsync(JsonNode item)
    {
        var filename = item["file"]!.GetValue<string>();
        if (_vm.File == filename && !await EnsureSavedAsync()) return;
        var name = await AskNameAsync("重命名脚本", item["name"]!.GetValue<string>(), filename);
        if (name == null) return;
        var fresh = _files.First(value => value?["file"]?.GetValue<string>() == filename)!;
        var result = await _vm.Client.CallAsync("rename_file", new JsonObject { ["file"] = filename,
            ["revision"] = fresh["revision"]!.DeepClone(), ["name"] = name });
        if (_vm.File == filename) _vm.Apply(result["document"]!, replaceDocument: false);
        await RefreshLibraryAsync(); _status.Text = "已重命名为“" + name + "”，原有任务绑定已保留。";
    }

    private async Task DeleteLibraryFileAsync(JsonNode item)
    {
        var filename = item["file"]!.GetValue<string>();
        var count = item["bindings"]?.AsArray().Count ?? 0;
        var message = "删除“" + item["name"] + "”？" + (count > 0 ? $"同时解除 {count} 个任务的绑定。" : "") + "\n文件会移入脚本库的 .trash 目录。";
        if (_vm.File == filename && HasChanges) message += "当前未保存的修改也会被放弃。";
        if (!await ConfirmDeleteAsync(message)) return;
        var current = _vm.File == filename;
        if (current && HasChanges) await _vm.ChangeAsync("discard");
        var result = await _vm.Client.CallAsync("delete_file", new JsonObject { ["file"] = filename, ["revision"] = item["revision"]!.DeepClone() });
        if (current) _vm.Apply(result["document"]!);
        await RefreshLibraryAsync(); _status.Text = "已删除脚本，恢复副本位于 recordings/.trash。";
    }
}
