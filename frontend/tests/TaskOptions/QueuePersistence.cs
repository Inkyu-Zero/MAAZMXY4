using System.Collections.ObjectModel;
using System.Reflection;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Pages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal static partial class Program
{
    private static void VerifyQueuePersistence()
    {
        var id = FixtureId();
        var config = new InstanceConfiguration(id);
        var processor = Empty<MaaProcessor>();
        Set(processor, "<InstanceConfiguration>k__BackingField", config);
        Set(processor, "<InstanceId>k__BackingField", id);
        var vm = Empty<TaskQueueViewModel>();
        Set(vm, "_processorField", processor);
        var rows = new ObservableCollection<DragItemViewModel>();
        Set(vm, "_taskItemViewModels", rows);
        var file = config.GetConfigFilePath();
        var key = ConfigurationKeys.TaskItems;
        config.SetValue("fixture", "present");
        const string fixture = """
            {"name":"主线","entry":"Mainline_063","future":{"a":1},"default_check":false,"option":[
                {"name":"挂机模式","index":0,"experimental":true,
                 "sub_options":[{"name":"失败重试设置","data":{"失败重试次数":"3"},"future_value":"held"}]}]}
            """;
        var model = JsonConvert.DeserializeObject<MaaInterface.MaaInterfaceTask>(fixture)!;
        var resource = new DragItemViewModel(new MaaInterface.MaaInterfaceResource { Name = "test-resource" });
        rows.Add(resource);
        for (int i = 0; i < 31; i++) rows.Add(new DragItemViewModel(model.Clone()) { OwnerViewModel = vm });
        var handlers = (Delegate?)typeof(LanguageHelper).GetField("LanguageChanged", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        Check(!handlers!.GetInvocationList().Any(h => h.Target is DragItemViewModel or MaaInterface.MaaInterfaceTask),
            "Language events must not strongly retain rows or cloned tasks");
        var batch = typeof(TaskQueueViewModel).GetMethod("SetQueueChecked", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var changes = 0;
        bool intermediateWrite = false;
        foreach (var row in rows)
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(row.IsCheckedWithNull)) return;
                changes++;
                if (changes <= 31 && JObject.Parse(File.ReadAllText(file)).ContainsKey(key)) intermediateWrite = true;
            };
        batch.Invoke(vm, [true]);
        var contents = JObject.Parse(File.ReadAllText(file));
        var tasks = contents[key]!.ToList();
        Check(!intermediateWrite && changes == 31 && tasks.Count == 31 && tasks.All(t => (bool)t["default_check"]!)
            && resource.IsChecked, "One selection snapshot after all changes, excluding resource rows");
        Check(tasks[0]["future"]!["a"]!.ToString() == "1" && (bool)tasks[0]["option"]![0]!["experimental"]!
            && tasks[0]["option"]![0]!["sub_options"]![0]!["future_value"]!.ToString() == "held", "Unknown fields must survive");
        var stamp = File.GetLastWriteTimeUtc(file);
        using (var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            batch.Invoke(vm, [true]);
            Check(!vm.HasQueueSaveError && changes == 31 && File.GetLastWriteTimeUtc(file) == stamp, "Unchanged selection is inert");
            batch.Invoke(vm, [false]);
            Check(vm.HasQueueSaveError && !rows[1].IsChecked && resource.IsChecked
                && (bool)JObject.Parse(File.ReadAllText(file))[key]![0]!["default_check"]!, "Failed batch retains draft only");
        }
        vm.RetryQueueSaveCommand.Execute(null);
        Check(!vm.HasQueueSaveError && JObject.Parse(File.ReadAllText(file))[key]!.All(t => !(bool)t["default_check"]!),
            "Retry publishes the current queue after unlock");
        rows[2].IsCheckedWithNull = null;
        var saved = JObject.Parse(File.ReadAllText(file));
        Check(rows[2].IsChecked && saved[key]![1]!["default_check"]!.Type == JTokenType.Null, "Tri-state is preserved");
        var existing = saved.ToString();
        var unused = rows[2].Clone();
        unused.IsChecked = false;
        Check(JObject.Parse(File.ReadAllText(file)).ToString() == existing, "Detached clones must not write the queue");
        VerifyEmptyQueueAndRecovery(vm, config, rows, file);
        Console.WriteLine("PASS queue: 31 changes, no intermediate snapshots, resource and unknown fields, retry, tri-state, weak language events.");
    }

    private static void VerifyEmptyQueueAndRecovery(TaskQueueViewModel vm, InstanceConfiguration config,
        ObservableCollection<DragItemViewModel> rows, string file)
    {
        Set(vm, "_currentResources", new ObservableCollection<MaaInterface.MaaInterfaceResource>());
        var normal = new MaaInterface.MaaInterfaceTask { Name = "Normal", Entry = "Normal" };
        var manual = new MaaInterface.MaaInterfaceTask { Name = "Manual", Entry = "Manual", DefaultAdd = false };
        var definitions = new List<MaaInterface.MaaInterfaceTask> { normal, manual };
        var loader = new TaskLoader(new MaaInterface { Task = definitions }, vm);
        var available = new ObservableCollection<DragItemViewModel>();
        bool first = false;
        void Load() => loader.LoadTasks(definitions, available, ref first);
        config.SetValues(new()
        {
            [ConfigurationKeys.TaskItems] = new List<MaaInterface.MaaInterfaceTask>(),
            [ConfigurationKeys.CurrentTasks] = new List<string> { "Normal<|||>Normal" },
            [ConfigurationKeys.InstancePresetKey] = ""
        });
        Load();
        Check(available.Count == 2 && rows.Count == 0, "An explicitly empty queue stays empty, with both tasks in the add dialog");
        config.SetValue(ConfigurationKeys.CurrentTasks, new List<string>());
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Load();
            Check(vm.HasQueueSaveError && rows.Count == 1 && rows[0].InterfaceItem?.Name == "Normal"
                && !JObject.Parse(File.ReadAllText(file))[ConfigurationKeys.CurrentTasks]!.Any(), "Failed refresh must keep both drafts");
        }
        vm.RetryQueueSaveCommand.Execute(null);
        var saved = JObject.Parse(File.ReadAllText(file));
        Check(!vm.HasQueueSaveError && saved[ConfigurationKeys.CurrentTasks]!.Single()!.ToString() == "Normal<|||>Normal"
            && saved[ConfigurationKeys.TaskItems]!.Single()!["entry"]!.ToString() == "Normal", "Retry publishes rows and history together");
        foreach (var malformed in new[] { """{"TaskItems":"not a list"}""", """{"CurrentTasks":[null]}""" })
        {
            File.WriteAllText(file, malformed);
            config.ReloadFromDisk();
            Load();
            vm.RetryQueueSaveCommand.Execute(null);
            Check(vm.HasQueueSaveError && File.ReadAllText(file) == malformed, "Malformed queues cannot be silently replaced by defaults");
        }
    }
}
