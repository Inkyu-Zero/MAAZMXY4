using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.Services;
using MFAAvalonia.Views.Mobile;
using MFAAvalonia.Views.Pages;

namespace MFAAvalonia.Views.UserControls;

/// <summary>Reuse the studio's last catalog. Rendering a queue never starts a worker.</summary>
public sealed class TaskBindingButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private StudioBindingIndex? _index;

    public TaskBindingButton()
    {
        FontSize = 11;
        MinHeight = 22;
        MinWidth = 0;
        Padding = new Thickness(5, 2);
        Margin = new Thickness(4, 0, 0, 0);
        VerticalAlignment = VerticalAlignment.Center;
        DataContextChanged += (_, _) => Refresh();
        PointerEntered += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            _index = StudioBindingIndex.For(top);
            _index.Changed += Refresh;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_index != null) _index.Changed -= Refresh;
            _index = null;
        };
        Click += (_, _) =>
        {
            if (DataContext is DragItemViewModel { InterfaceItem: { Name: { } name, Entry: { } entry } } row
                && this.FindAncestorOfType<RootViewContent>()?.OpenTaskBinding(name, entry) != true)
                row.OwnerViewModel?.AddLog("脚本工具暂时无法打开。请等待当前操作结束后再试。");
        };
    }

    private void Refresh()
    {
        if (DataContext is not DragItemViewModel { IsResourceOptionItem: false, InterfaceItem: { Name: { } name, Entry: { } entry } task } row)
        {
            IsVisible = false;
            return;
        }
        IsVisible = true;
        var state = _index?.Find(name, entry);
        string hint = state == null ? "打开脚本库查看此任务的绑定。" :
            $"脚本库最近一次刷新 · {state.Label}" + (state.File == null ? "" : " · " + state.File);
        var label = state?.Label ?? "查看绑定";
        if (state?.Invalid == true) hint += "\n请检查脚本是否完整，并重新绑定。";
        else if (state?.Mode == "replace")
        {
            if (task.Option?.Any(o => o.Name == "挂机模式" && o.Index == 1) == true)
            {
                label = "挂机冲突";
                hint += "\n挂机需要原任务流程，请改为仅替换回放。";
            }
            else if (row.OwnerViewModel?.Processor is { } processor && GameManagementService.HasRecoveryPolicy(processor))
            {
                label = "托管冲突";
                hint += "\n整任务替换无法使用自动恢复，请保留原流程或关闭托管。";
            }
            if (entry == "生存大冒险_入口") hint += "\n当前仅执行脚本，DP 和强化学习答题不生效。";
        }
        Content = label;
        ToolTip.SetTip(this, hint);
    }
}
