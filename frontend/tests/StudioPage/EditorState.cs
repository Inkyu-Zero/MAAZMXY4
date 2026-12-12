using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using MFAAvalonia.Controls;
using MFAAvalonia.Views.Pages;

internal static partial class Program
{
    private static JsonNode Sheet(string? file = "user.json", bool dirty = false, int count = 5)
    {
        var items = new JsonArray();
        for (int i = 0; i < count; ++i) items.Add(Operation(i.ToString(), 65 + i % 5, 500 + 100 * i, 60).Data);
        return new JsonObject { ["file"] = file, ["name"] = file ?? "未命名", ["duration_ms"] = 10000.0,
            ["operations"] = items, ["dirty"] = dirty };
    }

    private static void EditorStateSeparateFiles()
    {
        var (window, view, model) = Open(false);
        try
        {
            model.Client.Handler = (method, args) => method switch
            {
                "load" => Task.FromResult(Sheet(args!["file"]!.GetValue<string>())),
                "new" => Task.FromResult(Sheet(null)),
                "delete_many" => Task.FromResult(Sheet("default.json", true)),
                _ => null
            };
            model.Apply(Sheet());
            Field<TabControl>(view, "_tabs").SelectedIndex = 1;
            var timeline = Field<ScriptTimeline>(view, "_timeline");
            var picker = Field<ComboBox>(view, "_editorPicker");
            var list = Field<ListBox>(view, "_events");
            window.Width = 940; Draw(window);
            timeline.SetSelection(["0", "1"], true);
            timeline.SetCursor(2400);
            Check(list.SelectedItems?.Count == 2, "Selection fixture not established");
            picker.SelectedItem = picker.Items.OfType<JsonNode>().Single(i => i["file"]!.ToString() == "default.json");
            Draw(window);
            Check(model.File == "default.json" && timeline.SelectedIds.Count == 0
                && timeline.CursorMs == 0 && list.SelectedItems?.Count == 0, "Copied IDs must not carry a selection across files");
            timeline.Focus(); window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Check(!model.Client.Calls.Contains("delete_many"), "Delete was sent to the copy without a selection");
            model.ChangeAsync("new").GetAwaiter().GetResult();
            timeline.SetSelection(["1"], true);
            model.ChangeAsync("new").GetAwaiter().GetResult();
            Check(timeline.SelectedIds.Count == 0, "Two unnamed drafts are distinct documents");
        }
        finally { Close(window, model); }
    }

    private static void EditorStatePendingDuration()
    {
        var (window, view, model) = Open(false);
        try
        {
            model.Apply(Sheet());
            Field<TabControl>(view, "_tabs").SelectedIndex = 1;
            var timeline = Field<ScriptTimeline>(view, "_timeline");
            var duration = Field<NumericUpDown>(view, "_scriptDuration");
            var moved = Sheet(dirty: true);
            moved["operations"]![0]!["start_ms"] = 510.0;
            model.Client.BatchSnapshot = moved; Draw(window);
            timeline.SetSelection(["0"], true);
            duration.Text = "32.500";
            Check(Field<TextBlock>(view, "_summary").Text!.Contains("待应用"), "Unsaved duration must not appear saved");
            timeline.Focus(); window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Draw(window);
            Check(model.Operations[0].Start == 510 && duration.Value == 32.5m && model.Duration == 10000,
                "A same-document move must not overwrite the pending duration");
            Check(!model.Client.Calls.Contains("set_duration"), "Move must not silently apply a draft");
            Click(Find(window, "保存"));
            Check(model.Client.DurationRequest == 32500 && model.Client.Calls.Count(x => x == "set_duration") == 1,
                "A saved draft duration must be applied exactly once");
        }
        finally { Close(window, model); }
    }

    private static void EditorStateBusySave()
    {
        var (window, view, model) = Open(false);
        try
        {
            Field<TabControl>(view, "_tabs").SelectedIndex = 1;
            var timeline = Field<ScriptTimeline>(view, "_timeline");
            foreach (var mode in new[] { "success", "failure", "switch", "detached" })
            {
                model.Apply(Sheet()); Draw(window);
                var pending = new TaskCompletionSource<JsonNode>();
                model.Client.Handler = (method, args) => method switch
                {
                    "move_many" => pending.Task,
                    "save" => Task.FromResult(Sheet()),
                    _ => null
                };
                model.Client.Calls.Clear();
                timeline.SetSelection(["0"], true);
                timeline.Focus();
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                Check(model.Client.Calls.Contains("move_many") && Field<bool>(view, "_busy"), "Expected an in-flight move");
                window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
                window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
                Check(!model.Client.Calls.Contains("save"), "Save must not race the pending operation");
                if (mode == "switch") model.Apply(Sheet("default.json"));
                if (mode == "detached") window.Content = null;
                if (mode == "failure") pending.SetException(new InvalidOperationException("模拟移动失败"));
                else pending.SetResult(Sheet(dirty: true));
                Dispatcher.UIThread.RunJobs();
                Check(model.Client.Calls.Count(x => x == "save") == (mode == "success" ? 1 : 0),
                    "Coalesced save must only follow a successful edit of the same document: " + mode);
                if (mode == "switch") Check(model.File == "default.json", "Late response overwrote a different file");
                if (mode == "detached") window.Content = view;
            }
        }
        finally { Close(window, model); }
    }

    private static void EditorStateBatchNotification()
    {
        var (window, view, model) = Open(false);
        try
        {
            model.Apply(Sheet(count: 80));
            Field<TabControl>(view, "_tabs").SelectedIndex = 1;
            var timeline = Field<ScriptTimeline>(view, "_timeline");
            var list = Field<ListBox>(view, "_events");
            int changes = 0;
            list.SelectionChanged += (_, _) => changes++;
            Draw(window); timeline.Focus();
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            Check(changes == 1 && timeline.SelectedIds.Count == 80 && list.SelectedItems?.Count == 80,
                "Ctrl+A must notify once");
            changes = 0;
            var subset = model.Operations.Where((_, i) => i % 3 == 0).Select(item => item.Id).ToArray();
            timeline.SetSelection(subset, true);
            Check(changes == 1 && list.SelectedItems?.Count == subset.Length && subset.ToHashSet().SetEquals(timeline.SelectedIds),
                "Partial selections must match the timeline and notify once");
        }
        finally { Close(window, model); }
    }

    private static void EditorStateSavedRowAndFallback()
    {
        var (window, view, model) = Open(false);
        try
        {
            model.Apply(Sheet(dirty: true));
            var files = Field<JsonArray>(view, "_files");
            var user = files.Single(f => f!["file"]!.ToString() == "user.json")!;
            user["bindings"] = new JsonArray(new JsonObject { ["id"] = "task", ["label"] = "One", ["mode"] = "pipeline" });
            user["folder_id"] = "group";
            var response = Sheet();
            response["saved_item"] = new JsonObject { ["file"] = "user.json", ["revision"] = "saved",
                ["event_count"] = 10, ["name"] = "Updated", ["duration_ms"] = 10000.0 };
            model.Client.Handler = (method, args) =>
            {
                if (method != "save") return null;
                Check(args?["view"]?.ToString() == "editor", "Expected compact response negotiation");
                return Task.FromResult(response.DeepClone());
            };
            model.Client.Calls.Clear();
            Click(Find(window, "保存"));
            var updated = Field<JsonArray>(view, "_files").First()!;
            Check(!model.Client.Calls.Contains("list") && updated["revision"]!.ToString() == "saved"
                && updated["folder_id"]!.ToString() == "group" && updated["bindings"]!.AsArray().Count == 1,
                "Ordinary save must update the revision without a library scan or lost metadata");
            model.Client.Handler = (method, _) => method == "save" ? Task.FromResult(Sheet()) : null;
            model.Client.FailLists = 1;
            Click(Find(window, "保存"));
            var status = Field<TextBlock>(view, "_status").Text;
            Check(!model.Dirty && model.Client.Calls.Count(x => x == "list") == 1
                && status!.Contains("已保存") && status.Contains("刷新"), "Legacy save and failed list refresh are independent results");
        }
        finally { Close(window, model); }
    }

    private static void BindingNamesAndStatus()
    {
        var tasks = JsonNode.Parse("""
          [{"id":"a","name":"主线（天禄金山）","label":"六欲魔天 · 天禄金山","entry":"Mainline_063","groups":["六欲魔天"],
            "modes":["pipeline","replace"],"requires_binding":true},
           {"id":"b","name":"竞技场","label":"竞技场","entry":"Arena","modes":["pipeline","replace"],
            "binding":{"file":"user.json","mode":"pipeline"}},
           {"id":"c","name":"答题","label":"答题","entry":"生存大冒险_入口","modes":["replace"],
            "binding":{"file":"user.json","mode":"replace"}},
           {"id":"d","name":"原生","label":"原生","entry":"Native","modes":["replace"],"requires_binding":false}]
          """)!.AsArray();
        var picker = new TaskBindingPicker(tasks, "user.json", true, 220);
        var window = new Window { Width = 326, Height = 525, Content = picker };
        window.Show();
        try
        {
            var index = StudioBindingIndex.For(window);
            var files = new Dictionary<string, JsonNode> { ["user.json"] = new JsonObject { ["can_bind"] = true } };
            index.Refresh(tasks, files, true);
            Check(index.Find("主线（天禄金山）", "Mainline_063")?.Label == "需绑定"
                && index.Find("竞技场", "Arena")?.Label == "替换回放"
                && index.Find("原生", "Native")?.Label == "原流程", "Capabilities and requirements must be independent");
            var main = picker.Choices.Filter("天禄金山", null, false).Single();
            foreach (var term in new[] { "主线（天禄金山）", "MAINLINE_063", "主线关卡", "六欲魔天" })
                Check(picker.Choices.Filter(term, null, false).Single() == main, "Missing binding search term " + term);
            picker.Choices.Set(main, true, "pipeline");
            picker.Choices.Set(picker.Choices.Filter("Arena", null, false).Single(), true, "replace");
            picker.Choices.Set(picker.Choices.Filter("答题", null, false).Single(), false, "replace");
            picker.FilterByTask("Mainline_063");
            Draw(window, "binding-details.png");
            var text = Field<TextBlock>(picker, "_summary").Text!;
            Check(text.Contains("2 项变更被筛选隐藏") && text.Contains("更改方式 · 竞技场")
                && text.Contains("解除 · 答题") && text.Contains("新增 · 六欲魔天"), "All changes must remain reviewable");
            files.Clear(); index.Refresh(tasks, files, true);
            Check(index.Find("竞技场", "Arena")?.Invalid == true, "Missing binding warning");
            index.Refresh(tasks, files, false);
            Check(index.Find("竞技场", "Arena") == null, "Invalid catalog must clear the display snapshot");
        }
        finally { window.Close(); }
        var (owner, view, model) = Open(false);
        try
        {
            model.Apply(Sheet(dirty: true));
            var before = model.Client.Calls.Count;
            Check(view.FocusBinding("主线（天禄金山）", "Mainline_063"), "Allow explicit queue shortcut");
            owner.Width = 640; owner.Height = 600; Draw(owner, "binding-target.png");
            Check(Field<Grid>(view, "_bindingTarget").IsVisible && model.Dirty && model.Client.Calls.Count == before,
                "Queue shortcut does not apply, save or load another document");
        }
        finally { Close(owner, model); }
    }
}
