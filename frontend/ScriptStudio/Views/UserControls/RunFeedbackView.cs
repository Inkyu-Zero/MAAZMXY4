using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Threading;
using MFAAvalonia.ViewModels.Other;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Services;
using MFAAvalonia.Views.Pages;
using MFAAvalonia.Views.UserControls.Dashboard;

namespace MFAAvalonia.Views.UserControls
{
    public sealed class RunFeedbackView : StackPanel
    {
        private readonly TextBlock _line = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = .85 };
        private readonly TextBlock _advice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        private readonly WrapPanel _tools = new();
        private readonly Button _copy = new() { Content = "复制脱敏摘要" };
        private readonly Button _logs = new() { Content = "展开日志" };

        internal static bool TryLocate(ItemsControl list, TaskRunFeedback report)
        {
            if (report.LogMarker.Length == 0) return false;
            for (int index = list.Items.Count - 1; index >= 0; index--)
            {
                if (list.Items[index] is not LogItemViewModel log || !log.Content.StartsWith(report.LogMarker, StringComparison.Ordinal))
                    continue;
                if (list.ContainerFromIndex(index) is not { } container) return false;
                container.BringIntoView();
                return true;
            }
            return false;
        }

        public RunFeedbackView()
        {
            IsVisible = false;
            Margin = new Thickness(6, 3, 2, 6);
            Spacing = 4;
            Children.Add(_line);
            Children.Add(_advice);
            foreach (var button in new[] { _logs, _copy })
            {
                button.FontSize = 12; button.Padding = new Thickness(8, 4);
                button.Margin = new Thickness(0, 0, 6, 3);
                _tools.Children.Add(button);
            }
            Children.Add(_tools);
            _logs.Click += (_, _) =>
            {
                var page = this.FindAncestorOfType<TaskQueueView>();
                var card = page?.FindControl<DashboardCard>("LogCard");
                if (card == null) { _logs.Content = "请查看日志卡片"; return; }
                if (DataContext is not TaskRunFeedback report || page?.DataContext is not TaskQueueViewModel owner) return;
                card.ShowTaskLog();
                card.BringIntoView();
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(report, DataContext) || !ReferenceEquals(owner, page.DataContext)) return;
                    var list = card.GetVisualDescendants().OfType<ItemsControl>()
                        .FirstOrDefault(control => ReferenceEquals(control.ItemsSource, owner.LogItemViewModels));
                    if (list == null) { _logs.Content = "请查看日志卡片"; return; }
                    var found = TryLocate(list, report);
                    _logs.Content = found ? "已定位本轮日志" : "记录已移出列表";
                    if (!found)
                        _advice.Text = report.Advice + "\n请按以下时间和编号查看日志文件。\n" + report.FailureContext + " " + report.LogMarker;
                }, DispatcherPriority.Loaded);
            };
            _copy.Click += async (_, _) =>
            {
                if (DataContext is not TaskRunFeedback report) return;
                try
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard == null) throw new InvalidOperationException();
                    await clipboard.SetTextAsync(report.SafeSummary);
                    if (ReferenceEquals(report, DataContext)) _copy.Content = "已复制";
                }
                catch (Exception) { if (ReferenceEquals(report, DataContext)) _copy.Content = "复制失败，请重试"; }
            };
            DataContextChanged += (_, _) =>
            {
                IsVisible = DataContext is TaskRunFeedback;
                if (DataContext is not TaskRunFeedback report) return;
                _line.Text = report.Progress;
                _tools.IsVisible = _advice.IsVisible = report.Failed;
                _advice.Text = report.Failed ? report.Advice : "";
                _copy.Content = "复制脱敏摘要";
                _logs.Content = "定位本轮日志";
            };
        }
    }
}

namespace MFAAvalonia.Views.UserControls.Dashboard
{
    public partial class DashboardCard
    {
        internal void ShowTaskLog()
        {
            if (!IsCollapsed) return;
            IsCollapsed = false;
            CollapseStateChanged?.Invoke(this, false);
        }
    }
}
