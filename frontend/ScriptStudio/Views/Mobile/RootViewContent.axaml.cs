using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Services;
using MFAAvalonia.Views.Pages;
using MFAAvalonia.Views.UserControls;
using MFAAvalonia.Views.UserControls.Settings;
using SukiUI.Controls;

namespace MFAAvalonia.Views.Mobile;

public partial class RootViewContent : UserControl
{
    private PageTourHost? _tour;
    private Flyout? _replayMenu;
    private ScriptStudioView? _lessonStudio;

    public RootViewContent()
    {
        InitializeComponent();
        var overlay = this.FindControl<TeachingTipOverlay>("TutorialOverlay")!;
        overlay.Dismissed += (_, _) =>
        {
            if (!IntroductionSession.IsActive && _tour?.IsPaused != true) LeaveLesson();
        };
        Loaded += (_, _) =>
        {
            if (Design.IsDesignMode || _tour != null) return;
            var firstPage = PageTourConfiguration.Current().RequiredPage;
            if (firstPage != null && !TourBusy()) RouteIntroduction(firstPage);
            _tour = new PageTourHost(this, overlay, CurrentTourPage, TourBusy, PageTourConfiguration.Current,
                TourObscured, RouteIntroduction);
            if (!IntroductionSession.IsActive) _tour.PauseCancelled += () => LeaveLesson();
        };
        Unloaded += (_, _) =>
        {
            _replayMenu?.Hide(); _tour?.Dispose(); _tour = null;
            LeaveLesson(false);
        };
    }

    private void LeaveLesson(bool loadIfAttached = true)
    {
        _lessonStudio?.LeaveLibraryTour(loadIfAttached);
        _lessonStudio = null;
    }

    private void RouteIntroduction(string? page)
    {
        if (page == null && IntroductionSession.IsActive)
        {
            // Recreate the host's cached instances using the untouched personal profile.
            Instances.RestartApplication();
            return;
        }
        if (SideMenu is not { } menu || TourBusy()) return;
        var target = menu.Items.OfType<SukiSideMenuItem>().FirstOrDefault(item => page switch
        {
            "script_library" => item.PageContent is ScriptStudioView,
            "game_database" => item.PageContent is GameDatabaseView,
            _ => item.PageContent is InstanceContainerView
        });
        if (target == null) return;
        if (target.PageContent is ScriptStudioView studio)
        {
            (_lessonStudio = studio).EnterLibraryTour();
            studio.SelectGuidePage("script_library");
        }
        menu.SelectedItem = target;
        if (page != "script_library") LeaveLesson(false);
    }

    private SukiSideMenu? SideMenu => this.GetVisualDescendants().OfType<SukiSideMenu>().FirstOrDefault();
    private bool Visible(Control control) => TeachingTipOverlay.VisibleBounds(control, this) != null;
    private Control? Named(Control owner, params string[] names) => owner.GetVisualDescendants().OfType<Control>()
        .FirstOrDefault(c => names.Contains(c.Name) && Visible(c));

    private bool TourBusy()
    {
        // Read existing memory only. In particular, do not create a processor or game-management service here.
        lock (ScriptStudioGuard.SyncRoot)
            if (ScriptStudioGuard.IsCapturing ||
                !string.IsNullOrEmpty(ScriptStudioGuard.UpdateBlockReason)) return true;
        return MaaProcessorManager.IsInstanceCreated && MaaProcessorManager.Instance.Instances.Any(p => p.IsTaskRunActive);
    }

    private bool TourObscured()
    {
        lock (ScriptStudioGuard.SyncRoot)
            if (ScriptStudioGuard.GameManagementOperations != 0) return true;
        return PageTourHost.HasModalWindow(this) || (MaaProcessorManager.IsInstanceCreated &&
            MaaProcessorManager.Instance.Instances.Any(p => p.IsConnecting));
    }

    private PageTourPage? CurrentTourPage()
    {
        if (SideMenu is not { IsEffectivelyVisible: true } menu) return null;
        var scope = ConfigurationManager.Current.Config;
        if (menu.SelectedItem?.PageContent is ScriptStudioView script && Visible(script))
            return new PageTourPage(script.GuidePageId, script, script.DataContext, scope,
                PageTourCatalog.Steps(script.GuidePageId, step => script.FindGuideTarget(step, Visible),
                    script.BeginBindingLesson, script.EndBindingLesson, script.OwnsBindingLessonInput));
        if (menu.SelectedItem?.PageContent is GameDatabaseView database && Visible(database))
            return new PageTourPage("game_database", database, database.DataContext, scope,
                PageTourCatalog.Steps("game_database", step => database.FindGuideTarget(step, Visible)));
        if (menu.SelectedItem?.PageContent is InstanceContainerView home)
        {
            var task = home.GetVisualDescendants().OfType<TaskQueueView>().FirstOrDefault(Visible);
            if (task == null) return null;
            Control? Target(string step) => step switch
            {
                "connection" => Named(task, "DeviceSelectorPanel", "DeviceSelectorPanelCompact") ?? Named(task, "TopToolbar"),
                "task_list" => Named(task, "TaskListCard"),
                "task_settings" or "rounds" => Named(task, "SettingCard"),
                "live_view" => Named(task, "LiveViewCard", "LiveViewFrame"),
                "game_management" => Named(task, "IntroductionCard"),
                "run_stop" => Named(task, "TaskToggleBorder", "TaskToggleBorder1"),
                "logs" => Named(task, "LogCard"),
                _ => null
            };
            return new PageTourPage("task_page", task, task.DataContext, scope, PageTourCatalog.Steps("task_page", Target));
        }
        if (menu.SelectedItem?.PageContent is SettingsView settings)
        {
            var version = settings.GetVisualDescendants().OfType<VersionUpdateSettingsUserControl>().FirstOrDefault();
            // Settings sections share a scrolling page. Merely constructing an offscreen section is not an entry.
            if (version == null || TeachingTipOverlay.VisibleBounds(version, this) is not { Height: >= 120 }) return null;
            Control? Target(string step) => Named(version, step switch
            { "version" => "TourVersion", "export_backup" => "TourExportBackup", "import_backup" => "TourImportBackup", _ => "" });
            return new PageTourPage("version_transfer", version, version.DataContext, scope, PageTourCatalog.Steps("version_transfer", Target));
        }
        return null;
    }

    // Kept for the framework's existing Settings/About tutorial button.
    public void TryStartTutorial()
    {
        if (_tour == null) return;
        var anchor = Named(this, "TutorialCard") ?? this;
        var choices = new StackPanel { Spacing = 8, MaxWidth = 300 };
        choices.Children.Add(new TextBlock { Text = "重看页面介绍", FontWeight = Avalonia.Media.FontWeight.SemiBold });
        if (TourBusy() || TourObscured()) choices.Children.Add(new TextBlock { Text = "请在任务、录制或连接结束后重看。", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        else foreach (var page in PageTourCatalog.Pages)
        {
            var button = new Button { Content = page.Label, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            button.Click += async (_, _) =>
            {
                _replayMenu?.Hide();
                var tour = _tour;
                if (tour == null) return;
                var started = false;
                try { started = await tour.ReplayAsync(page.Id, token => NavigateForReplayAsync(page.Id, token)); }
                catch (Exception error) { LoggerHelper.Warning("页面介绍未打开：" + error.Message); }
                finally { if (!started && !IntroductionSession.IsActive) LeaveLesson(); }
            };
            choices.Children.Add(button);
        }
        _replayMenu?.Hide();
        _replayMenu = new Flyout { Content = choices };
        _replayMenu.ShowAt(anchor);
    }

    internal bool OpenTaskBinding(string name, string entry)
    {
        if (SideMenu is not { } menu || TourObscured()) return false;
        var target = menu.Items.OfType<SukiSideMenuItem>().FirstOrDefault(item => item.PageContent is ScriptStudioView);
        if (target?.PageContent is not ScriptStudioView studio || !studio.FocusBinding(name, entry)) return false;
        menu.SelectedItem = target;
        return true;
    }

    private async Task<bool> NavigateForReplayAsync(string page, CancellationToken cancellation)
    {
        var tour = _tour;
        var menu = SideMenu;
        if (menu == null || TourBusy() || TourObscured()) return false;
        var items = menu.Items.OfType<SukiSideMenuItem>().Concat(menu.FooterMenuItems.OfType<SukiSideMenuItem>()).ToArray();
        var script = items.Select(i => i.PageContent).OfType<ScriptStudioView>().FirstOrDefault();
        // The same dirty-document dialog as ordinary editor navigation; cancelling leaves the destination unopened.
        if (script != null && !await script.PrepareGuideNavigationAsync(page)) return false;
        if (cancellation.IsCancellationRequested || tour == null || !ReferenceEquals(tour, _tour) || TourBusy() || TourObscured()) return false;
        var target = items.FirstOrDefault(i => page switch
        {
            "task_page" => i.PageContent is InstanceContainerView,
            "script_library" or "timeline_editor" => i.PageContent is ScriptStudioView,
            "game_database" => i.PageContent is GameDatabaseView,
            "version_transfer" => i.PageContent is SettingsView,
            _ => false
        });
        if (target == null) return false;
        if (page == "script_library" && target.PageContent is ScriptStudioView library)
        {
            (_lessonStudio = library).EnterLibraryTour();
            if (!library.InLibraryTour) return false;
        }
        menu.SelectedItem = target;
        if (target.PageContent is ScriptStudioView studio) studio.SelectGuidePage(page);
        if (target.PageContent is SettingsView settings)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (cancellation.IsCancellationRequested) return;
                settings.UpdateLayout();
                var version = settings.GetVisualDescendants().OfType<VersionUpdateSettingsUserControl>().FirstOrDefault();
                version?.FindControl<Control>("TourVersion")?.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
        return true;
    }

    private void SwitchToDarkTheme(object? sender, RoutedEventArgs e) => Instances.GuiSettingsUserControlModel.BaseTheme = ThemeVariant.Dark;
    private void SwitchToLightTheme(object? sender, RoutedEventArgs e) => Instances.GuiSettingsUserControlModel.BaseTheme = ThemeVariant.Light;
}
