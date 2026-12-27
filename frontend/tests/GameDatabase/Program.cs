using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MFAAvalonia.Services;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Views.Pages;

internal static class Program
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;
    private static void PumpUntil(Func<bool> done)
    {
        // RunJobs drains queued work but does not run the headless platform's
        // timer loop. Pump a DispatcherFrame so the real debounce can fire.
        var frame = new DispatcherFrame();
        var elapsed = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_,_) => { if (done() || elapsed.Elapsed > TimeSpan.FromSeconds(10)) frame.Continue=false; };
        timer.Start();
        try { Dispatcher.UIThread.PushFrame(frame); }
        finally { timer.Stop(); }
        Dispatcher.UIThread.RunJobs(); Check(done(), "Headless page operation timed out");
    }
    [STAThread]
    public static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static int Run(string[] args)
    {
        var renderDirectory=Environment.GetEnvironmentVariable("GAME_DATABASE_RENDER_DIR");
        AppBuilder.Configure<TestApplication>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
            { UseHeadlessDrawing=renderDirectory==null && TestApplication.ThemeDirectory==null }).SetupWithoutStarting();
        var root = args.Length > 0 ? args[0] : Path.Combine(Environment.CurrentDirectory,"agent","data","game_database");
        var catalog = GameDatabaseCatalog.Load(root);
        var reviewed=catalog.Entries.Where(e=>e.Behavior!=null).ToArray();
        Check(reviewed.Length==6 && reviewed.Select(e=>e.Name).ToHashSet().SetEquals(
            new[]{"诛仙剑","戮仙剑","陷仙剑","绝仙剑","巨水灵","香音神"}),"Keep the original five Boss trees and the reviewed Xiangyin profile");
        ValidateXiangyin(catalog);
        var sword=catalog.Entries.Single(e=>e.Name=="绝仙剑");
        Check(sword.Behavior!.MonsterIds.SequenceEqual(new[]{"3627"}),"Tree scope binds the normal variant rather than every namesake");
        Check(catalog.Search("瞬移判定","Boss").Any(e=>e.Name=="戮仙剑"),"Behavior conditions are searchable");
        ValidateBehaviorFiles(root);
        var boss = catalog.Entries.Single(entry => entry.Name == "九尾天狐");
        Check(GameDatabasePresentation.Facts(boss).All(fact => fact.Label != "编号"), "Player facts exclude technical IDs");
        Check(GameDatabasePresentation.Stat(new("命中","0.03;0.04")) == "3% ～ 4%", "Stat ranges use readable percentages");
        Check(GameDatabasePresentation.Stat(new("攻击","404;520")) == "404 ～ 520", "Stat ranges preserve numeric meaning");
        Check(GameDatabasePresentation.Stat(new("破魔","0.1"))=="10%", "Magic penetration is a percentage");
        Check(GameDatabasePresentation.Stat(new("生命增幅（比例）","0.125"))=="12.5%", "Ratio variants use percent units");
        Check(GameDatabasePresentation.FormatText("魔抗: 0.05;0.07\n魔抗+ 0.007\n防御+ 5.4\n暴击: 4%-6%")
            =="魔抗: 5% ～ 7%\n魔抗+ 0.7%\n防御+ 5.4\n暴击: 4% ～ 6%", "Inline attributes convert ratios once while absolute values stay numeric");
        var recipe=GameDatabasePresentation.Facts(catalog.Search("朱电霹雳棍")[0]).First(f=>f.Label=="制作方法");
        Check(string.Concat(catalog.LinkSpans(recipe).Select(s=>s.Text))==recipe.Value,"Links preserve the complete fact text");
        Check(catalog.LinkSpans(recipe).Any(s=>s.Text=="七彩晶" && catalog.FindLinkEntry(s.Target!)?.Name=="七彩晶"),"Recipes resolve to stable local entries");
        var unsafeFact=new GameFact("用途","禁止链接") { Links=[new("禁止链接","file:///C:/Windows")] };
        Check(catalog.LinkSpans(unsafeFact).All(span=>span.Target==null),"Disallowed links remain harmless text");
        Check(catalog.Search("复活8次", "Boss").Any(entry => entry.Name=="九尾天狐"), "Skill descriptions are searchable");
        Check(catalog.Entries.Count > 2000,"Catalogue should contain the audited official indexes");
        Check(catalog.Search("琉璃宫", "Boss").Any(e=>e.Name=="九尾天狐"),"Boss acquisition/location search");
        Check(catalog.Search("朱电霹雳棍")[0].Name=="朱电霹雳棍","Exact name ranks first");
        Check(catalog.Search("七彩晶", "装备").Any(e=>e.Name=="朱电霹雳棍"),"Recipe is searchable");
        Check(catalog.Search("不存在的材料abcdef").Length==0,"Empty search");
        Check(!GameDatabaseCatalog.IsReferenceUrl("file:///C:/Windows") && !GameDatabaseCatalog.IsReferenceUrl("https://news.4399.com.evil.invalid/x"),"Reference URL policy");
        var calls=0;
        var model=new GameDatabaseViewModel(()=> { if (++calls==1) throw new IOException("injected load failure"); return catalog; });
        var view=new GameDatabaseView(model);
        var window=new Window { Width=1150,Height=760,Content=view };
        void Capture(string name)
        {
            if (renderDirectory==null) return;
            Directory.CreateDirectory(renderDirectory);
            var app=Application.Current!;
            var original=app.RequestedThemeVariant;
            try
            {
                foreach (var theme in new[]{ThemeVariant.Light,ThemeVariant.Dark})
                {
                    app.RequestedThemeVariant=theme;
                    if (TestApplication.ThemeDirectory!=null)
                    {
                        // Allow Suki's animated foreground brushes to settle before sampling pixels.
                        var elapsed=Stopwatch.StartNew();
                        PumpUntil(()=>{ AvaloniaHeadlessPlatform.ForceRenderTimerTick(); return elapsed.ElapsedMilliseconds>=200; });
                    }
                    var suffix=theme==ThemeVariant.Dark ? "-dark" : "";
                    Render(window,Path.Combine(renderDirectory,name+suffix+".png"));
                }
            }
            finally { app.RequestedThemeVariant=original; }
        }
        void CaptureBehavior(TreeView tree, string name)
        {
            if (renderDirectory==null) return;
            var scroll=Field<ScrollViewer>(view,"_detailScroll");
            window.UpdateLayout();
            var top=tree.TranslatePoint(default,scroll)!.Value.Y;
            scroll.Offset=new Vector(0,Math.Max(0,scroll.Offset.Y+top-96));
            Capture(name);
        }
        void CheckTourTargets()
        {
            window.UpdateLayout();
            bool Visible(Control c) => c.IsEffectivelyVisible && c.Bounds.Width > 0 && c.Bounds.Height > 0;
            var shortcuts=Field<Control>(view,"_entryHeader").IsVisible ? "_shortcuts" : "_detailScroll";
            foreach (var (step, field) in new[] { ("database_search","_filters"),
                ("database_results","_results"), ("database_details",shortcuts) })
            {
                Check(view.FindGuideTarget(step, Visible) == Field<Control>(view,field), "Tour anchors the visible control for " + step);
                Check(view.FindGuideTarget(step, _ => false) == null, "Clipped controls never receive a stale highlight");
            }
            Check(view.FindGuideTarget("unknown", Visible) == null,"Unknown tour steps need no target");
        }
        window.Show();
        PumpUntil(()=>Field<Button>(view,"_retry").IsVisible);
        CheckTourTargets();
        Check(calls==1 && Field<Button>(view,"_retry").IsVisible, "A tour must not retry a failed load");
        var retry=Field<Button>(view,"_retry");retry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        PumpUntil(()=>Field<GameDatabaseCatalog?>(view,"_catalog")!=null);
        Check(calls==2,"Failed initialization must retry");
        var results=Field<ListBox>(view,"_results");Check(results.ItemCount==60,"Result pages stay bounded");
        Check((results.SelectedItem as GameDatabaseEntry)?.Published==catalog.Entries.Max(e=>e.Published),
            "Browsing starts with the latest article without changing exact-name search");
        CheckTourTargets();
        Capture("database-index");
        void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var first=results.SelectedItem;
        Click(Field<Button>(view,"_next"));
        Check(Field<int>(view,"_pageIndex")==1 && results.SelectedIndex==0 && results.SelectedItem!=first,
            "Next page selects the next group of articles");
        Click(Field<Button>(view,"_previous"));
        Check(results.SelectedItem==first && !Field<Button>(view,"_previous").IsEnabled,"Previous returns to the newest record");
        var category=Field<ComboBox>(view,"_category");
        var subtype=Field<ComboBox>(view,"_subtype");
        category.SelectedItem="Boss"; subtype.SelectedItem="主线BOSS";
        Check(results.ItemCount>0 && results.Items.Cast<GameDatabaseEntry>().All(e=>e.Category=="Boss" && e.Subtype=="主线BOSS"),
            "Category and subtype filters work together");
        category.SelectedIndex=0;
        Check(subtype.SelectedIndex==0 && results.SelectedItem==first,"Changing category resets the subtype and page");
        var search=Field<TextBox>(view,"_search");search.Text="九尾天狐";
        var expected=catalog.Search("九尾天狐");
        Check(expected.Length==6,"Boss query includes its five drop recipes");
        PumpUntil(()=>results.ItemCount==expected.Length);
        Check((results.SelectedItem as GameDatabaseEntry)?.Name=="九尾天狐","Exact Boss result is selected first");
        Check(view.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t=>t.Text?.Contains("破魔珠璃")==true)
            || view.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="破魔珠璃"),"Boss skills are rendered");
        Capture("database");
        search.Text="朱电霹雳棍";
        PumpUntil(()=>(results.SelectedItem as GameDatabaseEntry)?.Name=="朱电霹雳棍");
        Check(Field<Avalonia.Media.Imaging.Bitmap?>(view,"_bitmap")!=null,"Selected equipment decodes its packaged icon");
        window.UpdateLayout();Dispatcher.UIThread.RunJobs();
        var materialLink=view.GetVisualDescendants().OfType<HyperlinkButton>().First(link=>Avalonia.Automation.AutomationProperties.GetName(link)=="七彩晶");
        var linkLabel=(TextBlock)materialLink.Content!;
        var paragraph=materialLink.GetVisualAncestors().OfType<SelectableTextBlock>().First();
        var baseline=linkLabel.TranslatePoint(new Point(0,linkLabel.TextLayout.TextLines[0].Baseline),paragraph)!.Value.Y;
        Check(Math.Abs(baseline-paragraph.TextLayout.TextLines[0].Baseline)<1.1,"Inline link glyphs share the prose baseline");
        materialLink.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(Field<GameDatabaseEntry?>(view,"_currentEntry")?.Name=="七彩晶","Inline hyperlink opens the material without launching a browser");
        Capture("database-material");
        Field<Button>(view,"_back").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(Field<GameDatabaseEntry?>(view,"_currentEntry")?.Name=="朱电霹雳棍" && search.Text=="朱电霹雳棍","Back restores the previous entry and preserves search");
        Capture("database-equipment");
        search.Text="香音神 腰鼓男";
        PumpUntil(()=>(results.SelectedItem as GameDatabaseEntry)?.Id=="4399-1017744");
        window.UpdateLayout();Dispatcher.UIThread.RunJobs();
        var valleyTree=view.GetVisualDescendants().OfType<TreeView>().Single(t=>t.Name=="BossBehaviorTree");
        var valleyRoots=valleyTree.ItemsSource!.Cast<TreeViewItem>().ToArray();
        Check(valleyRoots.Any(t=>t.IsExpanded && t.ItemsSource!.Cast<TreeViewItem>().Any()),
            "The valley search opens a populated Xiangyin behavior tree");
        Check(valleyRoots.All(t=>!string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetHelpText(t))),
            "Xiangyin branch sources are available to screen readers");
        var viewport=Field<ScrollViewer>(view,"_detailScroll");
        void Jump(string name)
        {
            var button=Field<WrapPanel>(view,"_shortcuts").Children.OfType<Button>()
                .Single(b=>Avalonia.Automation.AutomationProperties.GetName(b)==name);
            var center=button.TranslatePoint(new Point(button.Bounds.Width/2,button.Bounds.Height/2),window)!.Value;
            window.MouseDown(center,MouseButton.Left);window.MouseUp(center,MouseButton.Left);
            Dispatcher.UIThread.RunJobs();window.UpdateLayout();
        }
        Jump("技能");
        var skillsY=viewport.Offset.Y;
        Check(skillsY>0,"Skills shortcut scrolls past the overview");
        Jump("行为树");
        var treeY=viewport.Offset.Y;
        Check(treeY>skillsY,"Behavior tree shortcut bypasses the skills");
        Jump("属性"); Check(viewport.Offset.Y>treeY,"Attributes shortcut bypasses the behavior tree");
        Check(viewport.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text?.Contains("魔音幽谷-BOSS")==true),
            "Single-variant attributes retain the client scenario");
        Check(!GameDatabasePresentation.VariantTitle(new("example","0",[],[])).Contains("0 级"),
            "Missing level does not appear as level zero");
        Jump("来源"); Check(viewport.Offset.Y>treeY,"Sources remain reachable");
        Jump("概览"); Check(viewport.Offset.Y==0,"Overview jumps back to the top");
        Capture("database-xiangyin");
        CaptureBehavior(valleyTree,"boss-behavior-xiangyin");
        search.Text="绝仙剑";
        PumpUntil(()=>(results.SelectedItem as GameDatabaseEntry)?.Name=="绝仙剑");
        window.Height=900;window.UpdateLayout();Dispatcher.UIThread.RunJobs();
        var tree=view.GetVisualDescendants().OfType<TreeView>().Single(t=>t.Name=="BossBehaviorTree");
        var treeRoots=tree.ItemsSource!.Cast<TreeViewItem>().ToArray();
        Check(treeRoots.Length==2 && treeRoots.All(t=>t.IsExpanded),"Action and judgment roots start open");
        Check(treeRoots[0].ItemsSource!.Cast<TreeViewItem>().Any(t=>Avalonia.Automation.AutomationProperties.GetName(t)?.Contains("不高于 90%") == true),"Conditional healing branch is rendered");
        var judgment=treeRoots[1];judgment.BringIntoView();window.UpdateLayout();Dispatcher.UIThread.RunJobs();
        Check(judgment.Focus(),"Behavior tree supports keyboard focus");
        judgment.IsSelected=true;
        window.KeyPressQwerty(PhysicalKey.ArrowLeft,RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.ArrowLeft,RawInputModifiers.None);Dispatcher.UIThread.RunJobs();
        Check(!judgment.IsExpanded,"Keyboard left collapses the selected tree branch");
        window.KeyPressQwerty(PhysicalKey.ArrowRight,RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.ArrowRight,RawInputModifiers.None);Dispatcher.UIThread.RunJobs();
        Check(judgment.IsExpanded,"Keyboard right expands the selected tree branch");
        CaptureBehavior(tree,"boss-behavior");
        window.Width=640;window.Height=960;Dispatcher.UIThread.RunJobs();window.UpdateLayout();
        var attackBranch=treeRoots[0].ItemsSource!.Cast<TreeViewItem>().First(t=>Avalonia.Automation.AutomationProperties.GetName(t)?.StartsWith("分支计时") == true);
        var visibleTitle=((StackPanel)attackBranch.Header!).Children.OfType<TextBlock>().First();
        var right=visibleTitle.TranslatePoint(new Point(visibleTitle.Bounds.Width,0),tree)!.Value.X;
        Check(right<=tree.Bounds.Width+1,"Long behavior conditions wrap within a narrow tree");
        CaptureBehavior(tree,"boss-behavior-narrow");
        window.Width=1150;window.Height=760;Dispatcher.UIThread.RunJobs();
        search.Text="九尾天狐";
        PumpUntil(()=>(results.SelectedItem as GameDatabaseEntry)?.Name=="九尾天狐");
        window.Width=640;Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Check(results.TranslatePoint(new Point(0,results.Bounds.Height),Field<ScrollViewer>(view,"_detailScroll"))?.Y<=1,
            "Narrow page stacks details below results");
        CheckTourTargets();
        Check(search.Text=="九尾天狐" && (results.SelectedItem as GameDatabaseEntry)?.Name=="九尾天狐",
            "Tour preserves the current search and selection");
        Capture("database-narrow");
        // Switching sidebar pages before debounce must apply the pending
        // query on return, while retaining the one loaded data snapshot.
        search.Text="金丝布";Dispatcher.UIThread.RunJobs();
        window.Content=null;Dispatcher.UIThread.RunJobs();
        Check(!Field<DispatcherTimer>(view,"_debounce").IsEnabled,"Hidden page stops debounce");
        window.Content=view;Dispatcher.UIThread.RunJobs();
        Check((results.SelectedItem as GameDatabaseEntry)?.Name=="金丝布","Pending search resumes after reattach");
        window.Width=1150;
        category.SelectedItem="Boss"; subtype.SelectedItem="主线BOSS";
        search.Text="未收录的材料";Dispatcher.UIThread.RunJobs();
        PumpUntil(()=>results.ItemCount==0 && !Field<DispatcherTimer>(view,"_debounce").IsEnabled);
        Check(!Field<Button>(view,"_next").IsEnabled,"Empty page cannot advance");
        Capture("database-empty");
        Click(Field<StackPanel>(view,"_details").GetVisualDescendants().OfType<Button>()
            .Single(b=>b.Content is "清除搜索和筛选"));
        Check(string.IsNullOrEmpty(search.Text) && category.SelectedIndex==0 && subtype.SelectedIndex==0
            && results.SelectedItem==first && results.ItemCount==60,"Clear filters restores the first page without reloading");
        window.Close();
        Check(!Field<DispatcherTimer>(view,"_debounce").IsEnabled,"Detached page stops search timer");
        Check(calls==2,"Search/page operations must reuse the loaded snapshot");
        Console.WriteLine($"PASS catalogue/search/recipe/skills/behavior evidence/keyboard/narrow layout/retry/paging/disposal: {catalog.Entries.Count} entries; no client, controller or browser opened.");
        return 0;
    }
    private static void ValidateXiangyin(GameDatabaseCatalog catalog)
    {
        var boss=catalog.Entries.Single(e=>e.Id=="4399-1017744");
        Check(boss.Name=="香音神" && boss.Category=="Boss" && boss.Subtype=="主线BOSS","Xiangyin is a mainline Boss");
        Check(boss.References.Any(r=>r.Kind=="official" && r.Url==boss.SourceUrl && r.Url.EndsWith("/boss/1017744.html")),
            "Xiangyin references the official desktop guide");
        Check(GameDatabasePresentation.Facts(boss).Any(f=>f.Label=="出现地点" && f.Value.Contains("魔音幽谷")),
            "The player sees the valley as Xiangyin's location");
        var variant=boss.ConfigVariants.Single(v=>v.Id=="4283");
        Check(variant.Level=="136" && variant.Stats.Any(s=>s.Label=="魔抗" && s.Value=="0.52" && GameDatabasePresentation.Stat(s)=="52%"),
            "Xiangyin keeps the level and raw resistance ratio from the client");
        foreach (var name in new[]{"五音择一","幻香沉梦"})
            Check(boss.Skills.Any(s=>s.Name.Contains(name) && !string.IsNullOrWhiteSpace(s.Description)),"Missing Xiangyin skill: "+name);
        foreach (var query in new[]{"魔音幽谷","香音神 腰鼓男","乾闼婆 五音择一","香音神 妙香霓裳"})
            Check(catalog.Search(query,"Boss","主线BOSS").Contains(boss),"Cannot find Xiangyin with "+query);
        var behavior=boss.Behavior!;
        Check(behavior.MonsterIds.SequenceEqual(new[]{"4283"}),"Only Xiangyin's mainline variant receives the behavior tree");
        Check(behavior.Nodes.Any(n=>(n.Title+" "+n.Text).Contains("五音择一") && n.EvidenceIds.Length>0),
            "The five-tone behavior has traceable evidence");
        Check(behavior.Sources.Any(s=>s.SourceSha256=="51bf0b89e8d2038bd32bd5afb52f2e34d0cbf8d6ddc95ec0c245eb5069266604"),
            "Xiangyin behavior cites the V59.6 client snapshot");
    }
    private static void ValidateBehaviorFiles(string root)
    {
        var temporary=Path.Combine(Environment.GetEnvironmentVariable("GAME_DATABASE_TEST_DIR") ?? Path.GetTempPath(),"boss-behavior-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        File.Copy(Path.Combine(root,"catalog.json"),Path.Combine(temporary,"catalog.json"));
        Check(GameDatabaseCatalog.Load(temporary).Entries.All(e=>e.Behavior==null),"Older catalogue-only packages remain readable");
        var original=File.ReadAllText(Path.Combine(root,"boss-behaviors.json"));
        void Reject(Action<JsonNode> change,string message)
        {
            var doc=JsonNode.Parse(original)!;change(doc);
            File.WriteAllText(Path.Combine(temporary,"boss-behaviors.json"),doc.ToJsonString());
            try { GameDatabaseCatalog.Load(temporary);throw new Exception("Expected rejection: "+message); }
            catch (InvalidDataException) { }
        }
        Reject(doc=>doc["profiles"]![0]!["roots"]![0]!["evidence_ids"]=new JsonArray("missing-evidence"),"dangling evidence");
        Reject(doc=>doc["profiles"]![0]!["monster_ids"]=new JsonArray("90097-wrong-variant"),"wrong variant");
        Reject(doc=>doc["evidence"]![0]!["url"]="file:///C:/Windows","unsafe evidence URL");
    }
    private static void Render(Window window,string path)
    {
        Dispatcher.UIThread.RunJobs();window.UpdateLayout();
        using var image=new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)Math.Ceiling(window.ClientSize.Width),
            (int)Math.Ceiling(window.ClientSize.Height)),new Vector(96,96));
        image.Render(window);image.Save(path);
    }
}
internal sealed class TestApplication : Application
{
    public static string? ThemeDirectory { get; }=Environment.GetEnvironmentVariable("GAME_DATABASE_MFA_THEME_DIR");
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        if (ThemeDirectory is not { } directory) return;
        // Load the host's theme resources only, without initializing its services or game controller.
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving+=(_,name)=>
        {
            var path=Path.Combine(directory,name.Name+".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        foreach (var (assembly,type) in new[]{("FluentAvalonia","FluentAvalonia.Styling.FluentAvaloniaTheme"),("SukiUI","SukiUI.SukiTheme")})
        {
            var style=(IStyle)Activator.CreateInstance(Assembly.LoadFrom(Path.Combine(directory,assembly+".dll")).GetType(type,true)!)!;
            if (style.GetType().GetProperty("ThemeColor") is { } color) color.SetValue(style,Enum.Parse(color.PropertyType,"Blue"));
            Styles.Add(style);
        }
    }
}
namespace MFAAvalonia.ViewModels.Pages { public abstract class ViewModelBase { } }
