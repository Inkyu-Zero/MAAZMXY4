using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Configuration;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.Converters;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.ViewModels.Windows;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using MFAAvalonia.Services;
using Newtonsoft.Json;

// Exercise the actual built host generator, without constructing the app,
// queue, controller or processor. Collaborators are inert memory objects; the
// host's static toolkit initialization is confined to this test's output root.
internal static partial class Program
{
    private static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    private static void Set(object target, string field, object? value) => target.GetType()
        .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    [STAThread]
    public static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void Run(string[] args)
    {
        AppBuilder.Configure<TestApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,"plugins"));
        var root = Empty<RootViewModel>(); Set(root, "_idle", true);
        var services = (ConcurrentDictionary<Type,Lazy<object>>)typeof(Instances)
            .GetField("ServiceCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        services[typeof(RootViewModel)] = new Lazy<object>(() => root);
        var viewModel = Empty<TaskQueueViewModel>(); Set(viewModel, "_processorField", Empty<MaaProcessor>());
        var source = JsonConvert.DeserializeObject<MaaInterface>(File.ReadAllText(args[0]),
            new MaaInterfaceSelectAdvancedConverter(false), new MaaInterfaceSelectOptionConverter(false))!;
        foreach (var pair in source.Option!) pair.Value.Name = pair.Key;
        // Bypass the production setter's metadata/language/background services.
        typeof(MaaProcessor).GetField("<Interface>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, source);
        services[typeof(GuiSettingsUserControlModel)] = new Lazy<object>(() => Empty<GuiSettingsUserControlModel>());
        VerifyInstanceWrites();
        VerifyProfileAndMigration();
        VerifyManagementWriteFailure();
        VerifyQueuePersistence();
        VerifyManualTaskLoading(source);
        VerifyRunFeedback();
        var saves=0;
        var generator = new TaskOptionGenerator(viewModel, () => saves++);
        var task = new MaaInterface.MaaInterfaceTask { Entry="Counter", Name="测试任务", Option =
        [new() { Name="挂机模式", Index=0 }, new() { Name="刷取次数", Data=new() { ["刷取次数"]="7" } },
         new() { Name="战斗录制内容", Index=1 }, new() { Name="失败自动重试", Index=0 }] };
        var item=Empty<DragItemViewModel>(); Set(item,"_interfaceItem",task);
        var panel=new StackPanel();
        generator.GenerateCommonPanelContent(panel,item);
        var window=new Window { Content=new ScrollViewer { Content=panel }, Width=450,Height=700 };
        window.Show(); Draw(window,"task-options-finite.png");
        Check(panel.GetVisualDescendants().OfType<TextBlock>().Count(label=>label.Text=="完成轮数")==1,"Completion count must have exactly one visible label");
        var afk=panel.GetVisualDescendants().OfType<CheckBox>().Single();
        var count=panel.GetVisualDescendants().OfType<TextBox>().Single(input=>input.Text=="7");
        afk.IsChecked=true; Dispatcher.UIThread.RunJobs();
        Check(!count.IsEffectivelyEnabled && task.Option[0].Index==1 && count.Text=="7","AFK disables saved count without losing it");
        Draw(window,"task-options-afk.png");
        afk.IsChecked=false; Dispatcher.UIThread.RunJobs();
        Check(count.IsEffectivelyEnabled && count.Text=="7","Disabling AFK restores the finite count");
        var validate = typeof(TaskQueueViewModel).GetMethod("ValidateOptionsRecursive", BindingFlags.Static | BindingFlags.NonPublic)!;
        string? Validate() => (string?)validate.Invoke(null, [task.Option]);
        foreach (var bad in new[] { "0", "", "-1", "4294967295", "100000000000" })
        {
            count.Text = bad; Draw(window);
            Check(Validate() != null && task.Option[1].Data!["刷取次数"] == "7", "Invalid finite edits must stay local");
            afk.IsChecked = true; Draw(window);
            Check(!count.IsEffectivelyEnabled && Validate() == null && count.Text == "7", "AFK ignores a disabled invalid draft");
            afk.IsChecked = false; Draw(window);
            Check(count.Text == "7" && Validate() == null, "Finite mode restores the last valid limit");
        }
        task.Option[0].Index = 1;
        task.Option[1].Data!["刷取次数"] = "";
        task.Option[3].Index = 1;
        task.Option[3].SubOptions = [new() { Name="失败重试设置", Data=new() { ["失败重试次数"]="21" } }];
        Check(Validate() == null, "Previously saved invalid finite fields must not block AFK");
        task.Option[0].Index = 0;
        Check(Validate() != null, "Finite mode must validate enabled fields");
        task.Option[3].Index = 0;
        task.Option[1].Data!["刷取次数"]="-1";
        panel.Children.Clear(); generator.GenerateCommonPanelContent(panel,item); Draw(window);
        Check(task.Option[0].Index==1 && task.Option[1].Data!["刷取次数"]=="1","Legacy -1 is migrated to AFK with a usable finite value");
        task.Option[0].Index=0;
        task.Option[3].Index=1;
        task.Option[3].SubOptions=[new() { Name="失败重试设置", Data=new() { ["失败重试次数"]="0" } }];
        panel.Children.Clear(); generator.GenerateCommonPanelContent(panel,item); Draw(window);
        Check(task.Option[3].Index==0 && task.Option[3].SubOptions![0].Data!["失败重试次数"]=="3",
            "Legacy enabled-plus-zero becomes an explicit disabled retry with a usable limit");
        task.Repeatable=true;task.RepeatCount=-1;task.Option.RemoveAt(1);
        panel.Children.Clear();generator.GenerateCommonPanelContent(panel,item);Draw(window);
        Check(task.Option[0].Index==1 && task.RepeatCount==1,"Host-owned unlimited repeat uses the same AFK migration");
        Check(panel.GetVisualDescendants().OfType<TextBlock>().Count(label=>label.Text=="完成轮数")==1,
            "Host-owned repetition also shows one count label");
        root.Idle=false;Dispatcher.UIThread.RunJobs();
        Check(panel.GetVisualDescendants().OfType<CheckBox>().All(check=>!check.IsEffectivelyEnabled),
            "Idle bindings keep AFK controls locked while tasks run");
        root.Idle=true;
        task = new MaaInterface.MaaInterfaceTask { Entry="GenericScriptPlayback", Name="通用脚本播放",
            Repeatable=true, RepeatCount=7, Option=[new() { Name="持续播放", Index=0 }] };
        Set(item,"_interfaceItem",task);
        panel.Children.Clear();generator.GenerateCommonPanelContent(panel,item);
        window.Width=360;Draw(window,"generic-playback-finite.png");
        Check(panel.GetVisualDescendants().OfType<TextBlock>().Count(label=>label.Text=="播放次数")==1,
            "Pure playback uses a single playback-count label");
        var continuous=panel.GetVisualDescendants().OfType<CheckBox>().Single();
        var repeat=panel.GetVisualDescendants().OfType<NumericUpDown>().Single();
        Check(repeat.Minimum==1 && repeat.Value==7,"Pure playback has a positive finite count");
        continuous.IsChecked=true;Draw(window,"generic-playback-continuous.png");
        Check(!repeat.IsEffectivelyEnabled && task.RepeatCount==7,"Continuous keeps the saved count disabled");
        continuous.IsChecked=false;Dispatcher.UIThread.RunJobs();
        Check(repeat.IsEffectivelyEnabled && repeat.Value==7,"Turning continuous off restores count");
        Check(!panel.GetVisualDescendants().OfType<TextBlock>().Any(label=>label.Text=="战败处理"),
            "Pure playback never offers combat retry settings");
        root.Idle=false;Dispatcher.UIThread.RunJobs();
        Check(!continuous.IsEffectivelyEnabled && !repeat.IsEffectivelyEnabled,"Running locks task options");
        Check(saves>0,"Changes flow through the host save callback");
        root.Idle=true;
        var combat = new MaaInterface.MaaInterfaceTask { Entry="Arena", Name="竞技场",
            Option=[new() { Name="失败自动重试", Index=0 }, new() { Name="战前心法", Index=0 },
                    new() { Name="战斗录制内容", Index=1 }, new() { Name="挂机模式", Index=0 }] };
        Set(item,"_interfaceItem",combat);
        panel.Children.Clear(); generator.GenerateCommonPanelContent(panel,item); Draw(window);
        var sections = panel.Children.OfType<Expander>().ToList();
        Check(sections.Select(section => section.Name).SequenceEqual(
            new[] { "TaskExecution", "TaskPreparation", "TaskRecording", "TaskDefeat" }),
            "Saved retry-first instances display fixed sibling sections");
        Check(combat.Option.Select(o=>o.Name).SequenceEqual(new[]{"失败自动重试","战前心法","战斗录制内容","挂机模式"}),
            "Display grouping never reorders persisted identifiers");
        var preparation = (StackPanel)sections[1].Content!;
        var mode = preparation.GetVisualDescendants().OfType<ComboBox>().Single();
        mode.SelectedIndex=1; Draw(window);
        var slot=preparation.GetVisualDescendants().OfType<ComboBox>().Single(box=>box!=mode);
        slot.SelectedIndex=1; Draw(window,"battle-preparation-narrow.png");
        var recordingMode = sections[2].GetVisualDescendants().OfType<ComboBox>().Single();
        Check(Grid.GetRow(recordingMode) == 1, "The recording prompt and selector do not overlap at 360px");
        window.Width=540; Draw(window);
        Check(Grid.GetRow(recordingMode) == 0 && Grid.GetColumn(recordingMode) == 1,
            "Wider panels restore the inline selector");
        window.Width=360; Draw(window);
        Check(combat.Option[1].SubOptions!.Single().Index==1,"Selected second mind method is saved");
        mode.SelectedIndex=2; Draw(window);
        Check(preparation.GetVisualDescendants().OfType<ComboBox>().Single(box=>box!=mode).SelectedIndex==1,
            "Changing timing retains the selected mind method");
        sections[1].IsExpanded=false;
        sections[3].IsExpanded=false;
        Draw(window,"task-options-summary.png");
        string Summary(Expander e) => ((StackPanel)e.Header!).Children.OfType<TextBlock>().Last().Text ?? "";
        Check(Summary(sections[1]).Contains("第二心法") && Summary(sections[1]).Contains("进关前")
            && Summary(sections[3])=="关闭重试", "Collapsed headers show the actual independent settings");
        sections[0].GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
        sections[1].IsExpanded=true; Draw(window);
        Check(mode.IsEffectivelyEnabled && Summary(sections[3]).Contains("不限次"), "AFK only locks retry and count");
        mode.SelectedIndex=0; Draw(window);
        Check(preparation.GetVisualDescendants().OfType<ComboBox>().Single()==mode,"Disabled mode hides the target slot");
        foreach (var name in new[] { "竞技场", "悬赏（守卫宝烛）", "通用脚本播放" })
        {
            var example = source.Task!.Single(t => t.Name == name).Clone();
            example.RepeatCount = 7;
            foreach (var option in example.Option!)
            {
                TaskLoader.SetDefaultOptionValue(source, option);
                if (option.Name == "刷取次数") option.Data!["刷取次数"] = "7";
                if (option.Name == "盒子与脚本倍速") option.Index = 1;
                if (option.Name == "竞技场对手") option.Index = 4;
            }
            Set(item, "_interfaceItem", example);
            panel.Children.Clear(); generator.GenerateCommonPanelContent(panel, item); Draw(window);
            var headers = panel.Children.OfType<Expander>().ToDictionary(e => e.Name!);
            foreach (var expander in headers.Values) expander.IsExpanded = false;
            Draw(window, "summary-" + example.Entry + ".png");
            var execution = Summary(headers["TaskExecution"]);
            Check(execution.Contains("2 倍"), "Execution summary includes current speed");
            if (name == "竞技场") Check(execution.Contains("7 次") && execution.Contains("第 5 位普通对手"), "Arena opponent and count");
            if (name == "悬赏（守卫宝烛）") Check(Summary(headers["TaskRecording"]) == "录制包含返回地图", "Legacy recording option");
            if (name == "通用脚本播放") Check(execution.Contains("播放 7 次"), "Playback phrasing");
        }
        var adventure = new MaaInterface.MaaInterfaceTask { Entry="生存大冒险_入口", Name="生存大冒险·自动答题",
            Option=[new() { Name="生存大冒险答题策略", Index=0 }] };
        Set(item,"_interfaceItem",adventure);
        panel.Children.Clear();generator.GeneratePanelContent(panel,item); Draw(window);
        var strategy = panel.GetVisualDescendants().OfType<ComboBox>().Single();
        Check(strategy.SelectedIndex==0 && strategy.IsEffectivelyEnabled, "Adventure defaults to DP");
        strategy.SelectedIndex=1; Draw(window,"adventure-strategy.png");
        Check(adventure.Option[0].Index==1, "Reinforcement learning selection is saved by the host");
        var hint = panel.GetVisualDescendants().OfType<TextBlock>().Single(t=>t.Name=="AdventureStrategyHint");
        Check(Grid.GetRow(strategy)==1 && strategy.Bounds.Width>=240 && hint.Text!.Contains("PPO")
            && hint.Text.Contains("DP") && hint.IsEffectivelyVisible,
            "Narrow adventure card shows the whole strategy field and an explanation");
        window.Width=540; Draw(window);
        Check(Grid.GetRow(strategy)==0 && strategy.SelectedIndex==1, "Wide adventure card preserves selection");
        window.Width=360; Draw(window);
        panel.Children.Clear();generator.GenerateCommonPanelContent(panel,item); Draw(window);
        Check(panel.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex==1,
            "Restoring an instance preserves the actor selection");
        var pureProcessor=Empty<MaaProcessor>();Set(pureProcessor,"_inputOnlyPlayback",true);
        Check(pureProcessor.GetTaskerAsync().GetAwaiter().GetResult()==null,"Pure playback cannot initialize a capture controller");
        pureProcessor.MeasureScreencapPerformanceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check(pureProcessor.PostScreencapPipelined()==null,"Live preview cannot queue screenshots in pure mode");
        Check(pureProcessor.GetBitmapImage()==null && pureProcessor.GetLiveViewCached()==null,"Direct preview also stays empty");
        var iterations=0;
        var finite=new MFATask {Count=3,MaaAction=()=> {iterations++;return Task.FromResult(MaaFramework.Binding.MaaJobStatus.Succeeded);} };
        Check(finite.Run(CancellationToken.None).GetAwaiter().GetResult().Status==MFATask.MFATaskStatus.SUCCEEDED && iterations==3,
            "The existing host scheduler plays the exact finite count without a Maa tasker");
        using var stop=new CancellationTokenSource();iterations=0;
        var unlimited=new MFATask {Count=-1,MaaAction=()=> {if(++iterations==5)stop.Cancel();return Task.FromResult(MaaFramework.Binding.MaaJobStatus.Succeeded);} };
        Check(unlimited.Run(stop.Token).GetAwaiter().GetResult().Status==MFATask.MFATaskStatus.STOPPED && iterations==5 && unlimited.Count==-1,
            "Continuous playback remains unlimited and stops through the host token");
        iterations=0;
        var failed=new MFATask {Count=3,ContinueOnError=false,MaaAction=()=> {iterations++;return Task.FromResult(MaaFramework.Binding.MaaJobStatus.Failed);} };
        Check(failed.Run(CancellationToken.None).GetAwaiter().GetResult().Status==MFATask.MFATaskStatus.FAILED && iterations==1,
            "A failed playback is not counted or retried as success");
        VerifyContinuedFailureCount();
        VerifySpeedTaskLifecycle(source,panel,item,generator,window,root);
        VerifyIdleGameMonitoring();
        window.Close();
        Console.WriteLine("PASS actual built task options: one count label, AFK dependencies, saved values, legacy migration; no app/controllers/processes created.");
    }

    private static void VerifyContinuedFailureCount()
    {
        // Supply the host only for the actual iteration callbacks so the test
        // never starts a timer, initializes telemetry, or writes application logs.
        var row = Empty<DragItemViewModel>();
        row.RunId = 43;
        row.RunState = TaskRunState.Running;
        var vm = Empty<TaskQueueViewModel>();
        Set(vm, "_taskRunId", row.RunId);
        var counts = new List<int>();
        var task = new MFATask { Count=3, ContinueOnError=true, RunId=row.RunId, SourceItem=row };
        task.MaaAction = () =>
        {
            counts.Add(row.CompletedRunCount);
            task.OwnerViewModel = counts.Count == 3 ? null : vm;
            return Task.FromResult(counts.Count == 1
                ? MaaFramework.Binding.MaaJobStatus.Failed : MaaFramework.Binding.MaaJobStatus.Succeeded);
        };
        var result = task.Run(CancellationToken.None).GetAwaiter().GetResult();
        Check(result.Status == MFATask.MFATaskStatus.FAILED && result.ContinueQueue
            && counts.SequenceEqual(new[] {0, 0, 1}), "Continue-on-error preserves failure and counts only successful iterations");
    }

    private static void VerifyIdleGameMonitoring()
    {
        // No constructor, process or controller: dependencies after the idle
        // gate remain deliberately unset, so touching them would fault the loop.
        var service=Empty<GameManagementService>();
        using var lifetime=new CancellationTokenSource();
        var schedule=new GameRestartSchedule();
        var options=new GameManagementOptions {RestartOnMemory=true};
        schedule.Observe(options,2_000_000_000,1,DateTimeOffset.UnixEpoch,true);
        schedule.Observe(options,2_000_000_000,1,DateTimeOffset.UnixEpoch.AddSeconds(5),true);
        Set(service,"_processor",Empty<MaaProcessor>()); Set(service,"_sync",new object());
        Set(service,"_schedule",schedule); Set(service,"_lifetime",lifetime);
        Set(service,"_identity",new TaskProcessIdentity(-1,1,"unused.exe"));
        var method=typeof(GameManagementService).GetMethod("MonitorAsync",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var monitor=Task.Run(()=>(Task)method.Invoke(service,null)!);
        try
        {
            Task.Delay(5500).GetAwaiter().GetResult();
            Check(!monitor.IsCompleted,"Idle monitor skips all process and operation dependencies");
            Check(schedule.PendingReason==null,"Idle monitor clears an old memory request");
        }
        finally {lifetime.Cancel();monitor.GetAwaiter().GetResult();}
        Console.WriteLine("PASS actual idle monitoring: no process sampling or restart dispatch.");
    }

    private static void VerifySpeedTaskLifecycle(MaaInterface source,StackPanel panel,DragItemViewModel item,
        TaskOptionGenerator generator,Window window,RootViewModel root)
    {
        var calls=new List<string>();
        var task=new MFATask {Count=3,MaaAction=()=> {calls.Add("play");return Task.FromResult(MaaFramework.Binding.MaaJobStatus.Succeeded);},
            CompletionCleanup=()=> {calls.Add("cleanup");return Task.CompletedTask;} };
        Check(task.Run(CancellationToken.None).GetAwaiter().GetResult().Status==MFATask.MFATaskStatus.SUCCEEDED
            && calls.SequenceEqual(new[]{"play","play","play","cleanup"}),"One speed cleanup follows all host repetitions");
        using var cancellation=new CancellationTokenSource();calls.Clear();
        task.Count=-1;task.MaaAction=()=> {calls.Add("play");cancellation.Cancel();return Task.FromResult(MaaFramework.Binding.MaaJobStatus.Succeeded);};
        Check(task.Run(cancellation.Token).GetAwaiter().GetResult().Status==MFATask.MFATaskStatus.STOPPED
            && calls.SequenceEqual(new[]{"play","cleanup"}),"Manual stop still awaits native reset");
        calls.Clear();task.Count=1;task.MaaAction=()=>Task.FromResult(MaaFramework.Binding.MaaJobStatus.Failed);
        Check(task.Run(CancellationToken.None).GetAwaiter().GetResult().Status==MFATask.MFATaskStatus.FAILED && calls.Count==1,
            "Failed task also releases native speed once");
        task.ContinueOnError=true;task.MaaAction=()=>Task.FromResult(MaaFramework.Binding.MaaJobStatus.Succeeded);
        task.CompletionCleanup=()=>throw new InvalidOperationException("reset not confirmed");
        var failure=task.Run(CancellationToken.None).GetAwaiter().GetResult();
        Check(failure.Status==MFATask.MFATaskStatus.FAILED && !failure.ContinueQueue,"A failed native reset cannot continue the queue");
        var normal=new NativeBoxSpeedSession(1);
        Check(normal.EnsureAsync(Empty<MaaProcessor>(),null,CancellationToken.None).GetAwaiter().GetResult()==null,
            "Default 1x never starts a worker, captures, or reads window state");
        normal.CloseAsync().GetAwaiter().GetResult();
        var remembered=NativeBoxSpeedSession.WithProof("{}",new System.Text.Json.Nodes.JsonObject { ["state"]="ready",["speed"]=2 });
        var cleared=System.Text.Json.Nodes.JsonNode.Parse(NativeBoxSpeedSession.WithProof(remembered,null))!.AsObject();
        var settings=TaskScriptPlan.Parameters(cleared,"脚本任务设置");
        Check(settings["box_speed"]!.GetValue<int>()==1 && settings["box_speed_proof"]==null,
            "A default-speed task clears a previous task's native confirmation");
        var choices=source.Option!["盒子与脚本倍速"].Cases!;
        for(var index=0;index<2;index++)
        {
            var parameters=JsonConvert.SerializeObject(choices[index].PipelineOverride);
            Check(NativeBoxSpeedSession.Read(parameters,"Mainline_001")==index+1
                && NativeBoxSpeedSession.Read(parameters,GenericScriptPlayback.Entry)==index+1,
                "The same option controls farming and generic playback");
        }
        var selection=new MaaInterface.MaaInterfaceTask {Name="speed",Entry=GenericScriptPlayback.Entry,
            Option=[new(){Name="持续播放",Index=0},new(){Name="盒子与脚本倍速",Index=0}]};
        Set(item,"_interfaceItem",selection);panel.Children.Clear();generator.GenerateCommonPanelContent(panel,item);
        window.Width=360;Draw(window,"native-speed-default.png");
        var combo=panel.GetVisualDescendants().OfType<ComboBox>().Single(c=>c.Items.OfType<MaaInterface.MaaInterfaceOptionCase>().Any(v=>v.Name=="2 倍"));
        Check(combo.SelectedIndex==0,"Native speed defaults to 1x in a narrow layout");
        combo.SelectedIndex=1;Dispatcher.UIThread.RunJobs();
        Check(selection.Option[1].Index==1,"2x selection uses the host's saved task option");
        root.Idle=false;Dispatcher.UIThread.RunJobs();
        Check(!combo.IsEffectivelyEnabled,"Running tasks cannot change the selected factor");
        root.Idle=true;
        Console.WriteLine("PASS native-speed options and task-wide cleanup: repetition, cancellation, failure, and failed-reset queue stop.");
    }
    private static void Draw(Window window,string? name=null)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        using var image=new RenderTargetBitmap(new PixelSize((int)window.Width,(int)window.Height),new Vector(96,96));
        image.Render(window);
        if(name!=null && Environment.GetEnvironmentVariable("TASK_OPTIONS_RENDER_DIR") is {} folder)
        { Directory.CreateDirectory(folder); image.Save(Path.Combine(folder,name)); }
    }

    private static void VerifyRunFeedback()
    {
        var owner = Empty<MaaProcessor>();
        var other = Empty<MaaProcessor>();
        var item = Empty<DragItemViewModel>();
        var queue = Empty<TaskQueueViewModel>();
        Set(queue, "_processorField", owner);
        Set(owner, "<InstanceId>k__BackingField", FixtureId());
        Set(owner, "<LogItemViewModels>k__BackingField", Activator.CreateInstance(typeof(MaaProcessor).GetProperty("LogItemViewModels")!.PropertyType));
        item.OwnerViewModel = queue;
        item.RunId = 12;
        item.RunState = TaskRunState.Running;
        var reporter = new TaskRunReporter(owner, item, 12);
        string Signal(long job, string stage, string reason = "", string run = "") =>
            "[task_progress] " + JsonConvert.SerializeObject(new { job, stage, reason, retries = 1, slot = 2, run });
        using (reporter.Begin(false))
        {
            TaskRunReporter.Bind(owner, 78);
            TaskRunReporter.Consume(owner, Signal(78,"loading"));
            TaskRunReporter.Consume(other, Signal(78,"playback"));
            TaskRunReporter.Consume(owner, Signal(77,"playback"));
            Dispatcher.UIThread.RunJobs();
            Check(item.Feedback?.Stage=="等待加载", "Stale jobs and parallel processors cannot overwrite the active queue item");
            var id = Guid.NewGuid().ToString();
            TaskRunReporter.Consume(owner, Signal(78,"confirmed",run:id));
            TaskRunReporter.Consume(owner, Signal(78,"confirmed",run:id));
            Dispatcher.UIThread.RunJobs();
            Check(item.Feedback?.Confirmed == 1, "Repeated finish notification only advances once");
            TaskRunReporter.Consume(owner, Signal(78,"confirmed",run:Guid.NewGuid().ToString()));
            TaskRunReporter.Consume(owner, Signal(78,"confirmed",run:id));
            Dispatcher.UIThread.RunJobs();
            Check(item.Feedback?.Confirmed == 2, "Out-of-order A-B-A must not inflate the UI count");
            TaskRunReporter.UseManagedCounts(owner);
            TaskRunReporter.Consume(owner, Signal(78,"confirmed",run:Guid.NewGuid().ToString()));
            TaskRunReporter.Update(owner, state => state with { Phase="restart", Restarts=2 });
            TaskRunReporter.Consume(owner, Signal(78,"mind"));
            TaskRunReporter.Consume(owner, Signal(78,"failure","mind_bag_close_failed"));
            Dispatcher.UIThread.RunJobs();
            item.RunState = TaskRunState.Failed;
            var result = item.Feedback!;
            Check(result.Confirmed==2 && result.Restarts==2 && result.Retries==1 && result.Failed
                && result.Advice.Contains("第二心法已选中"), "Confirmed count, retry, restart and typed cause");
            Check(!(result with { Cause=@"账号角色C:\secret\my.json" }).SafeSummary.Contains("secret"),
                "Unknown worker errors never appear in the copyable summary");
            Dispatcher.UIThread.RunJobs();
            Check(result.LogMarker.Length > 0 && result.SafeSummary.Contains(result.LogMarker)
                && owner.LogItemViewModels.Count(l => l.Content.StartsWith(result.LogMarker, StringComparison.Ordinal)) == 1,
                "The same sanitized key must identify a single specific failure in the log");
            var logs = new ItemsControl { ItemsSource = owner.LogItemViewModels };
            var logWindow = new Window { Width = 340, Height = 140, Content = new ScrollViewer { Content = logs } };
            logWindow.Show(); Draw(logWindow);
            var locate = typeof(MFAAvalonia.Views.UserControls.RunFeedbackView).GetMethod("TryLocate", BindingFlags.Static | BindingFlags.NonPublic)!;
            Check((bool)locate.Invoke(null, [logs, result])!, "Matching marker locates the actual item");
            owner.LogItemViewModels.Clear(); Draw(logWindow);
            Check(!(bool)locate.Invoke(null, [logs, result])!, "Retired logs cannot navigate to a newer failure");
            logWindow.Close();
            var feedback = new MFAAvalonia.Views.UserControls.RunFeedbackView { DataContext=result };
            var window = new Window { Width=300,Height=240,Content=feedback };
            window.Show(); Draw(window, "failed-feedback.png");
            Check(feedback.IsVisible && feedback.GetVisualDescendants().OfType<Button>().Count(b=>b.IsEffectivelyVisible)==2,
                "Failure offers the log and safe-copy actions in a narrow row");
            window.Close();
            TaskRunReporter.Consume(owner, Signal(78,"loading"));
            item.RunId=13; item.RunState=TaskRunState.Queued;
            Dispatcher.UIThread.RunJobs();
            Check(item.Feedback==null,"Late callback cannot restore a previous run's feedback");
        }
        TaskRunReporter.Consume(owner, Signal(78,"failure","blocked_dialog"));
        Dispatcher.UIThread.RunJobs();
        Check(item.Feedback==null,"Finished worker cannot publish after cleanup");
        item.RunState = TaskRunState.Running;
        using (new TaskRunReporter(owner, item, 13).Begin(true))
        {
            Dispatcher.UIThread.RunJobs();
            item.CompletedRunCount = 2;
            Check(item.Feedback?.Progress.Contains("已播放 2 次") == true && !item.Feedback.Progress.Contains("已确认"),
                "Input-only progress counts completed plays, not game wins");
        }
        Check(!TaskRunReporter.Failure(owner, "private_path").Contains("private_path"),
            "A detached worker cannot put a raw error into the failure explanation");
    }

    private static void VerifyManualTaskLoading(MaaInterface source)
    {
        var config = Empty<InstanceConfiguration>();
        Set(config,"_instanceId","manual-task-test");
        Set(config,"_config",new Dictionary<string,object> { [ConfigurationKeys.InstancePresetKey]="" });
        var processor = Empty<MaaProcessor>();
        Set(processor,"<InstanceConfiguration>k__BackingField",config);
        var vm = Empty<TaskQueueViewModel>(); Set(vm,"_processorField",processor);
        var legacy = JsonConvert.DeserializeObject<MaaInterface.MaaInterfaceTask>("{\"name\":\"Legacy\",\"entry\":\"Old\"}")!;
        var manual = JsonConvert.DeserializeObject<MaaInterface.MaaInterfaceTask>("{\"name\":\"Mainline\",\"entry\":\"Stage001\",\"default_add\":false,\"default_check\":false}")!;
        Check(legacy.DefaultAdd!=false && manual.DefaultAdd==false && manual.Clone().DefaultAdd==false,"Clone preserves manual-only metadata and legacy defaults");
        var merged=legacy.Clone(); merged.Merge(manual); merged.Merge(legacy);
        Check(merged.DefaultAdd==false,"Absent metadata in a later resource does not restore auto-add");
        var definitions = new List<MaaInterface.MaaInterfaceTask> { legacy, manual };
        var loader = new TaskLoader(new MaaInterface { Task=definitions },vm);
        var sync = typeof(TaskLoader).GetMethod("SynchronizeTaskItems",BindingFlags.Instance|BindingFlags.NonPublic)!;
        (List<DragItemViewModel> Rows,List<string> History) Refresh(List<string> history,List<DragItemViewModel> rows)
        {
            object[] args = [history,rows,definitions];
            var result = ((List<DragItemViewModel>,List<DragItemViewModel>))sync.Invoke(loader,args)!;
            return (result.Item1,(List<string>)args[0]);
        }
        var fresh = Refresh([],[]);
        Check(fresh.Rows.Count==1 && fresh.Rows[0].InterfaceItem.Name=="Legacy","Fresh queues omit manual-only tasks");
        manual.Check=true;
        var chosen = new DragItemViewModel(manual.Clone()) { OwnerViewModel=vm };
        var restored = Refresh(["Mainline<|||>Stage001"],[chosen]);
        Check(restored.Rows.Contains(chosen) && chosen.InterfaceItem.Check==true,"Explicit + additions and checked state survive reload");
        var removed = Refresh(["Mainline<|||>Stage001"],[]);
        Check(removed.Rows.All(row=>row.InterfaceItem.Name!="Mainline"),"Deleted manual tasks stay deleted");
        Check(definitions.Count==2 && definitions.Any(task=>task.Name=="Mainline"),"Definition stays available to the + task source");
        definitions=source.Task!;
        var actual=new TaskLoader(source,vm);
        object[] actualArgs=[new List<string>(),new List<DragItemViewModel>(),definitions];
        var actualRows=((List<DragItemViewModel>,List<DragItemViewModel>))sync.Invoke(actual,actualArgs)!;
        Check(actualRows.Item1.All(row=>row.InterfaceItem?.DefaultAdd!=false),"Real mainline definitions never populate fresh queues");
        var mainline=definitions.Where(task=>task.Entry?.StartsWith("Mainline_")==true).ToList();
        var stages=mainline.Select(task=>task.Entry).Order().ToArray();
        Check(stages.Length>=66 && stages.SequenceEqual(Enumerable.Range(1,stages.Length).Select(n=>$"Mainline_{n:D3}")),
            "Mainline includes stage 66 and has no gaps or duplicate entries");
        Check(mainline.All(task=>task.DefaultAdd==false),"All mainline stages are explicitly add-only");
        using var addDialog=new AddTaskDialogViewModel(null!,definitions.Select(task=>new DragItemViewModel(task.Clone())).ToList(),vm);
        Check(addDialog.Sources.Select(item=>item.Source?.InterfaceItem?.Entry)
            .Where(entry=>entry?.StartsWith("Mainline_")==true).Order().SequenceEqual(stages),
            "The real + dialog offers every mainline task");
        Check(mainline.SelectMany(task=>task.Group??[]).Distinct().Count()==6,"Mainline tasks use six native map groups");
        var selected=definitions.Where(task=>task.DefaultAdd==false).Select(task=>new DragItemViewModel(task.Clone()){OwnerViewModel=vm}).ToList();
        actualArgs=[selected.Select(row=>row.InterfaceItem!.Name+"<|||>"+row.InterfaceItem.Entry).ToList(),selected,definitions];
        var restoredActual=((List<DragItemViewModel>,List<DragItemViewModel>))sync.Invoke(actual,actualArgs)!;
        Check(selected.All(row=>restoredActual.Item1.Contains(row)),"Mainline, legacy presets and arena selections survive reload");
        Console.WriteLine("PASS actual task loader: legacy auto-add, manual-only fresh queues, explicit additions and deleted-task history.");
    }
}
internal sealed class TestApp : Application { public override void Initialize() { Styles.Add(new FluentTheme()); Styles.Add(new SukiUI.SukiTheme()); } }
