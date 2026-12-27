using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MFAAvalonia.Services;
using MFAAvalonia.Controls;
using MFAAvalonia.ViewModels.Pages;

namespace MFAAvalonia.Views.Pages;

/// <summary>Offline PC-game catalogue, using the host's native navigation/theme.</summary>
public sealed partial class GameDatabaseView : UserControl
{
    private const int PageSize = 60;
    private readonly GameDatabaseViewModel _vm;
    private readonly Stack<GameDatabaseEntry> _history = new();
    private GameDatabaseEntry? _currentEntry;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private GameDatabaseCatalog? _catalog;
    private GameDatabaseEntry[] _matches = [];
    private Bitmap? _bitmap;
    private int _pageIndex;
    private bool _loading, _filtering, _filterPending;
    private bool? _narrow;

    public GameDatabaseView(GameDatabaseViewModel viewModel)
    {
        _vm = viewModel; DataContext = viewModel; PlayerUi.Apply(this); FontSize=15;
        Content = BuildPage();
        _debounce.Tick += (_, _) => { _debounce.Stop(); Filter(); };
        _search.TextChanged += (_, _) => { _filterPending = true; _debounce.Stop(); _debounce.Start(); };
        _category.SelectionChanged += (_, _) => { if (!_filtering) { UpdateSubtypes(); Filter(); } };
        _subtype.SelectionChanged += (_, _) => { if (!_filtering) Filter(); };
        _results.SelectionChanged += (_, _) => { _history.Clear(); ShowDetails(_results.SelectedItem as GameDatabaseEntry); };
        _back.Click += (_, _) => { if (_history.TryPop(out var previous)) ShowDetails(previous); };
        _previous.Click += (_, _) => { _pageIndex--; RenderPage(); };
        _next.Click += (_, _) => { _pageIndex++; RenderPage(); };
        _retry.Click += async (_, _) => await LoadAsync();
        AttachedToVisualTree += async (_, _) =>
        {
            if (_catalog == null) await LoadAsync();
            else if (_filterPending) Filter();
            else ShowDetails(_currentEntry ?? _results.SelectedItem as GameDatabaseEntry);
        };
        DetachedFromVisualTree += (_, _) => { _debounce.Stop(); ReleaseBitmap(); };
        SizeChanged += (_, _) => ResizePage();
        ShowDetails(null);
    }

    // The same controls survive paging, failed loads and the narrow layout.
    public Control? FindGuideTarget(string step, Func<Control, bool> visible)
    {
        Control? target = step switch
        {
            "database_search" => _filters,
            "database_results" => _results,
            "database_details" => _entryHeader.IsVisible ? _shortcuts : _detailScroll,
            _ => null
        };
        return target != null && visible(target) ? target : null;
    }

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true; _retry.IsVisible = false; _status.Text = "正在加载…";
        try { _catalog = await _vm.LoadAsync(); UpdateSubtypes(); Filter(); }
        catch (Exception error) { _status.Text = "加载失败"; _retry.IsVisible = true; ShowMessage("百科暂时无法打开", error.Message); }
        finally { _loading = false; }
    }
    private void UpdateSubtypes()
    {
        _filtering = true;
        var category = Category;
        _subtype.ItemsSource = new[] { "全部子类" }.Concat((_catalog?.Entries ?? []).Where(e => category == "全部" || e.Category == category)
            .Select(e => e.Subtype).Distinct().OrderBy(s => s, StringComparer.Ordinal)).ToArray();
        _subtype.SelectedIndex = 0; _filtering = false;
    }
    private void Filter()
    {
        if (_catalog == null) return;
        _debounce.Stop(); _filterPending = false;
        _matches = _catalog.Search(_search.Text, Category, _subtype.SelectedIndex > 0 ? (string)_subtype.SelectedItem! : "全部");
        _pageIndex = 0; RenderPage();
        _status.Text = string.IsNullOrWhiteSpace(_search.Text) && _category.SelectedIndex == 0 && _subtype.SelectedIndex == 0
            ? $"全部 {_matches.Length:N0} 项" : $"找到 {_matches.Length:N0} 项";
    }
    private string Category => _category.SelectedIndex > 0 ? (string)_category.SelectedItem! : "全部";

    private void RenderPage()
    {
        var count = Math.Max(1, (_matches.Length + PageSize - 1) / PageSize);
        _pageIndex = Math.Clamp(_pageIndex, 0, count - 1);
        _history.Clear();
        _results.ItemsSource = _matches.Skip(_pageIndex * PageSize).Take(PageSize).ToArray();
        _results.SelectedIndex = _matches.Length == 0 ? -1 : 0;
        _previous.IsEnabled = _pageIndex > 0; _next.IsEnabled = _pageIndex + 1 < count;
        _page.Text = $"{_pageIndex + 1} / {count}";
        if (_matches.Length != 0) _results.ScrollIntoView(0);
        if (_matches.Length == 0) ShowDetails(null);
    }
    private void ShowDetails(GameDatabaseEntry? entry)
    {
        ReleaseBitmap(); _details.Children.Clear(); _detailScroll.Offset = default;
        _currentEntry=entry;
        _back.IsVisible = _history.Count > 0;
        _entryHeader.IsVisible = entry != null;
        _shortcuts.Children.Clear();
        if (entry == null)
        {
            _identity.Content = null;
            if (_catalog == null) ShowMessage("正在加载游戏百科", "离线资料无需连接游戏。");
            else ShowMessage("没有找到匹配条目", "换一个关键词，或清除当前分类和搜索条件。");
            return;
        }
        ShowHeading(entry);
        var facts = GameDatabasePresentation.Facts(entry);
        if (facts.Length > 0)
        {
            var group = new StackPanel();
            foreach (var fact in facts)
            {
                var value = new StackPanel { Spacing = 4, Children = { FactText(fact) } };
                if ((fact.Label=="获取方式" || fact.Label.StartsWith("用途",StringComparison.Ordinal))
                    && !_catalog!.LinkSpans(fact).Any(span=>span.Target!=null)
                    && entry.References.FirstOrDefault(reference=>reference.Kind!="client") is { } source)
                {
                    var sourceLink=FactLink(new("查看来源 ↗",source.Url),13);
                    sourceLink.HorizontalAlignment=HorizontalAlignment.Left;
                    value.Children.Add(sourceLink);
                }
                AddFactRow(group, fact.Label, value);
            }
            _details.Children.Add(group);
        }
        if (entry.Skills.Length > 0)
        {
            AddSection("技能", $"技能（{entry.Skills.Length}）");
            var skills = new StackPanel { Spacing = 15 };
            for (var i = 0; i < entry.Skills.Length; ++i)
            {
                var skill = entry.Skills[i];
                var text = new StackPanel { Spacing = 4 };
                text.Children.Add(new TextBlock { Text = skill.Name, FontWeight = FontWeight.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap });
                text.Children.Add(new SelectableTextBlock { Text = GameDatabasePresentation.FormatText(skill.Description),
                    TextWrapping = TextWrapping.Wrap, FontSize=14, LineHeight=23, Opacity=.84 });
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
                row.Children.Add(SkillNumber(i+1));
                Grid.SetColumn(text,1); row.Children.Add(text);
                skills.Children.Add(row);
            }
            _details.Children.Add(skills);
        }
        if (entry.Behavior is { } behavior) ShowBehavior(behavior);
        if (entry.ConfigVariants.Length > 0)
        {
            var variants = new StackPanel { Spacing = 10 };
            variants.Children.Add(PlayerUi.Text("不同等级与场景的属性可能不同，以游戏内显示为准。", 12, true));
            for (var index = 0; index < entry.ConfigVariants.Length; index++)
            {
                var variant = entry.ConfigVariants[index];
                var stats = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 24, RowSpacing = 8 };
                foreach (var stat in variant.Stats)
                {
                    var row = stats.RowDefinitions.Count; stats.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                    var label = PlayerUi.Text(stat.Label.Replace("（比例）",""), 14, true); Grid.SetRow(label, row); stats.Children.Add(label);
                    var value = new SelectableTextBlock { Text = GameDatabasePresentation.Stat(stat), FontWeight = FontWeight.SemiBold, FontSize=15, TextWrapping=TextWrapping.Wrap };
                    Grid.SetRow(value, row); Grid.SetColumn(value, 1); stats.Children.Add(value);
                }
                if (entry.ConfigVariants.Length == 1)
                {
                    if (variant.Locations.Length > 0)
                        variants.Children.Add(PlayerUi.Text("适用场景　" + string.Join("、", variant.Locations), 14));
                    variants.Children.Add(stats);
                }
                else
                {
                    variants.Children.Add(new Expander { Header = GameDatabasePresentation.VariantTitle(variant, $"属性记录 {index + 1}"),
                        Content = stats, HorizontalAlignment = HorizontalAlignment.Stretch });
                }
            }
            AddSection("属性", "属性参考");
            _details.Children.Add(variants);
        }
        AddSection("来源", "资料来源");
        var references = new StackPanel { Spacing = 8 };
        references.Children.Add(PlayerUi.Text("资料可能随游戏更新变化，获取方式与数值以游戏内为准。", 12, true));
        foreach (var reference in entry.References.Where(reference => reference.Kind != "client").DistinctBy(reference => reference.Url))
        {
            var button = new Button { Content = reference.Kind == "wiki" ? "查看社区攻略" : "查看官方图鉴", HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += async (_, _) =>
            {
                if (!GameDatabaseCatalog.IsReferenceUrl(reference.Url)) return;
                try { if (TopLevel.GetTopLevel(this) is { } top) await top.Launcher.LaunchUriAsync(new Uri(reference.Url)); }
                catch (Exception error) { ShowLinkError(error); }
            };
            references.Children.Add(button);
        }
        foreach (var fact in entry.WikiFacts.Where(fact => !string.IsNullOrWhiteSpace(fact.Value)))
            references.Children.Add(new Expander { Header = "社区补充资料", IsExpanded = false,
                Content = new SelectableTextBlock { Text = GameDatabasePresentation.FormatText(fact.Value), TextWrapping = TextWrapping.Wrap, LineHeight=24 }, HorizontalAlignment = HorizontalAlignment.Stretch });
        _details.Children.Add(references);
        if (entry.Behavior != null) ShowEvidence(entry.Behavior);
    }
    private void ShowBehavior(GameBossBehavior behavior)
    {
        AddSection("行为树", "行为树");
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(PlayerUi.Text(behavior.Scope, 14));
        content.Children.Add(PlayerUi.Text(behavior.Version, 12, true));
        content.Children.Add(PlayerUi.Text("点箭头展开分支，悬停可查看依据。", 13, true));
        var tree = new TreeView { Name="BossBehaviorTree", ItemsSource=behavior.Roots.Select(n => BehaviorItem(n, behavior, 0)).ToArray(),
            HorizontalAlignment=HorizontalAlignment.Stretch };
        ScrollViewer.SetHorizontalScrollBarVisibility(tree, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(tree, "Boss 行为树");
        content.Children.Add(tree);
        content.Children.Add(PlayerUi.Text(behavior.Summary, 12, true));
        _details.Children.Add(PlayerUi.Card(content));
    }
    private void ShowEvidence(GameBossBehavior behavior)
    {
        var sources = new StackPanel { Spacing=12 };
        foreach (var source in behavior.Sources)
        {
            var item = new StackPanel { Spacing=4 };
            item.Children.Add(PlayerUi.Text(source.Title, 14));
            item.Children.Add(PlayerUi.Text(source.Version, 12, true));
            item.Children.Add(new SelectableTextBlock { Text=source.Locator, TextWrapping=TextWrapping.Wrap, FontSize=12 });
            var hashes = new SelectableTextBlock { Text=$"文件 SHA-256：{source.Sha256}\n原始包 SHA-256：{source.SourceSha256}",
                TextWrapping=TextWrapping.Wrap, FontSize=12 };
            item.Children.Add(new Expander { Header="校验摘要", Content=hashes, HorizontalAlignment=HorizontalAlignment.Stretch });
            item.Children.Add(FactLink(new("查看来源 ↗",source.Url),13));
            sources.Children.Add(item);
        }
        _details.Children.Add(new Expander { Header="行为依据与版本（离线核对）", Content=sources,
            HorizontalAlignment=HorizontalAlignment.Stretch });
    }
    private TreeViewItem BehaviorItem(GameBehaviorNode node, GameBossBehavior behavior, int depth)
    {
        var header = new StackPanel { Spacing=4, Margin=new Thickness(0,5) };
        header.Children.Add(new TextBlock { Text=node.Title, TextWrapping=TextWrapping.Wrap, FontSize=depth==0 ? 16 : 14, LineHeight=23,
            FontWeight=FontWeight.SemiBold });
        if (!string.IsNullOrWhiteSpace(node.Text)) header.Children.Add(new TextBlock { Text=node.Text, TextWrapping=TextWrapping.Wrap, FontSize=14, LineHeight=23, Opacity=.82 });
        var proof=string.Join("\n",node.EvidenceIds.Select(id => behavior.Evidence[id]).Select(s => s.Title+" · "+s.Version+"\n"+s.Locator));
        ToolTip.SetTip(header,proof);
        var item = new TreeViewItem { Header=header, IsExpanded=depth==0, HorizontalAlignment=HorizontalAlignment.Stretch,
            ItemsSource=node.Children.Select(child => BehaviorItem(child, behavior, depth+1)).ToArray() };
        AutomationProperties.SetName(item,node.Title);
        AutomationProperties.SetHelpText(item,proof);
        return item;
    }
    private SelectableTextBlock FactText(GameFact fact)
    {
        var text = new SelectableTextBlock { TextWrapping=TextWrapping.Wrap, FontFamily=PlayerUi.Font, FontSize=15, LineHeight=25, Inlines=new InlineCollection() };
        foreach (var span in _catalog?.LinkSpans(fact) ?? [new GameTextSpan(fact.Value)])
        {
            if (span.Target==null) { text.Inlines.Add(new Run(span.Text)); continue; }
            text.Inlines.Add(new InlineUIContainer(FactLink(span)));
        }
        return text;
    }
    private HyperlinkButton FactLink(GameTextSpan span, double fontSize=15)
    {
        var label=new TextBlock { Text=span.Text, FontFamily=PlayerUi.Font, FontSize=fontSize, LineHeight=25 };
        label.Bind(TextBlock.ForegroundProperty,new DynamicResourceExtension("DbAccent"));
        var link = new HyperlinkButton { Content=label, Padding=new Thickness(0), Margin=new Thickness(0), BorderThickness=new Thickness(0),
            MinWidth=0, MinHeight=0, FontFamily=PlayerUi.Font, FontSize=fontSize, VerticalAlignment=VerticalAlignment.Center };
        AutomationProperties.SetName(link,span.Text);
        // Embedded controls otherwise use their entire height as the baseline.
        // Use the actual text metrics so links and adjacent prose share a line.
        label.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        TextBlock.SetBaselineOffset(link,label.TextLayout.TextLines[0].Baseline);
        var destination=_catalog?.FindLinkEntry(span.Target!);
        ToolTip.SetTip(link,destination==null ? "打开资料网页："+span.Target : "查看百科："+destination.Name);
        link.Click += async (_,_) =>
        {
            if (destination!=null)
            {
                if (_currentEntry?.Id==destination.Id) return;
                if (_currentEntry!=null) _history.Push(_currentEntry);
                ShowDetails(destination);
            }
            else if (GameDatabaseCatalog.IsReferenceUrl(span.Target!))
            {
                try { if (TopLevel.GetTopLevel(this) is { } top) await top.Launcher.LaunchUriAsync(new Uri(span.Target!)); }
                catch (Exception error) { ShowLinkError(error); }
            }
        };
        return link;
    }
    private void ReleaseBitmap() { _bitmap?.Dispose(); _bitmap = null; }
}
