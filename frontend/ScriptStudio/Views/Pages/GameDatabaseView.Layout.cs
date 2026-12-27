using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using MFAAvalonia.Controls;
using MFAAvalonia.Services;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace MFAAvalonia.Views.Pages;

public sealed partial class GameDatabaseView
{
    private readonly Grid _root = new() { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 14 };
    private readonly Grid _filters = new() { ColumnSpacing = 12, RowSpacing = 6 };
    private readonly TextBlock _title = new() { Text = "游戏百科", FontSize = PlayerUi.TitleSize, FontWeight = FontWeight.Bold,
        VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _search = new() { Watermark = "搜索名称、地点或技能，空格组合关键词", MinHeight = 40 };
    private readonly ComboBox _category = new() { ItemsSource = new[] { "全部分类", "装备", "道具", "Boss" }, SelectedIndex = 0 };
    private readonly ComboBox _subtype = new() { ItemsSource = new[] { "全部子类" }, SelectedIndex = 0 };
    private readonly Grid _body = new();
    private readonly GridSplitter _splitter = new() { Background = Brushes.Transparent };
    private readonly ListBox _results = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
    private readonly TextBlock _status = new() { FontWeight = FontWeight.SemiBold, FontSize = 14,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _page = new() { FontSize = 13, Opacity = .75, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _previous = new(), _next = new(), _back = new();
    private readonly Button _retry = new() { Content = "重新加载", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Grid _article = new() { RowDefinitions = new RowDefinitions("Auto,*") };
    private Border _articleSurface = null!;
    private readonly Grid _entryHeader = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
        RowDefinitions = new RowDefinitions("Auto,Auto"), Margin = new Thickness(18,14,18,12) };
    private readonly ContentControl _identity = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly WrapPanel _shortcuts = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _details = new() { Spacing = 14, Margin = new Thickness(20, 0, 20, 20) };
    private readonly ScrollViewer _detailScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock _notice = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private static readonly IBrush Hairline = Brush.Parse("#288090A8");

    private Control BuildPage()
    {
        Resources.ThemeDictionaries[ThemeVariant.Light] = Palette(false);
        Resources.ThemeDictionaries[ThemeVariant.Dark] = Palette(true);
        this.Bind(BackgroundProperty, new DynamicResourceExtension("DbCanvas"));
        this.Bind(ForegroundProperty, new DynamicResourceExtension("DbInk"));
        _category.HorizontalAlignment = _subtype.HorizontalAlignment = HorizontalAlignment.Stretch;
        _category.MinHeight = _subtype.MinHeight = 40;
        AutomationProperties.SetName(_search, "搜索游戏百科");
        AutomationProperties.SetName(_category, "资料分类");
        AutomationProperties.SetName(_subtype, "子类");
        _filters.Children.AddRange([_title, _search, _category, _subtype]);
        _root.Children.Add(_filters);
        Grid.SetRow(_body, 1); _root.Children.Add(_body);
        _body.Children.Add(ResultsPane());
        _body.Children.Add(_splitter);
        Grid.SetColumn(_identity, 1); Grid.SetColumn(_shortcuts, 2);
        _entryHeader.Children.AddRange([_back, _identity, _shortcuts]);
        _article.Children.Add(_entryHeader);
        _detailScroll.Content = _details;
        Grid.SetRow(_detailScroll, 1); _article.Children.Add(_detailScroll);
        _articleSurface = Surface(_article);
        _body.Children.Add(_articleSurface);
        _article.SizeChanged += (_,_) => ArrangeShortcuts();
        IconButton(_back, "返回上一条目", "M19 12 H4 M11 5 L4 12 L11 19");
        _back.Margin = new Thickness(0,0,10,0);
        ResizePage();
        return _root;
    }

    private static ResourceDictionary Palette(bool dark) => new()
    {
        ["DbCanvas"] = Brush.Parse(dark ? "#191C22" : "#F3F6FB"),
        ["DbSurface"] = Brush.Parse(dark ? "#24272E" : "#FFFFFF"),
        ["DbInk"] = Brush.Parse(dark ? "#E8EDF6" : "#17243A"),
        ["DbAccent"] = Brush.Parse(dark ? "#91BBFF" : "#1057DE"),
        ["DbSelected"] = Brush.Parse(dark ? "#243F67" : "#EAF2FF"),
        ["DbHover"] = Brush.Parse(dark ? "#343944" : "#F2F5FA"),
        ["DbBoss"] = Brush.Parse(dark ? "#FFB080" : "#C45921"),
        ["DbItem"] = Brush.Parse(dark ? "#66D9C4" : "#067B70"),
    };

    private static Border Surface(Control content)
    {
        var border = new Border { Child = content, CornerRadius = new CornerRadius(12),
            BorderBrush = Hairline, BorderThickness = new Thickness(1), ClipToBounds = true };
        border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("DbSurface"));
        return border;
    }

    private static PathShape Glyph(string data, double size, string brush)
    {
        var icon = new PathShape { Data = Geometry.Parse(data), Stretch = Stretch.Uniform, Width = size, Height = size,
            StrokeThickness = size >= 20 ? 1.9 : 1.6,
            StrokeLineCap = PenLineCap.Round, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        icon.Bind(PathShape.StrokeProperty, new DynamicResourceExtension(brush));
        return icon;
    }

    // Rows use reusable category symbols. Only the selected record decodes an image from disk.
    private static Border Emblem(string category, double size, Bitmap? image = null)
    {
        var (brush, tint, outline) = category switch
        {
            "Boss" => ("DbBoss", "#1DF78848", "M5 10 L2 3 L9 6 H15 L22 3 L19 10 L20 15 L16 20 L12 22 L8 20 L4 15 Z M7 11 L10 13 M17 11 L14 13 M10 17 H14"),
            "装备" => ("DbAccent", "#1C578DF8", "M12 2 L21 6 V11 Q21 18 12 22 Q3 18 3 11 V6 Z M12 6 V17 M8 10 H16"),
            _ => ("DbItem", "#1D1CB99C", "M3 9 L7 4 H17 L21 9 L12 21 Z M3 9 H21 M12 4 L8 9 L12 21 L16 9 Z")
        };
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size*.26),
            Background = Brush.Parse(tint), VerticalAlignment = VerticalAlignment.Center,
            Child = image == null ? Glyph(outline, size*.54, brush) : new Image { Source = image, Margin = new Thickness(3), Stretch = Stretch.Uniform } };
    }

    private static void CompactButton(Button button, string name, Control content)
    {
        AutomationProperties.SetName(button, name);
        button.MinHeight = 32; button.MinWidth = 32;
        button.Padding = new Thickness(0); button.Margin = new Thickness(0);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.Content = content;
        button.Template = new FuncControlTemplate<Button>((owner,_) => new ContentPresenter
        {
            CornerRadius = new CornerRadius(7), HorizontalContentAlignment=HorizontalAlignment.Center,
            VerticalContentAlignment=VerticalAlignment.Center,
            [!ContentPresenter.ContentProperty] = owner[!ContentControl.ContentProperty],
            [!ContentPresenter.BackgroundProperty] = owner[!TemplatedControl.BackgroundProperty]
        });
        button.Background = Brushes.Transparent;
        button.PropertyChanged += (_,e) =>
        {
            if (e.Property == IsPointerOverProperty || e.Property == Button.IsPressedProperty ||
                e.Property == IsKeyboardFocusWithinProperty)
                button.Background = button.IsPressed ? Brush.Parse("#335889FF") :
                    button.IsPointerOver || button.IsKeyboardFocusWithin ? Brush.Parse("#205889FF") : Brushes.Transparent;
        };
    }

    private static void IconButton(Button button, string name, string path)
    {
        CompactButton(button,name,Glyph(path,14,"DbInk"));
        ToolTip.SetTip(button,name);
    }

    private Control ResultsPane()
    {
        IconButton(_previous,"上一页","M15 4 L7 12 L15 20");
        IconButton(_next,"下一页","M9 4 L17 12 L9 20");
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(15,7,7,7) };
        var pageControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { _previous, _page, _next } };
        Grid.SetColumn(pageControls,1); header.Children.AddRange([_status,pageControls]);
        _results.ItemTemplate = new FuncDataTemplate<GameDatabaseEntry>((entry,_) =>
        {
            if (entry == null) return null;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 11, Margin = new Thickness(12,9) };
            grid.Children.Add(Emblem(entry.Category,34));
            var titles = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(new TextBlock { Text = entry.Name, FontSize = 14, FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            titles.Children.Add(PlayerUi.Text(Kind(entry),12,true));
            Grid.SetColumn(titles,1); grid.Children.Add(titles); return grid;
        });
        _results.Styles.Add(new Style(x=>x.OfType<ListBoxItem>()) { Setters =
        {
            new Setter(TemplatedControl.TemplateProperty, new FuncControlTemplate<ListBoxItem>((item,_) =>
            {
                // Keep the host's selection color off the presenter. The two layers below follow our palette.
                var row = new ContentPresenter { Margin = new Thickness(6,1), CornerRadius = new CornerRadius(8),
                    Background = Brushes.Transparent,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    [!ContentPresenter.ContentProperty] = item[!ContentControl.ContentProperty],
                    [!ContentPresenter.ContentTemplateProperty] = item[!ContentControl.ContentTemplateProperty] };
                row.Bind(ContentPresenter.ForegroundProperty, new DynamicResourceExtension("DbInk"));
                var hover = new Border { CornerRadius=row.CornerRadius, Margin=row.Margin,
                    [!IsVisibleProperty]=item[!IsPointerOverProperty] };
                hover.Bind(Border.BackgroundProperty,new DynamicResourceExtension("DbHover"));
                var selected = new Border { CornerRadius=row.CornerRadius, Margin=row.Margin,
                    [!IsVisibleProperty]=item[!ListBoxItem.IsSelectedProperty] };
                selected.Bind(Border.BackgroundProperty,new DynamicResourceExtension("DbSelected"));
                return new Grid { Background=Brushes.Transparent, Children={ hover,selected,row } };
            }))
        }});
        ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Disabled);
        var pane = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        pane.Children.Add(new Border { Child=header, BorderBrush=Hairline, BorderThickness=new Thickness(0,0,0,1) });
        Grid.SetRow(_results,1); _results.Margin = new Thickness(0,5); pane.Children.Add(_results);
        return Surface(pane);
    }

    private static string Kind(GameDatabaseEntry entry) => entry.Category == "Boss" && entry.Subtype.EndsWith("BOSS",StringComparison.Ordinal)
        ? entry.Subtype.Replace("BOSS"," Boss") : entry.Category + " · " + entry.Subtype;

    private void ShowHeading(GameDatabaseEntry entry)
    {
        ToolTip.SetTip(_identity,null);
        if (_catalog != null && entry.Icon != null)
        {
            try
            {
                using var stream = File.OpenRead(Path.Combine(_catalog.Root, entry.Icon));
                _bitmap = Bitmap.DecodeToWidth(stream, 92);
            }
            catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
            { ToolTip.SetTip(_identity, $"图标未加载（{error.GetType().Name}）{error.Message}"); }
        }
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        header.Children.Add(Emblem(entry.Category,48,_bitmap));
        var titles = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text=entry.Name, FontSize=21, FontWeight=FontWeight.Bold, TextWrapping=TextWrapping.Wrap });
        var kind = Kind(entry);
        if (entry.ConfigVariants is [var variant] && int.TryParse(variant.Level, out var level) && level > 0)
            kind += $"  ·  {level} 级";
        titles.Children.Add(PlayerUi.Text(kind,13,true));
        Grid.SetColumn(titles,1); header.Children.Add(titles);
        _identity.Content = header;
        _notice.IsVisible = false; _details.Children.Add(_notice);
        Shortcut("概览",null);
        ArrangeShortcuts();
    }

    private void ShowMessage(string heading, string text)
    {
        _details.Children.Clear();
        var message = new StackPanel { Margin = new Thickness(0,28,0,0), Spacing = 10 };
        message.Children.Add(new TextBlock { Text=heading, FontWeight=FontWeight.SemiBold, FontSize=18, TextWrapping=TextWrapping.Wrap });
        message.Children.Add(PlayerUi.Text(text,14,true));
        _details.Children.Add(message);
        _details.Children.Add(_retry);
        if (_catalog != null)
        {
            var clear = new Button { Content = "清除搜索和筛选", HorizontalAlignment = HorizontalAlignment.Left };
            clear.Click += (_,_) =>
            {
                _search.Text = ""; _filtering = true; _category.SelectedIndex = 0;
                UpdateSubtypes(); Filter(); _search.Focus();
            };
            message.Children.Add(clear);
        }
    }

    private void ShowLinkError(Exception error)
    {
        _notice.Text = $"无法打开链接（{error.GetType().Name}）{error.Message}";
        _notice.IsVisible = true; _detailScroll.Offset = default;
    }

    private void AddFactRow(StackPanel group, string label, Control value)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("0.26*,*"), ColumnSpacing = 14 };
        var caption = PlayerUi.Text(label.Replace("（","\n（"),13,true); caption.LineHeight = 22;
        row.Children.Add(caption); Grid.SetColumn(value,1); row.Children.Add(value);
        group.Children.Add(new Border { Child=row, Padding=new Thickness(0,10), BorderBrush=Hairline, BorderThickness=new Thickness(0,1,0,0) });
    }

    private static Border SkillNumber(int index)
    {
        var label = new TextBlock { Text=index.ToString("00"), FontWeight=FontWeight.SemiBold, FontSize=12,
            VerticalAlignment=VerticalAlignment.Center, HorizontalAlignment=HorizontalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("DbAccent"));
        var block = new Border { Child=label, CornerRadius=new CornerRadius(6), Width=28, Height=23, VerticalAlignment=VerticalAlignment.Top };
        block.Bind(Border.BackgroundProperty,new DynamicResourceExtension("DbSelected"));
        return block;
    }

    private void AddSection(string name, string title)
    {
        var heading = new TextBlock { Text=title, FontSize=17, FontWeight=FontWeight.SemiBold, TextWrapping=TextWrapping.Wrap };
        var section = new Border { Child=heading, Padding=new Thickness(0,14,0,0), BorderThickness=new Thickness(0,1,0,0), BorderBrush=Hairline };
        _details.Children.Add(section);
        Shortcut(name,section);
    }

    private void Shortcut(string name, Control? anchor)
    {
        var label = new TextBlock { Text=name, FontSize=13, FontWeight=FontWeight.SemiBold,
            VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(8,0) };
        label.Bind(TextBlock.ForegroundProperty,new DynamicResourceExtension("DbAccent"));
        var button = new Button();
        CompactButton(button,name,label);
        button.Click += (_,_) => _detailScroll.Offset = new Vector(0,anchor?.Bounds.Y ?? 0);
        _shortcuts.Children.Add(button);
    }

    private void ArrangeShortcuts()
    {
        var compact = _article.Bounds.Width < 610;
        Grid.SetRow(_shortcuts,compact ? 1 : 0);
        Grid.SetColumn(_shortcuts,compact ? 0 : 2);
        Grid.SetColumnSpan(_shortcuts,compact ? 3 : 1);
        _shortcuts.Margin = new Thickness(compact ? -6 : 8,compact ? 6 : 0,0,0);
    }

    private void ResizePage()
    {
        var narrow = Bounds.Width < 780;
        if (_narrow == narrow) return;
        _narrow = narrow;
        _root.Margin = new Thickness(narrow ? 10 : 20);
        _root.RowSpacing = narrow ? 8 : 14;
        _filters.ColumnDefinitions = new ColumnDefinitions(narrow ? "*,*" : "Auto,*,144,154");
        _filters.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
        _title.IsVisible = !narrow;
        _title.Margin = new Thickness(0,0,18,0);
        Grid.SetColumn(_search,narrow ? 0 : 1); Grid.SetColumnSpan(_search,narrow ? 2 : 1);
        Grid.SetRow(_category,narrow ? 1 : 0); Grid.SetRow(_subtype,narrow ? 1 : 0);
        Grid.SetColumn(_category,narrow ? 0 : 2); Grid.SetColumn(_subtype,narrow ? 1 : 3);
        _body.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "284,14,*");
        _body.RowDefinitions = new RowDefinitions(narrow ? "0.37*,10,*" : "*");
        if (!narrow) { _body.ColumnDefinitions[0].MinWidth = 240; _body.ColumnDefinitions[2].MinWidth = 340; }
        else { _body.RowDefinitions[0].MinHeight = 115; _body.RowDefinitions[2].MinHeight = 145; }
        Grid.SetColumn(_splitter,narrow ? 0 : 1); Grid.SetColumn(_articleSurface,narrow ? 0 : 2);
        Grid.SetRow(_splitter,narrow ? 1 : 0); Grid.SetRow(_articleSurface,narrow ? 2 : 0);
        _splitter.ResizeDirection = narrow ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        _splitter.HorizontalAlignment = HorizontalAlignment.Stretch;
        _splitter.VerticalAlignment = VerticalAlignment.Stretch;
    }
}
