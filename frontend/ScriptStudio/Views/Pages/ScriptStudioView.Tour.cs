using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace MFAAvalonia.Views.Pages;

public sealed partial class ScriptStudioView
{
    // A separately constructed presentation keeps all real controls, items and unsaved edits detached.
    // It shares the view's layout builders but has no client subscriptions, polling, editor or input actions.
    private readonly bool _exampleOnly;
    private ScriptStudioView? _example;
    private object? _regularPage;
    private Grid? _sampleRow;
    private Button? _sampleBind;
    private Flyout? _sampleFlyout;
    private Action? _onLessonBound;
    private Action? _arrangeExample;
    private Control? _recordingTarget;

    public bool InLibraryTour => _example != null;
    public string GuidePageId => !InLibraryTour && _tabs.SelectedIndex == 1 ? "timeline_editor" : "script_library";

    public async Task<bool> PrepareGuideNavigationAsync(string page) =>
        !_busy && !_vm.Capturing && (page == "script_library" || page == GuidePageId || await EnsureSavedAsync());

    public void SelectGuidePage(string page)
    {
        if (!InLibraryTour) _tabs.SelectedIndex = page == "timeline_editor" ? 1 : 0;
    }

    public void EnterLibraryTour()
    {
        if (InLibraryTour || _exampleOnly || _busy || _vm.Capturing) return;
        _poll.Stop(); _libraryDelay.Stop(); _editorDelay.Stop();
        _regularPage = Content;
        _example = new ScriptStudioView(_vm, exampleOnly: true);
        Content = _example;
    }

    public void LeaveLibraryTour(bool loadIfAttached = true)
    {
        if (_example == null) return;
        EndBindingLesson();
        Content = _regularPage;
        _regularPage = null;
        _example = null;
        if (loadIfAttached && _attached) _ = ActivateLibraryAsync();
    }

    private void SetUpLibraryExample()
    {
        _documentTitle.Text = "教学演示";
        _libraryCount.Text = "1 个脚本";
        _status.Text = "教学绑定不会保存。";
        _save.IsEnabled = false;
        foreach (var button in _documentActions) button.IsEnabled = false;
        _search.IsReadOnly = true;
        _windows.ItemsSource = new[] { "造梦盒子（演示）" }; _windows.SelectedIndex = 0;
        var sample = new JsonObject { ["name"] = "教学示例 · 移动与攻击" };
        _sampleRow = (Grid)BuildLibraryRow(sample, false);
        _library.Items.Add(new ListBoxItem { Content = _sampleRow, HorizontalContentAlignment = HorizontalAlignment.Stretch });
    }

    private void SetUpExampleLayout(Grid layout, Border library, ScrollViewer recorder)
    {
        // Show the relevant half of the same layout at compact widths. The recorder is display-only.
        _recordingExpander!.IsHitTestVisible = false;
        _recordingExpander.Bind(Avalonia.Controls.Documents.TextElement.ForegroundProperty, new DynamicResourceExtension("SukiText"));
        _arrangeExample = () =>
        {
            var narrow = layout.Bounds.Width < 900;
            if (narrow != _libraryNarrow)
            {
                _libraryNarrow = narrow;
                layout.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 12);
                layout.ColumnDefinitions[2].Width = new GridLength(narrow ? 0 : 300);
                Grid.SetColumn(recorder, narrow ? 0 : 2);
            }
            library.IsVisible = !narrow || _recordingTarget == null;
            recorder.IsVisible = !narrow || _recordingTarget != null;
            if (_recordingTarget == _windows) recorder.Offset = default;
        };
        layout.SizeChanged += (_, _) =>
        {
            _arrangeExample();
            ScrollExampleStepIntoView();
        };
    }

    private void ConfigureExampleRow(Grid row, StackPanel info, Button bind, Button edit, Button more)
    {
        _sampleBind = bind;
        foreach (var text in info.Children.OfType<TextBlock>())
            text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("SukiText"));
        var notice = (TextBlock)info.Children[1];
        notice.FontWeight = FontWeight.Bold;
        notice.TextDecorations = TextDecorations.Underline;
        notice.Opacity = 1;
        edit.IsEnabled = more.IsEnabled = false;
        row.RowDefinitions = new RowDefinitions("Auto,Auto");
        row.SizeChanged += (_, _) =>
        {
            var compact = row.Bounds.Width < 410;
            var stack = row.Bounds.Width < 265;
            row.ColumnDefinitions[1].Width = compact ? GridLength.Auto : new GridLength(160);
            row.ColumnSpacing = compact ? 4 : 8;
            edit.IsVisible = more.IsVisible = !compact;
            Grid.SetColumnSpan(info, stack ? 4 : 1);
            Grid.SetColumn(bind, stack ? 0 : 1);
            Grid.SetColumnSpan(bind, stack ? 4 : 1);
            Grid.SetRow(bind, stack ? 1 : 0);
        };
    }

    public Control BeginBindingLesson(Action completed)
    {
        EnterLibraryTour();
        if (_example is not { } page) return this;
        page._onLessonBound ??= completed;
        page.ShowExampleTarget(null);
        page.ShowExampleBinding(false);
        return page._sampleRow!;
    }

    private void ShowExampleBinding(bool bound)
    {
        // Resuming at the bound/recorder steps also needs to show the completed exercise.
        if (_sampleBind?.Content is TextBlock caption)
            caption.Text = bound ? "教学任务" : "绑定任务…";
    }

    public void EndBindingLesson()
    {
        if (_example is not { } page) return;
        page._onLessonBound = null;
        page._sampleFlyout?.Hide();
        page._sampleFlyout = null;
    }

    public bool OwnsBindingLessonInput(object? source)
    {
        if (source is not Visual visual || _example?._sampleFlyout?.Content is not Control popup) return false;
        return ReferenceEquals(visual, popup) || visual.GetVisualAncestors().Contains(popup);
    }

    private void OpenExampleBinding(Button anchor)
    {
        if (_onLessonBound == null || _sampleFlyout?.IsOpen == true || anchor.GetVisualRoot() == null) return;
        var tasks = new JsonArray(new JsonObject { ["id"] = "lesson", ["label"] = "教学任务", ["modes"] = new JsonArray("pipeline") });
        var (picker, flyout) = CreateBindingFlyout(anchor, tasks, "teaching-example", canBind: true, exampleOnly: true);
        _sampleFlyout = flyout;
        var apply = new Button { Name = "TourConfirmBinding", Content = "确定", IsEnabled = false, Padding = new Thickness(14, 9), MinHeight = 38 };
        apply.Classes.Add("Flat");
        var cancel = new Button { Content = "取消", Padding = new Thickness(14, 9), MinHeight = 38 };
        picker.SelectionChanged += () => apply.IsEnabled = picker.Choices.Count == 1;
        cancel.Click += (_, _) => flyout.Hide();
        apply.Click += (_, _) =>
        {
            if (_onLessonBound == null || _sampleFlyout != flyout || !flyout.IsOpen || picker.Choices.Count != 1) return;
            var notify = _onLessonBound;
            _onLessonBound = null;
            flyout.Hide();
            ShowExampleBinding(true);
            notify();
        };
        picker.Children.Add(Wrap(apply, cancel));
        flyout.Closed += (_, _) => { if (_sampleFlyout == flyout) _sampleFlyout = null; };
        flyout.ShowAt(anchor);
    }

    private void ShowExampleTarget(Control? target)
    {
        if (ReferenceEquals(_recordingTarget, target)) return;
        _recordingTarget = target;
        _arrangeExample?.Invoke();
        UpdateLayout();
        ScrollExampleStepIntoView();
        UpdateLayout();
    }

    private void ScrollExampleStepIntoView()
    {
        _recordingTarget?.BringIntoView();
        // In a short viewport keep the second control in each explanation below the highlighted one.
        if (_recordingTarget == _windows) _countdown.BringIntoView();
        if (_recordingTarget == _stop) _pause.BringIntoView();
        if (_recordingTarget == _discardRecording) _doubleClickDiscard.BringIntoView();
    }

    public Control? FindGuideTarget(string step, Func<Control, bool> visible)
    {
        var page = _example ?? this;
        Control? Named(string name) => page.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name && visible(c));
        Control? record = step switch
        {
            "record_window" => page._windows,
            "record_start" => page._record,
            "record_stop" => page._stop,
            "record_double_discard" => page._discardRecording,
            _ => null
        };
        _example?.ShowExampleTarget(record);
        if (step == "bound" || record != null) _example?.ShowExampleBinding(true);
        return record ?? step switch
        {
            "library" => (Control?)_example?._sampleRow ?? Named("TourScriptLibrary"),
            "binding" => (Control?)_example?._sampleRow ?? Named("ScriptTaskBinding") ?? Named("TourScriptLibrary"),
            "bound" => _example?._sampleBind,
            "timeline" => _timelineScroll,
            "inspector" => _inspectorPane,
            "save_undo" => Named("TourScriptToolbar"),
            _ => null
        };
    }
}
