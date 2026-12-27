using System.Text.Json.Nodes;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Polygon = Avalonia.Controls.Shapes.Polygon;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;
using Avalonia.Threading;
using MFAAvalonia.Configuration;
using MFAAvalonia.Services;
using MFAAvalonia.Views.UserControls;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        try { AppBuilder.Configure<TestApplication>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting(); }
        catch (Exception error) { Console.WriteLine("FAIL headless setup: " + error); return 1; }
        Action[] tests = [ProgressCompatibility, StableResumeAndUnknownFields, MalformedRecordsAndWriteFailure, FreshInstallEvidence,
            ConfigScopeFence, PageLifecycleAndInstanceScope, BusyVisitAndMidTour, StepButtonsAreExplanations,
            MissingTargetsAndNarrowLayout, PointerAndKeyboardPassThrough, PendingReplayAndUnload, ReplayOnlySelectedPage, BusyBeforeDeferredFocus, UserNavigationCancelsReplay, ThemeAndScaledTargets, ResetWaitsForRestart, ConnectionCompletionKeepsTutorial,
            NotificationAndModalLifetime, DeferredConnectionEntryAndCancellation,
            UpgradeDoesNotEnroll, GuidedBindingAndResume, CompactEmphasis, CombinedLessonsResume, IsolatedStartupAndReturn];
        var failures = 0;
        foreach (var test in tests)
            try { test(); Console.WriteLine("PASS " + test.Method.Name); }
            catch (Exception error) { failures++; Console.WriteLine("FAIL " + test.Method.Name + ": " + error); }
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} onboarding checks passed; headless UI and fixture configuration only.");
        return failures == 0 ? 0 : 1;
    }

    private static readonly string[] Steps = ["one", "two", "three"];
    private static PageTourProgress Progress(string? json = null, bool fresh = true, bool legacy = false, Action<string>? save = null) =>
        new(json, fresh, legacy, save ?? (_ => { }), _ => { });
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void ProgressCompatibility()
    {
        Check(Progress().StartIndex("task_page", Steps, false) == 0, "New installation starts independently");
        Check(Progress(fresh: false).StartIndex("task_page", Steps, false) == null, "Existing configuration must not auto-play");
        Check(Progress(legacy: true).StartIndex("task_page", Steps, false) == null, "Even a false legacy key means existing configuration");
        Check(Progress(fresh: false).StartIndex("task_page", Steps, true) == 0, "Existing users retain replay");
    }
    private static void UpgradeDoesNotEnroll()
    {
        var completed = Progress("""{"version":1,"automatic":true,"introduction":"completed","pages":{}}""", fresh:false);
        Check(completed.RequiredPage == null && completed.StartIndex("game_database", Steps, false) == null,
            "An additional chapter does not reopen a completed tour after upgrade");
        foreach (var pages in new[] { "{}", """{"task_page":{"status":"skipped","version":1}}""",
            """{"task_page":{"status":"reading","step":"logs","version":1}}""" })
        {
            var legacy = "{\"version\":1,\"automatic\":true,\"pages\":" + pages + "}";
            var writes = 0;
            var p = Progress(legacy, fresh: false, save: _ => writes++);
            p.Initialize();
            Check(writes == 0 && !p.Automatic && p.RequiredPage == null, "Upgrading the previous tour never changes enrollment");
            foreach (var page in PageTourCatalog.Pages)
                Check(p.StartIndex(page.Id, Steps, false) == null && p.StartIndex(page.Id, Steps, true) == 0,
                    "Unseen pages on old installations are manual only");
            Check(Progress(PageTourProgress.ResetPages(legacy, PageTourCatalog.Pages.Select(i => i.Id)), fresh: false).RequiredPage == "task_page",
                "Only an explicit reset on an upgraded installation enrolls it");
        }
    }

    private static void GuidedBindingAndResume()
    {
        string saved;
        using (var f = new Fixture(guided:true))
        {
            Check(f.Overlay.IsRequired && !f.Overlay.FindControl<Button>("CloseButton")!.IsVisible, "No skip in the first tour");
            f.Click("CloseButton");
            f.Overlay.FindControl<Button>("NextButton")!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            var p = f.Business.TranslatePoint(new Point(40, 10), f.Window)!.Value;
            f.Window.MouseDown(p, MouseButton.Left); f.Window.MouseUp(p, MouseButton.Left); Draw(f.Window);
            Check(f.Overlay.IsRunning && f.Actions == 0, "Escape and outside clicks never skip or operate the business UI");
            for (var i = 0; i < PageTourCatalog.Steps("task_page", _ => null).Count; ++i) f.Click("NextButton");
            Check(f.PageId == "script_library" && f.Overlay.IsRequired, "Task tips lead to the script library");
            f.Click("NextButton");
            Check(f.Practice != null && !f.Overlay.FindControl<Button>("NextButton")!.IsVisible, "Only the exercise can advance");
            f.Click("NextButton");
            Check(f.Overlay.CurrentStep == 1 && f.Practice != null, "Programmatic Next cannot fake a binding");
            var expired = f.Complete!;
            f.Click("PrevButton"); f.Click("NextButton"); expired();
            Check(f.Overlay.CurrentStep == 1, "A previous step's callback cannot validate the new session");
            saved = f.Json!;
        }
        using var resumed = new Fixture(guided:true, saved:saved);
        Check(resumed.PageId == "script_library" && resumed.Practice != null, "Interrupted binding resumes in the library");
        resumed.Connecting = true; resumed.Host.Observe(); Draw(resumed.Window);
        Check(resumed.Practice == null, "An interruption disposes the training row");
        resumed.Connecting = false; resumed.Host.Observe(); Draw(resumed.Window);
        var point = resumed.Practice!.TranslatePoint(new Point(60, 20), resumed.Window)!.Value;
        resumed.Window.MouseDown(point, MouseButton.Left); resumed.Window.MouseUp(point, MouseButton.Left); Draw(resumed.Window);
        Check(resumed.Overlay.CurrentStep == 2 && resumed.Practice == null && resumed.Actions == 0, "Only the real training click advances the overlay");
        var scriptSteps = PageTourCatalog.Steps("script_library", _ => null);
        for (var i = 2; i < scriptSteps.Count; ++i)
        {
            Check(resumed.Overlay.CurrentStep == i && resumed.Overlay.IsRequired && resumed.Practice == null, "Recording is explanation only");
            resumed.Click("NextButton");
        }
        Check(resumed.PageId == "game_database" && resumed.Overlay.IsRequired, "The introduction continues in the encyclopedia");
        var wiki = PageTourCatalog.Steps("game_database", _ => null);
        for (var i = 0; i < wiki.Count; ++i)
        {
            if (i == wiki.Count - 1)
                Check((string)resumed.Overlay.FindControl<Button>("NextButton")!.Content! == "完成并重启助手", "Restart is explicit");
            resumed.Click("NextButton");
        }
        Check(resumed.PageId == "task_page" && !resumed.Overlay.IsRunning, "Returns to the task page after completion");
        using var again = new Fixture(guided:true, saved:resumed.Json);
        Check(!again.Overlay.IsRunning && Progress(resumed.Json, fresh:false).RequiredPage == null, "No repeat on restart or upgrade");
    }

    private static void CompactEmphasis()
    {
        using var f = new Fixture();
        foreach (var page in PageTourCatalog.Pages)
        {
            f.Visit(page.Id);
            foreach (var step in PageTourCatalog.Steps(page.Id, _ => null))
            {
                Check(step.Description.Replace("**", "").Length <= 100, "Each explanation fits a short paragraph");
                var runs = f.Overlay.FindControl<TextBlock>("TipDescription")!.Inlines!.OfType<Run>().ToArray();
                Check(runs.Any(r => r.FontWeight == FontWeight.Bold && r.TextDecorations == TextDecorations.Underline) &&
                    string.Concat(runs.Select(r => r.Text)) == step.Description.Replace("**", ""), "Native bold and underline without markup");
                f.Click("NextButton");
            }
        }
    }
    private static void CombinedLessonsResume()
    {
        foreach (var (page,oldId,newId) in new[]
        {
            ("task_page","connection","game_management"), ("task_page","task_settings","task_list"),
            ("script_library","record_countdown","record_window"), ("script_library","record_pause","record_stop"),
            ("script_library","record_discard","record_double_discard"), ("game_database","database_category","database_search")
        })
        {
            string? saved=null;
            var p=Progress(save:s=>saved=s);
            if(page!="task_page") p.Record("task_page","logs","completed");
            if(page=="game_database") p.Record("script_library","record_double_discard","completed");
            p.Record(page,oldId,"reading");
            var ids=PageTourCatalog.Steps(page,_=>null).Select(step=>step.Id).ToArray();
            var next=Progress(saved,fresh:false).StartIndex(page,ids,false);
            Check(next!=null && ids[next.Value]==newId, $"Resume {oldId} at {newId} without repeating a completed exercise");
        }
    }
    private static void StableResumeAndUnknownFields()
    {
        var json = "";
        var progress = Progress("""{"version":1,"automatic":true,"introduction":"task_page","extra":{"keep":7},"pages":{"task_page":{"version":1,"status":"reading","step":"two","future":9},"script_library":{"version":1,"status":"skipped","step":"one"}}}""", save: s => json = s);
        Check(progress.StartIndex("task_page", ["two", "one", "three"], false) == 0, "Reordered steps resume by ID");
        Check(progress.StartIndex("task_page", ["one", "three"], false) == 0, "Removed step falls back to start");
        progress.Record("task_page", "three", "completed");
        var restored = Progress(json, fresh: false);
        Check(restored.StartIndex("task_page", Steps, false) == null && restored.StartIndex("script_library", Steps, false) == null, "Completed and skipped pages survive restart");
        Check(restored.StartIndex("timeline_editor", Steps, false) == 0, "Other pages stay new");
        var node = JsonNode.Parse(json)!;
        Check((int)node["extra"]!["keep"]! == 7 && (int)node["pages"]!["task_page"]!["future"]! == 9, "Unknown fields retained");
        Check(restored.StartIndex("task_page", Steps, true) == 0, "Replay begins at first step");
    }
    private static void MalformedRecordsAndWriteFailure()
    {
        foreach (var json in new[] { "broken", "[]", """{"version":2,"pages":{}}""", """{"version":1,"automatic":[],"pages":{}}""" })
        {
            var writes = 0;
            var progress = Progress(json, save: _ => writes++);
            progress.Initialize(); progress.Record("task_page", "one", "completed");
            Check(writes == 0 && !progress.Automatic, "Unrecognized state must not be overwritten");
            Check(progress.StartIndex("task_page", Steps, true) == 0, "Broken state still permits a manual explanation");
        }
        var brokenPage = Progress("""{"version":1,"automatic":true,"introduction":"completed","pages":{"task_page":42}}""");
        Check(brokenPage.StartIndex("task_page", Steps, false) == null, "Malformed page is not a new page");
        var failures = 0;
        var failedSave = new PageTourProgress(null, true, false, _ => throw new IOException("fixture"), _ => failures++);
        failedSave.Initialize(); failedSave.Record("task_page", "one", "reading");
        Check(failures == 2, "Persistence failure remains advisory");
    }
    private static void FreshInstallEvidence()
    {
        var directory = Path.Combine(Path.GetTempPath(), "page-tour-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var global = Path.Combine(directory, "appsettings.json");
        var existing = Path.Combine(directory, "existing.json");
        try
        {
            Check(PageTourProgress.IsFreshConfiguration(directory, global), "Empty location is new");
            File.WriteAllText(existing, "{}");
            Check(!PageTourProgress.IsFreshConfiguration(directory, global), "Any existing config suppresses automatic upgrade prompts");
            File.Delete(existing); File.WriteAllText(global, "{}");
            Check(!PageTourProgress.IsFreshConfiguration(directory, global), "Global configuration also means existing installation");
        }
        finally { File.Delete(existing); File.Delete(global); Directory.Delete(directory); }
    }
    private static void ConfigScopeFence()
    {
        var config = new ConfigurationFixture(); ConfigurationManager.Current = config;
        config.Config["business"] = "unchanged";
        config.Config[ConfigurationKeys.HasCompletedFirstUseTutorial] = false;
        var first = PageTourConfiguration.Current();
        first.Record("task_page", "one", "completed");
        var otherInstance = PageTourConfiguration.Current();
        Check(otherInstance.StartIndex("task_page", Steps, false) == null, "Instance changes share assistant configuration");
        Check((string)config.Config["business"] == "unchanged" && !(bool)config.Config[ConfigurationKeys.HasCompletedFirstUseTutorial], "Legacy and business keys unchanged");
        config.Config = new Dictionary<string, object>();
        first.Record("task_page", "two", "reading");
        Check(config.Config.Count == 0, "Old callbacks cannot write into a new configuration");
        var newUser = PageTourConfiguration.Current();
        var saved = (string)config.Config[PageTourProgress.Key];
        Check(Progress(saved, fresh: false).RequiredPage == null, "Switching profiles cannot enroll an existing user");
        ConfigurationManager.Current = new ConfigurationFixture();
        newUser.Record("task_page", "one", "completed");
        Check((string)config.Config[PageTourProgress.Key] == saved, "An old scope cannot write after switching configurations");
    }

    private static void ResetWaitsForRestart()
    {
        var config = new ConfigurationFixture { FileName = "reset-fixture" };
        ConfigurationManager.Current = config;
        config.Config[PageTourProgress.Key] = """{"version":1,"automatic":false,"extra":9,"pages":{"task_page":{"version":1,"status":"completed","step":"logs","future":7},"script_library":{"version":1,"status":"skipped","step":"binding"}}}""";
        config.Config[ConfigurationKeys.HasCompletedFirstUseTutorial] = true;
        config.Config["business"] = "keep";
        var original = (string)config.Config[PageTourProgress.Key];
        PageTourConfiguration.Current();
        var view = new PageTourResetView();
        var window = new Window { Content = view, Width = 400, Height = 220 }; window.Show(); Draw(window);
        var profile = Directory.CreateTempSubdirectory("page-reset-");
        try
        {
            var button = ((StackPanel)view.Content!).Children.OfType<Button>().Single();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(PageTourConfiguration.IsResetPending, "Reset button records a next-start request");
            Check((string)config.Config[PageTourProgress.Key] == original && !PageTourConfiguration.Current().Automatic,
                "Clicking reset and revisiting pages must not change this session's tutorial state");
            var path = Path.Combine(profile.FullName, "mfa_player.json");
            var global = Path.Combine(profile.FullName, "appsettings.json");
            File.WriteAllText(global, """{"DefaultConfig":"player"}""");
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(config.Config));
            IntroductionSession.Prepare(profile.FullName, global, []);
            var restarted = PageTourConfiguration.Current();
            Check(IntroductionSession.IsActive && restarted.Automatic && !File.Exists(Path.Combine(profile.FullName, "config.json")),
                "Next startup finds the reset on the correct profile");
            Check(Directory.GetFileSystemEntries(IntroductionSession.ConfigDirectory!).Length == 0, "No personal data is copied into the introduction");
            foreach (var page in PageTourCatalog.Pages)
                Check(restarted.StartIndex(page.Id, PageTourCatalog.Steps(page.Id, _ => null).Select(s => s.Id).ToArray(), false) == 0,
                    "Every known page starts over after restarting");
            restarted.Record("task_page", "task_list", "reading");
            var persisted = JsonNode.Parse(File.ReadAllText(path))!;
            var state = JsonNode.Parse((string)persisted[PageTourProgress.Key]!)!;
            Check((int)state["extra"]! == 9 && (int)state["pages"]!["task_page"]!["future"]! == 7 &&
                (string)persisted["business"]! == "keep" && (bool)persisted[ConfigurationKeys.HasCompletedFirstUseTutorial]! &&
                !(bool)persisted[PageTourConfiguration.ResetKey]!, "Reset preserves unknown fields, business values and the legacy marker");
            IntroductionSession.Cleanup(null, EventArgs.Empty);
            IntroductionSession.Prepare(profile.FullName, global, []);
            Check(PageTourConfiguration.Current().StartIndex("task_page", ["connection", "task_list"], false) == 1, "A consumed reset does not run again");
        }
        finally { IntroductionSession.Cleanup(null, EventArgs.Empty); profile.Delete(true); window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    private static void IsolatedStartupAndReturn()
    {
        var root = Directory.CreateTempSubdirectory("page-tour-install-");
        var config = Path.Combine(root.FullName, "config");
        var file = Path.Combine(config, "config.json");
        var global = Path.Combine(root.FullName, "appsettings.json");
        try
        {
            IntroductionSession.Prepare(config, global, []);
            var temporary = IntroductionSession.ConfigDirectory;
            Check(temporary != null && temporary != config && ScriptStudioGuard.IntroductionActive &&
                IntroductionSession.SkipAutomaticStartup && !File.Exists(file), "Clean startup uses a separate empty profile before admission");
            var lesson = PageTourConfiguration.Current();
            Check(lesson.RequiredPage == "task_page", "New user starts on the task page");
            lesson.Record("task_page", "logs", "completed");
            lesson.Record("script_library", "record_double_discard", "completed");
            IntroductionSession.Cleanup(null, EventArgs.Empty);
            Check(!Directory.Exists(temporary), "Temporary settings are cleaned on exit");
            IntroductionSession.Prepare(config, global, []);
            lesson = PageTourConfiguration.Current();
            Check(lesson.RequiredPage == "game_database", "Interrupted final chapter remains isolated");
            lesson.Record("game_database", "database_details", "completed");
            IntroductionSession.Cleanup(null, EventArgs.Empty);
            var contents = File.ReadAllText(file);
            IntroductionSession.Prepare(config, global, [IntroductionSession.ReturnArgument]);
            Check(!IntroductionSession.IsActive && IntroductionSession.SkipAutomaticStartup && !ScriptStudioGuard.IntroductionActive,
                "Personal configuration returns without automatic game startup");
            IntroductionSession.Prepare(config, global, []);
            Check(!IntroductionSession.IsActive && !IntroductionSession.SkipAutomaticStartup && contents == File.ReadAllText(file),
                "Subsequent upgrade or normal launch leaves settings intact");
        }
        finally { IntroductionSession.Cleanup(null, EventArgs.Empty); root.Delete(true); }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly Grid Root = new();
        public readonly Border Page = new() { Background = Brushes.White };
        public readonly Button Business = new() { Content = "Business", Width = 130, Height = 36, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Margin = new Thickness(40) };
        public readonly TeachingTipOverlay Overlay = new();
        public readonly Window Window;
        public readonly PageTourHost Host;
        public string? PageId = "task_page";
        public object Instance = new(), Scope = new();
        public bool Busy, Connecting;
        public string? Json;
        public int Actions;
        public Fixture(bool busy = false, bool connecting = false, bool guided = false, string? saved = null)
        {
            Json = saved;
            Busy = busy; Connecting = connecting; Page.Child = Business; Root.Children.Add(Page); Root.Children.Add(Overlay);
            Business.Click += (_, _) => Actions++;
            Window = new Window { Content = Root, Width = 1000, Height = 680 };
            Window.Show(); Draw(Window);
            Host = new PageTourHost(Root, Overlay, () => PageId == null ? null : new PageTourPage(PageId, Page, Instance, Scope,
                    PageTourCatalog.Steps(PageId, _ => Business, guided ? BeginLesson : null, guided ? EndLesson : null)),
                () => Busy, () => Progress(Json, save: s => Json = s), () => Connecting || PageTourHost.HasModalWindow(Root),
                guided ? id => Visit(id ?? "task_page") : null);
            Host.Observe(); Draw(Window);
        }
        public Button? Practice;
        public Action? Complete;
        private Control BeginLesson(Action completed)
        {
            Complete = completed;
            Practice = new Button { Content = "确认练习", Width = 120, Height = 40, Margin = new Thickness(20),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
            Practice.Click += (_, _) => completed();
            var row = new Grid { Children = { Practice } };
            Page.Child = row;
            return row;
        }
        private void EndLesson() { Page.Child = Business; Practice = null; }
        public void Click(string name) { Overlay.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Draw(Window); }
        public void Visit(string? page) { PageId = page; Host.Observe(); Draw(Window); }
        public void Dispose() { Host.Dispose(); Window.Close(); Dispatcher.UIThread.RunJobs(); }
    }
    private static void Draw(Window window)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height), new Vector(96, 96));
        bitmap.Render(window);
    }
    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
        Check(task.IsCompleted, "Bounded UI operation did not finish"); task.GetAwaiter().GetResult(); Dispatcher.UIThread.RunJobs();
    }
    private static void PageLifecycleAndInstanceScope()
    {
        using var f = new Fixture();
        Check(f.Overlay.IsRunning, "First idle entry auto-starts");
        f.Click("NextButton"); f.Click("NextButton");
        f.Visit(null); Check(!f.Overlay.IsRunning, "Leaving closes the old position");
        f.Visit("task_page"); Check(f.Overlay.CurrentStep == 2, "Interrupted page resumes");
        f.Click("CloseButton"); f.Instance = new object(); f.Host.Observe();
        Check(!f.Overlay.IsRunning, "Skipped state is shared across instances");
        f.Visit("script_library"); Check(f.Overlay.IsRunning && f.Overlay.CurrentStep == 0, "A different page starts independently");
        f.Click("CloseButton"); f.Visit("timeline_editor");
        f.Click("NextButton"); f.Click("NextButton"); f.Click("NextButton");
        f.Visit(null); f.Visit("timeline_editor"); Check(!f.Overlay.IsRunning, "Completed page stays closed");
    }
    private static void ConnectionCompletionKeepsTutorial()
    {
        using var f = new Fixture();
        f.Click("NextButton");
        f.Connecting = true; f.Host.Observe();
        Check(!f.Overlay.IsRunning, "A connection temporarily hides the tutorial");
        f.Connecting = false; f.Host.Observe(); Draw(f.Window);
        Check(f.Overlay.IsRunning && f.Overlay.CurrentStep == 1, "Connection completion must restore the interrupted explanation on the same page");
    }
    private static void NotificationAndModalLifetime()
    {
        using var f = new Fixture(); f.Click("NextButton");
        var notification = new Window { Content = new TextBlock { Text = "连接成功" }, Width = 200, Height = 80, ShowActivated = false };
        notification.Show(f.Window); Draw(f.Window); f.Host.Observe();
        try
        {
            Check(f.Window.OwnedWindows.Contains(notification) && !PageTourHost.HasModalWindow(f.Root), "A modeless notification is not a modal blocker");
            Check(f.Overlay.IsRunning && f.Overlay.CurrentStep == 1, "A connection notification must not close or reset the tutorial");
        }
        finally { notification.Close(); }
        var dialog = new Window { Content = new TextBlock { Text = "确认连接" }, Width = 200, Height = 100 };
        var closed = dialog.ShowDialog(f.Window);
        f.Host.Observe();
        Check(!f.Overlay.IsRunning && PageTourHost.HasModalWindow(f.Root), "Real dialogs temporarily obscure the explanation");
        dialog.Close(); Pump(closed); f.Host.Observe(); Draw(f.Window);
        Check(f.Overlay.IsRunning && f.Overlay.CurrentStep == 1, "Closing a dialog resumes the same step");
        f.Click("CloseButton"); f.Connecting = true; f.Host.Observe(); f.Connecting = false; f.Host.Observe();
        Check(!f.Overlay.IsRunning, "Connection changes cannot revive a skipped tutorial");
    }
    private static void DeferredConnectionEntryAndCancellation()
    {
        using var f = new Fixture(connecting: true);
        Check(!f.Overlay.IsRunning && f.Json == null, "Entering during connection defers the first explanation");
        f.Connecting = false; f.Host.Observe(); Draw(f.Window);
        Check(f.Overlay.IsRunning && f.Overlay.CurrentStep == 0, "First explanation appears after connection on the same page");
        f.Connecting = true; f.Host.Observe(); f.Busy = true; f.Host.Observe();
        f.Connecting = f.Busy = false; f.Host.Observe();
        Check(!f.Overlay.IsRunning, "A real task/capture cancels the pending explanation without a late popup");
        f.Visit(null); f.Connecting = true; f.Visit("script_library"); f.Visit(null);
        f.Connecting = false; f.Host.Observe(); Check(!f.Overlay.IsRunning, "Page exit cancels deferred entry");
        f.Connecting = true; f.Visit("task_page"); f.Host.Dispose(); f.Connecting = false;
        f.Host.Observe(); Draw(f.Window); Check(!f.Overlay.IsRunning, "Disposal cancels connection callbacks");
    }
    private static void BusyVisitAndMidTour()
    {
        using var f = new Fixture(busy: true);
        Check(!f.Overlay.IsRunning && f.Json == null, "Busy entry does not mark a page completed");
        f.Busy = false; f.Host.Observe(); Check(!f.Overlay.IsRunning, "Finishing work does not cause a late popup");
        f.Visit(null); f.Visit("task_page"); Check(f.Overlay.IsRunning, "Next idle visit starts");
        f.Click("NextButton"); f.Busy = true; f.Host.Observe();
        Check(!f.Overlay.IsRunning, "Starting work interrupts the tip");
        f.Busy = false; f.Host.Observe(); Check(!f.Overlay.IsRunning, "No restart after interrupted business");
        f.Visit(null); f.Visit("task_page"); Check(f.Overlay.CurrentStep == 1, "Interrupted step is retained");
    }
    private static void StepButtonsAreExplanations()
    {
        using var f = new Fixture();
        foreach (var page in PageTourCatalog.Pages)
        {
            f.Visit(page.Id);
            var count = PageTourCatalog.Steps(page.Id, _ => null).Count;
            Check(!f.Overlay.FindControl<Button>("PrevButton")!.IsVisible, "First step has no Previous");
            for (var i = 1; i < count; i++) f.Click("NextButton");
            Check((string)f.Overlay.FindControl<Button>("NextButton")!.Content! == "完成", "Last button is Complete");
            f.Click("PrevButton"); Check(f.Overlay.CurrentStep == count - 2, "Previous only changes the current explanation");
            f.Click("NextButton"); f.Click("NextButton"); Check(!f.Overlay.IsRunning, "Complete dismisses only this page");
        }
        Check(f.Actions == 0, "Reading all steps must not click any business control");
    }
    private static void MissingTargetsAndNarrowLayout()
    {
        using var f = new Fixture();
        var arrow = f.Overlay.FindControl<Polygon>("TipArrow")!;
        Check(arrow.IsVisible, "Visible target gets an arrow");
        f.Business.IsVisible = false;
        f.Click("NextButton");
        Check(!arrow.IsVisible && !f.Overlay.FindControl<Border>("OverlayMask")!.IsVisible, "Missing target clears the previous arrow and highlight");
        f.Window.Width = 320; f.Window.Height = 420; Draw(f.Window);
        f.Click("NextButton");
        var tip = f.Overlay.FindControl<Border>("TipBorder")!;
        var next = f.Overlay.FindControl<Button>("NextButton")!;
        var bounds = TeachingTipOverlay.VisibleBounds(tip, f.Root)!.Value;
        Check(bounds.Width >= 280 && bounds.Height == tip.Bounds.Height && bounds.Width == tip.Bounds.Width, "Tip fits narrow window");
        Check(TeachingTipOverlay.VisibleBounds(next, f.Root)?.Height == next.Bounds.Height, "Buttons are not clipped");
        var text = PageTourCatalog.Steps("script_library", _ => null)[0].Description;
        Check(text.Contains("MAA 不提供脚本") && text.Contains("仅供演示"), "Even an empty library explains the sample");
        var scroller = new ScrollViewer { Width = 100, Height = 80, Content = new Border { Height = 500, Child = new Button { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom, Height = 30 } } };
        f.Page.Child = scroller; Draw(f.Window);
        Check(TeachingTipOverlay.VisibleBounds((Control)((Border)scroller.Content!).Child!, f.Root) == null, "Offscreen targets do not produce stale arrows");
    }
    private static void PointerAndKeyboardPassThrough()
    {
        using var f = new Fixture();
        var point = f.Business.TranslatePoint(new Point(50, 15), f.Window)!.Value;
        f.Window.MouseDown(point, MouseButton.Left); f.Window.MouseUp(point, MouseButton.Left); Draw(f.Window);
        Check(f.Actions == 1 && !f.Overlay.IsRunning, "Outside controls remain clickable and interrupt the tour");
        f.Visit(null); f.Visit("task_page");
        f.Business.Focus();
        var outsideEsc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
        f.Business.RaiseEvent(outsideEsc);
        Check(!outsideEsc.Handled && !f.Overlay.IsRunning, "Outside Escape is not intercepted");
        f.Visit(null); f.Visit("task_page");
        var next = f.Overlay.FindControl<Button>("NextButton")!; next.Focus();
        var insideEsc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
        next.RaiseEvent(insideEsc);
        Check(insideEsc.Handled && !f.Overlay.IsRunning, "Tip Escape skips the page");
        f.Visit(null); f.Visit("task_page"); Check(!f.Overlay.IsRunning, "Escape skip is persisted");
    }
    private static void PendingReplayAndUnload()
    {
        using var f = new Fixture();
        f.Host.Dispose();
        var done = new TaskCompletionSource<bool>();
        var host = new PageTourHost(f.Root, f.Overlay, () => new PageTourPage("task_page", f.Page, f.Instance, f.Scope, PageTourCatalog.Steps("task_page", _ => f.Business)), () => false, () => Progress());
        var replay = host.ReplayAsync("task_page", _ => done.Task);
        host.Dispose(); done.SetResult(true); Pump(replay);
        Check(!replay.Result && !f.Overlay.IsRunning, "Pending navigation cannot reopen after unload");
        f.Overlay.StartTutorial(PageTourCatalog.Steps("task_page", _ => f.Business));
        f.Root.Children.Remove(f.Overlay); Draw(f.Window); f.Root.Children.Add(f.Overlay); Draw(f.Window);
        Check(!f.Overlay.IsRunning, "Detached positioning callback stays cancelled after reattach");
        f.Overlay.StartTutorial(PageTourCatalog.Steps("task_page", _ => f.Business)); Draw(f.Window);
        f.Click("NextButton"); Check(f.Overlay.CurrentStep == 1, "Repeated attachment does not duplicate button handlers");
    }
    private static void ReplayOnlySelectedPage()
    {
        using var f = new Fixture(); f.Click("CloseButton"); f.Visit("script_library"); f.Click("CloseButton");
        var replay = f.Host.ReplayAsync("task_page", _ => { f.PageId = "task_page"; return Task.FromResult(true); }); Pump(replay);
        Check(replay.Result && f.Overlay.CurrentStep == 0, "Explicit replay begins at step one");
        f.Click("CloseButton"); f.Visit("script_library"); Check(!f.Overlay.IsRunning, "Replay does not reset another page");
        var cancelled = f.Host.ReplayAsync("timeline_editor", _ => Task.FromResult(false)); Pump(cancelled);
        Check(!cancelled.Result && f.PageId == "script_library" && !f.Overlay.IsRunning, "Cancelled dirty-document navigation does not start the destination");
    }

    private static void BusyBeforeDeferredFocus()
    {
        using var f = new Fixture();
        f.Visit(null); f.Business.Focus();
        f.PageId = "task_page"; f.Host.Observe();
        f.Busy = true; Draw(f.Window);
        Check(!f.Overlay.IsRunning && f.Business.IsFocused, "Queued positioning does not steal focus after business starts");
        f.Busy = false; f.Host.Observe(); Check(!f.Overlay.IsRunning, "Deferred focus cancellation does not leave an auto-popup pending");
    }

    private static void UserNavigationCancelsReplay()
    {
        using var f = new Fixture(); f.Click("CloseButton");
        var decision = new TaskCompletionSource<bool>();
        var replay = f.Host.ReplayAsync("timeline_editor", async cancellation =>
        {
            await decision.Task;
            if (cancellation.IsCancellationRequested) return false;
            f.PageId = "timeline_editor"; return true;
        });
        f.Business.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
        decision.SetResult(true); Pump(replay);
        Check(!replay.Result && f.PageId == "task_page" && !f.Overlay.IsRunning, "New user input cancels an old navigation callback");
    }

    private static void ThemeAndScaledTargets()
    {
        using var f = new Fixture();
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        foreach (var scale in new[] { 1.0, 1.25, 1.5 })
        {
            Application.Current!.RequestedThemeVariant = theme;
            f.Page.RenderTransformOrigin = RelativePoint.TopLeft;
            f.Page.RenderTransform = new ScaleTransform(scale, scale);
            f.Window.Width = 800; f.Window.Height = 600; Draw(f.Window);
            f.Click("NextButton"); f.Click("PrevButton");
            var tip = f.Overlay.FindControl<Border>("TipBorder")!;
            var title = f.Overlay.FindControl<TextBlock>("TipTitle")!;
            var arrow = f.Overlay.FindControl<Polygon>("TipArrow")!;
            Check(arrow.IsVisible && arrow.Fill != null && tip.BorderBrush != null, "The host accent colors render the arrow and highlight");
            Check(tip.Background is ISolidColorBrush background && title.Foreground is ISolidColorBrush foreground && background.Color != foreground.Color,
                "The themed tip has an opaque surface and readable text");
            var bounds = TeachingTipOverlay.VisibleBounds(tip, f.Root)!.Value;
            var target = TeachingTipOverlay.VisibleBounds(f.Business, f.Root)!.Value;
            Check(!bounds.Intersects(target) && Math.Abs(target.Width - f.Business.Bounds.Width * scale) < 1,
                $"Target scaling is reflected in placement: {theme}, {scale}, tip={bounds}, target={target}");
            f.Window.Width = 320; f.Window.Height = 420; Draw(f.Window); f.Click("NextButton");
            var next = f.Overlay.FindControl<Button>("NextButton")!;
            Check(TeachingTipOverlay.VisibleBounds(next, f.Root)?.Height == next.Bounds.Height, "Theme and scale do not clip step controls");
            if (theme == ThemeVariant.Dark && scale == 1.5 && Environment.GetEnvironmentVariable("PAGE_TOUR_RENDER_PATH") is { } path)
            {
                using var bitmap = new RenderTargetBitmap(new PixelSize(320, 420), new Vector(96, 96));
                bitmap.Render(f.Window); bitmap.Save(path);
            }
            f.Click("PrevButton");
        }
    }
}

internal sealed class TestApplication : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        if (Environment.GetEnvironmentVariable("PAGE_TOUR_THEME_DIR") is { } directory)
        {
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            {
                var file = Path.Combine(directory, new AssemblyName(args.Name).Name + ".dll");
                return File.Exists(file) ? Assembly.LoadFrom(file) : null;
            };
            foreach (var entry in new[] { ("FluentAvalonia", "FluentAvalonia.Styling.FluentAvaloniaTheme"), ("SukiUI", "SukiUI.SukiTheme") })
            {
                var style = (IStyle)Activator.CreateInstance(Assembly.LoadFrom(Path.Combine(directory, entry.Item1 + ".dll")).GetType(entry.Item2)!)!;
                // Match App.axaml: assigning ThemeColor initializes the Suki accent resources.
                if (style.GetType().GetProperty("ThemeColor") is { } color) color.SetValue(style, Enum.Parse(color.PropertyType, "Blue"));
                Styles.Add(style);
            }
        }
        else
        {
            Resources["SukiPrimaryColor"] = Colors.SteelBlue;
            Resources.ThemeDictionaries[ThemeVariant.Light] = new ResourceDictionary { ["SukiText"] = Colors.Black, ["SukiCardBackground"] = Colors.White };
            Resources.ThemeDictionaries[ThemeVariant.Dark] = new ResourceDictionary { ["SukiText"] = Colors.White, ["SukiCardBackground"] = Color.Parse("#323232") };
        }
    }
}
