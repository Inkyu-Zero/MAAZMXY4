using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Services;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Views.UserControls;
using Newtonsoft.Json.Linq;

internal static partial class Program
{
    private static string FixtureId() => $"headless-{Guid.NewGuid():N}";

    private static void VerifyInstanceWrites()
    {
        var dir = Path.GetFullPath(AppPaths.InstancesDirectory);
        Check(dir.StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase),
            "Test configuration must be under the isolated test bin");
        var id = FixtureId();
        var config = new InstanceConfiguration(id);
        var file = config.GetConfigFilePath();
        config.SetValues(new() { ["other"] = "before", ["field"] = "1" });
        var stale = new InstanceConfiguration(id);
        config.SetValue("other", "newer");
        stale.SetValue("field", "2");
        JObject Read() => JObject.Parse(File.ReadAllText(file));
        Check(Read()["other"]!.ToString() == "newer" && Read()["field"]!.ToString() == "2",
            "Disjoint edits from a stale instance must not drop newer fields");
        var saved = File.ReadAllBytes(file);
        stale.SetValue("other", "overwritten after merge");
        Check(File.ReadAllBytes(file).SequenceEqual(saved), "An unrelated commit cannot accept stale settings for another key");
        config.SetValue("field", "stale");
        Check(File.ReadAllBytes(file).SequenceEqual(saved), "Same-key write conflict must preserve newer data");
        config.ReloadFromDisk();
        config.SetValue("field", "3");
        Check(Read()["field"]!.ToString() == "3", "Explicit reload recovers from a conflict");

        InstanceConfiguration unreadable;
        using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            bool denied = false;
            try { File.ReadAllBytes(file); } catch (IOException) { denied = true; }
            Check(denied, "Injected exclusive read lock must actually block the reader");
            unreadable = new InstanceConfiguration(id);
        }
        saved = File.ReadAllBytes(file);
        unreadable.SetValue("new", "unsafe");
        Check(File.ReadAllBytes(file).SequenceEqual(saved), "A failed read must not become a blank document");
        unreadable.ReloadFromDisk();
        unreadable.SetValue("new", "safe");
        Check(Read()["other"]!.ToString() == "newer" && Read()["new"]!.ToString() == "safe",
            "A clean reload enables writing again");

        foreach (var broken in new[] { "{", "null", "[]", "", "{\"field\":1,\"field\":2}" })
        {
            File.WriteAllText(file, broken);
            var damaged = new InstanceConfiguration(id);
            damaged.SetValues(new() { ["new"] = 3 });
            damaged.RemoveValue("field");
            Check(File.ReadAllText(file) == broken, "Invalid instance was overwritten");
        }
        File.WriteAllText(file, "{/*legacy*/\"stamp\":\"2025-01-02T03:04:05Z\",\"future\":{\"flag\":false,\"zero\":0,\"empty\":null},}");
        config.ReloadFromDisk();
        config.SetValue("field", "4");
        Check(Read()["future"]?["empty"]?.Type == JTokenType.Null && File.ReadAllText(file).Contains("2025-01-02T03:04:05Z"),
            "JSONC and unknown fields survive a compatible write");
        var removed = new InstanceConfiguration(id);
        config.DeleteConfigFile();
        removed.SetValue("field", "revive");
        Check(!File.Exists(file), "A stale writer must not recreate a deleted instance");
        Console.WriteLine("PASS instance safety: locks, conflict, merge, damaged JSON, reload and deletion.");
    }

    private static void VerifyProfileAndMigration()
    {
        string root = Path.GetFullPath(AppPaths.ConfigDirectory);
        Check(root.StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase),
            "Profiles must stay in the headless bin");
        var id = FixtureId();
        var file = Path.Combine(root, id + ".json");
        var profile = new MFAConfiguration(id, id, new());
        var load = typeof(MFAConfiguration).GetMethod("LoadStored", BindingFlags.NonPublic | BindingFlags.Instance)!;
        File.WriteAllText(file, """{"setting":"old","future":{"enabled":false,"padding":null}}""");
        load.Invoke(profile, null);
        var scope = profile.Config;
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            profile.SetValue("setting", "new");
        Check(profile.PersistenceError != null && profile.GetValue("setting", "") == "old"
            && JObject.Parse(File.ReadAllText(file))["setting"]!.ToString() == "old", "Preferences must not claim a failed change");
        profile.SetValue("setting", "new");
        Check(profile.PersistenceError == null && ReferenceEquals(scope, profile.Config)
            && JObject.Parse(File.ReadAllText(file))["future"]?["padding"]?.Type == JTokenType.Null, "Preference scope and unknown fields");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            load.Invoke(profile, null);
        var original = File.ReadAllBytes(file);
        profile.SetValue("unrelated", "attempt");
        Check(original.SequenceEqual(File.ReadAllBytes(file)), "Failed reads cannot backfill the profile");
        load.Invoke(profile, null);

        var targetId = FixtureId();
        var target = new InstanceConfiguration(targetId);
        target.SetValue("other", "existing");
        string key = $"Instance.{targetId}.TaskItems";
        profile.SetValue(key, JArray.Parse("""[{"name":"任务","entry":"fixture","unknown":42}]"""));
        var previous = ConfigurationManager.Current;
        var manager = Empty<MaaProcessorManager>();
        Set(manager, "_lock", new object());
        Set(manager, "_instances", new Dictionary<string,MaaProcessor>());
        Set(manager, "_instanceNames", new Dictionary<string,string>());
        var order = new List<string>();
        Set(manager, "_instanceOrder", order);
        void Migrate(string method, params object[] arguments) => typeof(MaaProcessorManager)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, arguments);
        var instanceDir = AppPaths.InstancesDirectory;
        try
        {
            ConfigurationManager.Current = profile;
            var before = File.ReadAllBytes(file);
            using (new FileStream(target.GetConfigFilePath(), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool failed = false;
                try { Migrate("MigrateScopedKeysToFiles", instanceDir); }
                catch (TargetInvocationException error) when (error.InnerException is IOException) { failed = true; }
                Check(failed && before.SequenceEqual(File.ReadAllBytes(file)) && profile.Config.ContainsKey(key),
                    "Failed migration cannot retire a source key");
            }
            Migrate("MigrateScopedKeysToFiles", instanceDir);
            var merged = JObject.Parse(File.ReadAllText(target.GetConfigFilePath()));
            Check(merged["other"]!.ToString() == "existing" && merged["TaskItems"]![0]!["unknown"]!.ToString() == "42"
                && !profile.Config.ContainsKey(key) && !JObject.Parse(File.ReadAllText(file)).ContainsKey(key), "Scoped transfer preserves both sides");
            Migrate("MigrateScopedKeysToFiles", instanceDir);
            Check(!target.TryCopyToNewInstance(FixtureId(), out _), "Stale copy must wait for reload");
            target.ReloadFromDisk();
            var occupied = new InstanceConfiguration(FixtureId());
            occupied.SetValue("foreign", true);
            var existing = File.ReadAllBytes(occupied.GetConfigFilePath());
            Check(!target.TryCopyToNewInstance(Path.GetFileNameWithoutExtension(occupied.GetConfigFilePath()), out _)
                && existing.SequenceEqual(File.ReadAllBytes(occupied.GetConfigFilePath())), "Copy destination must be exclusive");
            var copyId = FixtureId();
            Check(target.TryCopyToNewInstance(copyId, out _) && new InstanceConfiguration(copyId).GetValue("other", "") == "existing",
                "Copy succeeds after reload");

            // Never run a directory-wide migration on an existing profile collection.
            Check(!Directory.EnumerateFiles(root, "mfa_*.json").Any(), "Legacy test needs a clean fixture root");
            var broken = Path.Combine(root, "mfa_" + FixtureId() + ".json");
            var empty = Path.Combine(root, "mfa_" + FixtureId() + ".json");
            var legacy = Path.Combine(root, "mfa_" + FixtureId() + ".json");
            File.WriteAllText(broken, "{");
            File.WriteAllText(empty, "{}");
            File.WriteAllText(legacy, """{"TaskItems":[{"name":"fixture","entry":"T"}],"future":42}""");
            var legacyBytes = File.ReadAllBytes(legacy);
            try
            {
                Migrate("MigrateRemainingConfigs", root, instanceDir);
                Check(File.ReadAllText(broken) == "{" && File.ReadAllText(empty) == "{}" && !File.Exists(legacy)
                    && order.Count == 1 && Directory.EnumerateFiles(Path.Combine(root,".maazmxy4-rollback"),Path.GetFileName(legacy)+".*.legacy")
                        .Any(p => File.ReadAllBytes(p).SequenceEqual(legacyBytes)), "Archive only the valid, transferred source unchanged");
                Migrate("MigrateRemainingConfigs", root, instanceDir);
                Check(order.Count == 1, "Repeating migration must not create another instance");
            }
            finally
            {
                if (File.Exists(broken) && File.ReadAllText(broken) == "{") File.Delete(broken);
                if (File.Exists(empty) && File.ReadAllText(empty) == "{}") File.Delete(empty);
                if (File.Exists(legacy) && File.ReadAllBytes(legacy).SequenceEqual(legacyBytes)) File.Delete(legacy);
            }
        }
        finally { ConfigurationManager.Current = previous; }
        Console.WriteLine("PASS shared preferences and migration: denied write, deferred source retirement, retry, safe copy, archive and idempotence.");
    }

    private static void VerifyManagementWriteFailure()
    {
        const string key = "GameManagement.Options";
        var id = FixtureId();
        var config = new InstanceConfiguration(id);
        var file = config.GetConfigFilePath();
        config.SetValue(key, System.Text.Json.JsonSerializer.Serialize(new GameManagementOptions { SaveSlot = 1 }));
        int DiskSlot() => GameManagementOptions.Parse(new InstanceConfiguration(id).GetValue(key, "{}")).SaveSlot;
        var processor = Empty<MaaProcessor>();
        Set(processor, "<InstanceConfiguration>k__BackingField", config);
        Set(processor, "<InstanceId>k__BackingField", id);
        Set(processor, "<LogItemViewModels>k__BackingField", Activator.CreateInstance(typeof(MaaProcessor).GetProperty("LogItemViewModels")!.PropertyType));
        var vm = Empty<TaskQueueViewModel>();
        Set(vm, "_processorField", processor);
        var view = new GameManagementView { DataContext = vm };
        T Field<T>(string name) => (T)view.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;
        var window = new Window { Content = view, Width = 360, Height = 640 };
        window.Show();
        try
        {
            var service = GameManagementService.For(processor);
            var slot = Field<ComboBox>("_slot");
            var save = Field<List<Button>>("_commands").Single(b => b.Content?.ToString() == "保存账号与存档");
            var draft = Field<TextBlock>("_draftHint");
            var feedback = Field<TextBlock>("_feedback");
            Draw(window);
            slot.SelectedIndex = 1;
            Draw(window);
            void Click()
            {
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            Check(draft.IsVisible && DiskSlot() == 1, "Edited slot should be a draft");
            using (var preventWrite = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool locked = false;
                try { using var attempt = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.Read); }
                catch (IOException) { locked = true; }
                Check(locked, "Injected write lock not active");
                Click();
                Check(service.Options.SaveSlot == 1 && DiskSlot() == 1 && slot.SelectedIndex == 1
                    && draft.IsVisible && feedback.Text!.Contains("保存") && !feedback.Text.Contains("已保存"),
                    "A failed write must retain the draft and the effective slot");
                Draw(window, "slot-write-failed.png");
            }
            Click();
            Check(DiskSlot() == 2 && service.Options.SaveSlot == 2 && !draft.IsVisible, "Unlocked retry must persist");
            Console.WriteLine("PASS management save: refused write keeps effective slot 1 and draft 2, retry commits 2.");
        }
        finally
        {
            window.Close();
            GameManagementService.Release(processor);
            Dispatcher.UIThread.RunJobs();
        }
    }
}
