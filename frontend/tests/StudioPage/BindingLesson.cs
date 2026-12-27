using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MFAAvalonia.Services;
using MFAAvalonia.Views.Pages;
using MFAAvalonia.Views.UserControls;
using MFAAvalonia.ViewModels.Pages;

internal static partial class Program
{
    private static T LessonControl<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void PressLesson(Window window, Control control, double? x = null)
    {
        var root = TopLevel.GetTopLevel(control)!;
        Check(control.IsEffectivelyVisible && control.IsEffectivelyEnabled, $"Expected active {control.Name}");
        var point = control.TranslatePoint(new Point(x ?? (control is CheckBox ? 12 : control.Bounds.Width / 2),
            control.Bounds.Height / 2), root)!.Value;
        Check(new Rect(root.ClientSize).Contains(point), $"Offscreen {control.Name} at {point}, viewport {root.ClientSize}");
        root.MouseMove(point);
        root.MouseDown(point, MouseButton.Left);
        root.MouseUp(point, MouseButton.Left);
        Draw(window);
    }

    private static void PressBindingCaption(Window window, CheckBox check, bool blank)
    {
        var label = ((StackPanel)check.Content!).Children[0];
        var tasks = check.GetVisualAncestors().OfType<ItemsControl>().First(c => c.Name == "BindingTasks");
        var x = blank ? tasks.TranslatePoint(new Point(tasks.Bounds.Width - 24, 0), label)!.Value.X : 12;
        PressLesson(window,label,x);
    }

    private static void RenderPicker(Control popup, string name)
    {
        if (Environment.GetEnvironmentVariable("STUDIO_RENDER_DIR") is not { } folder) return;
        var settled = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < settled)
        { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(10); }
        var top = TopLevel.GetTopLevel(popup)!;
        using var bmp = new RenderTargetBitmap(PixelSize.FromSize(top.ClientSize,1), new Vector(96,96));
        bmp.Render(top); bmp.Save(Path.Combine(folder,name));
    }

    private static Control LessonPopup(ScriptStudioView view)
    {
        var example = Field<ScriptStudioView>(view, "_example");
        var flyout = Field<Flyout>(example, "_sampleFlyout");
        Check(flyout is { IsOpen:true }, "The example opens a real binding flyout");
        var popup = (Control)flyout.Content!;
        Dispatcher.UIThread.RunJobs(); TopLevel.GetTopLevel(popup)!.UpdateLayout();
        return popup;
    }

    private static void BindingLessonWithTour()
    {
        var original = Application.Current!.RequestedThemeVariant;
        foreach (var (width,height,theme) in new[] { (1024,660,ThemeVariant.Light), (520,540,ThemeVariant.Dark), (320,420,ThemeVariant.Light) })
        {
            Application.Current.RequestedThemeVariant=theme;
            WindowFixture.ListCalls = 0;
            var model = new ScriptStudioViewModel();
            var view = new ScriptStudioView(model);
            view.EnterLibraryTour();
            var overlay = new TeachingTipOverlay();
            var root = new Grid { Children = {view,overlay} };
            var window = new Window { Width=width, Height=height, Content=root };
            try
            {
                window.Show(); Draw(window);
                var progress=new PageTourProgress(null,true,false,_=>{},_=>{});
                progress.Record("task_page","logs","completed");
                var steps = PageTourCatalog.Steps("script_library", id=>view.FindGuideTarget(id,c=>c.IsEffectivelyVisible),
                    view.BeginBindingLesson,view.EndBindingLesson,view.OwnsBindingLessonInput);
                using var host=new PageTourHost(root,overlay,()=>new PageTourPage("script_library",view,model,root,steps),
                    ()=>false,()=>progress,routeIntroduction:_=>{});
                host.Observe(); Draw(window,$"intro-{width}.png");
                void Next() => PressLesson(window, LessonControl<Button>(root, "NextButton"));
                Next();
                Check(overlay.IsRequired && overlay.CurrentStep==1, "Tutorial reaches practice step");
                Draw(window,$"binding-tour-{width}.png");
                PressLesson(window, LessonControl<Button>(view, "ScriptTaskBinding"));
                var popup = LessonPopup(view);
                var task = LessonControl<CheckBox>(popup,"BindTask");
                Check(view.OwnsBindingLessonInput(task) && overlay.OwnsInput(task), "The active popup belongs to the tutorial");
                var confirm = LessonControl<Button>(popup,"TourConfirmBinding");
                var summary = LessonControl<TextBlock>(popup,"BindingSummary");
                PressBindingCaption(window,task,blank:true);
                RenderPicker(popup,$"binding-blank-{width}.png");
                Check(task.IsChecked == true && confirm.IsEnabled && summary.Text!.StartsWith("已选 1 项"),
                    "Clicking blank row space checks the task and enables confirmation");
                PressBindingCaption(window,task,blank:false);
                RenderPicker(popup,$"binding-clear-{width}.png");
                Check(task.IsChecked == false && !confirm.IsEnabled && summary.Text!.StartsWith("已选 0 项"),
                    "Clicking task text clears the same checkbox and disables confirmation");
                PressLesson(window,task);
                RenderPicker(popup,$"binding-picker-{width}.png");
                Check(!task.GetVisualAncestors().OfType<ListBoxItem>().Any() && confirm.IsEnabled,
                    "Only the checkbox marks a selected task");
                PressLesson(window,confirm);
                Check(overlay.CurrentStep==2 && overlay.IsRunning && !view.OwnsBindingLessonInput(task),
                    "Confirmed teaching task advances once and closes the flyout");
                Draw(window,$"intro-bound-{width}.png");
                var example = Field<ScriptStudioView>(view, "_example");
                var targets = new Dictionary<string, string[]> {
                    ["record_window"] = ["_windows", "_countdown"],
                    ["record_start"] = ["_record"],
                    ["record_stop"] = ["_stop", "_pause"],
                    ["record_double_discard"] = ["_discardRecording", "_doubleClickDiscard"]
                };
                Check(steps.Skip(3).Select(s => s.Id).SequenceEqual(targets.Keys) &&
                    steps.Skip(3).All(s => s.BeginExercise == null), "Four recording explanations and no live actions");
                Check(steps[2].Description.Contains("仅替换回放，保留流程") && steps[2].Description.Contains("挂机模式") &&
                    steps[2].Description.Contains("战败处理") && steps[2].Description.Contains("先返回地图再进关") &&
                    steps[3].Description.Contains("不用录制进关") &&
                    steps[4].Description.Contains("录制内容是否包含返回地图") && steps[4].Description.Contains("**是**") &&
                    steps[4].Description.Contains("**否**"), "Binding scope, entry and both exit modes are explained");
                for (var i = 3; i < steps.Count; i++)
                {
                    Next();
                    var id = steps[i].Id;
                    Check(overlay.CurrentStep == i && id.StartsWith("record_"), $"Expect {id} at {width} step {i}, got {overlay.CurrentStep}");
                    var target = steps[i].FindTarget!()!;
                    Draw(window,$"intro-{id}-{width}.png");
                    var tip = TeachingTipOverlay.VisibleBounds(LessonControl<Border>(overlay, "TipBorder"), root)!.Value;
                    Check(target == Field<Control>(example,targets[id][0]), "Highlight the actual recording control");
                    foreach (var field in targets[id])
                    {
                        var control = Field<Control>(example, field);
                        var shown = TeachingTipOverlay.VisibleBounds(control, root);
                        Check(shown != null && shown.Value.Height >= control.Bounds.Height - 1 && !shown.Value.Intersects(tip),
                            $"Recording control {field} visible on {width}: {shown} vs {control.Bounds}, tip {tip}");
                    }
                }
                Next();
                Check(progress.RequiredPage == "game_database" && !overlay.IsRunning, "Script-library tour advances to the encyclopedia");
                view.LeaveLibraryTour(loadIfAttached: false);
                Draw(window);
                Check(model.Client.Calls.Count==0 && WindowFixture.ListCalls==0 && model.Document==null,
                    "Initial tour never loads files, user settings, windows or bindings");
                window.Content = null; root.Children.Remove(view);
                window.Content = view; Draw(window);
                Check(model.Client.Calls.SequenceEqual(["list"]) && WindowFixture.ListCalls==1, "Only an ordinary visit activates the library");
            }
            finally { Close(window,model); Application.Current.RequestedThemeVariant=original; }
        }
    }

    private static void BindingLessonPractice()
    {
        var (window, view, model) = Open(false);
        try
        {
            var requests = model.Client.Calls.Count;
            int completed = 0;
            view.EnterLibraryTour(); view.EnterLibraryTour(); Draw(window);
            var lesson = view.BeginBindingLesson(() => completed++);
            Check(ReferenceEquals(lesson,view.BeginBindingLesson(() => completed++)), "Repeated visits share one lesson");
            Draw(window, "binding-lesson.png");
            var list = lesson.GetVisualAncestors().OfType<ListBox>().Single();
            Check(lesson.Name == "LibraryScriptRow" && list.ItemCount == 1 &&
                view.FindGuideTarget("binding", c => c.IsEffectivelyVisible) == lesson,
                "Only one example in the same script list");
            var search = view.GetVisualDescendants().OfType<TextBox>().Single(c=>c.Watermark == "搜索脚本名称");
            Check(search.TranslatePoint(new Point(0,search.Bounds.Height),window)!.Value.Y <=
                lesson.TranslatePoint(default,window)!.Value.Y, "The teaching row is below the toolbar and search");
            var labels = lesson.GetVisualDescendants().OfType<TextBlock>().ToList();
            var warning = labels.Single(t => t.Text == "仅供演示，不能刷关");
            Check(labels.Any(t => t.Text == "教学示例 · 移动与攻击") &&
                warning.FontWeight == FontWeight.Bold && warning.TextDecorations == TextDecorations.Underline,
                "The demonstration warning is emphasized");
            var bind = LessonControl<Button>(lesson,"ScriptTaskBinding");
            PressLesson(window, bind);
            var popup = LessonPopup(view);
            var check = LessonControl<CheckBox>(popup,"BindTask");
            var apply = LessonControl<Button>(popup,"TourConfirmBinding");
            Check(Equals(check.Tag, "lesson") && check.IsChecked != true && !apply.IsEnabled &&
                popup.GetVisualDescendants().OfType<TaskBindingPicker>().Single().Choices.Ids.Count == 1,
                "Only the unselected teaching task is offered");
            Click(apply); Check(completed == 0, "Disabled confirmation cannot finish the lesson");
            PressLesson(window,check);
            Check(apply.IsEnabled && completed == 0, "Selecting a task does not confirm it");
            PressLesson(window,check);
            Check(!apply.IsEnabled, "Clearing the task also disables confirmation");
            PressLesson(window,check);
            PressLesson(window,apply); Click(apply);
            Check(completed == 1 && (bind.Content as TextBlock)?.Text == "教学任务",
                "Only one confirmation; the row shows the new temporary binding");
            view.EndBindingLesson();
            Check(lesson.GetVisualRoot() != null && view.InLibraryTour, "Example stays through recording explanations");
            view.LeaveLibraryTour(); Draw(window);
            Check(!view.InLibraryTour && lesson.GetVisualRoot() == null && model.Client.Calls.Count == requests &&
                model.Document == null, "Return to the previously loaded page without changes");
        }
        finally { Close(window, model); }
    }

    private static void BindingLessonIsolation()
    {
        var (window, view, model) = Open(false);
        try
        {
            model.Apply(JsonNode.Parse("""{"file":"private.json","name":"Private draft","duration_ms":1000,"operations":[],"dirty":true}""")!);
            var list = Field<ListBox>(view, "_library");
            var search = Field<TextBox>(view, "_search");
            search.Text = "Private query";
            var calls = model.Client.Calls.Count;
            var windows = WindowFixture.ListCalls;
            int callbacks = 0;
            view.EnterLibraryTour(); Draw(window);
            Check(list.GetVisualRoot() == null && search.GetVisualRoot() == null &&
                !view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("Private") == true),
                "Original draft, library, search, window and status controls are detached");
            var lesson = view.BeginBindingLesson(() => callbacks++);
            var bind = LessonControl<Button>(lesson, "ScriptTaskBinding");
            PressLesson(window,bind);
            var stale = LessonPopup(view);
            var oldConfirm = LessonControl<Button>(stale,"TourConfirmBinding");
            PressLesson(window,LessonControl<CheckBox>(stale,"BindTask"));
            PressLesson(window, stale.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"取消")));
            PressLesson(window,bind);
            var next = LessonPopup(view); Click(oldConfirm);
            Check(callbacks == 0 && LessonControl<CheckBox>(next,"BindTask").IsChecked != true,
                "Cancelled selections and stale confirmations never leak into a new attempt");
            view.EndBindingLesson(); view.EndBindingLesson(); Draw(window);
            Click(Find(window, "开始录制")); Click(Find(window,"刷新"));
            Check(model.Client.Calls.Count == calls && WindowFixture.ListCalls == windows && !model.Capturing,
                "Record and refresh cannot use real services in a teaching view");
            view.LeaveLibraryTour(); Draw(window);
            Check(list.GetVisualRoot() != null && model.Dirty && model.File=="private.json" &&
                search.Text=="Private query" && model.Client.Calls.Count == calls,
                "The user draft, search query and library survive the demonstration");
        }
        finally { Close(window, model); }
    }
}
